use std::{path::Path, ptr::copy_nonoverlapping};

use serde_json::{json, Value};
use webview2_com::take_pwstr;
use windows::{
    core::{w, HSTRING, PCWSTR},
    Win32::{
        Foundation::{GlobalFree, ERROR_CANCELLED, HANDLE, HWND},
        System::{
            Com::{CoCreateInstance, CLSCTX_INPROC_SERVER},
            DataExchange::{CloseClipboard, EmptyClipboard, OpenClipboard, SetClipboardData},
            Memory::{GlobalAlloc, GlobalLock, GlobalUnlock, GMEM_MOVEABLE},
            Ole::CF_UNICODETEXT,
            SystemInformation::GetLocalTime,
        },
        UI::Shell::{Common::COMDLG_FILTERSPEC, *},
    },
};

use crate::AppResult;

pub const LINE_LIMIT: usize = 8192;

// The browser never supplies a filesystem path or a raw line for the engine.
pub enum Command {
    Refresh,
    Startup(bool),
    Alerts(bool),
    Import,
    Export { period: String, ext: String },
    CopyClaude,
    Action(String),
    Background,
}

impl Command {
    pub fn parse(text: String) -> Option<Self> {
        if text.len() > LINE_LIMIT || text.chars().any(char::is_control) {
            return None;
        }
        Some(match text.as_str() {
            "refresh" => Self::Refresh,
            "background" => Self::Background,
            "startup:on" => Self::Startup(true),
            "startup:off" => Self::Startup(false),
            "alerts:on" => Self::Alerts(true),
            "alerts:off" => Self::Alerts(false),
            "import" => Self::Import,
            "claude:copy" => Self::CopyClaude,
            s if s.starts_with("export:") => {
                let (period, ext) = s[7..].split_once(':')?;
                if !matches!(period, "today" | "week" | "month" | "all")
                    || !matches!(ext, "csv" | "json" | "prom")
                {
                    return None;
                }
                Self::Export {
                    period: period.into(),
                    ext: ext.into(),
                }
            }
            s if s.starts_with("action:") => {
                if !serde_json::from_str::<Value>(&s[7..]).ok()?.is_object() {
                    return None;
                }
                Self::Action(text)
            }
            _ => return None,
        })
    }
}

fn file_command(path: &str, export: Option<(&str, &str)>) -> Option<String> {
    if !Path::new(path).is_absolute() || path.chars().any(char::is_control) {
        return None;
    }
    let actual = Path::new(path).extension()?.to_str()?.to_ascii_lowercase();
    let line = match export {
        None if matches!(actual.as_str(), "csv" | "json") => format!("import\t{path}"),
        Some((period, requested)) if actual == requested => format!("export\t{period}\t{path}"),
        _ => return None,
    };
    (line.len() <= LINE_LIMIT).then_some(line)
}

pub unsafe fn choose_file(hwnd: HWND, export: Option<(&str, &str)>) -> AppResult<Option<String>> {
    let class = if export.is_some() {
        &FileSaveDialog
    } else {
        &FileOpenDialog
    };
    let dialog: IFileDialog = CoCreateInstance(class, None, CLSCTX_INPROC_SERVER)?;
    let options = dialog.GetOptions()?
        | FOS_DONTADDTORECENT
        | FOS_FORCEFILESYSTEM
        | FOS_NOCHANGEDIR
        | FOS_PATHMUSTEXIST;
    if let Some((period, ext)) = export {
        dialog.SetTitle(w!("导出用量明细"))?;
        dialog.SetOptions(
            options | FOS_OVERWRITEPROMPT | FOS_STRICTFILETYPES | FOS_NOREADONLYRETURN,
        )?;
        let name = HSTRING::from(format!("{} 文件", ext.to_ascii_uppercase()));
        let filter = HSTRING::from(format!("*.{ext}"));
        dialog.SetFileTypes(&[COMDLG_FILTERSPEC {
            pszName: PCWSTR(name.as_ptr()),
            pszSpec: PCWSTR(filter.as_ptr()),
        }])?;
        dialog.SetDefaultExtension(&HSTRING::from(ext))?;
        let date = GetLocalTime();
        dialog.SetFileName(&HSTRING::from(format!(
            "AI-Usage-{period}-{:04}-{:02}-{:02}.{ext}",
            date.wYear, date.wMonth, date.wDay
        )))?;
    } else {
        dialog.SetTitle(w!("导入 CSV 或 JSON 用量记录"))?;
        dialog.SetOptions(options | FOS_FILEMUSTEXIST)?;
        dialog.SetFileTypes(&[COMDLG_FILTERSPEC {
            pszName: w!("用量记录 (*.csv, *.json)"),
            pszSpec: w!("*.csv;*.json"),
        }])?;
    }
    if let Err(error) = dialog.Show(Some(hwnd)) {
        if error.code() == ERROR_CANCELLED.to_hresult() {
            return Ok(None);
        }
        return Err(error.into());
    }
    let path = take_pwstr(dialog.GetResult()?.GetDisplayName(SIGDN_FILESYSPATH)?);
    let line = file_command(&path, export).ok_or("文件类型不符合要求或路径太长")?;
    Ok(Some(line))
}

