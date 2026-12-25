use super::*;
fn start() -> Timeline {
    let mut t = Timeline::default();
    t.request(&json!({"op":"init","branch":"A","data":"seed"}))
        .unwrap();
    t
}
#[test]
fn pending_queue_survives_fork() {
    let mut t = start();
    for (i, at) in [5, 2, 2, 11].iter().enumerate() {
        t.request(&json!({"op":"submit","branch":"A","key":i.to_string(),"input":{"index":i},"expected":i,"at":at})).unwrap();
    }
    t.request(&json!({"op":"snapshot","branch":"A","name":"pick","data":"loaded"}))
        .unwrap();
    let a = t
        .request(&json!({"op":"advance","branch":"A","steps":6}))
        .unwrap();
    let p = t.request(&json!({"op":"plan","branch":"A"})).unwrap();
    assert_eq!(p["base"]["data"], "loaded");
    assert_eq!(p["commands"], a["commands"]);
    assert_eq!(p["commands"][0]["key"], "1");
    assert_eq!(p["commands"][1]["key"], "2");
    t.request(&json!({"op":"fork","branch":"A","to":"B","point":"pick"}))
        .unwrap();
    let b = t
        .request(&json!({"op":"advance","branch":"B","steps":6}))
        .unwrap();
    assert_eq!(a, b);
    let state = json!(t);
    let mut copy = Timeline::default();
    copy.request(&json!({"op":"load","value":state})).unwrap();
    assert_eq!(json!(copy), state);
}
#[test]
fn same_tick_and_invalid_writes() {
    let mut t = start();
    let cmd =
        json!({"op":"submit","branch":"A","key":"k","expected":0,"input":{"action":"dispatch"}});
    t.request(&cmd).unwrap();
    assert_eq!(t.request(&cmd).unwrap()["duplicate"], true);
    let before = json!(t);
    for bad in [
        json!({"op":"fork","branch":"A","to":"A"}),
        json!({"op":"submit","branch":"A","key":"k2","input":{},"expected":0}),
        json!({"op":"load","value":{}}),
        json!({"op":"advance","branch":"A","steps":MAX_TICK+1}),
    ] {
        assert!(t.request(&bad).is_err());
        assert_eq!(json!(t), before)
    }
    let f = t
        .request(&json!({"op":"fork","branch":"A","to":"B","point":"origin"}))
        .unwrap();
    assert_eq!(f["cursor"], 0);
    assert_eq!(t.tracks["A"].log.len(), 1);
    assert!(t.tracks["B"].log.is_empty());
}
#[test]
fn retain_latest_eight_checkpoints_and_manual_points() {
    let mut t = start();
    let request = |name: &str, automatic: bool| {
        json!({
            "op":"snapshot","branch":"A","data":"ok","name":name,"automatic":automatic
        })
    };
    t.request(&request("saved", false)).unwrap();
    assert!(t.request(&request("_checkpoint_1", false)).is_err());
    assert!(t.request(&request("saved2", true)).is_err());
    for i in 1..=12 {
        t.request(&json!({"op":"advance","branch":"A","steps":1}))
            .unwrap();
        t.request(&request(&format!("_checkpoint_{i}"), true))
            .unwrap();
    }
    let pts = &t.tracks["A"].points;
    assert_eq!(pts.len(), 10);
    assert_eq!(pts[0].name, "origin");
    assert_eq!(pts[1].name, "saved");
    assert_eq!(pts[2].name, "_checkpoint_5");
    assert_eq!(pts.last().unwrap().name, "_checkpoint_12");
}
#[test]
fn validate_manifest() {
    let valid = " [game]\nid='depot'\nversion='1'\nengine='0.1.0'\nschema=1\nentry='Test'\nseed=42\nticks_per_second=20";
    assert!(manifest(valid).is_ok());
    assert!(manifest(&valid.replace("depot", "../demo")).is_err());
    assert!(manifest(&valid.replace("schema=1", "schema=2")).is_err());
}
