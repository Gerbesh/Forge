use super::*;
use std::ffi::CStr;
use std::ptr::{null, null_mut};

#[test]
fn rejects_bad_input_before_initialization() {
    let identity = Mat4::IDENTITY.to_cols_array();
    let mut pixel = [0; 4];
    unsafe {
        assert_ne!(
            forge_render(
                0,
                0,
                null(),
                0,
                identity.as_ptr(),
                pixel.as_mut_ptr(),
                null_mut(),
                null_mut()
            ),
            0
        );
        assert_ne!(
            forge_render(
                1,
                1,
                null(),
                0,
                null(),
                pixel.as_mut_ptr(),
                null_mut(),
                null_mut()
            ),
            0
        );
        assert_ne!(
            forge_render(
                1,
                1,
                null(),
                3,
                identity.as_ptr(),
                pixel.as_mut_ptr(),
                null_mut(),
                null_mut()
            ),
            0
        );
        assert_ne!(
            forge_render(
                1,
                1,
                null(),
                0,
                [0.; 16].as_ptr(),
                pixel.as_mut_ptr(),
                null_mut(),
                null_mut()
            ),
            0
        );
        assert!(!CStr::from_ptr(forge_renderer_error()).is_empty());
    }
    assert_eq!(forge_gpu_ms(), -1.);
    assert_eq!(pixel, [0; 4]);
}

fn triangle(z: f32, id: u32, color: [f32; 3]) -> [Vertex; 3] {
    [[-0.8, -0.8, z], [0.8, -0.8, z], [0., 0.8, z]].map(|position| Vertex {
        position,
        normal: [0., 1., 0.],
        color,
        id,
    })
}