fn claude_settings(dir: &Path) -> String {
    let exe = dir
        .join("UsageEngine.exe")
        .to_string_lossy()
        .replace('\\', "/");
    json!({"statusLine":{"type":"command","command":format!("\"{exe}\" --claude-status")}})
        .to_string()
}

pub unsafe fn copy_claude(hwnd: HWND, dir: &Path) -> windows::core::Result<()> {
    let text: Vec<u16> = claude_settings(dir).encode_utf16().chain([0]).collect();
    let memory = GlobalAlloc(GMEM_MOVEABLE, text.len() * 2)?;
    let result = (|| {
        let target = GlobalLock(memory);
        if target.is_null() {
            return Err(windows::core::Error::from_thread());
        }
        copy_nonoverlapping(text.as_ptr(), target.cast::<u16>(), text.len());
        let _ = GlobalUnlock(memory);
        OpenClipboard(Some(hwnd))?;
        let result = EmptyClipboard()
            .and_then(|_| SetClipboardData(CF_UNICODETEXT.0 as u32, Some(HANDLE(memory.0))));
        let _ = CloseClipboard();
        result.map(|_| ())
    })();
    // SetClipboardData takes ownership only on success.
    if result.is_err() {
        let _ = GlobalFree(Some(memory));
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bridge_accepts_only_framed_commands() {
        for value in [
            "import\tC:\\tmp.csv",
            "import:C:/demo.json",
            "export:week:C:/tmp.csv",
            "export:week:csv:more",
            "export:future:csv",
            "action:[]",
            "action:{}\nrefresh",
            "action:\t{}",
            "action:\r{}",
            "action:{",
            "refresh\0",
        ] {
            assert!(Command::parse(value.to_owned()).is_none());
        }
        assert!(
            Command::parse(format!("action:{{\"x\":\"{}\"}}", "z".repeat(LINE_LIMIT))).is_none()
        );
        assert!(matches!(
            Command::parse("export:week:prom".to_owned()),
            Some(Command::Export { .. })
        ));
        let text = "action:{ \"test\": true }".to_owned();
        assert!(matches!(Command::parse(text.clone()), Some(Command::Action(raw)) if raw == text));
    }

    #[test]
    fn only_selected_file_type_is_used() {
        assert_eq!(
            file_command(r"C:\报表 01.CSV", None).as_deref(),
            Some("import\tC:\\报表 01.CSV")
        );
        assert_eq!(
            file_command(r"C:\demo.json", Some(("week", "json"))).as_deref(),
            Some("export\tweek\tC:\\demo.json")
        );
        assert!(file_command("relative.csv", None).is_none());
        assert!(file_command("C:\\line\nbreak.csv", None).is_none());
        assert!(file_command("C:\\other.json", Some(("week", "csv"))).is_none());
    }

    #[test]
    fn claude_status_line_handles_spaces() {
        let v: Value = serde_json::from_str(&claude_settings(Path::new(r"C:\工具 安装"))).unwrap();
        assert_eq!(
            v["statusLine"]["command"],
            "\"C:/工具 安装/UsageEngine.exe\" --claude-status"
        );
        assert_eq!(v["statusLine"]["type"], "command");
    }
}
