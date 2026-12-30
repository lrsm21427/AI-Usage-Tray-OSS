#![windows_subsystem = "windows"]

mod browser;
mod commands;
mod engine;
mod preferences;
mod window;

use browser::Browser;
use commands::Command;
use engine::Service;
use preferences::{Alerts, Preferences};
use serde_json::Value;
use std::{env, path::PathBuf, process::ExitCode};
use window::*;
use windows::{
    core::{w, HSTRING},
    Win32::{
        System::Com::{CoInitializeEx, CoUninitialize, COINIT_APARTMENTTHREADED},
        UI::{
            Shell::{Shell_NotifyIconW, NIM_ADD},
            WindowsAndMessaging::*,
        },
    },
};

type AppResult<T> = Result<T, Box<dyn std::error::Error>>;

struct Host {
    exe: PathBuf,
    isolated: bool,
    prefs: Preferences,
    alerts: Alerts,
    service: Service,
}

impl Host {
    unsafe fn dispatch(
        &mut self,
        window: &Window,
        browser: &Browser,
        command: Command,
    ) -> AppResult<()> {
        // Exercise the engine protocol in offline fixtures without touching Windows settings.
        let fixture_action = matches!(command, Command::Action(_))
            && env::var_os("AI_TRAY_OFFLINE").is_some_and(|s| s == "1")
            && env::var_os("AI_TRAY_DATA_DIR").is_some_and(|s| PathBuf::from(s).is_absolute());
        if self.isolated
            && !fixture_action
            && !matches!(command, Command::Refresh | Command::Background)
        {
            browser.send(&self.prefs.event())?;
            browser.notice(false, "测试模式下不更改本机设置")?;
            return Ok(());
        }
        match command {
            Command::Refresh => self.service.send("refresh".into())?,
            Command::Action(line) => self.service.send(line)?,
            Command::Startup(enabled) => {
                self.prefs.set_startup(enabled, &self.exe)?;
                browser.send(&self.prefs.event())?;
            }
            Command::Alerts(enabled) => {
                self.prefs.set_alerts(enabled)?;
                self.alerts = Alerts::default();
                browser.send(&self.prefs.event())?;
                self.service.send(self.prefs.engine_line())?;
            }
            Command::CopyClaude => {
                commands::copy_claude(window.hwnd, self.exe.parent().ok_or("找不到程序目录")?)?;
                browser.notice(true, "已复制 Claude Code 状态栏配置")?;
            }
            Command::Background => {
                let _ = ShowWindow(window.hwnd, SW_HIDE);
            }
            Command::Import | Command::Export { .. } => {
                let export = match &command {
                    Command::Export { period, ext } => Some((period.as_str(), ext.as_str())),
                    _ => None,
                };
                match commands::choose_file(window.hwnd, export)? {
                    Some(line) => self.service.send(line)?,
                    None => browser.notice(false, "已取消文件选择")?,
                }
            }
        }
        Ok(())
    }
}

fn main() -> ExitCode {
    let test = env::args_os().any(|s| s == "--smoke-test");
    unsafe {
        if !test {
            if let Ok(hwnd) = FindWindowW(CLASS, None) {
                post(hwnd, SHOW);
                return ExitCode::SUCCESS;
            }
        }
        if CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_err() {
            return ExitCode::FAILURE;
        }
        let result = run(test);
        CoUninitialize();
        match result {
            Ok(()) => ExitCode::SUCCESS,
            Err(e) => {
                if test {
                    eprintln!("{e}");
                } else {
                    MessageBoxW(
                        None,
                        &HSTRING::from(e.to_string()),
                        w!("AI Usage Tray"),
                        MB_ICONERROR,
                    );
                }
                ExitCode::FAILURE
            }
        }
    }
}

