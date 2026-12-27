//! Index the immutable prefix separately from the draw list and the pose palette.
//! A pose may change its matrix, tint or object ID without changing which
//! triangles participate in queries. A range edit may touch only moving actors.
use super::{Input, STRIDE, Staging, TRIANGLE, palette, vertex_id};
use std::ops::Range;

// All offsets below are in triangles. The leading vertex determines the mask
// even on a triangle whose three vertices use different palette entries.
#[derive(Clone, Copy, PartialEq, Eq)]
enum Source {
    Fixed,
    Moving,
    Slot(u16),
}

struct Run {
    span: Range<u32>,
    source: Source,
}

#[derive(Default)]
pub(super) struct Selection {
    revision: u64,
    bytes: usize,
    flags: bool,
    mirrors: bool,
    palette: Vec<bool>,
    runs: Vec<Run>,
    ranges: Vec<[u32; 2]>,
    fixed: Vec<Range<u32>>,
    moving: Vec<Range<u32>>,
    scratch: Vec<Range<u32>>,
}

fn merge(list: &mut Vec<Range<u32>>, span: Range<u32>) {
    if let Some(tail) = list.last_mut().filter(|r| r.end == span.start) {
        tail.end = span.end;
    } else {
        list.push(span);
    }
}

impl Selection {
    fn extend(&mut self, vertices: &[u8]) {
        let count = self.palette.len();
        for (i, tri) in vertices[self.bytes..]
            .as_chunks::<TRIANGLE>()
            .0
            .iter()
            .enumerate()
        {
            let at = (self.bytes / TRIANGLE + i) as u32;
            let source = if let Some(slot) = palette(tri, count) {
                // MAX_TRANSFORMS is 65536. A slot may be reassigned to a new
                // object without replacing the mesh, so keep even excluded slots.
                Source::Slot(slot as u16)
            } else if self.flags && super::bin(vertex_id(tri), self.mirrors).is_none() {
                continue;
            } else if count > 0
                && (palette(&tri[STRIDE..], count).is_some()
                    || palette(&tri[2 * STRIDE..], count).is_some())
            {
                Source::Moving
            } else {
                Source::Fixed
            };
            if let Some(last) = self
                .runs
                .last_mut()
                .filter(|r| r.span.end == at && r.source == source)
            {
                last.span.end += 1;
            } else {
                self.runs.push(Run {
                    span: at..at + 1,
                    source,
                });
            }
        }
        self.bytes = vertices.len();
    }

    fn select(&mut self, span: Range<u32>) {
        if span.is_empty() {
            return;
        }
        let first = self.runs.partition_point(|r| r.span.end <= span.start);
        for run in &self.runs[first..] {
            if run.span.start >= span.end {
                break;
            }
            let target = match run.source {
                Source::Fixed => &mut self.scratch,
                Source::Slot(i) if !self.palette[i as usize] => continue,
                _ => &mut self.moving,
            };
            merge(
                target,
                run.span.start.max(span.start)..run.span.end.min(span.end),
            );
        }
    }

    // True only when the static acceleration structures or their hit data
    // must change. Never reuse vertex data across a mutable (zero) revision.
    pub(super) fn update(&mut self, input: &Input<'_>, flags: bool, mirrors: bool) -> bool {
        let reset = self.revision != input.revision
            || self.flags != flags
            || self.mirrors != mirrors
            || self.bytes > input.fixed.len()
            || (input.revision == 0 && !input.fixed.is_empty());
        let count = input.transforms.len() / 80;
        let reindex = reset || count != self.palette.len();
        if reindex {
            self.runs.clear();
            self.bytes = 0;
            self.revision = input.revision;
            self.flags = flags;
            self.mirrors = mirrors;
            self.palette.resize(count, true);
            if !flags {
                self.palette.fill(true);
            }
        }
        let mut changed = reindex || self.bytes != input.fixed.len() || self.ranges != input.ranges;
        if flags {
            for (active, pose) in self
                .palette
                .iter_mut()
                .zip(input.transforms.as_chunks::<80>().0)
            {
                let id = bytemuck::pod_read_unaligned(&pose[76..]);
                let include = super::bin(id, mirrors).is_some();
                changed |= *active != include;
                *active = include;
            }
        }
        if !changed {
            return false;
        }
        self.extend(input.fixed);
        self.ranges.clear();
        self.ranges.extend_from_slice(input.ranges);
        self.scratch.clear();
        self.moving.clear();
        if input.ranges.is_empty() {
            self.select(0..(input.fixed.len() / TRIANGLE) as u32);
        } else {
            // Preserve ordering and duplicate submissions, including after
            // merging two adjacent selected slices of the same mesh.
            for &[start, len] in input.ranges {
                self.select(start / 3..(start + len) / 3);
            }
        }
        let rebuild = reset || self.scratch != self.fixed;
        std::mem::swap(&mut self.fixed, &mut self.scratch);
        rebuild
    }

