// DeviceTopology controls are optional. Only traverse a single unambiguous
// signal path from the selected connector and never change other endpoints.
use super::*;
use windows::{
    core::{Error, HSTRING},
    Win32::Media::KernelStreaming::*,
};

fn normalized(min: f32, max: f32, step: f32, level: i32) -> f32 {
    let value = min + (max - min) * level.clamp(0, 100) as f32 / 100.;
    if step > 0. {
        (min + ((value - min) / step).round() * step).clamp(min, max)
    } else {
        value
    }
}
unsafe fn tone(part: &IPart, id: usize, set: bool, value: i32) -> Win<Item> {
    let mut raw = std::ptr::null_mut();
    let (iid, title) = [
        (IAudioBass::IID, "Низкие"),
        (IAudioMidrange::IID, "Средние"),
        (IAudioTreble::IID, "Высокие"),
    ][id];
    part.Activate(CLSCTX_ALL.0, &iid, Some(&mut raw))?;
    if raw.is_null() {
        return Err(Error::from_hresult(E_NOINTERFACE));
    }
    // All three tone interfaces inherit IPerChannelDbLevel without extra methods.
    let vol = IPerChannelDbLevel::from_raw(raw);
    let count = vol.GetChannelCount()?;
    if !(1..=32).contains(&count) {
        return Err(Error::from_hresult(E_INVALIDARG));
    }
    let mut ranges = vec![];
    for channel in 0..count {
        let (mut min, mut max, mut step) = (0., 0., 0.);
        vol.GetLevelRange(channel, &mut min, &mut max, &mut step)?;
        let current = vol.GetLevel(channel)?;
        if !min.is_finite()
            || !max.is_finite()
            || !step.is_finite()
            || !current.is_finite()
            || min >= max
        {
            return Err(Error::from_hresult(E_INVALIDARG));
        }
        ranges.push((min, max, step, current));
    }
    if set {
        let new = ranges
            .iter()
            .map(|&(min, max, step, _)| normalized(min, max, step, value))
            .collect::<Vec<_>>();
        let old = ranges.iter().map(|t| t.3).collect::<Vec<_>>();
        vol.SetLevelAllChannels(&new, None)?;
        if new.iter().enumerate().any(|(i, x)| {
            vol.GetLevel(i as u32)
                .map_or(true, |got| (got - *x).abs() > ranges[i].2.max(0.1))
        }) {
            vol.SetLevelAllChannels(&old, None)?;
            return Err(Error::from_hresult(E_FAIL));
        }
    }
    let (min, max, _, _) = ranges[0];
    let actual = vol.GetLevel(0)?;
    Ok(Item(
        id.to_string(),
        format!("{title} · {actual:+.1} дБ"),
        pct((actual - min) / (max - min)).clamp(0, 100),
        false,
    ))
}
unsafe fn noise(e: &IMMDeviceEnumerator, part: &IPart, set: bool) -> Win<Item> {
    let id = owned(part.GetTopologyObject()?.GetDeviceId()?);
    let device = e.GetDevice(&HSTRING::from(id))?;
    let ctrl: IKsControl = device.Activate(CLSCTX_ALL, None)?;
    let node = part.GetLocalId()? & 0xffff;
    let switch = |mode: u32, mut flag: i32| -> Win<i32> {
        let prop = KSNODEPROPERTY {
            Property: KSIDENTIFIER {
                Anonymous: KSIDENTIFIER_0 {
                    Anonymous: KSIDENTIFIER_0_0 {
                        Set: KSPROPSETID_TopologyNode,
                        Id: KSPROPERTY_TOPOLOGYNODE_ENABLE.0 as u32,
                        Flags: mode | KSPROPERTY_TYPE_TOPOLOGY,
                    },
                },
            },
            NodeId: node,
            Reserved: 0,
        };
        let mut bytes = 0;
        ctrl.KsProperty(
            &prop.Property,
            std::mem::size_of_val(&prop) as u32,
            std::ptr::addr_of_mut!(flag).cast(),
            4,
            &mut bytes,
        )?;
        if mode == KSPROPERTY_TYPE_GET && (bytes != 4 || !matches!(flag, 0 | 1)) {
            return Err(Error::from_hresult(E_FAIL));
        }
        Ok(flag)
    };
    let mut current = switch(KSPROPERTY_TYPE_GET, 0)?;
    if set {
        switch(KSPROPERTY_TYPE_SET, 1 - current)?;
        let actual = switch(KSPROPERTY_TYPE_GET, 0)?;
        if actual == current {
            return Err(Error::from_hresult(E_FAIL));
        }
        current = actual;
    }
    Ok(Item(
        "3".into(),
        "Шумоподавление микрофона".into(),
        -1,
        current != 0,
    ))
}
pub unsafe fn probe(e: &IMMDeviceEnumerator, r: &Request) -> Win<Vec<Item>> {
    let (key, id) = r
        .key
        .split_once(':')
        .ok_or_else(|| Error::from_hresult(E_INVALIDARG))?;
    let mic = key == "in";
    let d = e.GetDevice(&HSTRING::from(id))?;
    if d.cast::<IMMEndpoint>()?.GetDataFlow()? != if mic { eCapture } else { eRender } {
        return Err(Error::from_hresult(E_INVALIDARG));
    }
    let topo: IDeviceTopology = d.Activate(CLSCTX_ALL, None)?;
    let mut part = topo.GetConnector(0)?.GetConnectedTo()?.cast::<IPart>()?;
    let mut controls = vec![];
    let mut seen = std::collections::HashSet::new();
    let action = r
        .action
        .strip_prefix("hw:")
        .and_then(|v| v.parse::<usize>().ok());
    while seen.len() < 32 && seen.insert(part.GetLocalId()?) {
        let subtype = part.GetSubType()?;
        if mic && subtype == KSNODETYPE_NOISE_SUPPRESS {
            controls.push(noise(e, &part, action == Some(3))?);
            break;
        }
        if !mic && subtype == KSNODETYPE_TONE {
            for i in 0..3 {
                let set = action == Some(i);
                match tone(&part, i, set, r.value) {
                    Ok(control) => controls.push(control),
                    Err(err) if set => return Err(err),
                    Err(_) => {}
                }
            }
            break;
        }
        let Ok(next) = (if mic {
            part.EnumPartsIncoming()
        } else {
            part.EnumPartsOutgoing()
        }) else {
            break;
        };
        if next.GetCount()? != 1 {
            break;
        }
        part = next.GetPart(0)?;
    }
    Ok(controls)
}
#[test]
fn quantization() {
    assert_eq!(normalized(-6., 6., 1., 51), 0.);
    assert_eq!(normalized(-6., 6., 1., -5), -6.);
    assert_eq!(normalized(-6., 6., 1., 100), 6.);
}