#[test]
fn lighting_variants_preserve_geometry_and_recover_after_bad_input() {
    let vertices: Vec<_> = triangle(0.7, 42, [0.55; 3])
        .into_iter()
        .map(|mut v| {
            // Match the flat XY surface so the contact pass does not darken it.
            v.normal = [0., 0., 1.];
            v
        })
        .chain(triangle(0.2, 73, [1.01, 0.3, 0.25]).map(|mut v| {
            v.position[0] = 0.2 * v.position[0] - 0.45;
            v.position[1] = 0.2 * v.position[1] - 0.5;
            v
        }))
        .collect();
    let camera = Mat4::IDENTITY.to_cols_array();
    for (w, h) in [(1920u32, 1080u32), (2560, 1440)] {
        let n = (w * h) as usize;
        let mut pixels = vec![0u8; n * 4];
        let mut ids = vec![0u32; n];
        let mut depth = vec![0f32; n];
        let center = n / 2 + w as usize / 2;
        let marker = 3 * n / 4 + w as usize / 4;
        let legacy = unsafe {
            forge_render(
                w,
                h,
                vertices.as_ptr(),
                vertices.len() as u32,
                camera.as_ptr(),
                pixels.as_mut_ptr(),
                ids.as_mut_ptr(),
                depth.as_mut_ptr(),
            )
        };
        assert_eq!(legacy, 0);
        assert_eq!((ids[center], ids[marker]), (42, 73));
        let reference = pixels.clone();
        let geometry = (ids.clone(), depth.clone());
        let timed = forge_gpu_ms() >= 0.;
        let draw = |lighting: *const f32, pixels: &mut [u8], ids: &mut [u32], depth: &mut [f32]| unsafe {
            forge_render_lit(
                w,
                h,
                vertices.as_ptr(),
                vertices.len() as u32,
                camera.as_ptr(),
                pixels.as_mut_ptr(),
                ids.as_mut_ptr(),
                depth.as_mut_ptr(),
                lighting,
            )
        };
        let mut render = |lighting: [f32; 8]| {
            ids.fill(0);
            depth.fill(-1.);
            assert_eq!(
                draw(lighting.as_ptr(), &mut pixels, &mut ids, &mut depth),
                0
            );
            assert!(unsafe { CStr::from_ptr(forge_renderer_error()).is_empty() });
            assert!(ids == geometry.0 && depth == geometry.1);
            assert_eq!(forge_gpu_ms() >= 0., timed);
            for pass in 0..3 {
                assert_eq!(forge_gpu_pass_ms(pass) >= 0., timed);
            }
            for i in [0, marker] {
                assert_eq!(pixels[i * 4..i * 4 + 4], reference[i * 4..i * 4 + 4]);
            }
            if lighting == [1.; 8] {
                assert!(pixels == reference);
            }
            let p = &pixels[center * 4..center * 4 + 4];
            assert_eq!(p[3], 255);
            [p[2], p[1], p[0]]
        };
        let neutral = render([1.; 8]);
        let warm = render([1.5, 1., 0.4, 1., 1.3, 1., 0.35, 1.]);
        let cool = render([0.3, 1., 1.4, 1., 0.4, 1., 1.25, 1.]);
        assert!(warm[0] > neutral[0] && neutral[0] > cool[0]);
        assert!(warm[2] < neutral[2] && neutral[2] < cool[2]);
        assert_eq!((warm[1], cool[1]), (neutral[1], neutral[1]));
        println!("{w}x{h} neutral {neutral:?}, warm {warm:?}, cool {cool:?}");
        for channel in 0..3 {
            for source in [0, 4] {
                let mut light = [0.; 8];
                light[3] = 1.;
                light[7] = 1.;
                light[source + channel] = 1.;
                let rgb = render(light);
                for (i, c) in rgb.iter().enumerate() {
                    assert_eq!(*c > 0, i == channel);
                }
            }
        }
        assert_eq!(render([0.; 8]), [0; 3]);
        assert_eq!(render([1., 1., 1., 0., 0., 0., 0., 1.]), [0; 3]);
        assert_eq!(render([1., 1., 1., 1., 1., 1., 1., 0.]), [0; 3]);
        assert_eq!(render([16.; 8]), [255; 3]);

        let before_error = pixels.clone();
        for i in 0..=8 {
            let mut invalid = [1.; 8];
            let ptr = if i == 8 {
                null()
            } else {
                invalid[i] = [f32::NAN, f32::INFINITY, -0.01, 16.01][i % 4];
                invalid.as_ptr()
            };
            assert_ne!(draw(ptr, &mut pixels, &mut ids, &mut depth), 0);
            assert_eq!(forge_gpu_ms(), -1.);
            assert!(unsafe { !CStr::from_ptr(forge_renderer_error()).is_empty() });
            assert!(pixels == before_error && ids == geometry.0 && depth == geometry.1);
        }
        assert_eq!(draw([1.; 8].as_ptr(), &mut pixels, &mut ids, &mut depth), 0);
        assert!(unsafe { CStr::from_ptr(forge_renderer_error()).is_empty() });
        assert!(pixels == reference && ids == geometry.0 && depth == geometry.1);
    }
}

#[test]
fn occlusion_and_independent_outputs() {
    let vertices: Vec<_> = triangle(0.25, 0xfedcba01, [1.01, 0.2, 0.1])
        .into_iter()
        .chain(triangle(0.75, 7, [0., 0.8, 0.9]))
        .collect();
    let camera = Mat4::from_translation(glam::vec3(0., 0.15, 0.)).to_cols_array();
    for (w, h) in [(1920u32, 1080u32), (2560, 1440)] {
        let n = (w * h) as usize;
        let mut pixels = vec![0u8; n * 4];
        let mut ids = vec![0u32; n];
        let mut depths = vec![0f32; n];
        let sample = (w * h / 2 + w / 2) as usize;
        for mask in [3, 0, 1, 2] {
            ids.fill(1);
            depths.fill(-1.);
            let result = unsafe {
                forge_render(
                    w,
                    h,
                    vertices.as_ptr(),
                    6,
                    camera.as_ptr(),
                    pixels.as_mut_ptr(),
                    if mask & 1 == 1 {
                        ids.as_mut_ptr()
                    } else {
                        null_mut()
                    },
                    if mask & 2 == 2 {
                        depths.as_mut_ptr()
                    } else {
                        null_mut()
                    },
                )
            };
            assert_eq!(result, 0, "{}", unsafe {
                CStr::from_ptr(forge_renderer_error()).to_string_lossy()
            });
            assert_eq!(&pixels[..4], &[49, 37, 20, 255]);
            assert_eq!(pixels[sample * 4 + 2], 255);
            assert!(pixels[sample * 4 + 1].abs_diff(51) <= 1);
            assert!(pixels[sample * 4].abs_diff(26) <= 1);
            if mask & 1 != 0 {
                assert_eq!(ids[sample], 0xfedcba01);
                assert_eq!(ids[(w * (h / 10) + w / 2) as usize], 0xfedcba01);
                assert_eq!(ids[(w * (h * 9 / 10) + w / 2) as usize], 0);
                assert_eq!(ids[0], 0);
            } else {
                assert_eq!(ids[sample], 1)
            }
            if mask & 2 != 0 {
                assert_eq!(depths[sample], 0.25);
                assert_eq!(depths[0], 1.);
            } else {
                assert_eq!(depths[sample], -1.)
            }
            assert!(forge_gpu_ms() >= 0. || forge_gpu_ms() == -1.);
            assert_eq!(forge_gpu_pass_ms(3), -1.);
        }
        println!(
            "{w}x{h} {:?} GPU {:.3}ms, passes {:.3}/{:.3}/{:.3}ms",
            unsafe { CStr::from_ptr(forge_renderer_info()) },
            forge_gpu_ms(),
            forge_gpu_pass_ms(0),
            forge_gpu_pass_ms(1),
            forge_gpu_pass_ms(2)
        );
    }
    forge_renderer_shutdown();
}

