//! Only the named portable settings are archived. On restore preserve the host's
//! device selectors and background library, including presets added since export.
use super::*;

pub const CAMERA: &str = "camera-presets.json";
pub const COOLING: &str = "cooling-presets.json";

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", deny_unknown_fields)]
struct Named {
    name: String,
    values: Fields,
}

fn profile(file: &str) -> &'static str {
    if file == CAMERA {
        "camera.json"
    } else {
        "cooling-settings.json"
    }
}

fn check_names(file: &str, list: &[Named]) -> Res<()> {
    require(list.len() <= if file == CAMERA { 48 } else { 24 })?;
    let mut names = HashSet::new();
    for entry in list {
        let name = &entry.name;
        let max = if file == CAMERA { 36 } else { 40 };
        require(
            clean(name, max)
                && name.encode_utf16().count() <= max
                && names.insert(name.to_uppercase()),
        )?;
        if file == COOLING {
            require(name == name.trim() && !name.starts_with("__") && !name.contains('&'))?;
        }
    }
    Ok(())
}

fn read_local(file: &str, data: &[u8]) -> Res<Vec<Named>> {
    if data.is_empty() {
        return Ok(vec![]);
    }
    let text = std::str::from_utf8(data)?.trim_start_matches('\u{feff}');
    let list = if file == CAMERA {
        serde_json::from_str::<Vec<Named>>(text)?
    } else {
        serde_json::from_str::<BTreeMap<String, Fields>>(text)?
            .into_iter()
            .map(|(name, values)| Named { name, values })
            .collect()
    };
    check_names(file, &list)?;
    Ok(list)
}

pub fn capture(file: &str, data: &[u8]) -> Res<Fields> {
    let list = read_local(file, data)?;
    let mut map = Fields::new();
    for Named { name, mut values } in list {
        values.retain(|k, v| {
            !v.is_null()
                && (allowed_fields(profile(file)).contains(&k.as_str())
                    || (file == CAMERA && k == "Mode"))
        });
        // A picture path is local. Use blur on a new computer, not an
        // unrelated photo at the old index or an exposed background.
        if file == CAMERA && values.get("Mode") == Some(&Value::from(3)) {
            values.insert("Mode".into(), 2.into());
        }
        if !values.is_empty() {
            map.insert(name, serde_json::to_value(values)?);
        }
    }
    Ok(map)
}

fn checked(file: &str, map: &Fields) -> Res<Vec<Named>> {
    require(!map.is_empty() && map.len() <= 48)?;
    let mut list = Vec::new();
    for (name, value) in map {
        let values: Fields = serde_json::from_value(value.clone())?;
        require(
            !values.is_empty()
                && values.iter().all(|(k, v)| {
                    if file == CAMERA && k == "Mode" {
                        matches!(v.as_i64(), Some(0..=2))
                    } else {
                        valid_field(profile(file), k, v)
                    }
                }),
        )?;
        if file == COOLING {
            check_cooling(&values)?;
        }
        list.push(Named {
            name: name.clone(),
            values,
        });
    }
    check_names(file, &list)?;
    Ok(list)
}
pub fn validate(file: &str, map: &Fields) -> Res<()> {
    checked(file, map).map(|_| ())
}

pub fn merge(file: &str, old: &[u8], updates: &Fields) -> Res<Vec<u8>> {
    let mut list = read_local(file, old)?;
    for item in checked(file, updates)? {
        let folded = item.name.to_uppercase();
        if let Some(local) = list.iter_mut().find(|it| it.name.to_uppercase() == folded) {
            if file == COOLING {
                local.values.remove("Curve");
            }
            local.values.extend(item.values);
        } else {
            list.push(item);
        }
    }
    check_names(file, &list)?;
    let data = if file == CAMERA {
        serde_json::to_vec(&list)?
    } else {
        let map: BTreeMap<_, _> = list.into_iter().map(|n| (n.name, n.values)).collect();
        serde_json::to_vec(&map)?
    };
    require(data.len() <= file_limit(file))?;
    Ok(data)
}
