#pragma once
#include <stdint.h>

// Configuration ABI for optional C++ reconstruction modules on Windows x64.
// All strings are borrowed during preparation. Return the recommended input
// size and an opaque session. Configure is called after the frame queue drains.
namespace forge {
struct State {
    uint32_t stage, result, width, height, evaluations, resets;
};
struct Config {
    uint32_t size, mode, width, height, reversed;
    const char* project;
    const wchar_t* directory;
    const wchar_t* cache;
    void* session;
    State state;
};
static_assert(sizeof(State) == 24 && sizeof(Config) == 80);
}
