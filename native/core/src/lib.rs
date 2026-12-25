//! Native deterministic scheduler. Payloads and snapshots are opaque to Forge.
use serde::{Deserialize, Serialize};
use serde_json::{Value as V, json};
use std::collections::{BTreeMap, HashSet};
use std::ffi::{CStr, CString, c_char};
type Answer = Result<V, String>;
const MAX_TICK: u64 = 10_000_000_000;

#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Manifest {
    game: Config,
}
#[derive(Deserialize, Serialize)]
#[serde(deny_unknown_fields)]
struct Config {
    id: String,
    version: String,
    engine: String,
    schema: u32,
    entry: String,
    seed: i32,
    ticks_per_second: u32,
}
fn manifest(src: &str) -> Answer {
    let c = toml::from_str::<Manifest>(src)
        .map_err(|e| e.to_string())?
        .game;
    check_name(&c.id)?;
    if (c.engine != env!("CARGO_PKG_VERSION")
        && !matches!(c.engine.as_str(), "0.1.0" | "0.2.0" | "0.3.0"))
        || c.schema != 1
        || c.version.is_empty()
        || c.entry.is_empty()
        || !(1..=1000).contains(&c.ticks_per_second)
    {
        return Err(
            "incompatible game.toml: engine, schema, version, entry or ticks_per_second".into(),
        );
    }
    Ok(json!(c))
}

#[derive(Clone, Deserialize, Serialize)]
struct Command {
    at: u64,
    issued: u64,
    key: String,
    input: V,
}
#[derive(Clone, Deserialize, Serialize)]
struct Point {
    name: String,
    tick: u64,
    cursor: usize,
    data: String,
    #[serde(default)]
    rejection: Option<String>,
}
#[derive(Clone, Deserialize, Serialize, Default)]
struct Branch {
    tick: u64,
    log: Vec<Command>,
    points: Vec<Point>,
}
#[derive(Default, Serialize, Deserialize)]
pub struct Timeline {
    tracks: BTreeMap<String, Branch>,
}

