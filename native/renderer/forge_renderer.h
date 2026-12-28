#ifndef FORGE_RENDERER_H
#define FORGE_RENDERER_H
#include <stdint.h>
#include <string.h>
#ifdef __cplusplus
extern "C" {
#endif

typedef struct ForgeVertex {
    float position[3]; /* world-space, Y up */
    float normal[3];
    float color[3]; /* sRGB [0,1], a component >1.001 selects unlit */
    uint32_t id; /* flat per triangle, 0 reserved for background */
} ForgeVertex;

/* Optional synchronous preparation on a startup worker. Only installs a
   new device, grade and compositor if the renderer has not been used yet.
   No window, frame, history or readback. Supply the same UTF-8 shader bodies
   as for render and present, or NULL and length zero. On success *created
   is 1 for the initializer, 0 if another call already owns the renderer.
   Join the startup worker before shutdown. */
int32_t forge_renderer_prepare(const uint8_t *grade, uint32_t grade_len,
        const uint8_t *pixel, uint32_t pixel_len, uint32_t *created);

/* Render a self-contained interface layer after preparation or a world render.
   No world, window, shader hooks, temporal history or exposure are used.
   Input is an ordered array of 20 floats per item. Rectangles are x,y,w,h
   in physical pixels. Clip is left,top,right,bottom. Color is straight sRGB
   RGBA in [0,1]. Style is kind,radius,stroke,0. Kind 0 is a rounded rectangle
   (stroke zero fills it), 1 samples an R8 mask rect in detail, 2 draws a
   round-capped line between the two pixel coordinates in detail. Rect must
   bound the stroke. Supply a 1x1 mask for vector-only layers.
   Output is width*height*4 tightly packed premultiplied BGRA bytes. Dimensions
   1..4096, count 1..65536. Input and output buffers must be distinct and live
   for the duration of this synchronous call. */
typedef struct ForgeUiItem {
    float rect[4], clip[4], color[4], detail[4], style[4];
} ForgeUiItem;
int32_t forge_render_ui(uint32_t width, uint32_t height, const ForgeUiItem *items,
        uint32_t count, const uint8_t *mask, uint32_t mask_width,
        uint32_t mask_height, uint8_t *bgra);

/* Optional device-lifetime pipelines, independent of resolution.
   Choose one motion variant per shading and depth convention used.
   Temporal requires motion at draw time. Deferred motion also needs the
   ordinary deferred lighting pass. Unselected passes compile on first use. */
#define FORGE_WARM_FORWARD_MOTION          1u
#define FORGE_WARM_FORWARD_MOTION_REVERSED 2u
#define FORGE_WARM_DEFERRED_MOTION         4u
#define FORGE_WARM_DEFERRED_MOTION_REVERSED 8u
#define FORGE_WARM_TEMPORAL               16u
#define FORGE_WARM_SPATIAL                32u
#define FORGE_WARM_DEFERRED               64u
#define FORGE_WARM_CULLING               128u /* skipped on unsupported adapters */
#define FORGE_WARM_PARTICLES             256u
#define FORGE_WARM_RAY_SHADOWS           512u /* includes deferred, skipped if unsupported */
#define FORGE_WARM_RAY_REFLECTIONS      1024u /* includes shadow queries and deferred */
#define FORGE_WARM_MATERIAL_MIPMAPS     2048u
int32_t forge_renderer_prepare_pipelines(const uint8_t *grade, uint32_t grade_len,
        const uint8_t *pixel, uint32_t pixel_len, uint32_t mask, uint32_t *created);
/* Same cold-start contract, with an optional post-HUD filter body (UTF-8,
   max 32768 bytes). Input/output images are allocated only on first filtered use. */
int32_t forge_renderer_prepare_with_filter(const uint8_t *grade, uint32_t grade_len,
        const uint8_t *pixel, uint32_t pixel_len, const uint8_t *filter, uint32_t filter_len,
        uint32_t mask, uint32_t *created);
/* Includes pipelines compiled on first use. Blocks under the renderer lock.
   Do not call from a native pass. Returns zero after shutdown. */
uint32_t forge_renderer_cached_pipelines(void);
/* Upload one RGBA8 layer of the prepared device's grade_layers array.
 * A different edge or layer count replaces all layers. Upload between frames.
 * Power-of-two edge <= 1024, 1..256 layers, <= 64 MiB total at level zero. */
int32_t forge_renderer_set_material_layer(uint32_t edge, uint32_t count, uint32_t index,
                                         const uint8_t *rgba, uint32_t length);
/* Nonblocking sample of cold initialization, including the first lazy draw.
   Phases may repeat or be missed. This is diagnostic, not a readiness signal. */
enum ForgePreparationStage {
    FORGE_PREPARE_IDLE, FORGE_PREPARE_DEVICE, FORGE_PREPARE_WORLD,
    FORGE_PREPARE_GRADE, FORGE_PREPARE_COMPOSITOR, FORGE_PREPARE_MOTION,
    FORGE_PREPARE_TEMPORAL, FORGE_PREPARE_SPATIAL, FORGE_PREPARE_DEFERRED,
    FORGE_PREPARE_CULLING, FORGE_PREPARE_PARTICLES, FORGE_PREPARE_RAY_SHADOWS
};
uint32_t forge_renderer_preparation_stage(void);

/* Returns zero on success. The caller owns all buffers. Vertices are an
   unindexed triangle list. view_projection is a column-major matrix acting
   on column vectors (equivalent to raw System.Numerics row-vector layout).
   Each output requires width * height * 4 bytes, top-left origin, no padding.
   ids and depth may independently be NULL. Depth range is 0..1. */
int32_t forge_render(uint32_t width, uint32_t height,
                     const ForgeVertex *vertices, uint32_t vertex_count,
                     const float *view_projection, uint8_t *bgra,
                     uint32_t *ids, float *depth);

/* Same buffers as forge_render. lighting must point to 8 finite linear
   multipliers in [0,16]: sun R/G/B, intensity, ambient R/G/B, exposure.
   Eight ones reproduce forge_render. Only lit surfaces are affected.
   An invalid lighting value returns nonzero before writing any output. */
int32_t forge_render_lit(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting);

#define FORGE_GPU_CULLING (1u << 6)
#define FORGE_NO_DIRECTIONAL_SHADOWS (1u << 5)
#define FORGE_RAY_HARD (1u << 3)
#define FORGE_RAY_SOFT (1u << 4)
#define FORGE_RAY_POINTS (1u << 11)
#define FORGE_STATUS_REFLECTIONS (1u << 1)
#define FORGE_STATUS_RAY_AMBIENT (1u << 2)
#define FORGE_STATUS_RAY_INDIRECT (1u << 5)
#define FORGE_SUPPORTS_RAY_GUIDES (1u << 6)
/* Prepared device status. Bit 0 means inline ray support. Bit 6 means the
   device can render the additional reflection guides, independent of SDK
   availability. Bits 1..5 and 11 describe the last successful draw. */
uint32_t forge_renderer_ray_status(void);
/* Bits 0-2: 0 color, 1 normals, 2 depth, 3 AO, 4 lighting.
   Bits 3 and 4: optional hard or soft directional ray shadows, 3D only.
   Mutually exclusive. Automatically uses deferred lighting when active.
   Unsupported devices keep raster shadows. Bit 5 takes precedence.
   Bit 5: skip the 3D directional shadow map and light all receivers.
   Does not change vertex IDs, picking or the shadow-only flag.
   Bit 6: opt in to GPU camera and light culling for a nonzero static
   revision. Falls back to direct draws on unsupported adapters.
   Bit 7: skip spatial edge smoothing, e.g. before temporal reconstruction.
   Bit 8: flat XY pass.
   Bit 9: quarter-resolution bloom (color only).
   Bit 10: opt-in 3D shadow flags in the high bits of ForgeVertex.id.
   0x80000000 hides a caster from color, depth and picking. 0x40000000
   omits it from the shadow map. All three vertices must agree. Picking
   returns the low 30 bits in this mode, the complete ID otherwise.
   Bit 11: trace finite segments to contributing point lights. Independent
   of directional shadows. 3D only. Ignored on unsupported devices.
   Bit 14: 3D reverse Z. Pass a camera matrix mapping near to 1 and far to 0.
   The returned depth uses the same convention. Shadow depth is unaffected.
   Bit 15: deferred 3D lighting. Invalid with the flat XY pass.
   Bits 16..23: per-frame mode available in grade as scene.options.y (u32).
   Bits 24..31: near-field softening radius for inverse-square lights in
   1/64 world units. Zero retains the original attenuation curve.
   grade is an optional UTF-8 WGSL body. A single NUL separates it from an
   optional reflection coverage WGSL body. Both are limited to 16384 bytes
   each. No terminator needed. The same encoding applies to preparation. */
int32_t forge_render_frame(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len);
/* Same as forge_render_frame with optional GPU world normalization. Pass four
   floats [origin.x,origin.y,origin.z,scale] or NULL for identity. The vertex
   shader computes (position - origin) * scale before applying view_projection.
   The grade body may access scene.origin_scale to recover world coordinates. */
int32_t forge_render_world(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale);
/* Optional sun direction (three floats pointing towards the sun) and at most
   128 lamps, each [position.xyz, range, linear_r, linear_g, linear_b, energy].
   Position and range are given in the original world units. When flag 2048
   is set, a negative range skips the shadow ray for this light only. The
   absolute value is its radius. Zero range is always invalid. */
int32_t forge_render_lights(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count);
/* Same as forge_render_lights. Keep the entire vertex array available even on
   a cache hit. A nonzero revision identifies one immutable triangle prefix of
   fixed_count vertices across all clients. Use zero to force an upload.
   grade_parameters points to four finite floats for scene.grade_parameters,
   or NULL for zeros. */
int32_t forge_render_stream(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters);
/* Adds a tightly packed linear RGBA8 map up to 4096 per side. Pass 0,0,NULL,0
   for no texture. A nonzero texture revision must uniquely identify immutable
   content across clients. Sample with grade_texture and grade_sampler in WGSL. */
int32_t forge_render_composite(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision);
/* Optional per-vertex rigid transforms. IDs 0x20000000 + i for i less than
   transform_count refer to the palette below. Negative tint.r keeps vertex
   colors. Use rigid or uniformly scaled transforms. Both shadow and visible
   passes use the same positions and resolved IDs. Max 65536 records. */
typedef struct ForgeRigidTransform {
    float model[16];
    float tint[3];
    uint32_t id;
} ForgeRigidTransform;
int32_t forge_render_transformed(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count);
/* Optional lens[5]: near limit, near transition, far limit, far transition
   in world units, then radius in pixels [0,32]. Limits are signed distances
   along the view from the render origin. Zero transition disables that side.
   Null or zero radius disables the depth-of-field pass. */
int32_t forge_render_camera(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens);
/* Like forge_render_camera. Each optional (first,count) pair selects whole
   triangles from the static prefix for both geometry and shadow passes.
   Up to 4096 ranges and six million visible vertices including dynamic data.
   With nonempty ranges a revision may grow by appending immutable vertices. */
int32_t forge_render_ranges(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count);
/* Like forge_render_ranges for offscreen 3D color. Pass both pointers or neither.
   Normal XYZ mapped to [0,1], A = 0 for unlit, else 0.5 + 0.5 * sun visibility.
   Linear diffuse RGB after exposure (zero for unlit), A = maximum linear color
   before highlight compression. Use 4 and 8 bytes per pixel respectively. */
int32_t forge_render_layers(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count,
                         uint8_t *normal_visibility, uint16_t *diffuse_peak);
/* Opt-in motion in the opaque geometry pass. Provide previous normalized
   clip and origin_scale. Use scale=0 for a cut, 16 floats per transform in
   current slot order (zero matrix if missing), and optionally previous world
   XYZW per streamed vertex (W=1 known, W=0 missing). Token must be unique
   and nonzero. debug=1 replaces the scene image with a direction view.
   Requires 3D, null normal_visibility and diffuse_peak when motion is set. */
typedef struct {
    float clip[16], origin_scale[4];
    const float *models, *positions;
    uint64_t token;
    uint32_t debug; /* 0 velocity, 1 inspect, 2 request ray guides for v6/v7. */
} ForgeMotion;
int32_t forge_render_motion(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count,
                         uint8_t *normal_visibility, uint16_t *diffuse_peak,
                         const ForgeMotion *motion);
/* Like forge_render_motion, with optional GPU emitters in 3D color views.
   Elapsed time in seconds, sizes in world units, linear RGB in [0,65504] and
   alpha in [0,1]. At most 64 records, 1..1048576 particles total.
   Blank list: NULL,0. Release and streak durations are in [0,lifetime].
   Floor requires nonpositive vertical acceleration and spawns at or above floor_y. */
#define FORGE_PARTICLE_LOOP     1u
#define FORGE_PARTICLE_ADDITIVE 2u
#define FORGE_PARTICLE_FLOOR    4u
typedef struct ForgeParticleEmitter {
    float origin[3], age;
    float half_size[3], lifetime;
    float velocity[3], spread;
    float acceleration[3], start_radius;
    float start_color[4], end_color[4];
    float end_radius, release_duration, streak_seconds, floor_y;
    uint32_t count, seed, flags;
    float restitution;
} ForgeParticleEmitter;
int32_t forge_render_particles(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count,
                         uint8_t *normal_visibility, uint16_t *diffuse_peak,
                         const ForgeMotion *motion,
                         const ForgeParticleEmitter *emitters, uint32_t emitter_count);
/* One bounce on visible object IDs, after removing any opted-in shadow flags.
   Up to 64 unique IDs. Reflectance in (0,1], roughness in [0,1], range in
   world units [0,1e12] (zero = unlimited). Pass NULL and zero for no mirrors. */
typedef struct ForgeReflector {
    uint32_t id;
    float reflectance, roughness, range;
} ForgeReflector;
int32_t forge_render_reflections(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count,
                         uint8_t *normal_visibility, uint16_t *diffuse_peak,
                         const ForgeMotion *motion,
                         const ForgeParticleEmitter *emitters, uint32_t emitter_count,
                         const ForgeReflector *materials, uint32_t material_count);
/* Additional ray-traced ambient visibility for the sky term. Radius in world
   units [0,1e12]. Strength magnitude [0,1]; negative selects visible casters
   only (ignore ShadowOnly proxies for ambient rays, not sun or lamp rays).
   Zero or no ray support keeps screen-space AO. */
int32_t forge_render_ray_lighting(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count,
                         uint8_t *normal_visibility, uint16_t *diffuse_peak,
                         const ForgeMotion *motion,
                         const ForgeParticleEmitter *emitters, uint32_t emitter_count,
                         const ForgeReflector *materials, uint32_t material_count,
                         float ambient_radius, float ambient_strength);

/* One diffuse bounce from visible opaque materials. Separate world-space
   radius and strength in [0,1]. Zero for either parameter disables it. */
int32_t forge_render_indirect_lighting(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count,
                         uint8_t *normal_visibility, uint16_t *diffuse_peak,
                         const ForgeMotion *motion,
                         const ForgeParticleEmitter *emitters, uint32_t emitter_count,
                         const ForgeReflector *materials, uint32_t material_count,
                         float ambient_radius, float ambient_strength,
                         float indirect_radius, float indirect_strength);

/* Same arguments plus texture_filter. 0 keeps the single-level sampler.
   1 generates trilinear mips, 2/4/8/16 additionally request anisotropic
   filtering. RGBA8 channels are linear and filtered independently. */
int32_t forge_render_filtered_lighting(uint32_t width, uint32_t height,
                         const ForgeVertex *vertices, uint32_t vertex_count,
                         const float *view_projection, uint8_t *bgra,
                         uint32_t *ids, float *depth, const float *lighting,
                         uint32_t flags, const uint8_t *grade, uint32_t grade_len,
                         const float *origin_scale, const float *sun,
                         const float *points, uint32_t point_count,
                         uint32_t fixed_count, uint64_t revision, const float *grade_parameters,
                         uint32_t tex_width, uint32_t tex_height, const uint8_t *rgba, uint64_t texture_revision,
                         const ForgeRigidTransform *transforms, uint32_t transform_count, const float *lens,
                         const uint32_t (*ranges)[2], uint32_t range_count,
                         uint8_t *normal_visibility, uint16_t *diffuse_peak,
                         const ForgeMotion *motion,
                         const ForgeParticleEmitter *emitters, uint32_t emitter_count,
                         const ForgeReflector *materials, uint32_t material_count,
                         float ambient_radius, float ambient_strength,
                         float indirect_radius, float indirect_strength, uint32_t texture_filter);
/* Explicit synchronous capture. RGBA16Float: previous minus current XY
   (render pixels, Y down), previous depth, validity. Expires on next draw. */
int32_t forge_renderer_read_motion(uint64_t token, uint32_t width, uint32_t height, uint16_t *out);
/* Flag 8192 enables softened inverse-square attenuation in world units.
   Set flag 4096 and pass null bgra, ids and depth to defer display to present.
   Centre, full across and down vectors are clip-space XY with grade alpha Z.
   Centre.w selects the shader mode. A through D are shader parameters.
   For world coordinates use centre.w = -(mode + 1), full XYZ edge vectors,
   across.w = depth tolerance in world units (negative disables occlusion). */
typedef struct { float centre[4], across[4], down[4], a[4], b[4], c[4], d[4]; } ForgeOverlayQuad;
typedef struct {
    void *hwnd;
    uint32_t width, height, sync, count;
    const ForgeOverlayQuad *quads;
    const uint8_t *shader;
    uint32_t shader_len, atlas_width, atlas_height;
    const uint8_t *atlas;
    uint64_t atlas_revision;
    const uint8_t *hud;
} ForgeWindowFrame;
/* Same thread as render. Null HWND for offscreen, otherwise a live Win32
   window owned by the caller until detach. Optional UTF-8 WGSL function body,
   tightly packed straight RGBA8 atlas and full-size premultiplied BGRA8 HUD. */
int32_t forge_renderer_present(const ForgeWindowFrame *frame);
/* Same as present. A unique nonzero revision skips comparisons for an unchanged HUD. */
int32_t forge_renderer_present_hud(const ForgeWindowFrame *frame, uint64_t revision);
/* Filter the composed scene and HUD before blending the foreground.
   The UTF-8 WGSL function body receives four vec4f parameters.
   Foreground is another full-sized, premultiplied BGRA8 plane. */
int32_t forge_renderer_present_filtered(const ForgeWindowFrame *frame,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16]);
/* Compose into frame->width x frame->height, at least the submitted world size.
   The GPU resamples world colour, then draws quads, HUD and optional filter
   at output resolution. Pass NULL, 0, NULL, NULL for an unfiltered frame.
   Capture and previews use output pixels. Picking uses the submitted scene. */
