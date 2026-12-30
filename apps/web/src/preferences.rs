use std::{collections::HashSet, path::Path};

use serde_json::{json, Value};
use windows::{
    core::{w, HSTRING, PCWSTR},
    Win32::{Foundation::ERROR_FILE_NOT_FOUND, System::Registry::*},
};

use crate::AppResult;

const RUN: PCWSTR = w!("Software\\Microsoft\\Windows\\CurrentVersion\\Run");
const APP: PCWSTR = w!("Software\\AIUsageTray\\Web");
const NAME: PCWSTR = w!("AIUsageTray.Web");

#[derive(Default)]
pub struct Preferences {
    pub startup: bool,
    pub alerts: bool,
}

fn startup_line(exe: &Path) -> String {
    format!("\"{}\" --tray", exe.display())
}

impl Preferences {
    pub unsafe fn load(exe: &Path) -> Self {
        let mut buf = [0u16; 1024];
        let mut bytes = std::mem::size_of_val(&buf) as u32;
        let startup = RegGetValueW(
            HKEY_CURRENT_USER,
            RUN,
            NAME,
            RRF_RT_REG_SZ,
            None,
            Some(buf.as_mut_ptr().cast()),
            Some(&mut bytes),
        )
        .is_ok()
            && String::from_utf16_lossy(&buf[..(bytes as usize / 2).saturating_sub(1)])
                .eq_ignore_ascii_case(&startup_line(exe));
        let mut enabled = 0u32;
        let mut size = 4;
        let alerts = RegGetValueW(
            HKEY_CURRENT_USER,
            APP,
            w!("Alerts"),
            RRF_RT_REG_DWORD,
            None,
            Some((&mut enabled as *mut u32).cast()),
            Some(&mut size),
        )
        .is_ok()
            && enabled == 1;
        Self { startup, alerts }
    }

    pub unsafe fn set_startup(&mut self, enabled: bool, exe: &Path) -> AppResult<()> {
        if enabled {
            let command = HSTRING::from(startup_line(exe));
            if command.len() >= 260 {
                return Err("安装路径过长，无法启用开机启动".into());
            }
            RegSetKeyValueW(
                HKEY_CURRENT_USER,
                RUN,
                NAME,
                REG_SZ.0,
                Some(command.as_ptr().cast()),
                (command.len() as u32 + 1) * 2,
            )
            .ok()?;
        } else if Self::load(exe).startup {
            // Do not delete an entry that points at another installation.
            let status = RegDeleteKeyValueW(HKEY_CURRENT_USER, RUN, NAME);
            if status != ERROR_FILE_NOT_FOUND {
                status.ok()?;
            }
        }
        self.startup = enabled;
        Ok(())
    }

    pub unsafe fn set_alerts(&mut self, enabled: bool) -> AppResult<()> {
        let value = u32::from(enabled);
        RegSetKeyValueW(
            HKEY_CURRENT_USER,
            APP,
            w!("Alerts"),
            REG_DWORD.0,
            Some((&value as *const u32).cast()),
            4,
        )
        .ok()?;
        self.alerts = enabled;
        Ok(())
    }

    pub fn event(&self) -> String {
        json!({"event":"preferences","startup":self.startup,"alerts":self.alerts}).to_string()
    }

    pub fn engine_line(&self) -> String {
        format!("action:{}", json!({"op":"alerts","enabled":self.alerts}))
    }
}

// Keep active alert identities in memory only, never account aliases or API keys.
#[derive(Default)]
pub struct Alerts {
    limits: HashSet<(String, String)>,
    balances: HashSet<String>,
}

impl Alerts {
    pub fn update(&mut self, data: &Value) -> Option<String> {
        let mut quota = false;
        let mut balance = false;
        if let Some(limits) = data["limits"].as_array().filter(|rows| !rows.is_empty()) {
            let mut next = HashSet::new();
            for limit in limits {
                if limit["remaining"]
                    .as_f64()
                    .is_some_and(|remaining| (0.0..=20.0).contains(&remaining))
                {
                    let key = (
                        limit["name"].as_str()?.to_owned(),
                        limit["reset"].as_str().unwrap_or_default().to_owned(),
                    );
                    quota |= !self.limits.contains(&key);
                    next.insert(key);
                }
            }
            self.limits = next;
        }
        if let Some(accounts) = data["balances"].as_array() {
            for account in accounts {
                let Some(id) = account["id"].as_str() else {
                    continue;
                };
                if account["low"] == true {
                    balance |= self.balances.insert(id.to_owned());
                } else if account["amount"]
                    .as_str()
                    .is_some_and(|s| s.chars().any(|c| c.is_ascii_digit()))
                {
                    self.balances.remove(id);
                }
            }
        }
        match (quota, balance) {
            (true, true) => Some("Codex 额度剩余不超过 20%，且有 API 账号余额偏低。".into()),
            (true, false) => Some("Codex 额度剩余不超过 20%，点击查看重置时间。".into()),
            (false, true) => Some("有 API 账号余额已达到提醒阈值，点击查看详情。".into()),
            (false, false) => None,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn opt_in_and_deduplicate() {
        let prefs = Preferences::default();
        assert!(!prefs.startup && !prefs.alerts);
        let mut alerts = Alerts::default();
        let low = json!({"limits":[{"name":"7d","reset":"10:00","remaining":20}],
                        "balances":[{"id":"01","amount":"$1","low":true}]});
        assert!(alerts.update(&low).is_some());
        assert!(alerts.update(&low).is_none());
        assert!(alerts
            .update(&json!({"limits":[],"balances":[{"id":"01","amount":"—","low":false}]}))
            .is_none());
        assert!(alerts.update(&low).is_none());
        assert!(alerts
            .update(&json!({"limits":[{"name":"7d","reset":"11:00","remaining":10}]}))
            .is_some());
        assert!(alerts
            .update(&json!({"balances":[{"id":"01","amount":"$99","low":false}]}))
            .is_none());
        assert!(alerts
            .update(&json!({"balances":[{"id":"01","amount":"$1","low":true}]}))
            .is_some());
    }
}