struct Capture {
    pixels: Vec<u8>,
    ids: Vec<u32>,
    depth: Vec<f32>,
}

fn quad(tint: [f32; 3]) -> [Vertex; 6] {
    let d = 0.2;
    [[-d, -d], [d, -d], [d, d], [-d, -d], [d, d], [-d, d]].map(|[x, y]| Vertex {
        position: [x, y, 0.5],
        normal: [0., 0., 1.],
        color: tint,
        id: 0x1234,
    })
}

fn capture(w: u32, h: u32, flags: u32, tint: [f32; 3], grade: &str) -> Capture {
    let n = (w * h) as usize;
    let mut image = Capture {
        pixels: vec![0; n * 4],
        ids: vec![0; n],
        depth: vec![0.; n],
    };
    let result = unsafe {
        forge_render_frame(
            w,
            h,
            quad(tint).as_ptr(),
            6,
            Mat4::IDENTITY.to_cols_array().as_ptr(),
            image.pixels.as_mut_ptr(),
            image.ids.as_mut_ptr(),
            image.depth.as_mut_ptr(),
            [1.; 8].as_ptr(),
            flags,
            grade.as_ptr(),
            grade.len() as u32,
        )
    };
    assert_eq!(result, 0, "{}", unsafe {
        CStr::from_ptr(forge_renderer_error()).to_string_lossy()
    });
    let timed = forge_gpu_ms() >= 0.;
    for pass in 0..=7 {
        let expected = match pass {
            0 => flags & (graph::FLAT | graph::NO_DIRECTIONAL_SHADOWS) == 0,
            1 | 2 => true,
            3..=5 => flags & graph::BLOOM != 0 && flags & graph::VIEW == 0,
            7 => flags & graph::DEFERRED != 0,
            _ => false,
        };
        if expected && timed {
            assert!(forge_gpu_pass_ms(pass) >= 0., "Missing pass {pass}");
        } else {
            assert_eq!(forge_gpu_pass_ms(pass), -1.);
        }
    }
    image
}

