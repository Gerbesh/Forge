// Exercise the actual adapter with a scripted SDK report. No driver, HWND,
// GPU allocations or artificially exhausted VRAM required.
#include "../native/streamline/streamline.cpp"
#ifdef NDEBUG
#error Enable assertions for the Streamline pressure check.
#endif
#include <cassert>

namespace {
sl::Result next = sl::Result::eOk;
unsigned modeChanges{}, frees{};
sl::Result optionResult = sl::Result::eOk;

sl::Result query(const sl::ViewportHandle&, sl::DLSSGState& s, const sl::DLSSGOptions*) {
    if (next == sl::Result::eOk) {
        s.numFramesToGenerateMax = 1;
        s.numFramesActuallyPresented = 2;
        s.bIsVsyncSupportAvailable = sl::eTrue;
        s.minWidthOrHeight = 100;
    }
    return next;
}
}

int main() {
    Session s;
    s.slDLSSGGetState = query;
    s.slDLSSGSetOptions = [](const sl::ViewportHandle&, const sl::DLSSGOptions&) {
        ++modeChanges;
        return optionResult;
    };
    s.slFreeResources = [](sl::Feature feature, const sl::ViewportHandle&) {
        assert(feature == sl::kFeatureDLSS_G);
        ++frees;
        return sl::Result::eOk;
    };
    s.viewWidth = 1920;
    s.viewHeight = 1080;
    s.camera.generated = s.camera.sync = 1;
    s.keepWhileIdle = true;
    s.state();
    assert(s.configureGeneration() && s.allocated && s.report.presented == 2);

    next = sl::Result::eWarnOutOfVRAM;
    s.state();
    assert(s.report.maximum == 1 && s.report.minimum == 100 && s.report.vsync);
    assert(!s.report.presented && forge_streamline_pressure(&s) == 120);
    assert(!s.configureGeneration() && !s.enabled && !s.allocated && frees == 1);
    for (int i = 0; i < 2; ++i) {
        next = sl::Result::eOk;
        for (int j = 0; j < 119; ++j) {
            s.state();
            assert(!s.configureGeneration());
        }
        next = sl::Result::eWarnOutOfVRAM;
        s.state();
        assert(!s.configureGeneration() && modeChanges == 2 && frees == 1);
    }
    next = sl::Result::eOk;
    for (int i = 0; i < 120; ++i) s.state();
    assert(!forge_streamline_pressure(&s) && s.configureGeneration() && modeChanges == 3);

    next = sl::Result::eWarnOutOfVRAM;
    s.state();
    s.camera.generated = 0;
    assert(!s.configureGeneration() && frees == 2);
    next = sl::Result::eOk;
    for (int i = 0; i < 120; ++i) s.state();
    assert(!s.configureGeneration() && modeChanges == 4);

    // Even switching the feature off can report the same budget warning.
    s.camera.generated = 1;
    optionResult = sl::Result::eWarnOutOfVRAM;
    assert(!s.configureGeneration() && !s.enabled && !s.allocated);
    assert(modeChanges == 6 && frees == 3 && forge_streamline_pressure(&s) == 120);
    assert(!s.configureGeneration() && modeChanges == 6 && frees == 3);

    next = sl::Result::eErrorD3DAPI;
    assert(!s.memoryWarning(next));
    assert(protect([&] { s.state(); }) != 0);
    assert(strstr(failure, "slDLSSGGetState"));
    // A warning after evaluation must not discard the recorded command list
    // or break temporal history. A real failure must do both.
    struct Token final : sl::FrameToken {
        operator uint32_t() const override { return 1; }
    } token;
    s.token = &token;
    s.slSetConstants = [](const sl::Constants&, const sl::FrameToken&, const sl::ViewportHandle&) {
        return sl::Result::eOk;
    };
    s.slEvaluateFeature = [](sl::Feature, const sl::FrameToken&, const sl::BaseStructure**,
                             uint32_t, sl::CommandBuffer*) { return next; };
    ForgeDx12Reconstruction input{};
    auto& frame = input.frame;
    Upscaler sr;
    frame.size = sizeof(input);
    frame.version = 2;
    frame.flags = FORGE_DX12_RECONSTRUCT;
    frame.motion = &input; // opaque handle, never dereferenced by these callbacks
    frame.width = frame.output_width = sr.width = sr.dimensions[4] = 1920;
    frame.height = frame.output_height = sr.height = sr.dimensions[5] = 1080;
    frame.current = s.sceneToken = 1;
    s.pressureFrames = 0;
    next = sl::Result::eWarnOutOfVRAM;
    assert(sr.record(s, frame) && sr.previous == 1 && s.pressureFrames == 120);
    next = sl::Result::eErrorNGXFailed;
    frame.current = s.sceneToken = 2;
    assert(!sr.record(s, frame) && !sr.previous && sr.state.evaluations == 1);
    puts("Verified VRAM suspension, recovery, opt-out, reconstruction and fatal status.");
}
