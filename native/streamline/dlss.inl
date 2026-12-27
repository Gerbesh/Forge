// Reuse Forge's reconstruction ABI inside the session owning the swap chain.
// Viewport 0 is the visible display grid (normalized, unjittered flow).
// Viewport 1 is the scene grid (jittered motion in raster pixels). Both use
// the same application frame token, each with its own constants and extents.
namespace {
const sl::ViewportHandle sceneView{1};
struct Upscaler {
    forge::State state{};
    uint32_t dimensions[6]{};
    uint32_t width{}, height{};
    bool reverse{}, guided{};
#ifdef FORGE_RAY_RECONSTRUCTION
    sl::DLSSDOptions rayOptions{};
#endif
    uint64_t previous{};

    bool configure(Session& s, forge::Config& cfg) {
#ifdef FORGE_RAY_RECONSTRUCTION
        if (guided) {
            sl::DLSSDOptions options{};
            options.normalRoughnessMode = sl::DLSSDNormalRoughnessMode::ePacked;
            // Each evaluation supplies the actual unjittered view and inverse.
            // No camera has been submitted when a new mode is being selected.
            options.worldToCameraView[0] = {1, 0, 0, 0};
            options.worldToCameraView[1] = {0, 1, 0, 0};
            options.worldToCameraView[2] = {0, 0, 1, 0};
            options.worldToCameraView[3] = {0, 0, 0, 1};
            options.cameraViewToWorld = options.worldToCameraView;
            if (!setup(cfg, options, sl::DLSSDOptimalSettings{}, s.slDLSSDGetOptimalSettings, s.slDLSSDSetOptions))
                return false;
            rayOptions = options;
            return true;
        }
#endif
        sl::DLSSOptions options{};
        options.useAutoExposure = sl::eTrue;
        return setup(cfg, options, sl::DLSSOptimalSettings{}, s.slDLSSGetOptimalSettings, s.slDLSSSetOptions);
    }

    template<class Options, class Settings, class Get, class Set>
    bool setup(forge::Config& cfg, Options& o, Settings sizes, Get get, Set set) {
        constexpr sl::DLSSMode modes[] = {sl::DLSSMode::eDLAA, sl::DLSSMode::eMaxQuality,
            sl::DLSSMode::eBalanced, sl::DLSSMode::eMaxPerformance, sl::DLSSMode::eUltraPerformance};
        if (cfg.mode >= _countof(modes) || !cfg.width || !cfg.height) return false;
        o.mode = modes[cfg.mode];
        o.outputWidth = cfg.width;
        o.outputHeight = cfg.height;
        o.colorBuffersHDR = sl::eFalse;
        cfg.state.stage = 4;
        auto result = get(o, sizes);
        cfg.state.result = uint32_t(result);
        if (result != sl::Result::eOk) return false;
        uint32_t w = sizes.optimalRenderWidth, h = sizes.optimalRenderHeight;
        if (cfg.mode == 0) { w = cfg.width; h = cfg.height; }
        if (!w || !h || w > cfg.width || h > cfg.height) return false;
        cfg.state.stage = 6;
        result = set(sceneView, o);
        cfg.state.result = uint32_t(result);
        if (result != sl::Result::eOk) return false;
        state = cfg.state = {6, uint32_t(result), w, h, 0, 0};
        width = cfg.width;
        height = cfg.height;
        reverse = cfg.reversed != 0;
        previous = 0;
        dimensions[0] = cfg.mode && sizes.renderWidthMin ? std::min(w, sizes.renderWidthMin) : w;
        dimensions[1] = cfg.mode && sizes.renderHeightMin ? std::min(h, sizes.renderHeightMin) : h;
        dimensions[2] = w;
        dimensions[3] = h;
        dimensions[4] = cfg.mode ? std::clamp(sizes.renderWidthMax, w, width) : w;
        dimensions[5] = cfg.mode ? std::clamp(sizes.renderHeightMax, h, height) : h;
        return true;
    }

