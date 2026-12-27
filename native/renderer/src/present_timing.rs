//! A single opt-in readback of timestamp pairs, never of the render targets.
use super::window::call;
use super::*;

#[derive(Default)]
pub(super) struct Recorder {
    // Absent for a retained world. Its previous queries must not be reported.
    pub graph: Option<FrameGraph>,
    ticket: u64,
    pending: Option<Sample>,
}

struct Sample {
    layout: ScreenLayout,
    graph: Option<FrameGraph>,
    ticket: u64,
    data: Buffer,
    completion: mpsc::Receiver<Result<(), BufferAsyncError>>,
}

impl Recorder {
    pub fn begin_scene(&mut self) {
        self.graph = None;
        self.ticket = 0;
    }

    fn pass_count(&self) -> u32 {
        self.graph.as_ref().map_or(0, |g| g.stages().len() as u32)
    }

    pub fn writes<'a>(
        &self,
        timing: Option<&'a Timing>,
        offset: u32,
    ) -> Option<RenderPassTimestampWrites<'a>> {
        if self.ticket == 0 {
            return None;
        }
        let index = 2 * self.pass_count() + offset;
        Some(RenderPassTimestampWrites {
            query_set: &timing?.query,
            beginning_of_pass_write_index: Some(index),
            end_of_pass_write_index: Some(index + 1),
        })
    }

    pub fn resolve(
        &self,
        device: &Device,
        timing: Option<&Timing>,
        encoder: &mut CommandEncoder,
        layout: ScreenLayout,
    ) -> Option<Buffer> {
        if self.ticket == 0 {
            return None;
        }
        let t = timing?;
        let count = 2 * self.pass_count() + layout.count();
        let size = u64::from(count) * 8;
        let data = buffer(
            device,
            "Direct GPU timings",
            size,
            BufferUsages::COPY_DST | BufferUsages::MAP_READ,
        );
        encoder.resolve_query_set(&t.query, 0..count, &t.resolve, 0);
        encoder.copy_buffer_to_buffer(&t.resolve, 0, &data, 0, size);
        Some(data)
    }

    pub fn map(&mut self, data: Buffer, layout: ScreenLayout) {
        let (tx, completion) = mpsc::channel();
        data.slice(..).map_async(MapMode::Read, move |r| {
            let _ = tx.send(r);
        });
        self.pending = Some(Sample {
            layout,
            graph: self.graph.take(),
            ticket: std::mem::take(&mut self.ticket),
            data,
            completion,
        });
    }
}

// The first two ticks in each interval always measure the cost up to
// and including HUD. Encoder timestamps optionally split the first
// interval and measure postprocessing for both views of a pair.
pub(super) const QUERY_CAPACITY: u32 = 2 * PASS_COUNT as u32 + 8;

#[derive(Clone, Copy, Default)]
pub(super) struct ScreenLayout {
    pub detailed: bool,
    pub planes: bool,
    pub paired: bool,
}

impl ScreenLayout {
    pub fn first(self) -> u32 {
        if self.detailed {
            4 + u32::from(self.planes)
        } else {
            2
        }
    }
    fn count(self) -> u32 {
        self.first()
            + if self.paired {
                2 + u32::from(self.detailed)
            } else {
                0
            }
    }

    fn durations(self, bytes: &[u8], period: f32) -> (f64, [f64; 4]) {
        debug_assert_eq!(bytes.len(), self.count() as usize * 8);
        let tick = |i: usize| u64::from_ne_bytes(bytes[i * 8..i * 8 + 8].try_into().unwrap());
        let delta = |a, b| tick(b).saturating_sub(tick(a)) as f64 * period as f64 / 1e6;
        let next = self.first() as usize;
        let second = if self.paired {
            delta(next, next + 1)
        } else {
            0.
        };
        let screen = delta(0, 1) + second;
        if !self.detailed {
            return (screen, [-1.; 4]);
        }
        let planes = if self.planes { delta(0, 4) } else { 0. };
        let resolve = delta(if self.planes { 4 } else { 0 }, 2);
        let composite = delta(2, 1) + second;
        let post = delta(1, 3)
            + if self.paired {
                delta(next + 1, next + 2)
            } else {
                0.
            };
        (screen, [planes, resolve, composite, post])
    }
}

