use crate::{err, packages, Hub, Status};
use serde::{Deserialize, Serialize};
use std::io::{Read, Write};

#[derive(Deserialize, Serialize)]
#[serde(default, rename_all = "PascalCase")]
struct Preferences {
    rate: i32,
    limit: i32,
    seconds: i32,
    double_click: bool,
    lock_focus: bool,
}
impl Default for Preferences {
    fn default() -> Self {
        Self { rate: 8, limit: 0, seconds: 0, double_click: false, lock_focus: true }
    }
}

fn read() -> Result<Preferences, String> {
    let path = packages::root().join("clicker-settings.json");
    match std::fs::File::open(path) {
        Ok(file) => {
            let mut data = Vec::new();
            file.take(4097).read_to_end(&mut data).map_err(err)?;
            if data.len() > 4096 {
                return Err("Слишком большой файл параметров автокликера".into());
            }
            serde_json::from_slice(&data).map_err(err)
        }
        Err(e) if e.kind()==std::io::ErrorKind::NotFound => Ok(Preferences::default()),
        Err(e) => Err(err(e)),
    }
}

fn show(ui: &Hub, p: &Preferences) {
    ui.set_clicker_options(slint::ModelRc::new(slint::VecModel::from(vec![
        p.rate.clamp(1,40),p.limit.clamp(0,1_000_000),p.seconds.clamp(0,3600),
        i32::from(p.double_click),i32::from(p.lock_focus),
    ])));
}

pub(crate) fn load(ui: &Hub) -> Status {
    show(ui,&read()?);
    Ok(())
}

pub(crate) fn set(ui: &Hub, setting: &str, value: i32) -> Status {
    let mut p=read()?;
    match setting {
        "rate" => p.rate=value.clamp(1,40),
        "limit" => p.limit=value.clamp(0,1_000_000),
        "seconds" => p.seconds=value.clamp(0,3600),
        "double" => p.double_click=value==1,
        "focus" => p.lock_focus=value==1,
        _ => return Err("Неизвестный параметр автокликера".into()),
    };
    let root=packages::root();
    let path=root.join("clicker-settings.json");
    let mut random=[0_u8;16];
    getrandom::fill(&mut random).map_err(err)?;
    let name:u128=u128::from_le_bytes(random);
    let temporary=root.join(format!("clicker-settings.json.{name:032x}.part"));
    let data=serde_json::to_vec(&p).map_err(err)?;
    let result=(||->std::io::Result<()> {
        let mut file=std::fs::OpenOptions::new().create_new(true).write(true).open(&temporary)?;
        file.write_all(&data)?;
        drop(file);
        std::fs::rename(&temporary,path)
    })();
    if result.is_err() { let _=std::fs::remove_file(temporary); }
    result.map_err(err)?;
    show(ui,&p);
    Ok(())
}
