//! One supervisor per enabled hardware module. Audio requests share a live
//! COM process while controls are in use. DDC, WMI and HID calls remain
//! isolated so the supervisor can abandon a stalled driver call.
use super::{err, packages, Event, Output, Request};
use std::collections::HashMap;
use std::io::{Read, Write};
use std::os::windows::io::AsRawHandle;
use std::process::{Child, ChildStdout, Stdio};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{mpsc, Arc};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};
use windows::Win32::{Foundation::HANDLE, System::Pipes::PeekNamedPipe};

const DEADLINE: Duration = Duration::from_secs(8);
const IDLE: Duration = Duration::from_secs(5);
const MAX_REPLY: usize = 1024 * 1024;
type Token = Arc<AtomicBool>;
#[derive(Clone, Copy, PartialEq, Eq)]
pub enum ReadKind {
    Regular,
    DisplayScan,
    DisplayContrast,
    AudioDefaults,
}
struct Process {
    child: Child,
    out: ChildStdout,
}
impl Process {
    fn open(id: &str, request: &Request) -> Result<Self, String> {
        let mut cmd = packages::command(id)?;
        if id == "audio" {
            cmd.arg("--listen").stdin(Stdio::piped());
        } else {
            cmd.arg(serde_json::to_string(request).map_err(err)?)
                .stdin(Stdio::null());
        }
        let mut child = cmd.stdout(Stdio::piped()).spawn().map_err(err)?;
        let out = child.stdout.take().expect("piped stdout");
        Ok(Self { child, out })
    }
    fn reply(
        &mut self,
        r: &Request,
        cancel: &AtomicBool,
        deadline: Instant,
    ) -> Result<Output, String> {
        let keep = self.child.stdin.is_some();
        if let Some(input) = self.child.stdin.as_mut() {
            let line = serde_json::to_string(r).map_err(err)?;
            writeln!(input, "{line}").map_err(err)?;
        }

        let mut data = Vec::with_capacity(4096);
        loop {
            if cancel.load(Ordering::Acquire) {
                return Err("Опрос отменён".into());
            }
            if Instant::now() >= deadline {
                return Err("Устройство не ответило за 8 с. Опрос остановлен.".into());
            }
            // A single owner reads the pipe. Never block in read() or join a
            // reader thread whose handle may be inherited by a stuck driver.
            let ended = self.child.try_wait().map_err(err)?;
            let mut available = 0;
            let peek = unsafe {
                PeekNamedPipe(
                    HANDLE(self.out.as_raw_handle()),
                    None,
                    0,
                    None,
                    Some(&mut available),
                    None,
                )
            };
            if available > 0 {
                let mut chunk = [0; 8192];
                let room = chunk.len().min(available as usize);
                let count = self.out.read(&mut chunk[..room]).map_err(err)?;
                if count == 0 {
                    return Err("Канал устройства закрыт".into());
                }
                if data.len() + count > MAX_REPLY {
                    return Err("Ответ модуля слишком большой".into());
                }
                data.extend_from_slice(&chunk[..count]);
                if keep && data.last() == Some(&b'\n') {
                    break;
                }
                continue;
            }
            if let Some(status) = ended {
                if !status.success() {
                    return Err(format!(
                        "Модуль завершился с кодом 0x{:08X}",
                        status.code().unwrap_or(-1) as u32
                    ));
                }
                break;
            }
            // Broken pipe can precede the process exit by a few ms.
            if let Err(e) = peek {
                if e.code() != windows::Win32::Foundation::ERROR_BROKEN_PIPE.to_hresult() {
                    return Err(err(e));
                }
            }
            thread::sleep(Duration::from_millis(if keep { 5 } else { 20 }));
        }
        serde_json::from_slice(&data).map_err(|_| "Модуль не вернул данные".into())
    }
}
impl Drop for Process {
    fn drop(&mut self) {
        if self.child.stdin.take().is_some() {
            for _ in 0..15 {
                if let Ok(Some(_)) = self.child.try_wait() {
                    return;
                }
                thread::sleep(Duration::from_millis(10));
            }
        }
        if !matches!(self.child.try_wait(), Ok(Some(_))) {
            let _ = self.child.kill();
            if let Err(e) = self.child.wait() {
                eprintln!("Остановка опроса: {e}");
            }
        }
    }
}
fn request(
    process: &mut Option<Process>,
    id: &str,
    r: Request,
    cancel: &AtomicBool,
    deadline: Instant,
) -> Result<Output, String> {
    if cancel.load(Ordering::Acquire) {
        return Err("Опрос отменён".into());
    }
    if process.is_none() {
        *process = Some(Process::open(id, &r)?);
    }
    let result = process.as_mut().unwrap().reply(&r, cancel, deadline);
    if id != "audio" || result.is_err() {
        *process = None;
    }
    result
}
fn supervise(id: String, rx: mpsc::Receiver<(Request, Token)>, tx: mpsc::Sender<Event>) {
    let mut process = None;
    loop {
        let job = if process.is_some() {
            match rx.recv_timeout(IDLE) {
                Err(mpsc::RecvTimeoutError::Timeout) => {
                    process = None;
                    continue;
                }
                Err(mpsc::RecvTimeoutError::Disconnected) => break,
                Ok(job) => job,
            }
        } else {
            let Ok(job) = rx.recv() else {
                break;
            };
            job
        };
        let (r, cancel) = job;
        let kind = match (id.as_str(), r.action.as_str()) {
            ("brightness", "scan") => ReadKind::DisplayScan,
            ("brightness", "contrast-read" | "contrast-set") => ReadKind::DisplayContrast,
            ("audio", "prefer-virtual") => ReadKind::AudioDefaults,
            _ => ReadKind::Regular,
        };
        let deadline = Instant::now() + DEADLINE;
        let mut result = request(&mut process, &id, r, &cancel, deadline);
        if kind == ReadKind::DisplayScan
            && Instant::now() < deadline
            && matches!(&result, Ok(reply) if !matches!(reply, Ok(items) if !items.is_empty()))
            && !cancel.load(Ordering::Acquire)
        {
            let fallback = request(
                &mut process,
                &id,
                Request {
                    action: "direct".into(),
                    ..Default::default()
                },
                &cancel,
                deadline,
            );
            if matches!(&fallback, Ok(Ok(items)) if !items.is_empty()) || fallback.is_err() {
                result = fallback;
            }
        }
        if tx
            .send(Event::Read(id.clone(), cancel, kind, result))
            .is_err()
        {
            break;
        }
    }
}

