//! Optional physics and score rules. These services never own the game's timeline.
use rapier2d::prelude::*;
use std::panic::{AssertUnwindSafe, catch_unwind};

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Sample {
    x: f32,
    y: f32,
    hits: u32,
}
#[repr(C)]
#[derive(Clone, Copy)]
pub struct Pin {
    x: f32,
    y: f32,
    radius: f32,
}
#[repr(C)]
pub struct Shot {
    x: f32,
    y: f32,
    vx: f32,
    vy: f32,
    half_width: f32,
    finish: f32,
    radius: f32,
    gravity: f32,
}
fn shot(s: &Shot, pins: &[Pin], out: &mut [Sample]) -> Result<usize, String> {
    if ![
        s.x,
        s.y,
        s.vx,
        s.vy,
        s.half_width,
        s.finish,
        s.radius,
        s.gravity,
    ]
    .iter()
    .all(|v| v.is_finite() && v.abs() <= 1000.)
        || s.radius < 0.01
        || s.x.abs() + s.radius > s.half_width
        || s.y <= s.finish
        || s.gravity <= 0.
        || pins.iter().any(|p| {
            !p.x.is_finite()
                || !p.y.is_finite()
                || p.x.abs() > 1000.
                || p.y.abs() > 1000.
                || !(0.01..=100.).contains(&p.radius)
        })
    {
        return Err("Invalid arena".into());
    }
    let mut bodies = RigidBodySet::new();
    let mut colliders = ColliderSet::new();
    let mut pipeline = PhysicsPipeline::new();
    let mut islands = IslandManager::new();
    let mut broad = BroadPhaseMultiSap::new();
    let mut narrow = NarrowPhase::new();
    let mut joints = ImpulseJointSet::new();
    let mut multi = MultibodyJointSet::new();
    let mut ccd = CCDSolver::new();
    let dt = IntegrationParameters {
        dt: 1. / 120.,
        ..Default::default()
    };
    let ball = bodies.insert(
        RigidBodyBuilder::dynamic()
            .translation(vector![s.x, s.y])
            .linvel(vector![s.vx, s.vy])
            .ccd_enabled(true)
            .can_sleep(false)
            .build(),
    );
    let circle = |r| ColliderBuilder::ball(r).friction(0.04).restitution(0.62);
    let handle = colliders.insert_with_parent(circle(s.radius), ball, &mut bodies);
    for pin in pins {
        colliders.insert(circle(pin.radius).translation(vector![pin.x, pin.y]));
    }
    for side in [-1., 1.] {
        colliders.insert(
            ColliderBuilder::cuboid(0.5, 2000.)
                .translation(vector![side * (s.half_width + 0.5), 0.])
                .restitution(0.8)
                .friction(0.),
        );
    }
    let mut hits = 0;
    let mut last = Vec::new();
    for (tick, sample) in out.iter_mut().enumerate() {
        if tick > 0 {
            for _ in 0..6 {
                pipeline.step(
                    &vector![0., -s.gravity],
                    &dt,
                    &mut islands,
                    &mut broad,
                    &mut narrow,
                    &mut bodies,
                    &mut colliders,
                    &mut joints,
                    &mut multi,
                    &mut ccd,
                    None,
                    &(),
                    &(),
                );
                let mut now = Vec::new();
                for pair in narrow
                    .contact_pairs_with(handle)
                    .filter(|p| p.has_any_active_contact)
                {
                    let other = if pair.collider1 == handle {
                        pair.collider2
                    } else {
                        pair.collider1
                    };
                    if !last.contains(&other) && colliders[other].shape().as_ball().is_some() {
                        hits += 1;
                    }
                    now.push(other);
                }
                last = now;
            }
        }
        let p = bodies[ball].translation();
        *sample = Sample {
            x: p.x,
            y: p.y,
            hits,
        };
        if p.y <= s.finish {
            return Ok(tick + 1);
        }
    }
    Err("Trajectory timeout".into())
}

#[unsafe(no_mangle)]
pub extern "C" fn forge_modules_abi() -> u32 {
    1
}

/// # Safety
/// Caller provides a shot, pin_count readable pins and capacity disjoint writable samples.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_trace(
    s: *const Shot,
    pins: *const Pin,
    pin_count: usize,
    out: *mut Sample,
    capacity: usize,
) -> i32 {
    if s.is_null()
        || out.is_null()
        || (pins.is_null() && pin_count != 0)
        || pin_count > 512
        || !(2..=400).contains(&capacity)
    {
        return -1;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let pins = if pin_count == 0 {
            &[][..]
        } else {
            unsafe { std::slice::from_raw_parts(pins, pin_count) }
        };
        let samples = unsafe { std::slice::from_raw_parts_mut(out, capacity) };
        shot(unsafe { &*s }, pins, samples).map_or(-2, |n| n as i32)
    }))
    .unwrap_or(-3)
}