int32_t forge_renderer_present_scaled(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16]);
/* Reconstruct before compositing, at the exact output dimensions. current
   identifies the submitted motion plane. previous identifies the frame used
   for that motion, or 0 on a cut. Both camera matrices include their own
   raster displacement in scene pixels (right and down positive, +/-0.5).
   debug bit 0 shows accepted history as green and rejected samples as red.
   Bit 1 includes the marked world plane prefix in built-in TAA, including
   fallback from external reconstruction. Other bits must be zero. */
typedef struct {
    uint64_t current, previous;
    float offset[2];
    uint32_t debug;
} ForgeTemporal;
int32_t forge_renderer_present_temporal(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal);
/* Native descriptor version 1 processes the composed world after optional
   TAA. Version 2 replaces TAA and requires a valid ForgeTemporal. It receives
   jittered scene-resolution colour and motion, and must reconstruct the
   full centred output itself. On Busy, Unsupported or Declined the built-in
   TAA processes the same input instead. The debug history view skips
   the callback. Use only a version supported by the recorder.

   Trusted Direct3D 12 world pass. The callback runs synchronously
   under the render lock. No re-entry, exceptions, retaining frame pointers,
   closing the command list or submitting work. Record a complete output
   and return 1, or return 0 to discard the list and use Forge's image.
   The four slots can each own descriptors/uploads. Slot reuse is fenced.
   Keep callback-owned GPU resources alive until that slot is reused or
   forge_renderer_drain_dx12 succeeds. Drain before unloading the module. */
