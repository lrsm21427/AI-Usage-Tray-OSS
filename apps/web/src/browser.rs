use std::{env, fs, path::Path, sync::mpsc};
use webview2_com::{Microsoft::Web::WebView2::Win32::*, *};
use windows::{
    core::{w, Interface, HSTRING, PCWSTR, PWSTR},
    Win32::{
        Foundation::{E_OUTOFMEMORY, HWND, RECT},
        System::Com::{STGM_CREATE, STGM_SHARE_EXCLUSIVE, STGM_WRITE},
        UI::{
            Shell::{SHCreateMemStream, SHCreateStreamOnFileEx},
            WindowsAndMessaging::GetClientRect,
        },
    },
};

use crate::{commands::Command, window::*, AppResult};

const HOME: &str = "https://usage-tray.invalid/index.html";

pub struct Browser {
    controller: ICoreWebView2Controller,
    view: ICoreWebView2,
    pub commands: mpsc::Receiver<Command>,
}

impl Browser {
    pub unsafe fn new(hwnd: HWND, ui: &Path) -> AppResult<Self> {
        let folder =
            std::path::PathBuf::from(env::var_os("LOCALAPPDATA").ok_or("找不到本地用户目录")?)
                .join("AIUsageTray")
                .join("WebView2");
        let (tx, rx) = mpsc::channel();
        CreateCoreWebView2EnvironmentCompletedHandler::wait_for_async_operation(
            Box::new(move |handler| {
                CreateCoreWebView2EnvironmentWithOptions(
                    PCWSTR::null(),
                    &HSTRING::from(folder.as_os_str()),
                    None,
                    &handler,
                )
                .map_err(Into::into)
            }),
            Box::new(move |result, value| {
                result?;
                let _ = tx.send(value);
                Ok(())
            }),
        )
        .map_err(|e| format!("无法启动 WebView2，请检查 Microsoft Edge WebView2 运行时。{e}"))?;
        let environment = rx.recv()?.ok_or("WebView2 初始化失败")?;
        let (tx, rx) = mpsc::channel();
        let factory = environment.clone();
        CreateCoreWebView2ControllerCompletedHandler::wait_for_async_operation(
            Box::new(move |handler| {
                factory
                    .CreateCoreWebView2Controller(hwnd, &handler)
                    .map_err(Into::into)
            }),
            Box::new(move |result, value| {
                result?;
                let _ = tx.send(value);
                Ok(())
            }),
        )?;
        let controller = rx.recv()?.ok_or("无法启动 WebView2 窗口")?;
        let view = controller.CoreWebView2()?;
        let settings = view.Settings()?;
        settings.SetAreDevToolsEnabled(false)?;
        settings.SetAreDefaultContextMenusEnabled(false)?;
        settings.SetIsStatusBarEnabled(false)?;
        settings.SetAreHostObjectsAllowed(false)?;
        if let Ok(settings) = settings.cast::<ICoreWebView2Settings3>() {
            settings.SetAreBrowserAcceleratorKeysEnabled(false)?;
        }
        // API keys belong to the native account store, never the browser profile.
        if let Ok(settings) = settings.cast::<ICoreWebView2Settings4>() {
            settings.SetIsPasswordAutosaveEnabled(false)?;
            settings.SetIsGeneralAutofillEnabled(false)?;
        }
        if let Ok(ctrl) = controller.cast::<ICoreWebView2Controller2>() {
            ctrl.SetDefaultBackgroundColor(COREWEBVIEW2_COLOR {
                A: 255,
                R: 28,
                G: 31,
                B: 36,
            })?;
        }
        serve_ui(&view, environment, ui)?;
        let mut token = 0;
        let (commands_tx, commands) = mpsc::sync_channel(12);
        view.add_WebMessageReceived(
            &WebMessageReceivedEventHandler::create(Box::new(move |_, args| {
                if let Some(args) = args {
                    let mut text = PWSTR::null();
                    args.Source(&mut text)?;
                    if take_pwstr(text) != HOME || args.TryGetWebMessageAsString(&mut text).is_err()
                    {
                        return Ok(());
                    }
                    let message = take_pwstr(text);
                    match message.as_str() {
                        "ready" => post(hwnd, READY),
                        "rendered" => post(hwnd, RENDERED),
                        text if text.starts_with("tooltip:") => update_tip(hwnd, &text[8..]),
                        _ => {
                            // Dispatch outside the WebView2 callback. Native dialogs run a nested event loop.
                            if let Some(command) = Command::parse(message) {
                                if commands_tx.try_send(command).is_ok() {
                                    post(hwnd, COMMAND);
                                } else {
                                    post(hwnd, REJECTED);
                                }
                            } else {
                                post(hwnd, REJECTED);
                            }
                        }
                    }
                }
                Ok(())
            })),
            &mut token,
        )?;
        view.add_NavigationCompleted(
            &NavigationCompletedEventHandler::create(Box::new(move |_, args| {
                if let Some(args) = args {
                    let mut ok = Default::default();
                    args.IsSuccess(&mut ok)?;
                    if !ok.as_bool() {
                        post(hwnd, LOAD_FAILED);
                    }
                }
                Ok(())
            })),
            &mut token,
        )?;
        let browser = Self {
            controller,
            view,
            commands,
        };
        browser.resize(hwnd, true)?;
        browser.view.Navigate(&HSTRING::from(HOME))?;
        Ok(browser)
    }

