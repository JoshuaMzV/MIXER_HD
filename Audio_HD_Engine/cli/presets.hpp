#pragma once
#include <audiohd/dsp.hpp>
#include <string_view>

namespace audiohd {
ChainSettings referencePreset(std::string_view id);
}
