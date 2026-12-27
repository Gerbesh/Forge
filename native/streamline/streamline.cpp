#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dxgi1_6.h>
#include <d3d12.h>
#include <wrl/client.h>
#include <string>
#include <atomic>
#include <stdexcept>
#include <cstring>
#include "forge_renderer.h"
#include <cstdint>
#include <cstdio>
#include <sl.h>
#include <sl_dlss_g.h>
#include <sl_dlss.h>
#ifdef FORGE_RAY_RECONSTRUCTION
#include <sl_dlss_d.h>
#endif
#include <memory>
#include <algorithm>
#include "forge_reconstruction.h"
#include <sl_pcl.h>
#include <sl_reflex.h>
#include <sl_security.h>
using Microsoft::WRL::ComPtr;

namespace {
constexpr uint32_t slots = 3;
constexpr auto format = DXGI_FORMAT_R8G8B8A8_UNORM;
std::atomic_flag active = ATOMIC_FLAG_INIT;
thread_local char failure[512]{};

void check(HRESULT value, const char* operation) {
    if (FAILED(value)) throw std::runtime_error(std::string(operation) + " HRESULT " + std::to_string(value));
}
void check(sl::Result value, const char* operation) {
    if (value != sl::Result::eOk) throw std::runtime_error(std::string(operation) + " SL result " + std::to_string(int(value)));
}

template<class F> int protect(F f) noexcept {
    failure[0] = 0;
    try { f(); return 0; }
    catch (const std::exception& e) { snprintf(failure, sizeof(failure), "%s", e.what()); }
    catch (...) { strcpy_s(failure, "Unknown Streamline error"); }
    return 1;
}

// Row-major camera data, without temporal jitter.
struct Camera {
    float projection[16], inverse[16], toPrevious[16], toCurrent[16], camera[16];
    float nearPlane, farPlane, fov, aspect, jitterX, jitterY;
    uint32_t reverse, ortho, reset, generated, sync;
};
struct Report {
    uint32_t status, presented, maximum, minimum, vsync;
};

// The scene recorder only borrows a live session on its presenting thread.
// It cannot initialize another copy of NGX or call SL from a loading worker.
struct Session;
struct Upscaler;
thread_local Session* currentSession{};
struct Session {
    Upscaler* upscaler{};
    uint64_t sceneToken{};
    HMODULE library{};
    std::wstring root;
    std::string id;
    bool started{}, configured{}, enabled{}, sync{};
    bool allocated{}, keepWhileIdle{};
    sl::FrameToken* token{};
    HWND window{};
    uint32_t width{}, height{}, viewWidth{}, viewHeight{}, viewX{}, viewY{}, multiplier{};
    uint64_t serial{}, retire[slots]{};
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12Fence> fence;
    ComPtr<IDXGISwapChain4> swap;
    ComPtr<ID3D12CommandAllocator> allocators[slots];
    ComPtr<ID3D12GraphicsCommandList> list;
    Report report{};
    uint32_t pressureFrames{};
    Camera camera{};

#define FUNCTION(name) PFun_##name* name{}
    FUNCTION(slInit);
    FUNCTION(slShutdown);
    FUNCTION(slGetFeatureFunction);
    FUNCTION(slSetD3DDevice);
    FUNCTION(slIsFeatureSupported);
    FUNCTION(slUpgradeInterface);
    FUNCTION(slGetNewFrameToken);
    FUNCTION(slSetTagForFrame);
    FUNCTION(slSetConstants);
    FUNCTION(slEvaluateFeature);
    FUNCTION(slFreeResources);
    FUNCTION(slDLSSGetOptimalSettings);
    FUNCTION(slDLSSSetOptions);
#ifdef FORGE_RAY_RECONSTRUCTION
    FUNCTION(slDLSSDGetOptimalSettings);
    FUNCTION(slDLSSDSetOptions);
#endif
    FUNCTION(slDLSSGGetState);
    FUNCTION(slDLSSGSetOptions);
    FUNCTION(slPCLSetMarker);
    FUNCTION(slReflexSleep);
    FUNCTION(slReflexSetOptions);
#undef FUNCTION

