//! Frame dependencies. Stable C timer IDs are independent of execution order.
pub const VIEW: u32 = 7;
pub const RAY_HARD: u32 = 1 << 3;
pub const RAY_SOFT: u32 = 1 << 4;
pub const RAYS: u32 = RAY_HARD | RAY_SOFT;
pub const NO_DIRECTIONAL_SHADOWS: u32 = 1 << 5;
pub const GPU_CULLING: u32 = 1 << 6;
pub const UNSMOOTHED: u32 = 1 << 7;
pub const FLAT: u32 = 1 << 8;
pub const BLOOM: u32 = 1 << 9;
pub const SHADOW_FLAGS: u32 = 1 << 10;
pub const INVERSE_SQUARE: u32 = 1 << 13;
pub const REVERSED_Z: u32 = 1 << 14;
pub const DEFERRED: u32 = 1 << 15;
pub const GRADE_MODE: u32 = 0xff << 16;
pub const LIGHT_RADIUS: u32 = 0xff << 24;
pub const RAY_POINTS: u32 = 1 << 11;
pub const PASS_COUNT: usize = 11;
pub type Profile = [f64; PASS_COUNT + 1];
pub const NO_TIMES: Profile = [-1.; PASS_COUNT + 1];

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
#[repr(usize)]
pub enum Stage {
    Shadow = 0,
    Geometry = 1,
    Composite = 2,
    Extract = 3,
    Horizontal = 4,
    Vertical = 5,
    Focus = 6,
    Lighting = 7,
    Cull = 8,
    ParticleUpdate = 9,
    ParticleDraw = 10,
}

use Stage::*;

pub struct FrameGraph {
    order: [Stage; PASS_COUNT],
    len: usize,
    pub flat: bool,
    pub bloom: bool,
    pub deferred: bool,
    cull: bool,
    shadows: bool,
    pub particles: bool,
}

impl FrameGraph {
    #[cfg(test)]
    fn compile(flags: u32) -> Self {
        Self::with_effects(flags, false, false)
    }

    pub fn with_effects(flags: u32, requested: bool, focused: bool) -> Self {
        let mut graph = Self {
            order: [Composite; PASS_COUNT],
            len: 0,
            cull: flags & (GPU_CULLING | FLAT) == GPU_CULLING,
            particles: requested && flags & (FLAT | VIEW) == 0,
            flat: flags & FLAT != 0,
            shadows: flags & (NO_DIRECTIONAL_SHADOWS | FLAT) == 0,
            bloom: flags & BLOOM != 0 && flags & VIEW == 0,
            deferred: flags & (DEFERRED | FLAT) == DEFERRED,
        };
        graph.visit(if focused && flags & VIEW == 0 {
            Focus
        } else {
            Composite
        });
        graph
    }