fn field<'a>(v: &'a V, name: &str) -> Result<&'a str, String> {
    v[name]
        .as_str()
        .ok_or_else(|| format!("missing field: {name}"))
}
fn number(v: &V, name: &str) -> Result<u64, String> {
    v[name]
        .as_u64()
        .ok_or_else(|| format!("invalid number: {name}"))
}
fn check_name(s: &str) -> Result<(), String> {
    if s.is_empty()
        || s.len() > 96
        || !s
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'_' || b == b'-')
    {
        Err(format!("invalid identifier: {s}"))
    } else {
        Ok(())
    }
}
impl Branch {
    fn revision(&self) -> u64 {
        self.tick + self.log.len() as u64
    }
    fn check(&self) -> Result<(), String> {
        if self.tick > MAX_TICK
            || self
                .points
                .first()
                .is_none_or(|p| p.tick != 0 || p.cursor != 0 || p.name != "origin")
        {
            return Err("missing origin or invalid time".into());
        }
        let mut keys = HashSet::new();
        let mut last = 0;
        for c in &self.log {
            if !keys.insert(&c.key)
                || c.issued < last
                || c.issued > self.tick
                || c.at < c.issued
                || c.at > MAX_TICK
                || !c.input.is_object()
            {
                return Err("invalid journal order or duplicate request".into());
            }
            last = c.issued;
        }
        let mut names = HashSet::new();
        for p in &self.points {
            check_name(&p.name)?;
            if p.cursor > self.log.len()
                || p.tick > self.tick
                || p.data.is_empty()
                || !names.insert(&p.name)
                || (p.cursor > 0 && self.log[p.cursor - 1].issued > p.tick)
                || self.log.get(p.cursor).is_some_and(|c| c.issued < p.tick)
            {
                return Err("invalid snapshot cursor".into());
            }
        }
        Ok(())
    }
    fn plan(&self, v: &V) -> Answer {
        let named = v["point"]
            .as_str()
            .map(|name| {
                self.points
                    .iter()
                    .find(|p| p.name == name)
                    .ok_or("snapshot not found")
            })
            .transpose()?;
        let end = named
            .map(|p| p.tick)
            .or(v["tick"].as_u64())
            .unwrap_or(self.tick);
        if end > self.tick {
            return Err("target tick beyond recorded history".into());
        }
        let cursor = named
            .map(|p| p.cursor)
            .unwrap_or_else(|| self.log.partition_point(|c| c.issued <= end));
        let base = if v["cold"] == true {
            &self.points[0]
        } else {
            self.points
                .iter()
                .filter(|p| p.tick <= end && p.cursor <= cursor)
                .max_by_key(|p| (p.tick, p.cursor))
                .ok_or("no compatible snapshot")?
        };
        // Include pending inputs already in the queue when this snapshot was made.
        let mut due: Vec<_> = self.log[..cursor]
            .iter()
            .enumerate()
            .filter(|(i, c)| c.at <= end && (*i >= base.cursor || c.at > base.tick))
            .map(|(_, c)| c)
            .collect();
        due.sort_by_key(|c| c.at);
        Ok(json!({"base":base,"commands":due,"tick":end,"cursor":cursor}))
    }
}
impl Timeline {
    fn request(&mut self, v: &V) -> Answer {
        let op = field(v, "op")?;
        match op{
            "manifest"=>return manifest(field(v,"source")?),
            "load"=>{
                let t:Timeline=serde_json::from_value(v["value"].clone()).map_err(|e|e.to_string())?;
                if t.tracks.is_empty(){return Err("empty timeline".into())}
                for(n,b) in &t.tracks{check_name(n)?;b.check()?}
                *self=t;return Ok(json!(true))
            },
            "dump"=>return Ok(json!(self)),
            "list"=>return Ok(json!(self.tracks.iter().map(|(name,b)|json!({"branch":name,"tick":b.tick,"revision":b.revision(),"inputs":b.log.len(),"points":b.points.iter().map(|p|json!({"name":p.name,"tick":p.tick})).collect::<Vec<_>>()})).collect::<Vec<_>>())),
            _=>{}
        }
        let name = field(v, "branch")?;
        check_name(name)?;
        if op == "init" {
            if !self.tracks.is_empty() {
                return Err("already initialized".into());
            }
            let b = Branch {
                points: vec![Point {
                    name: "origin".into(),
                    tick: 0,
                    cursor: 0,
                    data: field(v, "data")?.into(),
                    rejection: None,
                }],
                ..Default::default()
            };
            b.check()?;
            self.tracks.insert(name.to_string(), b);
            return Ok(json!(true));
        }
        let b = self.tracks.get_mut(name).ok_or("unknown branch")?;
        match op {
            "plan" => b.plan(v),
            "head" => Ok(
                json!({"tick":b.tick,"revision":b.revision(),"pending":b.log.iter().filter(|c|c.at>b.tick).count()}),
            ),
            "fork" => {
                let dest = field(v, "to")?;
                check_name(dest)?;
                let p = b.plan(v)?;
                let tick = number(&p, "tick")?;
                let cursor = number(&p, "cursor")? as usize;
                let branch = Branch {
                    tick,
                    log: b.log[..cursor].to_vec(),
                    points: b
                        .points
                        .iter()
                        .filter(|s| s.tick <= tick && s.cursor <= cursor)
                        .cloned()
                        .collect(),
                };
                branch.check()?;
                if self.tracks.contains_key(dest) {
                    return Err("branch already exists".into());
                }
                self.tracks.insert(dest.to_string(), branch);
                Ok(p)
            }
            "snapshot" => {
                let id = field(v, "name")?;
                check_name(id)?;
                let data = field(v, "data")?;
                let automatic = v["automatic"] == true;
                if automatic != id.starts_with("_checkpoint_") {
                    return Err("reserved checkpoint prefix".into());
                }
                if data.is_empty() || b.points.iter().any(|p| p.name == id) {
                    return Err("snapshot must be unique and nonempty".into());
                }
                if automatic {
                    let mut points = b
                        .points
                        .iter()
                        .enumerate()
                        .filter(|(_, p)| p.name.starts_with("_checkpoint_"));
                    if let Some((oldest, _)) = points.next()
                        && points.count() >= 7
                    {
                        b.points.remove(oldest);
                    }
                }
                b.points.push(Point {
                    name: id.into(),
                    tick: b.tick,
                    cursor: b.log.len(),
                    data: data.into(),
                    rejection: v["rejection"].as_str().map(str::to_owned),
                });
                Ok(json!({"name":id,"tick":b.tick}))
            }
            "submit" => {
                let key = field(v, "key")?;
                check_name(key)?;
                let input = &v["input"];
                if let Some(c) = b.log.iter().find(|c| c.key == key) {
                    if input != &c.input || v["at"].as_u64().is_some_and(|n| n != c.at) {
                        return Err("request id reused with different input".into());
                    }
                    return Ok(json!({"duplicate":true,"at":c.at,"revision":b.revision()}));
                }
                if number(v, "expected")? != b.revision() {
                    return Err("stale revision".into());
                }
                let at = v["at"].as_u64().unwrap_or(b.tick);
                if at < b.tick || at > MAX_TICK || !input.is_object() {
                    return Err("invalid command time or payload".into());
                }
                b.log.push(Command {
                    at,
                    issued: b.tick,
                    key: key.into(),
                    input: input.clone(),
                });
                Ok(json!({"duplicate":false,"at":at,"revision":b.revision()}))
            }
            "advance" => {
                let next = b
                    .tick
                    .checked_add(number(v, "steps")?)
                    .filter(|n| *n <= MAX_TICK)
                    .ok_or("tick limit exceeded")?;
                let mut due: Vec<_> = b
                    .log
                    .iter()
                    .filter(|c| c.at > b.tick && c.at <= next)
                    .collect();
                due.sort_by_key(|c| c.at);
                b.tick = next;
                Ok(json!({"commands":due,"tick":next,"revision":b.revision()}))
            }
            _ => Err(format!("unknown operation: {op}")),
        }
    }
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_abi_version() -> u32 {
    1
}
#[unsafe(no_mangle)]
pub extern "C" fn forge_open() -> *mut Timeline {
    Box::into_raw(Box::default())
}
/// # Safety
/// Pass a live unique handle and NUL-terminated UTF-8. Free the result with forge_free.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_call(handle: *mut Timeline, request: *const c_char) -> *mut c_char {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| -> Answer {
        if handle.is_null() || request.is_null() {
            return Err("null handle or request".into());
        }
        let req: V = serde_json::from_slice(unsafe { CStr::from_ptr(request) }.to_bytes())
            .map_err(|e| e.to_string())?;
        unsafe { &mut *handle }.request(&req)
    }))
    .unwrap_or_else(|_| Err("native panic".into()));
    let response = match result {
        Ok(data) => json!({"data":data}),
        Err(error) => json!({"error":error}),
    };
    CString::new(response.to_string())
        .expect("JSON escapes NUL")
        .into_raw()
}
/// # Safety
/// Accepts only a fresh result of forge_call, exactly once.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_free(ptr: *mut c_char) {
    if !ptr.is_null() {
        drop(unsafe { CString::from_raw(ptr) })
    }
}
/// # Safety
/// Accepts only a live handle from forge_open, exactly once, with no pending calls.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_close(ptr: *mut Timeline) {
    if !ptr.is_null() {
        drop(unsafe { Box::from_raw(ptr) })
    }
}
#[cfg(test)]
mod tests;