#define FORGE_DX12_SLOTS 4
#define FORGE_DX12_TEMPORAL 1u
#define FORGE_DX12_REVERSED 2u
#define FORGE_DX12_RECONSTRUCT 4u
#define FORGE_DX12_REACTIVE 8u
typedef struct {
    uint32_t size, version, slot, flags;
    void *device, *commands; /* ID3D12Device, ID3D12GraphicsCommandList (DIRECT) */
    /* ID3D12Resource, read-only PIXEL_SHADER_RESOURCE | NON_PIXEL_SHADER_RESOURCE.
       colour = B8G8R8A8_UNORM display values before overlays, after optional
       TAA. depth = R32_FLOAT, motion = R16G16B16A16_FLOAT or NULL. */
    void *colour, *depth, *motion;
    /* R8G8B8A8_UNORM with UAV support. Enter and leave in RENDER_TARGET. */
    void *output;
    uint32_t width, height; /* colour extent */
    uint32_t output_width, output_height, scene_width, scene_height;
    float offset[2]; /* depth and motion use scene pixels, jitter right/down */
    uint64_t current, previous; /* motion token or 0, prior TAA token or 0 */
} ForgeDx12Frame;
/* For versions 2 and 4, cast the callback's frame pointer to this struct.
   Version 4 allows a varying input resolution under a fixed output size.
   Its prior_depth may differ in dimensions from the current depth. Query
   the resource description before sampling. v2 invalidates on such changes.
   The read-only history holds the prior accepted RGBA8_UNORM output before
   overlays, prior_depth its R32_FLOAT scene depth. Ignore both when previous
   is zero. prior_offset uses the same scene pixel convention as offset. */
