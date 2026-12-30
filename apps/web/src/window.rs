use crate::{commands::Command, preferences::Preferences};
use std::{cell::Cell, mem::size_of};
use windows::{
    core::{w, Result, HSTRING, PCWSTR},
    Win32::{
        Foundation::{HINSTANCE, HWND, LPARAM, LRESULT, POINT, RECT, WPARAM},
        Graphics::{
            Dwm::{DwmSetWindowAttribute, DWMWA_USE_IMMERSIVE_DARK_MODE},
            Gdi::{GetStockObject, BLACK_BRUSH, HBRUSH},
        },
        System::LibraryLoader::GetModuleHandleW,
        UI::{
            HiDpi::{
                GetDpiForSystem, SetProcessDpiAwarenessContext,
                DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2,
            },
            Shell::*,
            WindowsAndMessaging::*,
        },
    },
};

pub const CLASS: PCWSTR = w!("AIUsageTray.Rust.Web");
const TRAY: u32 = WM_APP + 1;
pub const RESTORE_TRAY: u32 = WM_APP + 2;
pub const READY: u32 = WM_APP + 3;
pub const COMMAND: u32 = WM_APP + 4;
pub const RENDERED: u32 = WM_APP + 5;
pub const RESIZE: u32 = WM_APP + 6;
pub const SHOW: u32 = WM_APP + 7;
pub const LOAD_FAILED: u32 = WM_APP + 8;
pub const REJECTED: u32 = WM_APP + 9;
pub const MENU: u32 = WM_APP + 10;
thread_local! { static TASKBAR_CREATED: Cell<u32> = const { Cell::new(0) }; }

pub fn post(hwnd: HWND, message: u32) {
    unsafe {
        let _ = PostMessageW(Some(hwnd), message, WPARAM(0), LPARAM(0));
    }
}

pub struct Window {
    pub hwnd: HWND,
    pub tray: Option<NOTIFYICONDATAW>,
}

pub unsafe fn update_tip(hwnd: HWND, value: &str) {
    let mut data = NOTIFYICONDATAW {
        cbSize: size_of::<NOTIFYICONDATAW>() as u32,
        hWnd: hwnd,
        uID: 1,
        uFlags: NIF_TIP,
        ..Default::default()
    };
    for (dest, ch) in data.szTip.iter_mut().take(127).zip(value.encode_utf16()) {
        *dest = ch;
    }
    let _ = Shell_NotifyIconW(NIM_MODIFY, &data);
}

impl Window {
    pub unsafe fn open(smoke: bool) -> Result<Self> {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        let instance = HINSTANCE(GetModuleHandleW(None)?.0);
        let icon = LoadIconW(Some(instance), PCWSTR(1 as *const u16))?;
        let class = if smoke {
            w!("AIUsageTray.Rust.Test")
        } else {
            CLASS
        };
        let wc = WNDCLASSW {
            hInstance: instance,
            hIcon: icon,
            hCursor: LoadCursorW(None, IDC_ARROW)?,
            lpszClassName: class,
            lpfnWndProc: Some(window_proc),
            hbrBackground: HBRUSH(GetStockObject(BLACK_BRUSH).0),
            ..Default::default()
        };
        if RegisterClassW(&wc) == 0 {
            return Err(windows::core::Error::from_thread());
        }
        let mut area = RECT::default();
        SystemParametersInfoW(
            SPI_GETWORKAREA,
            0,
            Some((&mut area as *mut RECT).cast()),
            Default::default(),
        )?;
        let dpi = GetDpiForSystem() as i32;
        let width = (1180 * dpi / 96).min(area.right - area.left);
        let height = (820 * dpi / 96).min(area.bottom - area.top);
        let hwnd = CreateWindowExW(
            Default::default(),
            class,
            w!("AI Usage Tray · 用量监控"),
            WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
            (area.left + area.right - width) / 2,
            (area.top + area.bottom - height) / 2,
            width,
            height,
            None,
            None,
            Some(instance),
            None,
        )?;
        let _ = DwmSetWindowAttribute(
            hwnd,
            DWMWA_USE_IMMERSIVE_DARK_MODE,
            (&1i32 as *const i32).cast(),
            4,
        );
        let mut window = Self { hwnd, tray: None };
        if !smoke {
            TASKBAR_CREATED.set(RegisterWindowMessageW(w!("TaskbarCreated")));
            let mut data = NOTIFYICONDATAW {
                cbSize: size_of::<NOTIFYICONDATAW>() as u32,
                hWnd: hwnd,
                uID: 1,
                uCallbackMessage: TRAY,
                hIcon: icon,
                uFlags: NIF_TIP | NIF_ICON | NIF_MESSAGE,
                ..Default::default()
            };
            let tip = HSTRING::from("AI Usage Tray · 用量监控");
            data.szTip[..tip.len()].copy_from_slice(&tip);
            Shell_NotifyIconW(NIM_ADD, &data).ok()?;
            window.tray = Some(data);
        }
        Ok(window)
    }