#[test]
fn hdr_layers_share_the_visible_fragment_and_preserve_the_final_frame() {
    // Both 4- and 8-byte rows need padding. A white material with high exposure
    // and an emissive surface can look identical after clipping.
    let (w, h) = (129, 83);
    let n = (w * h) as usize;
    let i = n / 2;
    for flags in [
        0,
        graph::BLOOM,
        graph::DEFERRED,
        graph::DEFERRED | graph::REVERSED_Z,
    ] {
        for tint in [[1., 1., 1.], [2., 2., 2.]] {
            let mut pixels = vec![0; n * 4];
            let mut ids = vec![0; n];
            let mut depth = vec![0.; n];
            let mut normals = vec![0; n * 4];
            let mut light = vec![0; n * 4];
            let mut exposure = [1.; 8];
            exposure[7] = 8.;
            let mesh = quad(tint);
            let mut draw = |flags, normal, hdr| unsafe {
                let result = forge_render_layers(
                    w,
                    h,
                    mesh.as_ptr(),
                    6,
                    Mat4::IDENTITY.to_cols_array().as_ptr(),
                    pixels.as_mut_ptr(),
                    ids.as_mut_ptr(),
                    depth.as_mut_ptr(),
                    exposure.as_ptr(),
                    flags,
                    null(),
                    0,
                    null(),
                    null(),
                    null(),
                    0,
                    0,
                    0,
                    null(),
                    0,
                    0,
                    null(),
                    0,
                    null(),
                    0,
                    null(),
                    null(),
                    0,
                    normal,
                    hdr,
                );
                (result, pixels.clone(), ids.clone(), depth.clone())
            };
            let plain = draw(flags, null_mut(), null_mut());
            let captured = draw(flags, normals.as_mut_ptr(), light.as_mut_ptr());
            assert_eq!(captured.0, 0, "{}", unsafe {
                CStr::from_ptr(forge_renderer_error()).to_string_lossy()
            });
            assert_eq!(plain, captured);
            assert_eq!(captured.2[i], 0x1234);
            assert_eq!(captured.3[i], 0.5);
            assert_eq!(normals[i * 4 + 2], 255);
            assert_eq!(normals[i * 4 + 3] == 0, tint[0] > 1.);
            assert_eq!(light[i * 4] == 0, tint[0] > 1.);
            assert!(light[i * 4 + 3] > 0x3c00); // binary16 for 1.0
            assert_eq!(&light[n * 4 - 4..], &[0; 4]);
            assert_eq!(&normals[..4], &[0; 4]);
            for bad in [1, graph::FLAT, gpu::DIRECT] {
                assert_ne!(draw(bad, normals.as_mut_ptr(), light.as_mut_ptr()).0, 0);
            }
            assert_ne!(draw(0, null_mut(), light.as_mut_ptr()).0, 0);
        }
    }
}

#[test]
fn compute_bloom_softens_only_highlights_without_changing_picking() {
    let bright = [1.01, 0.86, 0.48];
    for (w, h) in [(1920u32, 1080u32), (2560, 1440)] {
        let pixel = |x: u32, y: u32| (w * y + x) as usize;
        let center = pixel(w / 2, h / 2);
        for flags in [0, graph::FLAT, graph::DEFERRED] {
            let plain = capture(w, h, flags, bright, "");
            let bloom = capture(w, h, flags | graph::BLOOM, bright, "");
            assert!(plain.ids == bloom.ids && plain.depth == bloom.depth);
            assert_eq!((bloom.ids[center], bloom.depth[center]), (0x1234, 0.5));
            let rgb = |i: usize| {
                let p = &bloom.pixels[i * 4..];
                [p[2], p[1], p[0]]
            };
            // Neither axis may be skipped. These samples are outside the FXAA footprint.
            for sample in [pixel(3 * w / 5 + 10, h / 2), pixel(w / 2, 3 * h / 5 + 10)] {
                assert_eq!((bloom.ids[sample], bloom.depth[sample]), (0, 1.));
                assert!(rgb(sample)[0] > plain.pixels[sample * 4 + 2] + 8);
            }
            let distances = [8, 16, 24, 64].map(|d| rgb(pixel(3 * w / 5 + d, h / 2))[0]);
            assert!(
                distances.windows(2).all(|pair| pair[0] > pair[1]),
                "{distances:?}"
            );
            assert_eq!(distances[3], 20);
            assert_eq!(rgb(center)[0], 255);
            assert!(rgb(center)[1] < 245 && rgb(center)[2] < 190);
            println!(
                "{w}x{h} flags {flags} halo red {distances:?}, center {:?}; GPU {:.3}ms, extract/H/V {:.3}/{:.3}/{:.3}ms",
                rgb(center),
                forge_gpu_ms(),
                forge_gpu_pass_ms(3),
                forge_gpu_pass_ms(4),
                forge_gpu_pass_ms(5)
            );
            let off = capture(w, h, flags, bright, "");
            assert!(off.pixels == plain.pixels);
            drop(off);
            let dim = [0.2, 0.3, 0.4];
            assert!(
                capture(w, h, flags, dim, "").pixels
                    == capture(w, h, flags | graph::BLOOM, dim, "").pixels
            );
            for diagnostic in 1..=4 {
                let mode = flags | diagnostic;
                let a = capture(w, h, mode, bright, "");
                let b = capture(w, h, mode | graph::BLOOM, bright, "");
                assert!(a.pixels == b.pixels && a.ids == b.ids && a.depth == b.depth);
            }
        }
    }
}