typedef struct {
    ForgeDx12Frame frame;
    void *history, *prior_depth;
    float prior_offset[2];
} ForgeDx12Reconstruction;
/* Version 3 extends v2 for paired, synchronized window presentation.
   Version 5 extends v4 identically and allows prior_depth at the old size.
   Both targets remain at output size. Require explicit recorder support.
   intermediate has the same format, size and state contract as output.
   Return 2 to present intermediate then output, 1 for output alone, or 0
   to decline. Only return 2 with valid history. Neither image contains UI. */
typedef struct {
    ForgeDx12Reconstruction real;
    void *intermediate;
} ForgeDx12Pair;

/* ABI v6 (fixed raster) and v9 (variable raster as in v4). Four shader-read
 * resources at the current raster size, before UI. In v9 prior_depth may
 * have different dimensions. Inspect its description before sampling.
 * Linear diffuse and specular reflectance are RGBA8_UNORM. Signed unit world
 * normals plus linear roughness use RGBA16_FLOAT. R16_FLOAT hit distance is
 * in original world units with 65504 for sky/miss. All pointers borrowed.
 * Matrices are row-major, row vectors, no jitter, matching submitted VP. */
typedef struct {
    ForgeDx12Reconstruction real;
    void *diffuse, *specular, *normal_roughness, *hit_distance;
    float world_to_view[16], view_to_clip[16];
} ForgeDx12Guided;
/* ABI v7 extends v6 and v10 extends v9 with the intermediate target. */
typedef struct {
    ForgeDx12Guided guided;
    void *intermediate;
} ForgeDx12GuidedPair;
/* Optional tail after the entire v2..v7 or v9..v10 payload, included in frame.size.
 * R8_UNORM ID3D12Resource at input resolution in the same read state as
 * colour. A marked plane contributes opacity times strength, max on overlap.
 * Zero keeps normal history. The caller must not retain this resource. */