type Fallible<T> = Result<T, Box<dyn std::error::Error>>;
fn lua_score(text: &str, base: i32, hits: i32, turn: i32) -> Fallible<i32> {
    use mlua::{ChunkMode, HookTriggers, Lua, LuaOptions, StdLib};
    let lua = Lua::new_with(StdLib::NONE, LuaOptions::default())?;
    lua.set_memory_limit(512 * 1024)?;
    lua.set_hook(HookTriggers::new().every_nth_instruction(25000), |_, _| {
        Err(mlua::Error::runtime("Instruction budget exceeded"))
    });
    let env = lua.create_table()?;
    env.set("base", base)?;
    env.set("hits", hits)?;
    env.set("turn", turn)?;
    let value: mlua::Value = lua
        .load(text)
        .set_name("bonus.lua")
        .set_mode(ChunkMode::Text)
        .set_environment(env)
        .eval()?;
    if let mlua::Value::Integer(n) = value {
        Ok(n.try_into()?)
    } else {
        Err("Expected integer points".into())
    }
}
fn wasm_score(bytes: &[u8], base: i32, hits: i32, turn: i32) -> Fallible<i32> {
    use wasmi::{Config, Engine, Linker, Module, Store, StoreLimitsBuilder};
    let mut config = Config::default();
    config.consume_fuel(true);
    let engine = Engine::new(&config);
    let binary = wat::parse_bytes(bytes)?;
    if binary.len() > 65536 {
        return Err("Module too large".into());
    }
    let module = Module::new(&engine, &binary[..])?;
    if module.imports().next().is_some() {
        return Err("Imports disabled".into());
    }
    let limits = StoreLimitsBuilder::new()
        .instances(1)
        .memories(1)
        .memory_size(131072)
        .tables(1)
        .table_elements(128)
        .build();
    let mut store = Store::new(&engine, limits);
    store.limiter(|s| s);
    store.set_fuel(25000)?;
    let instance = Linker::new(&engine)
        .instantiate(&mut store, &module)?
        .ensure_no_start(&mut store)?;
    let f = instance.get_typed_func::<(i32, i32, i32), i32>(&store, "score")?;
    Ok(f.call(&mut store, (base, hits, turn))?)
}
/// # Safety
/// bytes points to len readable bytes. Negative results indicate invalid modules or input.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_score(
    language: u32,
    bytes: *const u8,
    len: usize,
    base: i32,
    hits: i32,
    turn: i32,
) -> i32 {
    if !(1..=16384).contains(&len) || bytes.is_null() {
        return -1;
    }
    catch_unwind(|| {
        let src = unsafe { std::slice::from_raw_parts(bytes, len) };
        let result = match language {
            1 => std::str::from_utf8(src)
                .map_err(Into::into)
                .and_then(|s| lua_score(s, base, hits, turn)),
            2 => wasm_score(src, base, hits, turn),
            _ => return -1,
        };
        match result {
            Ok(v @ 0..=999) => v,
            _ => -2,
        }
    })
    .unwrap_or(-3)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn lua_limits() {
        assert_eq!(lua_score("return base+hits*2", 7, 4, 1).unwrap(), 15);
        for bad in [
            "while true do end",
            "return os.time()",
            "return require('io')",
            "return 0.25",
            "return '1'",
        ] {
            assert!(lua_score(bad, 1, 1, 1).is_err());
        }
    }
    #[test]
    fn wasm_limits() {
        let valid=br#"(module(func(export "score")(param i32 i32 i32)(result i32) local.get 0 local.get 1 i32.add))"#;
        assert_eq!(wasm_score(valid, 7, 4, 1).unwrap(), 11);
        for bad in [
            r#"(module(import "host" "file"(func)))"#,
            r#"(module(memory 10))"#,
            r#"(module(func(export "score")(param i32 i32 i32)(result i32)(loop br 0) unreachable))"#,
        ] {
            assert!(wasm_score(bad.as_bytes(), 3, 2, 1).is_err());
        }
    }
    #[test]
    fn trace_contacts() {
        let mut out = [Sample::default(); 200];
        let s = Shot {
            x: 0.,
            y: 4.,
            vx: 0.2,
            vy: 0.,
            half_width: 2.,
            finish: -5.,
            radius: 0.2,
            gravity: 10.,
        };
        let n = shot(
            &s,
            &[Pin {
                x: 0.,
                y: 0.,
                radius: 0.2,
            }],
            &mut out,
        )
        .unwrap();
        assert!(out[n - 1].hits > 0 && out[n - 1].y <= s.finish);
        assert!(out[..n].iter().all(|p| p.x.abs() <= s.half_width));
        assert!(shot(&s, &[], &mut out[..2]).is_err());
    }
}