#[test]
fn paired_timing_excludes_the_swap_gap() {
    let ticks = [1_000u64, 3_000, 30_003_000, 30_004_000];
    let bytes = bytemuck::cast_slice(&ticks);
    let mut layout = ScreenLayout::default();
    assert_eq!(layout.durations(&bytes[..16], 500.), (1., [-1.; 4]));
    layout.paired = true;
    assert_eq!(layout.durations(bytes, 500.), (1.5, [-1.; 4]));
    // Plane, reconstruction, two HUD passes, two filters. Neither filter
    // nor the gap before the second swap contributes to legacy Screen.
    let ticks = [0u64, 6000, 3000, 6400, 1000, 90000, 91000, 91100];
    let bytes = bytemuck::cast_slice(&ticks);
    layout.detailed = true;
    layout.planes = true;
    assert_eq!(layout.durations(bytes, 1000.), (7., [1., 2., 4., 0.5]));
    layout.paired = false;
    layout.planes = false;
    assert_eq!(
        layout.durations(&bytes[..32], 1000.),
        (6., [0., 3., 3., 0.4])
    );
}

/// # Safety
/// Caller provides a writable accepted flag. The ticket identifies this submission.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_request_timing(ticket: u64, accepted: *mut u32) -> i32 {
    call(|g| {
        if ticket == 0 || accepted.is_null() || !g.submitted {
            return Err("Request timing after Submit with a nonzero ticket".into());
        }
        let r = &mut g.present_timing;
        let available = g.timing.is_some() && r.ticket == 0 && r.pending.is_none();
        if available {
            r.ticket = ticket;
        }
        unsafe {
            *accepted = u32::from(available);
        }
        Ok(())
    })
}

/// # Safety
/// Caller provides a writable ticket and ten doubles. A zero ticket means no result.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_poll_timing(ticket: *mut u64, times: *mut f64) -> i32 {
    unsafe { forge_renderer_poll_timing_v2(ticket, times, std::ptr::null_mut()) }
}

/// # Safety
/// Same output layout as the original call. Optional cull_ms points to a separate double.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_poll_timing_v2(
    ticket: *mut u64,
    times: *mut f64,
    cull_ms: *mut f64,
) -> i32 {
    unsafe { forge_renderer_poll_timing_v3(ticket, times, cull_ms, std::ptr::null_mut()) }
}

/// # Safety
/// Same outputs as v2. Optional particle_ms points to two more disjoint doubles.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_poll_timing_v3(
    ticket: *mut u64,
    times: *mut f64,
    cull_ms: *mut f64,
    particle_ms: *mut f64,
) -> i32 {
    unsafe {
        forge_renderer_poll_timing_v4(ticket, times, cull_ms, particle_ms, std::ptr::null_mut())
    }
}

/// # Safety
/// Same outputs as v3. Optional screen_ms points to four more disjoint doubles.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn forge_renderer_poll_timing_v4(
    ticket: *mut u64,
    times: *mut f64,
    cull_ms: *mut f64,
    particle_ms: *mut f64,
    screen_ms: *mut f64,
) -> i32 {
    call(|g| {
        if ticket.is_null() || times.is_null() {
            return Err("Missing GPU timing output".into());
        }
        unsafe {
            *ticket = 0;
        }
        let pending = &mut g.present_timing.pending;
        let Some(sample) = pending.as_ref() else {
            return Ok(());
        };
        let _ = g.device.poll(Maintain::Poll);
        match sample.completion.try_recv() {
            Err(mpsc::TryRecvError::Empty) => return Ok(()),
            Ok(Ok(())) => (),
            _ => {
                *pending = None;
                return Err("GPU timing mapping failed".into());
            }
        }
        let sample = pending.take().unwrap();
        let period = g.queue.get_timestamp_period();
        let bytes = sample.data.slice(..).get_mapped_range();
        let graph = sample.graph.as_ref();
        let world = graph.map_or(NO_TIMES, |graph| graph.profile(&bytes, period));
        let offset = graph.map_or(0, |graph| graph.stages().len() * 16);
        unsafe {
            // The original C ABI reserves slot 9 for screen time.
            std::ptr::copy_nonoverlapping(world.as_ptr(), times, 9);
            if !cull_ms.is_null() {
                *cull_ms = world[1 + Stage::Cull as usize];
            }
            if !particle_ms.is_null() {
                *particle_ms = world[1 + Stage::ParticleUpdate as usize];
                *particle_ms.add(1) = world[1 + Stage::ParticleDraw as usize];
            }
            let (total, detail) = sample.layout.durations(&bytes[offset..], period);
            *times.add(9) = total;
            if !screen_ms.is_null() {
                std::ptr::copy_nonoverlapping(detail.as_ptr(), screen_ms, 4);
            }
            *ticket = sample.ticket;
        }
        drop(bytes);
        sample.data.unmap();
        Ok(())
    })
}