static inline void *forge_dx12_reactive_mask(const ForgeDx12Frame *f) {
    if (!f || !(f->flags & FORGE_DX12_REACTIVE)) return 0;
    size_t base;
    switch (f->version) {
        case 2: case 4: base=sizeof(ForgeDx12Reconstruction); break;
        case 3: case 5: base=sizeof(ForgeDx12Pair); break;
        case 6: case 9: base=sizeof(ForgeDx12Guided); break;
        case 7: case 10: base=sizeof(ForgeDx12GuidedPair); break;
        default: return 0;
    }
    void *mask=0;
    if (f->size>=base+sizeof(mask)) memcpy(&mask,(const uint8_t*)f+base,sizeof(mask));
    return mask;
}
typedef int32_t (*ForgeDx12Record)(void *context, const ForgeDx12Frame *frame);
enum ForgeDx12Status {
    FORGE_DX12_DISABLED, FORGE_DX12_UNSUPPORTED, FORGE_DX12_BUSY,
    FORGE_DX12_DECLINED, FORGE_DX12_APPLIED, FORGE_DX12_PAIRED
};
typedef struct {
    uint32_t size, version; /* v1/v2/v4 sizeof(ForgeDx12Effect), v3/v5 sizeof(ForgeDx12PairEffect) */
    ForgeDx12Record record;
    void *context;
    uint32_t status; /* output ForgeDx12Status */
} ForgeDx12Effect;
/* v3/v5: pass &pair.base with size=sizeof(ForgeDx12PairEffect).
   target_us requests a minimum delay (0..32000 us) between present calls.
   measured_us reports the actual interval, not display scan-out.
   Both swaps reuse overlay inputs and the source camera and depth. */
typedef struct {
    ForgeDx12Effect base;
    uint32_t target_us, measured_us;
} ForgeDx12PairEffect;

/* Pass &guided.base with version 6 or 9 and size sizeof(ForgeDx12GuidedEffect).
 * Requires a direct draw using ForgeMotion.debug=2 and reflections or indirect rays.
 * Missing guides decline the pass before invoking its recorder. */
typedef struct {
    ForgeDx12Effect base;
    float world_to_view[16], view_to_clip[16];
} ForgeDx12GuidedEffect;
/* v7/v10: pass &pair.guided.base with size=sizeof(ForgeDx12GuidedPairEffect).
 * The v3 timing and return codes apply. Check both
 * renderer and recorder support before requesting this layout. */
typedef struct {
    ForgeDx12GuidedEffect guided;
    uint32_t target_us, measured_us;
} ForgeDx12GuidedPairEffect;
uint32_t forge_renderer_paired_guides(void);
/* Optional presentation deadline for v3/v5/v7/v10. Check support first.
   Append this suffix to the host pair descriptor and include it in base.size.
   remaining_us counts from entry to the native presentation call. minimum_us
   must not exceed target_us. With the suffix only, target_us is in/out and
   receives the chosen gap after setup if the intermediate was presented.
   measured_us still reports the actual interval between calls. */
typedef struct {
    uint32_t remaining_us, minimum_us;
} ForgeDx12PairBudget;
uint32_t forge_renderer_pair_budget(void);
/* Query before using v9 or v10. The recorder must also opt in. */
uint32_t forge_renderer_dynamic_guides(void);
int32_t forge_renderer_present_dx12(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal, ForgeDx12Effect *effect);
/* Same ABI. Allow up to 8000 microseconds of fence wait on a busy slot.
   Zero retains the nonblocking behaviour of forge_renderer_present_dx12. */
int32_t forge_renderer_present_dx12_wait(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal, ForgeDx12Effect *effect, uint32_t wait_us);
/* Probe only the next D3D12 or Vulkan recorder slot, without waiting,
   reserving it or clearing history. 0 ready or inactive, 2 busy, 1 error. */