    bool record(Session& s, const ForgeDx12Frame& f) {
        const auto last = previous;
        previous = 0;
        state.stage = 7;
        state.result = 0;
        const bool compatible = guided ?
            (f.version == 6 || f.version == 9) && f.size >= sizeof(ForgeDx12Guided) :
            (f.version == 2 || f.version == 4) && f.size >= sizeof(ForgeDx12Reconstruction);
        if (!compatible ||
            !s.token || !f.current || !f.motion || !(f.flags & FORGE_DX12_RECONSTRUCT) ||
            f.device != s.device.Get() || reverse != ((f.flags & FORGE_DX12_REVERSED) != 0) ||
            f.output_width != width || f.output_height != height || f.width < dimensions[0] ||
            f.height < dimensions[1] || f.width > dimensions[4] || f.height > dimensions[5]) return false;
        if (s.sceneToken != f.current) { state.stage = 11; return false; }
        s.sceneToken = 0;
        auto c = s.cameraConstants();
        c.jitterOffset = {f.offset[0], f.offset[1]};
        c.mvecScale = {1.0f / f.width, 1.0f / f.height};
        c.motionVectorsJittered = sl::eTrue;
        if (!last || f.previous != last) c.reset = sl::eTrue;
        state.stage = 8;
        auto result = s.slSetConstants(c, *s.token, sceneView);
        state.result = uint32_t(result);
        if (result != sl::Result::eOk) return false;

        constexpr auto srv = D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE | D3D12_RESOURCE_STATE_NON_PIXEL_SHADER_RESOURCE;
        constexpr auto tex = sl::ResourceType::eTex2d;
        sl::Resource color(tex, f.colour, srv), depth(tex, f.depth, srv), flow(tex, f.motion, srv);
        sl::Resource output(tex, f.output, D3D12_RESOURCE_STATE_RENDER_TARGET);
        const sl::Extent src{0, 0, f.width, f.height}, dst{0, 0, width, height};
        constexpr auto now = sl::ResourceLifecycle::eOnlyValidNow;
        sl::ResourceTag scene(&color, sl::kBufferTypeScalingInputColor, now, &src);
        sl::ResourceTag z(&depth, sl::kBufferTypeDepth, now, &src);
        sl::ResourceTag mv(&flow, sl::kBufferTypeMotionVectors, now, &src);
        sl::ResourceTag resolved(&output, sl::kBufferTypeScalingOutputColor, now, &dst);
        void* mask = forge_dx12_reactive_mask(&f);
        sl::Resource hint(tex, mask, srv);
        sl::ResourceTag bias(&hint, sl::kBufferTypeBiasCurrentColorHint, now, &src);
#ifdef FORGE_RAY_RECONSTRUCTION
        if (guided) {
            const auto& g = reinterpret_cast<const ForgeDx12Guided&>(f);
            if (!g.diffuse || !g.specular || !g.normal_roughness || !g.hit_distance) return false;
            memcpy(&rayOptions.worldToCameraView, g.world_to_view, sizeof(g.world_to_view));
            memcpy(&rayOptions.cameraViewToWorld, s.camera.camera, sizeof(s.camera.camera));
            result = s.slDLSSDSetOptions(sceneView, rayOptions);
            state.result = uint32_t(result);
            if (result != sl::Result::eOk) return false;
            sl::Resource diffuse(tex, g.diffuse, srv), specular(tex, g.specular, srv);
            sl::Resource normal(tex, g.normal_roughness, srv), distance(tex, g.hit_distance, srv);
            sl::ResourceTag albedo(&diffuse, sl::kBufferTypeAlbedo, now, &src);
            sl::ResourceTag spec(&specular, sl::kBufferTypeSpecularAlbedo, now, &src);
            sl::ResourceTag surface(&normal, sl::kBufferTypeNormalRoughness, now, &src);
            sl::ResourceTag hit(&distance, sl::kBufferTypeSpecularHitDistance, now, &src);
            const sl::BaseStructure* inputs[] = {
                &sceneView, &scene, &z, &mv, &resolved, &albedo, &spec, &surface, &hit, &bias
            };
            result = s.slEvaluateFeature(sl::kFeatureDLSS_RR, *s.token, inputs,
                mask ? _countof(inputs) : _countof(inputs)-1, f.commands);
        } else
#endif
        {
            const sl::BaseStructure* inputs[] = {&sceneView, &scene, &z, &mv, &resolved, &bias};
            result = s.slEvaluateFeature(sl::kFeatureDLSS, *s.token, inputs,
                mask ? _countof(inputs) : _countof(inputs)-1, f.commands);
        }
        state.result = uint32_t(result);
        // Streamline checks its VRAM budget after successful evaluation
        // (sl.common/commonInterface.cpp). The output is valid in that case.
        if (result != sl::Result::eOk && !s.memoryWarning(result)) return false;
        ++state.evaluations;
        if (c.reset == sl::eTrue) ++state.resets;
        previous = f.current;
        return true;
    }
};
}