    void start(const wchar_t* directory, const char* project) {
        root = directory;
        id = project;
        auto path = root + L"\\sl.interposer.dll";
        if (!sl::security::verifyEmbeddedSignature(path.c_str()))
            throw std::runtime_error("Invalid NVIDIA interposer signature");
        library = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
        if (!library) throw std::runtime_error("Cannot load Streamline interposer");
#define LOAD(name) name = reinterpret_cast<PFun_##name*>(GetProcAddress(library, #name)); \
    if (!name) throw std::runtime_error("Missing export " #name)
#pragma warning(push)
#pragma warning(disable:4191)
        LOAD(slInit);
        LOAD(slShutdown);
        LOAD(slGetFeatureFunction);
        LOAD(slSetD3DDevice);
        LOAD(slIsFeatureSupported);
        LOAD(slUpgradeInterface);
        LOAD(slGetNewFrameToken);
        LOAD(slSetTagForFrame);
        LOAD(slSetConstants);
        LOAD(slEvaluateFeature);
        LOAD(slFreeResources);
#pragma warning(pop)
#undef LOAD
        sl::Preferences p{};
        p.flags = sl::PreferenceFlags::eDisableCLStateTracking | sl::PreferenceFlags::eUseManualHooking |
                  sl::PreferenceFlags::eUseDXGIFactoryProxy | sl::PreferenceFlags::eUseFrameBasedResourceTagging;
        sl::Feature features[] = {sl::kFeatureDLSS_G, sl::kFeatureReflex, sl::kFeaturePCL, sl::kFeatureDLSS,
#ifdef FORGE_RAY_RECONSTRUCTION
            sl::kFeatureDLSS_RR,
#endif
        };
        p.featuresToLoad = features;
        p.numFeaturesToLoad = _countof(features);
        p.engineVersion = "0.4.0";
        p.projectId = id.c_str();
        const wchar_t* folder = root.c_str();
        p.pathsToPlugins = &folder;
        p.numPathsToPlugins = 1;
        p.showConsole = false;
        p.logMessageCallback = +[](sl::LogType level, const char* msg) {
            if (level != sl::LogType::eInfo) OutputDebugStringA(msg);
        };
        check(slInit(p, sl::kSDKVersion), "slInit");
        started = true;
    }

    // Only use for operations that can complete with a budget warning.
    // Never swallow a device, feature creation or integration error.
    bool memoryWarning(sl::Result result) {
        if (result != sl::Result::eWarnOutOfVRAM) return false;
        pressureFrames = 120;
        return true;
    }

    void state() {
        sl::DLSSGState s{};
        auto result = slDLSSGGetState(0, s, nullptr);
        if (memoryWarning(result)) {
            // Present has already succeeded. A warning can leave the state
            // incomplete. Keep known device limits but never reuse the last
            // frame's counters or infer a generated frame.
            if (!report.maximum && s.numFramesToGenerateMax)
                report = {0, 0, s.numFramesToGenerateMax, s.minWidthOrHeight,
                          uint32_t(s.bIsVsyncSupportAvailable == sl::eTrue)};
            report.status = uint32_t(s.status);
            report.presented = 0;
            return;
        }
        check(result, "slDLSSGGetState");
        if (pressureFrames) --pressureFrames;
        report = {uint32_t(s.status), s.numFramesActuallyPresented, s.numFramesToGenerateMax,
                  s.minWidthOrHeight, uint32_t(s.bIsVsyncSupportAvailable == sl::eTrue)};
    }

    void attach(ID3D12Device* d, HWND hwnd, uint32_t limit) {
        if (device || !IsWindow(hwnd)) throw std::runtime_error("Expected a new session and a valid HWND");
        auto luid = d->GetAdapterLuid();
        sl::AdapterInfo a{};
        a.deviceLUID = reinterpret_cast<uint8_t*>(&luid);
        a.deviceLUIDSizeInBytes = sizeof(luid);
        check(slIsFeatureSupported(sl::kFeatureDLSS_G, a), "DLSS Frame Generation support");
        check(slIsFeatureSupported(sl::kFeatureReflex, a), "Reflex support");
        check(slSetD3DDevice(d), "slSetD3DDevice");
        device = d;
        window = hwnd;
#define FEATURE(id, name) check(slGetFeatureFunction(sl::kFeature##id, #name, reinterpret_cast<void*&>(name)), #name)
        FEATURE(DLSS_G, slDLSSGGetState);
        FEATURE(DLSS_G, slDLSSGSetOptions);
        FEATURE(PCL, slPCLSetMarker);
        FEATURE(Reflex, slReflexSleep);
        FEATURE(Reflex, slReflexSetOptions);
        if (slIsFeatureSupported(sl::kFeatureDLSS, a) == sl::Result::eOk) {
            FEATURE(DLSS, slDLSSGetOptimalSettings);
            FEATURE(DLSS, slDLSSSetOptions);
        }
#ifdef FORGE_RAY_RECONSTRUCTION
        if (slIsFeatureSupported(sl::kFeatureDLSS_RR, a) == sl::Result::eOk) {
            FEATURE(DLSS_RR, slDLSSDGetOptimalSettings);
            FEATURE(DLSS_RR, slDLSSDSetOptions);
        }
#endif
#undef FEATURE
        state();
        if (!report.maximum) throw std::runtime_error("No generated frames supported on this device");
        sl::ReflexOptions opts{};
        opts.mode = sl::ReflexMode::eLowLatency;
        opts.frameLimitUs = limit;
        check(slReflexSetOptions(opts), "slReflexSetOptions");
        check(d->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&fence)), "CreateFence");
        for (auto& allocator : allocators)
            check(d->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator)), "CreateCommandAllocator");
    }

    void mark(sl::PCLMarker marker) { check(slPCLSetMarker(marker, *token), "slPCLSetMarker"); }
    void begin() {
        if (!window) throw std::runtime_error("No display window");
        sceneToken = 0;
        check(slGetNewFrameToken(token, nullptr), "slGetNewFrameToken");
        check(slReflexSleep(*token), "slReflexSleep");
        mark(sl::PCLMarker::eSimulationStart);
    }

    void wait(uint64_t value) {
        if (fence->GetCompletedValue() < value)
            check(fence->SetEventOnCompletion(value, nullptr), "Wait for presentation queue");
    }
    void drain() {
        if (queue) {
            check(queue->Signal(fence.Get(), ++serial), "Signal presentation fence");
            wait(serial);
        }
    }

    void mode(bool on) {
        sl::DLSSGOptions o{};
        o.mode = on ? sl::DLSSGMode::eOn : sl::DLSSGMode::eOff;
        // Switching to Off normally evicts the interpolation workload. A
        // motionless tick should not pay setup again on the next camera move.
        o.flags = sl::DLSSGFlags::eRetainResourcesWhenOff;
        o.numFramesToGenerate = on ? camera.generated : 1;
        if (on && (camera.generated > report.maximum || viewWidth < report.minimum || viewHeight < report.minimum))
            throw std::runtime_error("Unsupported DLSS-G multiplier or viewport");
        if (on && camera.sync && !report.vsync)
            throw std::runtime_error("VSync unavailable with DLSS-G");
        o.numBackBuffers = slots;
        o.mvecDepthWidth = o.colorWidth = viewWidth;
        o.mvecDepthHeight = o.colorHeight = viewHeight;
        o.colorBufferFormat = o.hudLessBufferFormat = o.uiBufferFormat = format;
        o.depthBufferFormat = DXGI_FORMAT_R32_FLOAT;
        o.mvecBufferFormat = DXGI_FORMAT_R16G16_FLOAT;
        o.enableUserInterfaceRecomposition = sl::eTrue;
        o.queueParallelismMode = sl::DLSSGQueueParallelismMode::eBlockPresentingClientQueue;
        const auto result = slDLSSGSetOptions(0, o);
        if (!memoryWarning(result)) check(result, "slDLSSGSetOptions");
        multiplier = on ? camera.generated : 0;
        sync = camera.sync != 0;
        enabled = on;
        if (on) allocated = true;
        configured = true;
    }

    void releaseGeneration(bool flush = false) {
        if (enabled) mode(false);
        if (flush || allocated) drain();
        if (!allocated) return;
        const auto result = slFreeResources(sl::kFeatureDLSS_G, 0);
        if (!memoryWarning(result)) check(result, "Release DLSS-G");
        allocated = false;
    }

    bool configureGeneration() {
        // Suppress only interpolation until the SDK reports sustained recovery.
        // Respect the original request when resuming, including a user opt-out.
        const uint32_t requested = pressureFrames ? 0 : camera.generated;
        if (!configured || multiplier != requested || sync != (camera.sync != 0)) {
            mode(requested != 0);
            camera.reset = 1;
        }
        // A request to turn generation on can itself raise the warning.
        // In that case turn it off before tagging this frame.
        if (pressureFrames || (!requested && !keepWhileIdle)) releaseGeneration();
        return enabled;
    }

    void create() {
        IDXGIFactory2* raw{};
        check(CreateDXGIFactory2(0, IID_PPV_ARGS(&raw)), "CreateDXGIFactory2");
        auto upgraded = slUpgradeInterface(reinterpret_cast<void**>(&raw));
        ComPtr<IDXGIFactory2> factory;
        factory.Attach(raw);
        check(upgraded, "Streamline DXGI factory");
        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = width;
        desc.Height = height;
        desc.Format = format;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = slots;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        ComPtr<IDXGISwapChain1> chain;
        check(factory->CreateSwapChainForHwnd(queue.Get(), window, &desc, nullptr, nullptr, &chain), "CreateSwapChainForHwnd");
        check(chain.As(&swap), "IDXGISwapChain4");
        factory->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
    }

    sl::Constants cameraConstants() const {
        const auto& c = camera;
        sl::Constants constants{};
        memcpy(&constants.cameraViewToClip, c.projection, sizeof(c.projection));
        memcpy(&constants.clipToCameraView, c.inverse, sizeof(c.inverse));
        memcpy(&constants.clipToPrevClip, c.toPrevious, sizeof(c.toPrevious));
        memcpy(&constants.prevClipToClip, c.toCurrent, sizeof(c.toCurrent));
        constants.jitterOffset = {c.jitterX, c.jitterY};
        constants.mvecScale = {1, 1};
        constants.cameraPinholeOffset = {0, 0};
        const auto* v = c.camera;
        constants.cameraPos = {v[12], v[13], v[14]};
        constants.cameraRight = {v[0], v[1], v[2]};
        constants.cameraUp = {v[4], v[5], v[6]};
        constants.cameraFwd = {-v[8], -v[9], -v[10]};
        constants.cameraNear = c.nearPlane;
        constants.cameraFar = c.farPlane;
        constants.cameraFOV = c.fov;
        constants.cameraAspectRatio = c.aspect;
        constants.depthInverted = c.reverse ? sl::eTrue : sl::eFalse;
        constants.orthographicProjection = c.ortho ? sl::eTrue : sl::eFalse;
        constants.cameraMotionIncluded = sl::eTrue;
        constants.motionVectors3D = sl::eFalse;
        constants.reset = c.reset ? sl::eTrue : sl::eFalse;
        return constants;
    }

    void tag(const ForgeDx12DisplayFrame& f) {
        check(slSetConstants(cameraConstants(), *token, 0), "slSetConstants");
        auto texture = [](void* p) {
            return sl::Resource(sl::ResourceType::eTex2d, p, D3D12_RESOURCE_STATE_RENDER_TARGET);
        };
        auto depth = texture(f.depth), velocity = texture(f.motion), scene = texture(f.hudless), ui = texture(f.ui);
        const sl::Extent extent{f.y, f.x, viewWidth, viewHeight};
        constexpr auto until = sl::ResourceLifecycle::eValidUntilPresent;
        sl::ResourceTag tags[] = {
            {&depth, sl::kBufferTypeDepth, until, &extent},
            {&velocity, sl::kBufferTypeMotionVectors, until, &extent},
            {&scene, sl::kBufferTypeHUDLessColor, until, &extent},
            {&ui, sl::kBufferTypeUIColorAndAlpha, until, &extent},
            {nullptr, sl::kBufferTypeBackbuffer, {}, &extent}
        };
        check(slSetTagForFrame(*token, 0, tags, _countof(tags), list.Get()), "slSetTagForFrame");
    }

    void present(const ForgeDx12DisplayFrame& frame) {
        if (frame.version != 1 || frame.size != sizeof(frame) || device.Get() != frame.device ||
            (queue && queue.Get() != frame.queue)) throw std::runtime_error("Mismatched display device or ABI");
        if (!queue) queue = static_cast<ID3D12CommandQueue*>(frame.queue);
        const bool resized = width != frame.width || height != frame.height;
        if (resized || viewWidth != frame.viewport_width || viewHeight != frame.viewport_height) {
            releaseGeneration(true);
            width = frame.width;
            height = frame.height;
            viewWidth = frame.viewport_width;
            viewHeight = frame.viewport_height;
            if (!swap) create();
            else if (resized)
                check(swap->ResizeBuffers(slots, width, height, format, 0), "ResizeBuffers");
            configured = false;
            camera.reset = 1;
        }
        if (viewX != frame.x || viewY != frame.y) {
            viewX = frame.x;
            viewY = frame.y;
            camera.reset = 1;
        }
        const bool on = configureGeneration();
        auto index = swap->GetCurrentBackBufferIndex();
        if (index >= slots) throw std::runtime_error("Invalid Streamline back buffer");
        wait(retire[index]);
        auto allocator = allocators[index].Get();
        check(allocator->Reset(), "Reset allocator");
        if (list) check(list->Reset(allocator, nullptr), "Reset display list");
        else check(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator, nullptr, IID_PPV_ARGS(&list)),
                   "CreateCommandList");
        ComPtr<ID3D12Resource> target;
        check(swap->GetBuffer(index, IID_PPV_ARGS(&target)), "GetBuffer");
        auto source = static_cast<ID3D12Resource*>(frame.color);
        D3D12_RESOURCE_BARRIER barriers[2]{};
        barriers[0].Transition = {source, 0, D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_COPY_SOURCE};
        barriers[1].Transition = {target.Get(), 0, D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_COPY_DEST};
        list->ResourceBarrier(2, barriers);
        list->CopyResource(target.Get(), source);
        for (auto& b : barriers) std::swap(b.Transition.StateBefore, b.Transition.StateAfter);
        list->ResourceBarrier(2, barriers);
        if (on) tag(frame);
        check(list->Close(), "Close display list");
        ID3D12CommandList* lists[] = {list.Get()};
        queue->ExecuteCommandLists(1, lists);
        check(queue->Signal(fence.Get(), ++serial), "Signal display fence");
        retire[index] = serial;
        mark(sl::PCLMarker::eRenderSubmitEnd);
        mark(sl::PCLMarker::ePresentStart);
        auto result = swap->Present(camera.sync, 0);
        mark(sl::PCLMarker::ePresentEnd);
        check(result, "Present");
        state();
        token = nullptr;
    }

    ~Session() {
        if (currentSession == this) currentSession = nullptr;
        protect([&] { releaseGeneration(true); });
        swap.Reset();
        if (started) slShutdown();
        if (library) FreeLibrary(library);
    }
};
}