    pub unsafe fn show(&self) {
        let _ = ShowWindow(
            self.hwnd,
            if IsIconic(self.hwnd).as_bool() {
                SW_RESTORE
            } else {
                SW_SHOW
            },
        );
        let _ = SetForegroundWindow(self.hwnd);
    }
}

impl Drop for Window {
    fn drop(&mut self) {
        unsafe {
            if let Some(tray) = &self.tray {
                let _ = Shell_NotifyIconW(NIM_DELETE, tray);
            }
            let _ = DestroyWindow(self.hwnd);
        }
    }
}

pub unsafe fn notify(hwnd: HWND, message: &str) {
    let mut data = NOTIFYICONDATAW {
        cbSize: size_of::<NOTIFYICONDATAW>() as u32,
        hWnd: hwnd,
        uID: 1,
        uFlags: NIF_INFO,
        dwInfoFlags: NIIF_INFO | NIIF_RESPECT_QUIET_TIME,
        ..Default::default()
    };
    for (dest, ch) in data
        .szInfoTitle
        .iter_mut()
        .zip("AI Usage Tray · 用量提醒".encode_utf16())
    {
        *dest = ch;
    }
    for (dest, ch) in data.szInfo.iter_mut().take(255).zip(message.encode_utf16()) {
        *dest = ch;
    }
    let _ = Shell_NotifyIconW(NIM_MODIFY, &data);
}

pub unsafe fn popup(window: &Window, prefs: &Preferences) -> Option<Command> {
    let hwnd = window.hwnd;
    let Ok(menu) = CreatePopupMenu() else {
        return None;
    };
    let _ = AppendMenuW(menu, MF_STRING, 1, w!("打开面板"));
    let _ = AppendMenuW(menu, MF_STRING, 2, w!("立即刷新"));
    let _ = AppendMenuW(menu, MF_STRING, 4, w!("导入用量记录…"));
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, None);
    let check = |on| if on { MF_CHECKED } else { MF_UNCHECKED };
    let _ = AppendMenuW(
        menu,
        MF_STRING | check(prefs.startup),
        5,
        w!("登录 Windows 时启动"),
    );
    let _ = AppendMenuW(
        menu,
        MF_STRING | check(prefs.alerts),
        6,
        w!("低额度和低余额提醒"),
    );
    let _ = AppendMenuW(menu, MF_SEPARATOR, 0, None);
    let _ = AppendMenuW(menu, MF_STRING, 3, w!("退出"));
    let _ = SetMenuDefaultItem(menu, 1, 0);
    let mut pt = POINT::default();
    let _ = GetCursorPos(&mut pt);
    let _ = SetForegroundWindow(hwnd);
    let item = TrackPopupMenu(
        menu,
        TPM_RETURNCMD | TPM_RIGHTBUTTON,
        pt.x,
        pt.y,
        None,
        hwnd,
        None,
    );
    let _ = DestroyMenu(menu);
    post(hwnd, WM_NULL);
    match item.0 {
        1 => window.show(),
        2 => return Some(Command::Refresh),
        3 => PostQuitMessage(0),
        4 => {
            window.show();
            return Some(Command::Import);
        }
        5 => return Some(Command::Startup(!prefs.startup)),
        6 => return Some(Command::Alerts(!prefs.alerts)),
        _ => {}
    }
    None
}

unsafe extern "system" fn window_proc(hwnd: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    match msg {
        TRAY => match lp.0 as u32 {
            WM_LBUTTONUP | NIN_BALLOONUSERCLICK => post(hwnd, SHOW),
            WM_RBUTTONUP => post(hwnd, MENU),
            _ => {}
        },
        WM_CLOSE => {
            let _ = ShowWindow(hwnd, SW_HIDE);
        }
        WM_SIZE | WM_MOVE | WM_SHOWWINDOW => post(hwnd, RESIZE),
        WM_DPICHANGED => {
            let rect = &*(lp.0 as *const RECT);
            let _ = SetWindowPos(
                hwnd,
                None,
                rect.left,
                rect.top,
                rect.right - rect.left,
                rect.bottom - rect.top,
                SWP_NOZORDER | SWP_NOACTIVATE,
            );
        }
        WM_GETMINMAXINFO => {
            let info = &mut *(lp.0 as *mut MINMAXINFO);
            info.ptMinTrackSize = POINT { x: 660, y: 460 };
        }
        WM_DESTROY => PostQuitMessage(0),
        id if id != 0 && id == TASKBAR_CREATED.get() => post(hwnd, RESTORE_TRAY),
        _ => return DefWindowProcW(hwnd, msg, wp, lp),
    }
    LRESULT(0)
}