    /// The final output pulls in only the passes that produce its inputs.
    /// Geometry is shared by the composite and bright-pass paths.
    fn inputs(&self, stage: Stage) -> &'static [Stage] {
        match stage {
            Cull => &[],
            Shadow if self.cull => &[Cull],
            Shadow => &[],
            Geometry if self.cull && (self.deferred || !self.shadows) => &[Cull],
            Geometry if !self.shadows || self.deferred => &[],
            Geometry => &[Shadow],
            Lighting if self.shadows => &[Shadow, Geometry],
            Lighting => &[Geometry],
            ParticleUpdate => &[],
            ParticleDraw if self.deferred => &[Lighting, ParticleUpdate],
            ParticleDraw => &[Geometry, ParticleUpdate],
            Extract if self.particles => &[ParticleDraw],
            Extract if self.deferred => &[Lighting],
            Extract => &[Geometry],
            Horizontal => &[Extract],
            Vertical => &[Horizontal],
            Composite if self.particles && self.bloom => &[ParticleDraw, Vertical],
            Composite if self.particles => &[ParticleDraw],
            Composite if self.bloom && self.deferred => &[Lighting, Vertical],
            Composite if self.bloom => &[Geometry, Vertical],
            Composite if self.deferred => &[Lighting],
            Composite => &[Geometry],
            Focus => &[Composite],
        }
    }

    fn visit(&mut self, stage: Stage) {
        if self.stages().contains(&stage) {
            return;
        }
        for &input in self.inputs(stage) {
            self.visit(input);
        }
        self.order[self.len] = stage;
        self.len += 1;
    }

    pub fn stages(&self) -> &[Stage] {
        &self.order[..self.len]
    }

    pub fn query_bytes(&self) -> u64 {
        (self.len * 16) as u64
    }

    /// Query pairs are recorded contiguously, so skipped stages never read stale ticks.
    pub fn profile(&self, timestamps: &[u8], period_ns: f32) -> Profile {
        let ticks =
            |i: usize| u64::from_ne_bytes(timestamps[i * 8..(i + 1) * 8].try_into().unwrap());
        let elapsed =
            |start, end| ticks(end).saturating_sub(ticks(start)) as f64 * period_ns as f64 / 1e6;
        let mut result = NO_TIMES;
        result[0] = elapsed(0, self.len * 2 - 1);
        for (i, &stage) in self.stages().iter().enumerate() {
            result[stage as usize + 1] = elapsed(i * 2, i * 2 + 1);
        }
        result
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn schedules_only_dependencies_and_maps_queries_to_abi() {
        let graph = FrameGraph::compile(BLOOM);
        assert_eq!(
            graph.stages(),
            FrameGraph::compile(BLOOM | UNSMOOTHED).stages()
        );
        assert_eq!(
            graph.stages(),
            &[Shadow, Geometry, Extract, Horizontal, Vertical, Composite]
        );
        let flat = FrameGraph::compile(BLOOM | FLAT);
        assert_eq!(
            flat.stages(),
            &[Geometry, Extract, Horizontal, Vertical, Composite]
        );
        let diagnostic = FrameGraph::compile(BLOOM | FLAT | 4);
        assert_eq!(diagnostic.stages(), &[Geometry, Composite]);
        assert_eq!(
            FrameGraph::compile(0).stages(),
            &[Shadow, Geometry, Composite]
        );
        assert_eq!(
            FrameGraph::with_effects(BLOOM, false, true).stages(),
            &[
                Shadow, Geometry, Extract, Horizontal, Vertical, Composite, Focus
            ]
        );
        assert_eq!(
            FrameGraph::with_effects(1, false, true).stages(),
            &[Shadow, Geometry, Composite]
        );
        let pairs = [0u64, 1, 10, 12, 20, 23, 30, 34, 40, 45];
        assert_eq!(
            flat.profile(bytemuck::cast_slice(&pairs), 1e6),
            [45., -1., 1., 5., 2., 3., 4., -1., -1., -1., -1., -1.]
        );
    }

    #[test]
    fn cull_precedes_both_consumers_and_preserves_timer_ids() {
        let graph = FrameGraph::with_effects(GPU_CULLING | DEFERRED | BLOOM, false, true);
        assert_eq!(
            graph.stages(),
            &[
                Cull, Shadow, Geometry, Lighting, Extract, Horizontal, Vertical, Composite, Focus
            ]
        );
        assert_eq!(graph.query_bytes(), 144);
        assert_eq!(
            FrameGraph::compile(GPU_CULLING | FLAT).stages(),
            &[Geometry, Composite]
        );
        let forward = FrameGraph::compile(GPU_CULLING);
        let pairs = [0u64, 9, 10, 11, 12, 14, 15, 18];
        assert_eq!(
            forward.profile(bytemuck::cast_slice(&pairs), 1e6),
            [18., 1., 2., 3., -1., -1., -1., -1., -1., 9., -1., -1.]
        );
    }

    #[test]
    fn particles_load_opaque_light_and_feed_bloom_only_in_3d_color() {
        let graph = FrameGraph::with_effects(GPU_CULLING | DEFERRED | BLOOM, true, true);
        assert_eq!(
            graph.stages(),
            &[
                Cull,
                Shadow,
                Geometry,
                Lighting,
                ParticleUpdate,
                ParticleDraw,
                Extract,
                Horizontal,
                Vertical,
                Composite,
                Focus
            ]
        );
        assert_eq!(graph.query_bytes(), 176);
        let forward = FrameGraph::with_effects(0, true, false);
        assert_eq!(
            forward.stages(),
            &[Shadow, Geometry, ParticleUpdate, ParticleDraw, Composite]
        );
        for flags in [FLAT, 1, 2, 3, 4] {
            assert_eq!(
                FrameGraph::with_effects(flags, true, false).stages(),
                FrameGraph::compile(flags).stages()
            );
        }
    }

    #[test]
    fn disabling_directional_shadows_keeps_camera_culling_and_effects() {
        for mode in [0, DEFERRED] {
            for cull in [0, GPU_CULLING] {
                let flags = mode | cull | BLOOM;
                let lit = FrameGraph::with_effects(flags, true, true);
                let unshadowed =
                    FrameGraph::with_effects(flags | NO_DIRECTIONAL_SHADOWS, true, true);
                let expected: Vec<_> = lit
                    .stages()
                    .iter()
                    .copied()
                    .filter(|s| *s != Shadow)
                    .collect();
                assert_eq!(unshadowed.stages(), expected);
            }
        }
    }

    #[test]
    fn deferred_lighting_precedes_effects_and_has_its_own_timer() {
        let all = FrameGraph::with_effects(DEFERRED | BLOOM | REVERSED_Z, false, true);
        assert_eq!(
            all.stages(),
            &[
                Shadow, Geometry, Lighting, Extract, Horizontal, Vertical, Composite, Focus
            ]
        );
        assert_eq!(all.query_bytes(), 128);
        let diagnostic = FrameGraph::with_effects(DEFERRED | BLOOM | 4, false, true);
        assert_eq!(
            diagnostic.stages(),
            &[Shadow, Geometry, Lighting, Composite]
        );
        let pairs = [0u64, 1, 10, 12, 20, 23, 30, 34];
        assert_eq!(
            diagnostic.profile(bytemuck::cast_slice(&pairs), 1e6),
            [34., 1., 2., 4., -1., -1., -1., -1., 3., -1., -1., -1.]
        );
    }
}