#define API extern "C" __declspec(dllexport)
API uint32_t forge_streamline_version() { return 1; }
API const char* forge_streamline_error() { return failure; }
API Session* forge_streamline_start(const wchar_t* directory, const char* project) {
    if (active.test_and_set()) {
        strcpy_s(failure, "A Streamline session is already running");
        return nullptr;
    }
    Session* s{};
    int result = protect([&] {
        s = new Session();
        s->start(directory, project);
    });
    // The security header and the interposer both print signature diagnostics
    // through the shared CRT. Finish those lines before the host's JSON report.
    std::fflush(stdout);
    if (result) {
        delete s;
        active.clear();
        return nullptr;
    }
    return s;
}
API void forge_streamline_stop(Session* s) {
    delete s;
    active.clear();
}
API int forge_streamline_attach(Session* s, void* device, HWND window, uint32_t limit) {
    return protect([&] {
        s->attach(static_cast<ID3D12Device*>(device), window, limit);
        currentSession = s;
    });
}
API int forge_streamline_begin(Session* s) {
    return protect([&] { s->begin(); });
}
API int forge_streamline_render(Session* s) {
    return protect([&] {
        s->mark(sl::PCLMarker::eSimulationEnd);
        s->mark(sl::PCLMarker::eRenderSubmitStart);
    });
}
API void forge_streamline_camera(Session* s, const Camera* data) {
    s->camera = *data;
    s->keepWhileIdle = false;
}
API void forge_streamline_camera_v2(Session* s, const Camera* data, uint32_t keepWhileIdle) {
    s->camera = *data;
    s->keepWhileIdle = keepWhileIdle != 0;
}
API void forge_streamline_scene(Session* s, const Camera* data, uint64_t token) {
    s->camera = *data;
    s->sceneToken = token;
}
API int forge_streamline_present(void* context, const ForgeDx12DisplayFrame* frame) {
    return protect([&] { static_cast<Session*>(context)->present(*frame); });
}
API int forge_streamline_pause(Session* s) {
    return protect([&] {
        s->releaseGeneration(true);
    });
}
// A scene change can remove the view during simulation. Close only the
// interval we opened. No Present or fabricated frame markers on cancellation.
API int forge_streamline_cancel(Session* s, uint32_t rendering) {
    return protect([&] {
        if (!s->token) throw std::runtime_error("No Streamline frame to cancel");
        s->mark(rendering ? sl::PCLMarker::eRenderSubmitEnd : sl::PCLMarker::eSimulationEnd);
        s->token = nullptr;
        s->sceneToken = 0;
    });
}
// A paused flip chain still owns its HWND. Give it back to the host without
// destroying the device, the DLSS viewport or the Reflex session.
API int forge_streamline_window(Session* s, HWND hwnd) {
    return protect([&] {
        if (!s->device || s->token || (hwnd && !IsWindow(hwnd)))
            throw std::runtime_error("Switch the display window between frames");
        s->releaseGeneration(true);
        s->swap.Reset();
        s->window = hwnd;
        s->configured = false;
        s->width = s->height = s->viewWidth = s->viewHeight = 0;
        s->viewX = s->viewY = 0;
        s->sceneToken = 0;
    });
}
API void forge_streamline_report(Session* s, Report* output) { *output = s->report; }
API uint32_t forge_streamline_pressure(Session* s) { return s->pressureFrames; }

#include "dlss.inl"
