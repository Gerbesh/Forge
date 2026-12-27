use super::*;
use std::ptr::{null, null_mut};

type Quad = [[f32; 4]; 7];

#[test]
fn plane_records_preserve_painter_order() {
    let mut plane: Quad = Default::default();
    plane[0][3] = -1.;
    plane[2][3] = -5.;
    let mut pose: Quad = Default::default();
    pose[2][3] = -7.;
    let hud: Quad = Default::default();
    let prefix = |v: &[Quad]| plane_prefix(bytemuck::cast_slice(v));
    assert!(prefix(&[plane]).is_err());
    assert!(prefix(&[plane, hud]).is_err());
    assert_eq!(
        prefix(&[plane, pose, hud, plane]).unwrap(),
        (2, false, true)
    );
    plane[2][3] = -6.;
    assert_eq!(prefix(&[plane, pose]).unwrap(), (2, true, true));
    plane[2][3] = -3.;
    assert_eq!(prefix(&[plane]).unwrap(), (1, false, true));
    plane[2][3] = -1.5;
    assert_eq!(prefix(&[plane]).unwrap(), (1, true, false));
}

#[test]
fn plane_pose_motion_matches_perspective_corners() {
    // Decline the effect to exercise fallback and retain both opaque and
    // external depth buffers for an independent readback.
    unsafe extern "C" fn decline(_: *mut c_void, _: *const c_void) -> i32 {
        0
    }
    let mut gpu = Gpu::new("").unwrap();
    let backend = gpu.adapter.get_info().backend;
    assert!(matches!(backend, Backend::Vulkan | Backend::Dx12));
    eprintln!("Verifying world planes on {backend:?}");
    let mut effect = NativeEffect {
        size: size_of::<NativeEffect>() as u32,
        version: 2,
        record: Some(decline),
        context: null_mut(),
        status: 0,
    };
    let shader = b"return select(d, d*.25, uv.y>.78);";
    let mut plane: Quad = Default::default();
    plane[0] = [0., 0., -3., -1.];
    plane[1] = [4., 0., 1.2, 0.];
    plane[2] = [0., -2., 0., -5.8];
    plane[6] = [0., 0.8, 0., 0.8];
    let mut pose: Quad = Default::default();
    pose[2][3] = -7.;
    pose[3] = [0.13, -0.09, -3.15, 0.5];
    pose[4] = [0.2, 2.4, -0.3, 0.];
    pose[5] = [1.9, -0.35, 0.2, 0.];
    let records = [plane, pose];
    let v = |x, y| [x, y, -6., 0., 0., 1., 0.1, 0.1, 0.1, f32::from_bits(1)];
    let verts = [v(-8., -6.), v(8., -6.), v(0., 8.)];
    for (w, h, rev) in [(1920u32, 1080u32, false), (2560, 1440, true)] {
        let flags = DIRECT | if rev { crate::graph::REVERSED_Z } else { 0 };
        gpu.configure(flags, "").unwrap();
        let aspect = w as f32 / h as f32;
        let (near, far) = if rev { (50., 0.5) } else { (0.5, 50.) };
        let lens = Mat4::perspective_rh(std::f32::consts::FRAC_PI_2, aspect, near, far);
        let origin = Vec3::new(0.1, -0.2, 0.3);
        let prior = motion::Descriptor::camera(
            1,
            lens * Mat4::from_scale(Vec3::splat(1. / 0.75)),
            origin.extend(0.75).to_array(),
        );
        gpu.render(
            w,
            h,
            Geometry {
                history: Some(unsafe { prior.read(0, 0) }.unwrap()),
                emitters: &[],
                ranges: &[],
                transforms: &[],
                bytes: bytemuck::cast_slice(&verts),
                fixed_count: 3,
                revision: 1,
            },
            lens,
            Lights {
                parameters: [0.; 4],
                lens: [0.; 5],
                lighting: [1.; 8],
                origin_scale: [0., 0., 0., 1.],
                sun: Vec3::Y,
                lamps: &[],
                ambient: [0.; 2],
                indirect: [0.; 2],
                mirrors: &[],
            },
            [null_mut(); 5],
        )
        .unwrap();
        let f = Frame {
            handle: null_mut(),
            width: w,
            height: h,
            sync: 0,
            count: 2,
            quads: records.as_ptr().cast(),
            shader: shader.as_ptr(),
            shader_len: shader.len() as u32,
            atlas_width: 0,
            atlas_height: 0,
            atlas: null(),
            atlas_revision: 0,
            hud: null(),
        };
        let t = temporal::Frame {
            current: 1,
            previous: 0,
            offset: [0.; 2],
            debug: 0,
        };
        unsafe {
            gpu.present(
                &f,
                None,
                0,
                None,
                Some(&t),
                Some((backend, 0, &mut effect, None)),
                None,
                None,
                None,
                None,
                markers::Clock::default(),
            )
        }
        .unwrap();
        assert_eq!(effect.status, 3);
        let screen = gpu.screen.as_ref().unwrap();
        let (motion, depth) = screen.plane_motion.as_ref().unwrap();
        let mut data = vec![0u8; (w * h * 8) as usize];
        let mut read = |img: &Image, stride: u32, points: &[(u32, u32)]| {
            unsafe { gpu.download(img, data.as_mut_ptr(), w, h, stride) }.unwrap();
            points
                .iter()
                .map(|&(x, y)| {
                    let i = ((w * y + x) * stride) as usize;
                    data[i..i + stride as usize].to_vec()
                })
                .collect::<Vec<_>>()
        };
        let points = [
            (w / 2 - w / 12, h / 2 - h / 12),
            (w / 2 + w / 12, h / 2 + h / 20),
            (w / 2, h / 2 + h / 8),
        ];
        let velocities = read(motion, 8, &points);
        let depths = read(depth, 4, &points);
        let bg = read(&gpu.surface.as_ref().unwrap().depth, 4, &points);
        let opaque = read(&gpu.motion.as_ref().unwrap().image, 8, &points);
        let display = read(&screen.result, 4, &points);
        for (i, &(x, y)) in points[..2].iter().enumerate() {
            // Independently intersect the current pixel ray with z=-3+0.3x.
            let px = x as f32 + 0.5;
            let py = y as f32 + 0.5;
            let ray = Vec3::new(
                (2. * px / w as f32 - 1.) * aspect,
                1. - 2. * py / h as f32,
                -1.,
            );
            let hit = ray * (3. / (1. + 0.3 * ray.x));
            let old = Vec3::new(0.13, -0.09, -3.15) + Vec3::new(0.2, 2.4, -0.3) * (hit.x / 4.)
                - Vec3::new(1.9, -0.35, 0.2) * (hit.y / 2.);
            let prev = lens.project_point3(old - origin);
            let expected = [
                (prev.x + 1.) * w as f32 / 2. - px,
                (1. - prev.y) * h as f32 / 2. - py,
                prev.z,
                1.,
            ];
            let value = f32::from_ne_bytes(depths[i][..].try_into().unwrap());
            assert!((value - lens.project_point3(hit).z).abs() < 0.00001);
            for (j, &target) in expected.iter().enumerate() {
                let bits = u16::from_ne_bytes(velocities[i][2 * j..2 * j + 2].try_into().unwrap());
                let exponent = i32::from((bits >> 10) & 31);
                let actual = if exponent == 0 {
                    0.
                } else {
                    (1. + f32::from(bits & 1023) / 1024.)
                        * 2f32.powi(exponent - 15)
                        * if bits & 0x8000 == 0 { 1. } else { -1. }
                };
                let tolerance = if j < 2 { 0.5 } else { 0.001 };
                assert!(
                    (actual - target).abs() < tolerance,
                    "{backend:?} at {x},{y} component {j}: {actual} vs {target}"
                );
            }
            assert!(display[i][1] >= 204, "Shader lost D on fallback");
        }
        // Below the threshold the original opaque depth and flow survive.
        assert_eq!(depths[2], bg[2]);
        assert_eq!(velocities[2], opaque[2]);
    }
}
