use std::{
    io::{self, BufRead, BufReader, Write},
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    sync::mpsc::{self, Receiver, SyncSender},
    thread,
    time::{Duration, Instant},
};

use crate::preferences::Preferences;

/// Keep the two anonymous pipes off the UI thread. Never log request lines.
struct Engine {
    child: Child,
    commands: Option<SyncSender<String>>,
    snapshots: Receiver<String>,
}

impl Engine {
    pub fn start(dir: &Path) -> io::Result<Self> {
        const CREATE_NO_WINDOW: u32 = 0x08000000;
        let mut child = Command::new(dir.join("UsageEngine.exe"))
            .arg("--web")
            .current_dir(dir)
            .creation_flags(CREATE_NO_WINDOW)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::null())
            .spawn()?;
        let mut input = child.stdin.take().unwrap();
        let output = child.stdout.take().unwrap();
        let (commands, requests) = mpsc::sync_channel::<String>(8);
        let (tx, snapshots) = mpsc::sync_channel(2);
        thread::spawn(move || {
            while let Ok(mut line) = requests.recv() {
                line.push('\n');
                if input.write_all(line.as_bytes()).is_err() {
                    break;
                }
            }
        });
        thread::spawn(move || {
            for line in BufReader::new(output).lines().map_while(Result::ok) {
                if line.trim().is_empty() {
                    continue;
                }
                if tx.send(line).is_err() {
                    return;
                }
            }
        });
        Ok(Self {
            child,
            commands: Some(commands),
            snapshots,
        })
    }

    fn send(&self, line: String) -> Result<(), &'static str> {
        self.commands
            .as_ref()
            .ok_or("服务正在关闭")?
            .try_send(line)
            .map_err(|_| "用量服务繁忙，请稍后重试")
    }

    pub fn receive(&self) -> Result<Option<String>, &'static str> {
        match self.snapshots.try_recv() {
            Ok(data) => Ok(Some(data)),
            Err(mpsc::TryRecvError::Empty) => Ok(None),
            Err(mpsc::TryRecvError::Disconnected) => Err("用量服务已停止，请重新打开应用。"),
        }
    }
}

impl Drop for Engine {
    fn drop(&mut self) {
        // Closing stdin signals normal shutdown, even while the reader is blocked.
        self.commands.take();
        for _ in 0..30 {
            if let Ok(Some(_)) = self.child.try_wait() {
                return;
            }
            thread::sleep(Duration::from_millis(50));
        }
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

/// Restart a failed worker with bounded backoff. Never replay earlier user actions.
pub struct Service {
    dir: PathBuf,
    live: Option<Engine>,
    retry: Instant,
    failures: u32,
    last_refresh: Option<Instant>,
}

impl Service {
    pub fn new(dir: &Path) -> Self {
        Self {
            dir: dir.to_owned(),
            live: None,
            retry: Instant::now(),
            failures: 0,
            last_refresh: None,
        }
    }

    pub fn poll(&mut self, prefs: &Preferences) -> Result<Option<String>, &'static str> {
        let result = match &self.live {
            Some(engine) => engine.receive(),
            None if Instant::now() < self.retry => return Ok(None),
            None => match Engine::start(&self.dir) {
                Ok(engine) => {
                    engine.send(prefs.engine_line())?;
                    self.live = Some(engine);
                    return Ok(None);
                }
                Err(_) => Err("无法启动 UsageEngine.exe，请检查解压目录。"),
            },
        };
        if result.is_err() {
            self.live = None;
            self.failures = (self.failures + 1).min(6);
            self.retry = Instant::now() + Duration::from_secs(1 << (self.failures - 1));
            return Err("用量服务已断开，正在自动重连。请检查 UsageEngine.exe 是否完整。");
        }
        result
    }

    pub fn connected(&mut self) {
        self.failures = 0;
    }

    pub fn send(&mut self, command: String) -> Result<(), &'static str> {
        if command == "refresh" {
            if self.live.is_none() {
                self.retry = Instant::now();
                return Ok(());
            }
            if self
                .last_refresh
                .is_some_and(|t| t.elapsed() < Duration::from_secs(1))
            {
                return Err("刷新过于频繁，请稍后再试");
            }
            self.last_refresh = Some(Instant::now());
        }
        self.live
            .as_ref()
            .ok_or("用量服务尚未就绪，请稍后重试")?
            .send(command)
    }
}