#[test]
fn bloom_grade_reloads_and_rejects_bad_flags_and_invalid_edits() {
    let bright = [1.01, 0.85, 0.42];
    let code = "return rgb.bgr;";
    let flag = graph::BLOOM;
    let before = capture(1920, 1080, flag, bright, code);
    assert_eq!(&before.pixels[..4], &[20, 37, 49, 255]);
    for (flags, body) in [
        (graph::RAY_HARD | graph::RAY_SOFT, code),
        (graph::FLAT | graph::RAY_HARD, code),
        (graph::FLAT | graph::RAY_POINTS, code),
        (graph::FLAT | graph::SHADOW_FLAGS, code),
        (graph::FLAT | graph::NO_DIRECTIONAL_SHADOWS, code),
        (graph::FLAT | graph::DEFERRED, code),
        (flag | 5, code),
        (flag, "return does_not_exist;"),
        (flag, "return rgb; } fn injected() {"),
    ] {
        let mut pixels = vec![111; 1920 * 1080 * 4];
        let result = unsafe {
            forge_render_frame(
                1920,
                1080,
                null(),
                0,
                Mat4::IDENTITY.to_cols_array().as_ptr(),
                pixels.as_mut_ptr(),
                null_mut(),
                null_mut(),
                [1.; 8].as_ptr(),
                flags,
                body.as_ptr(),
                body.len() as u32,
            )
        };
        assert_ne!(result, 0);
        assert!(pixels.iter().all(|p| *p == 111));
        assert_eq!(forge_gpu_ms(), -1.);
        assert_eq!(forge_gpu_pass_ms(5), -1.);
        let after = capture(1920, 1080, flag, bright, code);
        assert!(before.pixels == after.pixels);
    }
}

// Run in isolation with --nocapture for a small paired GPU timing report.
// The machine can be busy, so performance is reported, not used as a pass condition.
#[test]
fn bloom_profile_without_optional_readbacks() {
    let scene = quad([1.01, 0.86, 0.48]);
    let median = |mut values: Vec<f64>| {
        values.sort_by(f64::total_cmp);
        values[values.len() / 2]
    };
    for (w, h) in [(1920u32, 1080u32), (2560, 1440)] {
        let mut pixels = vec![0u8; (w * h * 4) as usize];
        let mut plain = Vec::new();
        let mut lit = Vec::new();
        let mut compute = Vec::new();
        for i in 0..16 {
            for flag in [0, graph::BLOOM] {
                let result = unsafe {
                    forge_render_frame(
                        w,
                        h,
                        scene.as_ptr(),
                        scene.len() as u32,
                        Mat4::IDENTITY.to_cols_array().as_ptr(),
                        pixels.as_mut_ptr(),
                        null_mut(),
                        null_mut(),
                        [1.; 8].as_ptr(),
                        flag,
                        null(),
                        0,
                    )
                };
                assert_eq!(result, 0);
                let sample = ((h / 2 * w + 3 * w / 5 + 10) * 4 + 2) as usize;
                assert_eq!(pixels[sample] > 28, flag != 0);
                if i < 5 {
                    continue;
                }
                if flag == 0 {
                    plain.push(forge_gpu_ms());
                } else {
                    lit.push(forge_gpu_ms());
                    let times = [3, 4, 5].map(|index| forge_gpu_pass_ms(index));
                    compute.push(if times[0] < 0. {
                        -1.
                    } else {
                        times.iter().sum()
                    });
                }
            }
        }
        println!(
            "{w}x{h} {:?} median ms: off {:.4}, on {:.4}, compute {:.4}",
            unsafe { CStr::from_ptr(forge_renderer_info()) },
            median(plain),
            median(lit),
            median(compute)
        );
    }
}