    pub unsafe fn resize(&self, hwnd: HWND, visible: bool) -> AppResult<()> {
        if visible {
            let mut bounds = RECT::default();
            GetClientRect(hwnd, &mut bounds)?;
            self.controller.SetBounds(bounds)?;
            self.controller.NotifyParentWindowPositionChanged()?;
        }
        self.controller.SetIsVisible(visible)?;
        Ok(())
    }

    pub unsafe fn send(&self, json: &str) -> AppResult<()> {
        self.view.PostWebMessageAsJson(&HSTRING::from(json))?;
        Ok(())
    }

    pub unsafe fn notice(&self, ok: bool, message: &str) -> AppResult<()> {
        self.send(&serde_json::json!({"event":"notice", "ok":ok, "message":message}).to_string())
    }

    pub unsafe fn screenshot(&self, file: &Path) -> AppResult<()> {
        if !file.is_absolute()
            || !file
                .extension()
                .is_some_and(|ext| ext.eq_ignore_ascii_case("png"))
        {
            return Err("AI_TRAY_SCREENSHOT 必须是 PNG 文件的完整路径".into());
        }
        let stream = SHCreateStreamOnFileEx(
            &HSTRING::from(file.as_os_str()),
            (STGM_CREATE | STGM_WRITE | STGM_SHARE_EXCLUSIVE).0,
            0,
            true,
            None,
        )?;
        let view = self.view.clone();
        CapturePreviewCompletedHandler::wait_for_async_operation(
            Box::new(move |callback| {
                view.CapturePreview(
                    COREWEBVIEW2_CAPTURE_PREVIEW_IMAGE_FORMAT_PNG,
                    &stream,
                    &callback,
                )
                .map_err(Into::into)
            }),
            Box::new(|result| result),
        )?;
        Ok(())
    }
}

impl Drop for Browser {
    fn drop(&mut self) {
        unsafe {
            let _ = self.controller.Close();
        }
    }
}

// Serve only the local bundle. No TCP listener, file: origin, or direct filesystem bridge.
unsafe fn serve_ui(
    view: &ICoreWebView2,
    environment: ICoreWebView2Environment,
    ui: &Path,
) -> AppResult<()> {
    let html = fs::read(ui.join("index.html"))?;
    let css = fs::read(ui.join("style.css"))?;
    let js = fs::read(ui.join("app.js"))?;
    let mut token = 0;
    view.AddWebResourceRequestedFilter(w!("*"), COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL)?;
    view.add_WebResourceRequested(&WebResourceRequestedEventHandler::create(Box::new(move |_, args| {
        if let Some(args) = args {
            let mut uri = PWSTR::null();
            args.Request()?.Uri(&mut uri)?;
            let resource = match take_pwstr(uri).as_str() {
                HOME => Some((&html, "text/html")),
                "https://usage-tray.invalid/style.css" => Some((&css, "text/css")),
                "https://usage-tray.invalid/app.js" => Some((&js, "text/javascript")),
                _ => None,
            };
            let response = if let Some((body, mime)) = resource {
                let stream = SHCreateMemStream(Some(body)).ok_or(E_OUTOFMEMORY)?;
                let headers = HSTRING::from(format!(
                    "Content-Type: {mime}; charset=utf-8\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff"
                ));
                environment.CreateWebResourceResponse(&stream, 200, w!("OK"), &headers)?
            } else {
                environment.CreateWebResourceResponse(None, 403, w!("Blocked"), w!("Cache-Control: no-store"))?
            };
            args.SetResponse(&response)?;
        }
        Ok(())
    })), &mut token)?;
    view.add_NavigationStarting(
        &NavigationStartingEventHandler::create(Box::new(|_, args| {
            if let Some(args) = args {
                let mut uri = PWSTR::null();
                args.Uri(&mut uri)?;
                if take_pwstr(uri) != HOME {
                    args.SetCancel(true)?;
                }
            }
            Ok(())
        })),
        &mut token,
    )?;
    view.add_NewWindowRequested(
        &NewWindowRequestedEventHandler::create(Box::new(|_, args| {
            if let Some(args) = args {
                args.SetHandled(true)?;
            }
            Ok(())
        })),
        &mut token,
    )?;
    Ok(())
}
