#include "audiohd_dsp.h"
#include "presets.hpp"

#include <cmath>
#include <limits>

struct audiohd_handle { audiohd::Chain chain; };

uint32_t audiohd_abi_version(void) { return 1; }

audiohd_handle* audiohd_create(uint32_t rate, uint32_t channels, const char* preset) {
    if (!preset) return nullptr;
    try {
        return new audiohd_handle{audiohd::Chain(rate, channels, audiohd::referencePreset(preset))};
    } catch (...) {
        return nullptr;
    }
}

uint32_t audiohd_latency_frames(const audiohd_handle* handle) {
    return handle ? handle->chain.latencyFrames() : 0;
}

int audiohd_set_param(audiohd_handle* handle, enum audiohd_param parameter, float value) {
    if (!handle || !std::isfinite(value)) return -1;
    switch (parameter) {
    case AUDIOHD_BYPASS: handle->chain.setBypass(value != 0); break;
    case AUDIOHD_TRIM_DB: handle->chain.setTrim(value); break;
    case AUDIOHD_FOOTSTEPS: handle->chain.setFootsteps(value); break;
    default: return -1;
    }
    return 0;
}

int audiohd_process(audiohd_handle* handle, const float* in, float* out, size_t frames) {
    if (!handle || frames > std::numeric_limits<size_t>::max() / (2 * sizeof(float))) return -1;
    if (frames == 0) return 0;
    if (!in || !out) return -1;
    handle->chain.process(in, out, frames);
    return 0;
}

void audiohd_destroy(audiohd_handle* handle) { delete handle; }
