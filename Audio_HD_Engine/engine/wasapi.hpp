#pragma once

#include "mic_pipeline.hpp"

#include <atomic>
#include <string>

namespace audiohd::engine {

struct EngineIpcState;
struct SharedMeters;

struct RouteOptions {
    std::wstring input;
    std::wstring output;
    unsigned seconds = 0;
    bool latencyReference = false;
    MicSettings microphone{};
    EngineIpcState* ipc = nullptr;
    void* externalStopEvent = nullptr;
    SharedMeters* externalMeters = nullptr;
};

struct GameRouteOptions {
    std::wstring input, output, microphoneOutput, recordInput, traceFifo;
    std::string preset = "competitive-fps";
    unsigned seconds = 0;
    bool gameOnly = false;
    bool bypass = false;
    bool minimumLatency = false;
    EngineIpcState* ipc = nullptr;
    void* externalStopEvent = nullptr;
    SharedMeters* externalMeters = nullptr;
};

void listDevices();
int runRoute(const RouteOptions& options);
int runGameRoute(const GameRouteOptions& options);
int runServeMode();

} // namespace audiohd::engine
