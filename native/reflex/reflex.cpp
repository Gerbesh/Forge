// Optional NVAPI low-latency bridge. One render thread, one active view.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <dxgi1_6.h>
#include <d3d12.h>
#include <wrl/client.h>
#include <nvapi.h>
#include <cstdint>
#include <new>
#include <cstdio>
#include "forge_renderer.h"

#define EXPORT extern "C" __declspec(dllexport)

namespace {
struct State {
    uint32_t size, mode, interval, stage;
    int32_t error, sleepQuery, latencyQuery;
    uint32_t flags;
    uint64_t id, sleeps, frames, markers;
    uint32_t driverInterval, count;
};
struct Sample {
    uint64_t id, simStart, simEnd, submitStart, submitEnd, presentStart, presentEnd;
    uint64_t driverStart, driverEnd, queueStart, queueEnd, gpuStart, gpuEnd;
};
struct Session {
    Microsoft::WRL::ComPtr<ID3D12Device> device;
    State state{};
    uint64_t first = 0;
    bool configured = false;

    NvAPI_Status configure(uint32_t mode, uint32_t interval) {
        if (mode > 2 || interval > 1000000 || state.stage != 0) return NVAPI_INVALID_ARGUMENT;
        if (configured && mode == state.mode && interval == state.interval) return NVAPI_OK;
        NV_SET_SLEEP_MODE_PARAMS data{};
        data.version = NV_SET_SLEEP_MODE_PARAMS_VER;
        data.bLowLatencyMode = mode != 0;
        data.bLowLatencyBoost = mode == 2;
        data.minimumIntervalUs = interval;
        data.bUseMarkersToOptimize = true;
        auto result = NvAPI_D3D_SetSleepMode(device.Get(), &data);
        if (result == NVAPI_OK) {
            state.mode = mode;
            state.interval = interval;
            configured = true;
        }
        return result;
    }

    bool check(NvAPI_Status result) {
        if (result == NVAPI_OK) return true;
        if (!state.error) state.error = result;
        return false;
    }

    void mark(NV_LATENCY_MARKER_TYPE type) {
        if (state.error) return;
        if (static_cast<uint32_t>(type) != state.stage) {
            check(NVAPI_INVALID_ARGUMENT);
            return;
        }
        NV_LATENCY_MARKER_PARAMS p{};
        p.version = NV_LATENCY_MARKER_PARAMS_VER;
        p.frameID = state.id;
        p.markerType = type;
        if (check(NvAPI_D3D_SetLatencyMarker(device.Get(), &p))) {
            state.markers++;
            if (type == PRESENT_END) {
                state.frames++;
                state.stage = 0;
            } else state.stage++;
        }
    }
};

struct Config {
    uint32_t size, mode, interval, version;
    Session* session;
    char reason[128];

    void fail(const char* operation, NvAPI_Status status) {
        NvAPI_ShortString detail{};
        NvAPI_GetErrorMessage(status, detail);
        std::snprintf(reason, sizeof(reason), "%s (%d) %s", operation, static_cast<int>(status), detail);
    }
};
static_assert(sizeof(State) == 72 && sizeof(Sample) == 104 && sizeof(Config) == 152);
}

// Keep the driver library alive through the final wgpu device release.
// The D3D12 runtime can still call into NVAPI after the last session closes.
EXPORT int32_t forge_reflex_initialize() noexcept { return NvAPI_Initialize(); }
EXPORT int32_t forge_reflex_shutdown() noexcept { return NvAPI_Unload(); }

// Device discovery must not change sleep policy, reserve a session or emit markers.
EXPORT void forge_reflex_probe(int32_t* status, ID3D12Device* device) noexcept {
    if (!device || !status) return;
    NV_GET_SLEEP_STATUS_PARAMS probe{};
    probe.version = NV_GET_SLEEP_STATUS_PARAMS_VER;
    *status = NvAPI_D3D_GetSleepStatus(device, &probe);
}

