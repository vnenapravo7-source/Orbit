use hub::core::Item;
use rusqlite::{params, Connection};
use std::time::{Duration, SystemTime, UNIX_EPOCH};

pub fn update(items: &mut Vec<Item>) -> Result<(), String> {
    let path = std::env::var_os("LOCALAPPDATA").ok_or("Недоступен LOCALAPPDATA")?;
    let now = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map_err(|e| e.to_string())?
        .as_secs() as i64;
    let mut db =
        Connection::open(std::path::PathBuf::from(path).join("OrbitHub/battery-history.sqlite"))
            .map_err(|e| e.to_string())?;
    merge(&mut db, items, now).map_err(|e| e.to_string())
}

fn merge(db: &mut Connection, items: &mut Vec<Item>, now: i64) -> rusqlite::Result<()> {
    db.busy_timeout(Duration::from_millis(150))?;
    let tx = db.transaction()?;
    tx.execute_batch("CREATE TABLE IF NOT EXISTS last_sample (id TEXT PRIMARY KEY, title TEXT NOT NULL, level INTEGER NOT NULL, seen INTEGER NOT NULL)")?;
    tx.execute_batch(
        "CREATE TABLE IF NOT EXISTS charge_hour (
        id TEXT NOT NULL, hour INTEGER NOT NULL, level INTEGER NOT NULL, PRIMARY KEY(id,hour)
    ) WITHOUT ROWID",
    )?;
    tx.execute(
        "DELETE FROM charge_hour WHERE hour < ?1 OR hour > ?2",
        params![now / 3600 - 23, now / 3600],
    )?;
    tx.execute(
        "DELETE FROM last_sample WHERE seen < ?1 OR seen > ?2",
        params![now - 7 * 86400, now],
    )?;
    for Item(id, title, level, _) in items.iter() {
        if !(0..=100).contains(level) {
            // A renamed device may be visible before it provides its next reading.
            tx.execute(
                "UPDATE last_sample SET title=?2 WHERE id=?1 AND title<>?2",
                params![id, title],
            )?;
            continue;
        }
        tx.execute(
            "INSERT OR REPLACE INTO charge_hour VALUES(?,?,?)",
            params![id, now / 3600, level],
        )?;
        tx.execute(
            "INSERT OR REPLACE INTO last_sample VALUES (?1,?2,?3,?4)",
            params![id, title, level, now],
        )?;
    }
    {
        let mut stmt=tx.prepare("SELECT id,title,level,seen,strftime('%d.%m %H:%M',seen,'unixepoch','localtime') FROM last_sample ORDER BY seen DESC, id")?;
        let mut rows = stmt.query([])?;
        while let Some(row) = rows.next()? {
            let id: String = row.get(0)?;
            let level: i32 = row.get(2)?;
            let stamp: String = row.get(4)?;
            let suffix = format!(" · было {level}% ({stamp})");
            if let Some(item) = items.iter_mut().find(|r| r.0 == id) {
                if item.2 == -1 {
                    item.1.push_str(&suffix)
                } else if item.2 >= 0 {
                    item.1.push_str(&format!(" · опрос {}", &stamp[6..]))
                }
            } else {
                let name: String = row.get(1)?;
                items.push(Item(id, format!("{name}{suffix}"), -1, false));
            }
        }
    }
    tx.commit()
}

#[test]
fn old_data_is_never_current_or_shared() {
    let mut db = Connection::open_in_memory().unwrap();
    let item = |id: &str, v| Item(id.into(), "Мышь".into(), v, false);
    merge(&mut db, &mut vec![item("A", 10), item("B", 75)], 100).unwrap();
    let mut next = vec![item("B", -1)];
    merge(&mut db, &mut next, 200).unwrap();
    assert_eq!(next.len(), 2);
    assert!(next[0].1.contains("75%"));
    assert!(next[1].1.contains("10%"));
    assert!(next.iter().all(|i| i.2 == -1));
    let mut gone = vec![];
    merge(&mut db, &mut gone, 100 + 7 * 86400 + 1).unwrap();
    assert!(gone.is_empty());
}

#[test]
fn rename_without_response_keeps_original_sample_time() {
    let mut db = Connection::open_in_memory().unwrap();
    let item = |title: &str, level| Item("fixed-id".into(), title.into(), level, false);
    merge(&mut db, &mut vec![item("Old", 42)], 123).unwrap();
    let mut renamed = vec![item("New", -1)];
    merge(&mut db, &mut renamed, 456).unwrap();
    assert_eq!(renamed.len(), 1);
    let mut gone = vec![];
    merge(&mut db, &mut gone, 500).unwrap();
    assert_eq!(gone.len(), 1);
    assert!(gone[0].1.starts_with("New · было 42%"));
    assert_eq!(gone[0].2, -1);
    assert_eq!(
        db.query_row("SELECT seen FROM last_sample", [], |row| row
            .get::<_, i64>(0))
            .unwrap(),
        123
    );
}

#[test]
fn reconnect_and_rename_keep_history_without_faking_offline_samples() {
    let mut db = Connection::open_in_memory().unwrap();
    let item = |v| Item("hid:fixed".into(), "Old".into(), v, false);
    merge(&mut db, &mut vec![item(65)], 100).unwrap();
    merge(&mut db, &mut vec![item(60)], 200).unwrap();
    merge(&mut db, &mut vec![item(-1)], 3700).unwrap();
    merge(
        &mut db,
        &mut vec![Item("hid:fixed".into(), "New".into(), 55, false)],
        7300,
    )
    .unwrap();
    let history = |db: &Connection| {
        db.prepare("SELECT hour,level FROM charge_hour ORDER BY hour")
            .unwrap()
            .query_map([], |r| Ok((r.get::<_, i64>(0)?, r.get::<_, i32>(1)?)))
            .unwrap()
            .collect::<Result<Vec<_>, _>>()
            .unwrap()
    };
    assert_eq!(history(&db), vec![(0, 60), (2, 55)]);
    merge(&mut db, &mut vec![], 24 * 3600).unwrap();
    assert_eq!(history(&db), vec![(2, 55)]);
}
