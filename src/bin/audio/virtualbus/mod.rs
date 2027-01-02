mod host;
pub mod install;
pub(crate) mod uac;
pub mod wire;
use crate::stream::bridge::{Bridge, Route};
use crate::stream::mixer::Outputs;
use hub::core::Item;
use hub::routes::{Settings, CHANNELS};
use std::net::{Ipv4Addr, TcpListener};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc, Mutex,
};
use std::time::{Duration, Instant};
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};

struct Session {
    port: Option<host::Attached>,
    thread: Option<std::thread::JoinHandle<()>>,
    stop: Arc<AtomicBool>,
    updates: mpsc::Sender<Route>,
    last: Option<Route>,
    error: Arc<Mutex<String>>,
    ready_target: Arc<Mutex<Option<String>>>,
}
impl Session {
    fn connect(bus: usize, outputs: Outputs) -> Result<Self, String> {
        let driver = host::controller()?
            .ok_or("Контроллер USB/IP не найден. Подключите виртуальные устройства ещё раз.")?;
        let listener = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).map_err(|e| e.to_string())?;
        let service = listener.local_addr().map_err(|e| e.to_string())?.port();
        let token = host::token()?;
        let (updates, rx) = mpsc::channel();
        let mut session = Self {
            stop: Arc::default(),
            error: Arc::default(),
            ready_target: Arc::default(),
            port: None,
            thread: None,
            updates,
            last: None,
        };
        let stopped = session.stop.clone();
        let error = session.error.clone();
        let ready_target = session.ready_target.clone();
        session.thread = Some(std::thread::spawn(move || {
            let result = (|| -> Result<(), String> {
                let socket =
                    wire::accept(listener, bus, &token, &stopped).map_err(|e| e.to_string())?;
                unsafe {
                    CoInitializeEx(None, COINIT_MULTITHREADED)
                        .ok()
                        .map_err(|e| e.to_string())?;
                }
                let run = {
                    let mut bridge = Bridge::new(rx, error.clone(), ready_target, outputs);
                    wire::run(socket, bus, &stopped, &mut bridge)
                };
                unsafe {
                    CoUninitialize();
                }
                run.map_err(|e| e.to_string())
            })();
            if !stopped.load(Ordering::Acquire) {
                *error.lock().unwrap() = result
                    .err()
                    .unwrap_or_else(|| "Связь с USB/IP прервана".into());
            }
        }));
        session.port = Some(host::Attached::new(driver, bus, service, token)?);
        Ok(session)
    }
    fn update(&mut self, route: Route) {
        if self.last.as_ref() != Some(&route) && self.updates.send(route.clone()).is_ok() {
            self.last = Some(route);
        }
    }
}
impl Drop for Session {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        self.port.take();
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
    }
}
#[derive(Default)]
pub struct Buses {
    outputs: Outputs,
    sessions: [Option<Session>; 3],
    retry: [Option<Instant>; 3],
    errors: [String; 3],
}
impl Buses {
    pub fn sync(&mut self, settings: &Settings, items: &[Item]) -> ([bool; 3], String) {
        if !settings.plan.virtual_devices {
            *self = Self::default();
            return ([false; 3], String::new());
        }
        let mut ready = [false; 3];
        let endpoints = hub::routes::virtual_keys_by_bus(items);
        for (bus, slot) in self.sessions.iter_mut().enumerate() {
            if slot
                .as_ref()
                .is_some_and(|s| s.thread.as_ref().is_some_and(|t| t.is_finished()))
            {
                self.errors[bus] = slot.as_ref().unwrap().error.lock().unwrap().clone();
                *slot = None;
                self.retry[bus] = Some(Instant::now() + Duration::from_secs(5));
            }
            if slot.is_none() && self.retry[bus].is_none_or(|t| Instant::now() >= t) {
                match Session::connect(bus, self.outputs.clone()) {
                    Ok(session) => *slot = Some(session),
                    Err(e) => {
                        self.retry[bus] = Some(Instant::now() + Duration::from_secs(8));
                        self.errors[bus] = e;
                    }
                }
            }
            if let Some(s) = slot.as_mut() {
                let target = settings.plan.target(bus, items).unwrap_or_default();
                s.update(Route::from(settings, items, bus, &target));
                self.errors[bus] = s.error.lock().unwrap().clone();
                ready[bus] = endpoints[bus].is_some()
                    && !target.is_empty()
                    && self.errors[bus].is_empty()
                    && s.ready_target.lock().unwrap().as_deref() == Some(target.as_str());
            }
        }
        let message = self
            .errors
            .iter()
            .enumerate()
            .find(|(_, s)| !s.is_empty())
            .map(|(bus, text)| format!("{} · {text}", CHANNELS[bus]))
            .unwrap_or_default();
        (ready, message)
    }
}