    pub(super) fn stage(&self, out: &mut Staging, input: &Input<'_>, moving: bool) {
        let (ranges, transforms) = if moving {
            (&self.moving, input.transforms)
        } else {
            (&self.fixed, &[][..])
        };
        for r in ranges {
            let slice = &input.fixed[r.start as usize * TRIANGLE..r.end as usize * TRIANGLE];
            for (i, tri) in slice.as_chunks::<TRIANGLE>().0.iter().enumerate() {
                out.append(tri, transforms, (r.start + i as u32) * 3);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    const POSE: u32 = 0x20000000;
    const NO_SHADOW: u32 = 0x40000000;
    const ONLY: u32 = 0x80000000;

    fn mesh(ids: &[[u32; 3]]) -> Vec<u8> {
        let mut bytes = vec![0; ids.len() * TRIANGLE];
        for (i, (v, id)) in bytes
            .as_chunks_mut::<STRIDE>()
            .0
            .iter_mut()
            .zip(ids.iter().flatten())
            .enumerate()
        {
            v[..4].copy_from_slice(&(i as f32).to_ne_bytes());
            v[36..].copy_from_slice(&id.to_ne_bytes());
        }
        bytes
    }

    fn pose(id: u32, x: f32) -> [u8; 80] {
        let mut bytes = [0; 80];
        let matrix = glam::Mat4::from_translation(glam::Vec3::X * x).to_cols_array();
        bytes[..64].copy_from_slice(bytemuck::bytes_of(&matrix));
        bytes[76..].copy_from_slice(&id.to_ne_bytes());
        bytes
    }

    #[test]
    fn changing_actors_does_not_rebuild_static_casters() {
        let mut cache = Selection::default();
        let geometry = mesh(&[[9; 3], [POSE; 3], [NO_SHADOW; 3], [POSE + 1; 3], [8; 3]]);
        let hidden = [pose(NO_SHADOW | 15, 0.), pose(ONLY | 2, 1.)];
        let mut data = Input {
            fixed: &geometry[..3 * TRIANGLE],
            ranges: &[],
            streamed: &[],
            revision: 1,
            transforms: bytemuck::cast_slice(&hidden),
        };
        assert!(cache.update(&data, true, false));
        assert!(cache.moving.is_empty());
        // Append one actor and a static surface outside the selected ranges.
        data.fixed = &geometry;
        data.ranges = &[[0, 3], [9, 3], [3, 6]];
        assert!(!cache.update(&data, true, false));
        assert_eq!(cache.moving.as_slice(), std::slice::from_ref(&(3..4)));
        let visible = [pose(8, 3.), pose(NO_SHADOW | 2, 2.)];
        data.transforms = bytemuck::cast_slice(&visible);
        assert!(!cache.update(&data, true, false));
        assert_eq!(cache.moving.as_slice(), std::slice::from_ref(&(1..2)));
        data.ranges = &[[0, 3], [12, 3]];
        assert!(cache.update(&data, true, false));
        assert!(cache.moving.is_empty());
        assert!(!cache.update(&data, true, false));
        data.revision = 2;
        assert!(cache.update(&data, true, false));
        data.revision = 0;
        assert!(cache.update(&data, true, false));
        assert!(cache.update(&data, true, false));
    }

    #[test]
    fn selected_positions_and_hit_attributes_match_triangle_walk() {
        let geometry = mesh(&[
            [7; 3],
            [ONLY | 2; 3],
            [NO_SHADOW | 1; 3],
            [POSE + 1; 3],
            [4, POSE, 4],
            [POSE, 3, POSE + 1],
            [POSE; 3],
            [POSE; 3],
            [7, 4, POSE + 1],
            [8; 3],
        ]);
        let mut cache = Selection::default();
        let mut actual = [Staging::default(), Staging::default()];
        for frame in 0..192 {
            let poses = [
                pose((frame % 4) << 30, frame as f32),
                pose(1, -(frame as f32)),
            ];
            let data = Input {
                fixed: &geometry,
                ranges: match frame % 4 {
                    0 => &[],
                    1 => &[[0, 18], [18, 12]],
                    2 => &[[21, 9], [6, 18], [0, 0], [12, 6]],
                    _ => &[[0, 0]],
                },
                streamed: &[],
                revision: 1,
                transforms: bytemuck::cast_slice(&poses[..(frame / 5 % 3) as usize]),
            };
            let flags = frame / 23 % 2 == 0;
            let mirrors = frame / 11 % 2 == 0;
            let rebuild = cache.update(&data, flags, mirrors);
            let mut reference = [Staging::default(), Staging::default()];
            for (i, stage) in actual.iter_mut().enumerate() {
                if i == 1 || rebuild {
                    stage.clear(flags, mirrors);
                    cache.stage(stage, &data, i == 1);
                }
                reference[i].clear(flags, mirrors);
            }
            let ranges = if data.ranges.is_empty() {
                &[[0, 30]][..]
            } else {
                data.ranges
            };
            for &[first, len] in ranges {
                for j in (first..first + len).step_by(3) {
                    let tri = &geometry[j as usize * STRIDE..][..TRIANGLE];
                    let moving = tri
                        .as_chunks::<STRIDE>()
                        .0
                        .iter()
                        .any(|v| palette(v, data.transforms.len() / 80).is_some());
                    reference[moving as usize].append(tri, data.transforms, j);
                }
            }
            for (a, b) in actual.iter().zip(&reference) {
                for (left, right) in a.bins.iter().zip(&b.bins) {
                    assert_eq!(left.points, right.points, "frame {frame}");
                    assert_eq!(left.sources, right.sources, "frame {frame}");
                }
            }
        }
    }
}