unsafe fn run(test: bool) -> AppResult<()> {
    const TIMEOUT: usize = 1;
    const CAPTURE: usize = 2;
    const READ_PIPE: usize = 3;
    let exe = env::current_exe()?;
    let dir = exe.parent().ok_or("找不到程序目录")?;
    let window = Window::open(test)?;
    let hwnd = window.hwnd;
    let browser = Browser::new(hwnd, &dir.join("ui"))?;
    let isolated = test || env::var_os("AI_TRAY_OFFLINE").is_some_and(|s| s == "1");
    let mut host = Host {
        exe: exe.clone(),
        isolated,
        prefs: if isolated {
            Preferences::default()
        } else {
            Preferences::load(&exe)
        },
        alerts: Alerts::default(),
        service: Service::new(dir),
    };
    // The timer also resumes delivery after a nested Win32 popup menu loop.
    if SetTimer(Some(hwnd), READ_PIPE, 300, None) == 0 {
        return Err(windows::core::Error::from_thread().into());
    }
    if test {
        SetTimer(Some(hwnd), TIMEOUT, 60_000, None);
    } else if !env::args_os().any(|s| s == "--tray") {
        window.show();
    }
    let mut ready = false;
    let mut capturing = false;
    let mut latest: Option<String> = None;
    let mut msg = MSG::default();
    loop {
        match GetMessageW(&mut msg, None, 0, 0).0 {
            -1 => return Err(windows::core::Error::from_thread().into()),
            0 => {
                return if test {
                    Err("测试未完成".into())
                } else {
                    Ok(())
                }
            }
            _ => {}
        }
        if msg.hwnd == hwnd {
            match msg.message {
                READY => {
                    ready = true;
                    browser.send(&host.prefs.event())?;
                    if let Some(json) = &latest {
                        browser.send(json)?;
                    }
                }
                WM_TIMER if msg.wParam.0 == READ_PIPE => {
                    if !ready {
                        continue;
                    }
                    for _ in 0..8 {
                        let json = match host.service.poll(&host.prefs) {
                            Ok(Some(json)) => json,
                            Ok(None) => break,
                            Err(message) if test => return Err(message.into()),
                            Err(message) => {
                                browser.notice(false, message)?;
                                break;
                            }
                        };
                        let Ok(data) = serde_json::from_str::<Value>(&json) else {
                            browser.notice(false, "用量服务返回了无效数据")?;
                            continue;
                        };
                        if data.get("event").is_none() && data["schema"] == 1 {
                            host.service.connected();
                            if host.prefs.alerts {
                                if let Some(message) = host.alerts.update(&data) {
                                    notify(hwnd, &message);
                                }
                            }
                            browser.send(&json)?;
                            latest = Some(json);
                        } else {
                            browser.send(&json)?;
                        }
                    }
                }
                MENU | COMMAND => {
                    let command = if msg.message == MENU {
                        popup(&window, &host.prefs)
                    } else {
                        browser.commands.try_recv().ok()
                    };
                    if let Some(cmd) = command {
                        if let Err(error) = host.dispatch(&window, &browser, cmd) {
                            browser.send(&host.prefs.event())?;
                            browser.notice(false, &format!("操作未完成：{error}"))?;
                        }
                    }
                }
                REJECTED => browser.notice(false, "命令无效、过长或过于频繁")?,
                SHOW => window.show(),
                RESIZE => browser.resize(
                    hwnd,
                    test || (IsWindowVisible(hwnd).as_bool() && !IsIconic(hwnd).as_bool()),
                )?,
                RENDERED if test && ready && latest.is_some() && !capturing => {
                    capturing = true;
                    SetTimer(Some(hwnd), CAPTURE, 450, None);
                }
                WM_TIMER if test && msg.wParam.0 == CAPTURE => {
                    KillTimer(Some(hwnd), CAPTURE)?;
                    if let Some(file) = env::var_os("AI_TRAY_SCREENSHOT") {
                        browser.screenshot(&PathBuf::from(file))?;
                    }
                    return Ok(());
                }
                WM_TIMER if test && msg.wParam.0 == TIMEOUT => return Err("渲染超时".into()),
                LOAD_FAILED if !ready => return Err("无法加载本地界面，请检查 ui 目录。".into()),
                RESTORE_TRAY => {
                    if let Some(tray) = &window.tray {
                        let _ = Shell_NotifyIconW(NIM_ADD, tray);
                    }
                }
                _ => {}
            }
        }
        let _ = TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
}