static void prepareScene(void* context, void* device, bool guided) noexcept {
    auto* cfg = static_cast<forge::Config*>(context);
    if (!cfg || cfg->size != sizeof(forge::Config)) return;
    auto* host = currentSession;
    if (!host || host->device.Get() != device || !cfg->project || host->id != cfg->project ||
#ifdef FORGE_RAY_RECONSTRUCTION
        (guided && !host->slDLSSDSetOptions) ||
#endif
        (!guided && !host->slDLSSSetOptions)) { cfg->state.stage = 3; return; }
    if (host->upscaler) { cfg->state.stage = 9; return; }
    try {
        auto sr = std::make_unique<Upscaler>();
        sr->guided = guided;
        if (sr->configure(*host, *cfg)) cfg->session = host->upscaler = sr.release();
    } catch (...) { cfg->state.stage = 10; }
}

API void forge_dlss_prepare(void* context, void* device) noexcept {
    prepareScene(context, device, false);
}
#ifdef FORGE_RAY_RECONSTRUCTION
API void forge_dlss_prepare_ray(void* context, void* device) noexcept {
    prepareScene(context, device, true);
}
API void forge_dlss_guided_range(void* context, uint32_t dimensions[6]) noexcept {
    auto& sizes = static_cast<Upscaler*>(context)->dimensions;
    std::copy_n(sizes, 6, dimensions);
}
#endif
API int32_t forge_dlss_configure(forge::Config* cfg) noexcept {
    auto* host = currentSession;
    if (!host || !host->upscaler || !cfg || cfg->size != sizeof(forge::Config) ||
        cfg->session != host->upscaler) return 0;
    try { return host->upscaler->configure(*host, *cfg); }
    catch (...) { cfg->state.stage = 10; return 0; }
}
API int32_t forge_dlss_record(void* context, const ForgeDx12Frame* frame) noexcept {
    auto* host = currentSession;
    if (!host || !context || context != host->upscaler || !frame) return 0;
    try { return host->upscaler->record(*host, *frame); } catch (...) { return 0; }
}
API void forge_dlss_range(void* context, uint32_t dimensions[6]) noexcept {
    auto& sr = *static_cast<Upscaler*>(context);
    // A v6-only host must never receive variable guided dimensions.
    if (sr.guided) {
        for (int i = 0; i < 6; ++i) dimensions[i] = sr.dimensions[2 + i%2];
    } else std::copy_n(sr.dimensions, 6, dimensions);
}
API void forge_dlss_state(void* context, forge::State* state) noexcept {
    *state = static_cast<Upscaler*>(context)->state;
}
API void forge_dlss_close(void* context) noexcept {
    auto* host = currentSession;
    if (host && context && host->upscaler == context) {
        host->upscaler = nullptr;
        auto feature = sl::kFeatureDLSS;
#ifdef FORGE_RAY_RECONSTRUCTION
        if (static_cast<Upscaler*>(context)->guided) feature = sl::kFeatureDLSS_RR;
#endif
        protect([&] { check(host->slFreeResources(feature, sceneView), "Release DLSS"); });
    }
    delete static_cast<Upscaler*>(context);
}
