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
