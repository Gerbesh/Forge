#pragma once
#include <condition_variable>
#include <mutex>
#include <thread>

namespace forge::xess {
// The host serializes operations per session but may switch caller threads.
// Keep every XeSS API call on one thread for the entire context lifetime.
// The caller owns the command buffer and waits until recording is finished.
// The exchange uses a borrowed stack closure, with no allocation per frame.
class Owner {
    std::mutex mutex;
    std::condition_variable changed;
    void (*invoke)(void*){};
    void* argument{};
    bool done{};
    std::thread thread;
    void loop() {
        std::unique_lock lock(mutex);
        for (;;) {
            changed.wait(lock,[this]{ return done || invoke; });
            if (done) return;
            invoke(argument);
            invoke=nullptr;
            argument=nullptr;
            changed.notify_one();
        }
    }
public:
    Owner() : thread([this]{ loop(); }) {}
    ~Owner() {
        {
            std::lock_guard lock(mutex);
            done=true;
        }
        changed.notify_one();
        thread.join();
    }
    template<typename F> bool call(F job) {
        bool ok=false;
        auto work=[&]() noexcept {
            try { ok=job(); } catch (...) { ok=false; }
        };
        std::unique_lock lock(mutex);
        argument=&work;
        invoke=[](void* p){ (*static_cast<decltype(work)*>(p))(); };
        changed.notify_one();
        changed.wait(lock,[this]{ return !invoke; });
        return ok;
    }
};
} // namespace forge::xess