EXPORT void forge_reflex_prepare(Config* c, ID3D12Device* device) noexcept {
    if (!device || !c || c->size != sizeof(Config) || c->version != 1) return;
    auto s = new (std::nothrow) Session;
    if (s) {
        s->device = device;
        NV_GET_SLEEP_STATUS_PARAMS probe{};
        probe.version = NV_GET_SLEEP_STATUS_PARAMS_VER;
        auto status = NvAPI_D3D_GetSleepStatus(device, &probe);
        if (status == NVAPI_OK) {
            status = s->configure(c->mode, c->interval);
            if (status == NVAPI_OK) {
                c->session = s;
                return;
            }
            c->fail("SetSleepMode", status);
        } else c->fail("GetSleepStatus", status);
        delete s;
    } else c->fail("Session", NVAPI_ERROR);
}

EXPORT int32_t forge_reflex_configure(Session* s, uint32_t mode, uint32_t interval) noexcept {
    return s->configure(mode, interval);
}

EXPORT int32_t forge_reflex_begin(Session* s, uint64_t id) noexcept {
    auto& t = s->state;
    if (t.error) return t.error;
    if (t.stage != 0 || id <= t.id) return NVAPI_INVALID_ARGUMENT;
    if (!s->check(NvAPI_D3D_Sleep(s->device.Get()))) return t.error;
    t.sleeps++;
    t.id = id;
    if (!s->first) s->first = id;
    s->mark(SIMULATION_START);
    return t.error;
}

EXPORT int32_t forge_reflex_submit(Session* s) noexcept {
    s->mark(SIMULATION_END);
    s->mark(RENDERSUBMIT_START);
    return s->state.error;
}

EXPORT void forge_reflex_boundary(void* context, uint64_t id, uint32_t boundary) noexcept {
    auto s = static_cast<Session*>(context);
    if (s->state.id != id || boundary > FORGE_PRESENT_END) {
        s->check(NVAPI_INVALID_ARGUMENT);
        return;
    }
    constexpr NV_LATENCY_MARKER_TYPE types[]{RENDERSUBMIT_END, PRESENT_START, PRESENT_END};
    s->mark(types[boundary]);
}

EXPORT int32_t forge_reflex_read(Session* s, State* out, Sample* samples, uint32_t capacity) noexcept {
    if (!out || out->size != sizeof(State) || !samples || capacity < 64) return NVAPI_INVALID_ARGUMENT;
    *out = s->state;
    out->size = sizeof(State);
    NV_GET_SLEEP_STATUS_PARAMS sleep{};
    sleep.version = NV_GET_SLEEP_STATUS_PARAMS_VER;
    out->sleepQuery = NvAPI_D3D_GetSleepStatus(s->device.Get(), &sleep);
    if (out->sleepQuery == NVAPI_OK) {
        out->flags = (sleep.bLowLatencyMode ? 1u : 0u) | (sleep.bUseGameSleep ? 2u : 0u)
                   | (sleep.bCplVsyncOn ? 4u : 0u) | (sleep.bFsVrr ? 8u : 0u);
        out->driverInterval = sleep.sleepIntervalUs;
    }
    NV_LATENCY_RESULT_PARAMS history{};
    history.version = NV_LATENCY_RESULT_PARAMS_VER;
    out->latencyQuery = NvAPI_D3D_GetLatency(s->device.Get(), &history);
    if (out->latencyQuery == NVAPI_OK) {
        for (const auto& f : history.frameReport) {
            if (out->count >= capacity) break;
            if (!f.frameID || f.frameID < s->first || f.frameID > out->id || !f.simStartTime) continue;
            samples[out->count++] = { f.frameID, f.simStartTime, f.simEndTime,
                f.renderSubmitStartTime, f.renderSubmitEndTime, f.presentStartTime, f.presentEndTime,
                f.driverStartTime, f.driverEndTime, f.osRenderQueueStartTime, f.osRenderQueueEndTime,
                f.gpuRenderStartTime, f.gpuRenderEndTime };
        }
    }
    return NVAPI_OK;
}

EXPORT void forge_reflex_close(Session* s) noexcept {
    if (!s) return;
    NV_SET_SLEEP_MODE_PARAMS data{};
    data.version = NV_SET_SLEEP_MODE_PARAMS_VER;
    NvAPI_D3D_SetSleepMode(s->device.Get(), &data);
    delete s;
}