int32_t forge_renderer_poll_native_slot(void);
/* Wait for the active D3D12 or Vulkan recorder before reading its own
   staging resources. Preserves temporal history. Drain before unloading. */
int32_t forge_renderer_wait_native(void);
int32_t forge_renderer_drain_dx12(void);
/* Between frames, after detaching the callback. 0 drained, 2 still on GPU,
   1 error. Keep plugin resources alive until the drain succeeds. */
int32_t forge_renderer_try_drain_dx12(void);
/* Borrow the prepared device to probe capabilities and create resources
   before choosing the scene size. Windows only. The visitor runs once
   under the render lock. No re-entry or exceptions. Acquire a separate
   COM reference for any ownership beyond the callback. */
#ifdef _WIN32
typedef void (*ForgeDx12Visitor)(void *context, void *device);
int32_t forge_renderer_visit_dx12(ForgeDx12Visitor visit, void *context);

/* Windows external swap chain, ABI 1. Call after a tracked offscreen resolve.
   Supply an optional full-window premultiplied BGRA8 layer. The five GPU
   textures are final RGBA8, HUD-free RGBA8, device depth R32F, unjittered
   current-to-previous UV flow RG16F and premultiplied UI RGBA8. Borrowed
   until return. Submit all work to the supplied direct queue, restoring
   RENDER_TARGET on every texture. No exceptions or renderer re-entry. */
typedef struct ForgeDx12DisplayFrame {
    uint32_t size, version, width, height, x, y, viewport_width, viewport_height;
    void *device, *queue, *color, *hudless, *depth, *motion, *ui;
} ForgeDx12DisplayFrame;
typedef int32_t (*ForgeDx12Display)(void *context, const ForgeDx12DisplayFrame *frame);
int32_t forge_renderer_display_dx12(uint64_t token, const uint8_t *overlay_bgra,
                                    uint32_t width, uint32_t height,
                                    ForgeDx12Display display, void *context);
/* Diagnostic readback of the application frame before the DXGI copy.
   Excludes any frames synthesized by the external presentation API. */
int32_t forge_renderer_display_capture(uint64_t token, uint8_t *rgba, uint32_t width, uint32_t height);
/* Read back the exact two full-window inputs of the latest external display.
   Provide separate writable RGBA8 planes. UI uses premultiplied alpha. */
int32_t forge_renderer_display_layers(uint64_t token, uint8_t *hudless, uint8_t *ui,
        uint32_t width, uint32_t height);
/* Synchronous display inputs. Distinct full-size buffers for device depth
   (one float/pixel) and previous minus current UV (two binary16/pixel). */
int32_t forge_renderer_display_geometry(uint64_t token, float *depth, uint16_t *flow,
                                        uint32_t width, uint32_t height);
#endif

#ifdef _WIN32
/* Synchronous visitor on a dedicated setup queue. Only during this callback
   may a plug-in submit and wait for its own commands on the borrowed queue.
   The main render loop may continue. Do not retain extension pointers or call Forge. Release
   all resources before renderer shutdown. Drain before reconfiguration. */
typedef struct {
    uint32_t size, family;
    void *instance, *physical, *device, *queue;
    void *get_instance_proc, *get_device_proc;
    uint32_t instance_count, device_count;
    const char *const *instance_extensions, *const *device_extensions;
} ForgeVulkanDevice;
typedef void (*ForgeVulkanVisitor)(void *context, const ForgeVulkanDevice *device);
int32_t forge_renderer_visit_vulkan(ForgeVulkanVisitor visitor, void *context);
/* Some SDKs pick the device's default queue for uploads. Keep pipeline
   compilation outside the gate and call it just for synchronous setup or
   teardown that may access queue 0. No reentry, including from record.
   The gate remains valid until the session closes, before shutdown. */
typedef int32_t (*ForgeVulkanQueueGate)(void (*work)(void *), void *context);
typedef void (*ForgeVulkanSharedVisitor)(void *context, const ForgeVulkanDevice *device,
                                         ForgeVulkanQueueGate gate);
int32_t forge_renderer_visit_vulkan_shared(ForgeVulkanSharedVisitor visitor, void *context);
/* Poll after detaching a recorder. 2 means still in flight, 0 drained. */
int32_t forge_renderer_try_drain_vulkan(void);
uint32_t forge_renderer_vulkan_setup_available(void);
#endif

/* Trusted Vulkan world pass, ABI v1/v2/v8/v11. The same lifetime, synchronous
   recording and decline contract as DX12 applies. The command buffer is
   primary, recording outside a render pass on the graphics queue. Never
   reset/end/submit it, call back into Forge, or retain any frame pointers.
   The device is borrowed. Keep plugin objects alive until their slot is
   reused or forge_renderer_drain_vulkan succeeds. Drain before unload. */
#define FORGE_VULKAN_SLOTS 4
#define FORGE_VULKAN_TEMPORAL 1u
#define FORGE_VULKAN_REVERSED 2u
#define FORGE_VULKAN_RECONSTRUCT 4u
#define FORGE_VULKAN_REACTIVE 8u
typedef struct {
    uint32_t size, version, slot, flags;
    void *device, *commands; /* VkDevice, VkCommandBuffer */
    /* VkImageView handles as 64-bit bits. Colour B8G8R8A8_UNORM and optional
       motion R16G16B16A16_SFLOAT in SHADER_READ_ONLY_OPTIMAL, depth D32_SFLOAT
       in DEPTH_STENCIL_READ_ONLY_OPTIMAL. Output R8G8B8A8_UNORM is a storage
       image in GENERAL. Preserve all layouts and write the entire output. */
    uint64_t colour, depth, motion, output;
    uint32_t width, height; /* input colour, after optional temporal pass */
    uint32_t output_width, output_height, scene_width, scene_height;
    float offset[2]; /* subpixel offsets in scene pixels, right/down */
    uint64_t current, previous;
    void *instance, *physical, *get_device_proc_addr; /* PFN_vkGetDeviceProcAddr */
    uint64_t colour_image, depth_image, motion_image, output_image; /* VkImage */
} ForgeVulkanFrame;
/* Version 2 follows ForgeDx12Reconstruction. history is RGBA8_UNORM in
   SHADER_READ_ONLY_OPTIMAL, prior_depth matches depth format and layout. */
