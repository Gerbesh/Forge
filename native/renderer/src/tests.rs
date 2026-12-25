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