struct Probe {
    submit: mpsc::Sender<(Request, Token)>,
    task: JoinHandle<()>,
}
#[derive(Default)]
pub(super) struct Pool {
    probes: HashMap<String, Probe>,
    closing: Vec<JoinHandle<()>>,
}
impl Pool {
    pub fn submit(
        &mut self,
        id: &str,
        r: Request,
        cancel: Token,
        tx: mpsc::Sender<Event>,
    ) -> Result<(), String> {
        if self.probes.get(id).is_some_and(|p| p.task.is_finished()) {
            self.stop(id);
        }
        if !self.probes.contains_key(id) {
            let (submit, rx) = mpsc::channel();
            let name = id.to_owned();
            let task = thread::Builder::new()
                .name(format!("poll-{id}"))
                .spawn(move || supervise(name, rx, tx))
                .map_err(err)?;
            self.probes.insert(id.into(), Probe { submit, task });
        }
        self.probes[id]
            .submit
            .send((r, cancel))
            .map_err(|_| "Опрос остановлен. Повторите попытку.".into())
    }
    pub fn detach(&mut self, id: &str) -> Option<JoinHandle<()>> {
        let p = self.probes.remove(id)?;
        drop(p.submit);
        Some(p.task)
    }
    fn stop(&mut self, id: &str) {
        if let Some(task) = self.detach(id) {
            self.closing.push(task);
        }
    }
    pub fn reap(&mut self) {
        let mut tasks = std::mem::take(&mut self.closing);
        for task in tasks.drain(..) {
            if !task.is_finished() {
                self.closing.push(task);
            } else if task.join().is_err() {
                eprintln!("Ошибка фонового опроса");
            }
        }
    }
    pub fn shutdown(&mut self) {
        for (_, p) in self.probes.drain() {
            self.closing.push(p.task);
        }
        for task in self.closing.drain(..) {
            if task.join().is_err() {
                eprintln!("Ошибка при остановке опроса");
            }
        }
    }
}

#[cfg(test)]
#[test]
fn detached_supervisor_can_be_awaited_without_blocking_the_ui() {
    let (submit, input) = mpsc::channel();
    let (signal, dropped) = mpsc::channel();
    let (finish, release) = mpsc::channel();
    let task = thread::spawn(move || {
        assert!(matches!(
            input.recv_timeout(Duration::from_secs(3)),
            Err(mpsc::RecvTimeoutError::Disconnected)
        ));
        signal.send(()).unwrap();
        release.recv_timeout(Duration::from_secs(3)).unwrap();
    });
    let mut pool = Pool::default();
    pool.probes
        .insert("brightness".into(), Probe { submit, task });
    assert!(pool.detach("audio").is_none());
    let stopping = pool.detach("brightness").unwrap();
    dropped.recv_timeout(Duration::from_secs(3)).unwrap();
    assert!(!stopping.is_finished());
    assert!(pool.detach("brightness").is_none());
    finish.send(()).unwrap();
    stopping.join().unwrap();
}