typedef struct {
    ForgeVulkanFrame frame;
    uint64_t history, prior_depth;
    float prior_offset[2];
    uint64_t history_image, prior_depth_image;
} ForgeVulkanReconstruction;
/* Version 8 is opt-in. The v2 prefix always exists. If REACTIVE is set,
   mask is an R8_UNORM sampled VkImageView at scene resolution in
   SHADER_READ_ONLY_OPTIMAL, with its underlying VkImage. Both handles
   are zero on unmarked frames. Do not retain them after recording. */
typedef struct {
    ForgeVulkanReconstruction base;
    uint64_t mask, mask_image;
} ForgeVulkanReactive;
/* Version 11 preserves history across source resizes. Read previous depth
   at prior_width x prior_height only if previous is nonzero. */
typedef struct {
    ForgeVulkanReactive reactive;
    uint32_t prior_width, prior_height;
} ForgeVulkanDynamic;
/* Version 12 includes v11. Four sampled images at scene size, in
   SHADER_READ_ONLY_OPTIMAL. In order: diffuse and specular albedo
   (RGBA8_UNORM), world normal and roughness (RGBA16_SFLOAT), specular
   hit distance (R16_SFLOAT). Borrowed for this submission only. */
typedef struct {
    ForgeVulkanDynamic base;
    uint64_t views[4], images[4];
    float world_to_view[16], view_to_clip[16];
} ForgeVulkanGuided;
uint32_t forge_renderer_vulkan_guides(void);
typedef int32_t (*ForgeVulkanRecord)(void *context, const ForgeVulkanFrame *frame);
enum ForgeVulkanStatus {
    FORGE_VULKAN_DISABLED, FORGE_VULKAN_UNSUPPORTED, FORGE_VULKAN_BUSY,
    FORGE_VULKAN_DECLINED, FORGE_VULKAN_APPLIED
};
typedef struct {
    uint32_t size, version; /* sizeof(ForgeVulkanEffect), 1, 2, 8 or 11 */
    ForgeVulkanRecord record;
    void *context;
    uint32_t status;
} ForgeVulkanEffect;
/* Version 12. Set base.size to the extended size. Supply the unjittered
   matrices used for this frame, in the same convention as ForgeDx12Guided. */
typedef struct {
    ForgeVulkanEffect base;
    float world_to_view[16], view_to_clip[16];
} ForgeVulkanGuidedEffect;
int32_t forge_renderer_present_vulkan(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal, ForgeVulkanEffect *effect);
/* Same ABI. Allow up to 8000 microseconds of fence wait on a busy slot.
   Zero polls only. Timeout still means BUSY and ordinary composition. */
int32_t forge_renderer_present_vulkan_wait(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal, ForgeVulkanEffect *effect, uint32_t wait_us);
int32_t forge_renderer_drain_vulkan(void);
/* Full window in BGRA8, with a viewport placed at x,y. frame dimensions,
   optional HUD and native effect all refer to the viewport. The background
   is opaque, tightly packed width*height*4 bytes. Use revision 0 for mutable
   data or a unique nonzero version across hosts. vulkan selects the type
   of the optional effect (0 ForgeDx12Effect, 1 ForgeVulkanEffect). */
typedef struct {
    uint32_t width, height, x, y;
    uint64_t revision;
    const uint8_t *bgra;
} ForgeCanvas;
int32_t forge_renderer_present_canvas(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, const ForgeTemporal *temporal,
        void *effect, uint32_t vulkan, uint32_t wait_us, const ForgeCanvas *canvas);
/* Optional observer for the regular or canvas path. Called synchronously on
   the submitting thread under the render lock. No re-entry or unwinding.
   The final queue submission triggers SUBMITTED. Only a real surface swap
   triggers START and END. No callback or context is retained. */
enum ForgeFrameBoundary { FORGE_SUBMITTED, FORGE_PRESENT_START, FORGE_PRESENT_END };
typedef struct {
    void (*record)(void *context, uint64_t frame_id, uint32_t boundary);
    void *context;
    uint64_t frame_id; /* nonzero */
} ForgeFrameObserver;
int32_t forge_renderer_present_marked(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal, void *effect, uint32_t vulkan, uint32_t wait_us,
        const ForgeCanvas *canvas, const ForgeFrameObserver *observer);
/* Poll the shared wgpu device without waiting. On success idle is 1 if
   no submissions remain. This does not test display scanout. */
int32_t forge_renderer_poll_queue_idle(uint32_t *idle);
/* Synchronous CPU wall times in milliseconds, summed across both images of
   a generated pair. The observer is optional here. Pass exclusive storage
   for cost and read it only on success. No GPU wait is added. */
typedef struct ForgePresentationCost {
    double lock, setup, surface, resources, slot_wait, handoff, native;
    double temporal, compose, acquire, submit, pace, present;
} ForgePresentationCost;
int32_t forge_renderer_present_profiled(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal, void *effect, uint32_t vulkan, uint32_t wait_us,
        const ForgeCanvas *canvas, const ForgeFrameObserver *observer, ForgePresentationCost *cost);
#ifdef _WIN32
/* As present_profiled for a tracked offscreen DX12 frame, cost optional.
   Defer the viewport HUD and trailing ui_quads sprites to display_dx12.
   Projected labels are allowed, world reconstruction planes are not.
   With a filter, defer only the foreground and pass ui_quads=0. The regular
   offscreen capture intentionally excludes the deferred layer. */
int32_t forge_renderer_present_display(const ForgeWindowFrame *frame,
        uint32_t world_width, uint32_t world_height, uint64_t hud_revision,
        const uint8_t *code, uint32_t length, const uint8_t *foreground, const float params[16],
        const ForgeTemporal *temporal, void *effect, uint32_t wait_us,
        const ForgeCanvas *canvas, const ForgeFrameObserver *observer, ForgePresentationCost *cost,
        uint32_t ui_quads);
#endif
/* The canvas includes the surrounding UI. The regular capture still
   reads the viewport alone. token is the submitted motion token or 0. */
int32_t forge_renderer_capture_canvas(uint8_t *bgra, uint32_t width, uint32_t height, uint64_t token);
/* Direct scene only. Requires a nonzero, unique motion token. Coordinates
   address the jittered input, before reconstruction. Writes one ID. */
int32_t forge_renderer_presented_id(uint64_t token, uint32_t x, uint32_t y, uint32_t *id);
int32_t forge_renderer_capture(uint8_t *bgra, uint32_t width, uint32_t height);
/* Diagnostics: arm after a motion-enabled presentation. Before the next submit
   after a pair, read the full intermediate display once with its new token. */
int32_t forge_renderer_request_pair_capture(uint64_t token);
int32_t forge_renderer_capture_pair(uint8_t *bgra, uint32_t width, uint32_t height,
        uint64_t token, uint32_t *available);
void forge_renderer_detach(void);
/* One outstanding RGBA8 preview per device. A newer request supersedes it.
   Poll with the same dimensions and width*height*4 writable bytes.
   On success, *ready is 0 while pending or 1 when the pixels were copied. */
int32_t forge_renderer_queue_preview(uint32_t width, uint32_t height);
int32_t forge_renderer_poll_preview(uint8_t *rgba, uint32_t width, uint32_t height, uint32_t *ready);
/* Shared adapter after preparation or lazy initialization, including from
   another thread. Copy before the next info query on the calling thread. */
const char *forge_renderer_info(void);
/* Selected device API. Does not initialize a device or read the environment. */
enum ForgeGraphicsBackend {
    FORGE_BACKEND_NONE = 0, FORGE_BACKEND_DX12 = 1, FORGE_BACKEND_VULKAN = 2,
    FORGE_BACKEND_METAL = 3, FORGE_BACKEND_OTHER = 4
};
uint32_t forge_renderer_backend(void);
/* Thread-local. Copy before the next rendering call on this thread. */
const char *forge_renderer_error(void);
/* 1 if the most recent render on this thread reused a retained direct scene.
   The screen pass is still run for each presentation. No GPU query or wait. */
uint32_t forge_renderer_reused_scene(void);
/* Last draw on this thread. state: 0 disabled, 1 unsupported, 2 no eligible
   geometry, 3 retained, 4 active. Counts exclude dynamic vertices. Both
   vertex counts are -1 unless active and rendered offscreen. */
typedef struct ForgeVisibility {
    uint32_t state, clusters;
    int32_t camera_vertices, shadow_vertices;
} ForgeVisibility;
ForgeVisibility forge_gpu_visibility(void);
/* Last GPU frame and individual pass times in ms. -1 if unavailable.
   Pass 0: shadow map. Pass 1: lit geometry. Pass 2: final composition.
   Passes 3, 4 and 5: bloom extraction, horizontal and vertical filter.
   Pass 6: depth of field. Pass 7: deferred lighting (pass 1 writes
   the G-buffer in this mode). Pass 8: static mesh culling.
   Passes 9 and 10: emitter evaluation and drawing. */
double forge_gpu_ms(void);
double forge_gpu_pass_ms(uint32_t pass);
/* Between direct submission and presentation request one timestamp sample.
   Use a nonzero ticket. accepted=0 if unsupported or another sample is busy.
   A new submission cancels a request not yet presented. Poll never waits.
   ticket=0 means no result. Otherwise times[0] is world duration in ms,
   [1..8] are pass IDs above (+1), [9] is screen composite including upscaling
   and HUD, excluding optional screen filter, window blit and display wait.
   Retained scenes and skipped passes have -1 for their world timers. */
int32_t forge_renderer_request_timing(uint64_t ticket, uint32_t *accepted);
int32_t forge_renderer_poll_timing(uint64_t *ticket, double times[10]);
/* Same ten values, plus optional culling duration in ms (-1 when skipped). */
int32_t forge_renderer_poll_timing_v2(uint64_t *ticket, double times[10], double *cull_ms);
/* Optional particle_ms receives two more doubles: update, draw. */
int32_t forge_renderer_poll_timing_v3(uint64_t *ticket, double times[10], double *cull_ms,
                                     double particle_ms[2]);
/* Optional screen_ms receives four doubles: pre-reconstruction planes,
   reconstruction, composition and postprocessing. All -1 if unavailable.
   The first three sum to times[9]. The fourth excludes the swap wait. */
int32_t forge_renderer_poll_timing_v4(uint64_t *ticket, double times[10], double *cull_ms,
                                     double particle_ms[2], double screen_ms[4]);
void forge_renderer_shutdown(void);
#ifdef __cplusplus
}
#endif
#endif
