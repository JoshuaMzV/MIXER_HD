#pragma once

#include <windows.h>
#include <aclapi.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <map>
#include <mutex>
#include <sstream>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace audiohd::engine {

inline constexpr wchar_t ipcPipeName[] = L"\\\\.\\pipe\\AudioHD.Engine";
inline constexpr wchar_t metersMapName[] = L"Local\\AudioHD.Meters";
inline constexpr std::size_t maxIpcLineBytes = 64 * 1024;

struct SharedMeters {
    std::uint32_t version = 1;
    std::uint32_t sequence = 0; // Impar mientras se escribe (seqlock)
    float gameInputPeakL = 0.0f;
    float gameInputPeakR = 0.0f;
    float gameOutputPeakL = 0.0f;
    float gameOutputPeakR = 0.0f;
    float gameRmsL = 0.0f;
    float gameRmsR = 0.0f;
    float gameGainReductionDb = 0.0f;
    float gameOutputLufs = -70.0f;
    float micInputPeak = 0.0f;
    float micOutputPeak = 0.0f;
    float micRms = 0.0f;
    float micGainReductionDb = 0.0f;
    std::uint64_t timestampMs = 0;
};

class SharedMetersWriter {
public:
    explicit SharedMetersWriter(const wchar_t* mapName = metersMapName) noexcept {
        mapping_ = CreateFileMappingW(INVALID_HANDLE_VALUE, nullptr, PAGE_READWRITE, 0,
            sizeof(SharedMeters), mapName);
        if (mapping_) {
            view_ = static_cast<SharedMeters*>(MapViewOfFile(mapping_, FILE_MAP_WRITE, 0, 0, sizeof(SharedMeters)));
            if (view_) {
                *view_ = SharedMeters{};
            }
        }
    }

    ~SharedMetersWriter() {
        if (view_) UnmapViewOfFile(view_);
        if (mapping_) CloseHandle(mapping_);
    }

    SharedMetersWriter(const SharedMetersWriter&) = delete;
    SharedMetersWriter& operator=(const SharedMetersWriter&) = delete;

    // Actualiza la memoria compartida con seqlock como máximo a 30 Hz (>= 33 ms).
    void publish(const SharedMeters& meters, std::uint64_t nowMs) noexcept {
        if (!view_) return;
        if (lastPublishMs_ != 0 && nowMs - lastPublishMs_ < 33) return;
        lastPublishMs_ = nowMs;

        auto* seqPtr = reinterpret_cast<std::atomic<std::uint32_t>*>(&view_->sequence);
        const std::uint32_t oddSeq = seq_ + 1;
        seqPtr->store(oddSeq, std::memory_order_release);
        std::atomic_thread_fence(std::memory_order_release);

        view_->version = 1;
        view_->gameInputPeakL = meters.gameInputPeakL;
        view_->gameInputPeakR = meters.gameInputPeakR;
        view_->gameOutputPeakL = meters.gameOutputPeakL;
        view_->gameOutputPeakR = meters.gameOutputPeakR;
        view_->gameRmsL = meters.gameRmsL;
        view_->gameRmsR = meters.gameRmsR;
        view_->gameGainReductionDb = meters.gameGainReductionDb;
        view_->gameOutputLufs = meters.gameOutputLufs;
        view_->micInputPeak = meters.micInputPeak;
        view_->micOutputPeak = meters.micOutputPeak;
        view_->micRms = meters.micRms;
        view_->micGainReductionDb = meters.micGainReductionDb;
        view_->timestampMs = nowMs;

        std::atomic_thread_fence(std::memory_order_release);
        seq_ = oddSeq + 1;
        seqPtr->store(seq_, std::memory_order_release);
    }

private:
    HANDLE mapping_ = nullptr;
    SharedMeters* view_ = nullptr;
    std::uint32_t seq_ = 0;
    std::uint64_t lastPublishMs_ = 0;
};

struct RouteConfig {
    bool active = false;
    std::string input;
    std::string output;
    std::string inputId;
    std::string outputId;
    std::string preset = "competitive-fps";
    std::string latencyMode = "stable";
};

struct RouteHealth {
    std::atomic<std::uint64_t> underruns{0};
    std::atomic<std::uint64_t> hardGaps{0};
    std::atomic<std::uint64_t> concealedEvents{0};
    std::atomic<std::uint64_t> dfnFallbackBlocks{0};
    std::atomic<float> engineP50Ms{0.0f};
    std::atomic<float> engineP95Ms{0.0f};
    std::atomic<float> dspBlockMaxMs{0.0f};
    std::atomic<float> algoLatencyMs{0.0f};
    std::atomic<unsigned> reservePercentile{99};
    std::atomic<float> reserveMs{0.0f};
    std::atomic<int> deviceState{0}; // 0 = ok, 1 = missing, 2 = reopening
    std::atomic<int> phase{0};       // 0 = stopped, 1 = starting, 2 = running, 3 = failed
    std::atomic<std::uint64_t> generation{0};
    std::string lastError;

    void reset() noexcept {
        underruns.store(0, std::memory_order_relaxed);
        hardGaps.store(0, std::memory_order_relaxed);
        concealedEvents.store(0, std::memory_order_relaxed);
        dfnFallbackBlocks.store(0, std::memory_order_relaxed);
        engineP50Ms.store(0.0f, std::memory_order_relaxed);
        engineP95Ms.store(0.0f, std::memory_order_relaxed);
        dspBlockMaxMs.store(0.0f, std::memory_order_relaxed);
        algoLatencyMs.store(0.0f, std::memory_order_relaxed);
        reservePercentile.store(99, std::memory_order_relaxed);
        reserveMs.store(0.0f, std::memory_order_relaxed);
        deviceState.store(0, std::memory_order_relaxed);
    }
};

struct EngineIpcState {
    std::atomic<bool> running{true};
    std::atomic<bool> supervisorActive{false};
    std::atomic<bool> pipeConflict{false};
    std::atomic<bool> gameBypass{false};
    std::atomic<bool> micBypass{false};
    std::atomic<int> micCleanState{0}; // 0 = standard, 1 = loading, 2 = max
    std::atomic<void*> dfnMaxPtr{nullptr};
    std::atomic<bool> dfnLoadFailed{false};
    std::atomic<float> micDfnCpuPct{0.0f};
    std::atomic<float> gameTrimDb{0.0f};
    std::atomic<float> gameFootsteps{50.0f};
    std::atomic<float> gameBass{0.0f};
    std::atomic<float> gameClarity{0.0f};
    std::atomic<float> gameGunshots{0.0f};
    std::atomic<float> gameJumpscare{0.0f};
    std::atomic<float> micTrimDb{0.0f};
    std::atomic<float> micThresholdDb{-42.0f};
    std::atomic<float> micGateHoldMs{120.0f};
    std::atomic<bool> micEqEnabled{true};
    std::atomic<float> micHighPassHz{85.0f};
    std::atomic<float> micBodyDb{0.0f};
    std::atomic<float> micPresenceDb{3.0f};
    std::atomic<int> presetVersion{0};
    std::atomic<int> paramVersion{0};
    std::atomic<int> routeControlVersion{0};

    std::atomic<bool> gameRouteRunning{false};
    std::atomic<bool> micRouteRunning{false};
    std::atomic<bool> gameRouteDesired{false};
    std::atomic<bool> micRouteDesired{false};

    RouteHealth gameHealth;
    RouteHealth micHealth;

    std::mutex metaMutex;
    std::string preset = "competitive-fps";
    std::string latencyMode = "stable";
    std::string dfnLastError;
    RouteConfig gameConfig;
    RouteConfig micConfig;

    std::function<std::string()> listDevicesCallback;
    std::function<std::string(const std::string&, const std::string&, const std::string&, const std::string&, const std::string&)> validateRouteCallback;
    std::function<bool()> canLoadDfnCallback;
    std::function<void*()> createDfnCallback;
    std::function<void(void*)> destroyDfnCallback;

    std::mutex dfnLoaderMutex;
    std::jthread dfnLoaderThread;

    ~EngineIpcState() {
        if (dfnLoaderThread.joinable()) dfnLoaderThread.join();
        if (void* p = dfnMaxPtr.exchange(nullptr, std::memory_order_acq_rel)) {
            if (destroyDfnCallback) destroyDfnCallback(p);
        }
    }
};

namespace json {

struct Value {
    enum class Type { Null, Bool, Number, String, Object, Array };
    Type type = Type::Null;
    bool boolVal = false;
    double numVal = 0.0;
    std::string strVal;
    std::map<std::string, Value> objVal;
    std::vector<Value> arrVal;
};

class Parser {
public:
    explicit Parser(std::string_view input) : s_(input) {}

    bool parse(Value& out) {
        if (s_.size() >= 3 &&
            static_cast<unsigned char>(s_[0]) == 0xEF &&
            static_cast<unsigned char>(s_[1]) == 0xBB &&
            static_cast<unsigned char>(s_[2]) == 0xBF) {
            pos_ = 3;
        }
        skipWs();
        if (!parseValue(out)) return false;
        skipWs();
        return pos_ == s_.size();
    }

private:
    void skipWs() noexcept {
        while (pos_ < s_.size() && (s_[pos_] == ' ' || s_[pos_] == '\t' || s_[pos_] == '\r' || s_[pos_] == '\n'))
            ++pos_;
    }

    bool parseValue(Value& out) {
        if (depth_ > 16) return false;
        skipWs();
        if (pos_ >= s_.size()) return false;
        const char c = s_[pos_];
        if (c == '{') return parseObject(out);
        if (c == '[') return parseArray(out);
        if (c == '"') {
            out = Value{};
            out.type = Value::Type::String;
            return parseString(out.strVal);
        }
        if (c == 't' && s_.substr(pos_, 4) == "true") {
            pos_ += 4;
            out = Value{};
            out.type = Value::Type::Bool;
            out.boolVal = true;
            return true;
        }
        if (c == 'f' && s_.substr(pos_, 5) == "false") {
            pos_ += 5;
            out = Value{};
            out.type = Value::Type::Bool;
            out.boolVal = false;
            return true;
        }
        if (c == 'n' && s_.substr(pos_, 4) == "null") {
            pos_ += 4;
            out = Value{};
            out.type = Value::Type::Null;
            return true;
        }
        if (c == '-' || (c >= '0' && c <= '9')) return parseNumber(out);
        return false;
    }

    bool parseString(std::string& out) {
        if (pos_ >= s_.size() || s_[pos_] != '"') return false;
        ++pos_;
        out.clear();
        while (pos_ < s_.size()) {
            const char c = s_[pos_++];
            if (c == '"') return true;
            if (static_cast<unsigned char>(c) < 0x20) return false;
            if (c == '\\') {
                if (pos_ >= s_.size()) return false;
                const char esc = s_[pos_++];
                switch (esc) {
                case '"': out.push_back('"'); break;
                case '\\': out.push_back('\\'); break;
                case '/': out.push_back('/'); break;
                case 'b': out.push_back('\b'); break;
                case 'f': out.push_back('\f'); break;
                case 'n': out.push_back('\n'); break;
                case 'r': out.push_back('\r'); break;
                case 't': out.push_back('\t'); break;
                case 'u': {
                    auto parseHex4 = [&](std::uint32_t& code) -> bool {
                        if (pos_ + 4 > s_.size()) return false;
                        code = 0;
                        for (int k = 0; k < 4; ++k) {
                            const char h = s_[pos_++];
                            code <<= 4;
                            if (h >= '0' && h <= '9') code |= static_cast<std::uint32_t>(h - '0');
                            else if (h >= 'a' && h <= 'f') code |= static_cast<std::uint32_t>(h - 'a' + 10);
                            else if (h >= 'A' && h <= 'F') code |= static_cast<std::uint32_t>(h - 'A' + 10);
                            else return false;
                        }
                        return true;
                    };
                    std::uint32_t cp = 0;
                    if (!parseHex4(cp)) return false;
                    if (cp >= 0xD800 && cp <= 0xDBFF) {
                        if (pos_ + 2 > s_.size() || s_[pos_] != '\\' || s_[pos_ + 1] != 'u') return false;
                        pos_ += 2;
                        std::uint32_t low = 0;
                        if (!parseHex4(low) || low < 0xDC00 || low > 0xDFFF) return false;
                        cp = 0x10000 + (((cp - 0xD800) << 10) | (low - 0xDC00));
                    } else if (cp >= 0xDC00 && cp <= 0xDFFF) {
                        return false;
                    }
                    if (cp <= 0x7F) {
                        out.push_back(static_cast<char>(cp));
                    } else if (cp <= 0x7FF) {
                        out.push_back(static_cast<char>(0xC0 | (cp >> 6)));
                        out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
                    } else if (cp <= 0xFFFF) {
                        out.push_back(static_cast<char>(0xE0 | (cp >> 12)));
                        out.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
                        out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
                    } else {
                        out.push_back(static_cast<char>(0xF0 | (cp >> 18)));
                        out.push_back(static_cast<char>(0x80 | ((cp >> 12) & 0x3F)));
                        out.push_back(static_cast<char>(0x80 | ((cp >> 6) & 0x3F)));
                        out.push_back(static_cast<char>(0x80 | (cp & 0x3F)));
                    }
                    break;
                }
                default: return false;
                }
            } else {
                out.push_back(c);
            }
        }
        return false;
    }

    bool parseNumber(Value& out) {
        const std::size_t start = pos_;
        if (s_[pos_] == '-') ++pos_;
        if (pos_ >= s_.size() || s_[pos_] < '0' || s_[pos_] > '9') return false;
        if (s_[pos_] == '0') {
            ++pos_;
        } else {
            while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') ++pos_;
        }
        if (pos_ < s_.size() && s_[pos_] == '.') {
            ++pos_;
            if (pos_ >= s_.size() || s_[pos_] < '0' || s_[pos_] > '9') return false;
            while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') ++pos_;
        }
        if (pos_ < s_.size() && (s_[pos_] == 'e' || s_[pos_] == 'E')) {
            ++pos_;
            if (pos_ < s_.size() && (s_[pos_] == '+' || s_[pos_] == '-')) ++pos_;
            if (pos_ >= s_.size() || s_[pos_] < '0' || s_[pos_] > '9') return false;
            while (pos_ < s_.size() && s_[pos_] >= '0' && s_[pos_] <= '9') ++pos_;
        }
        const std::string numStr(s_.substr(start, pos_ - start));
        char* endPtr = nullptr;
        const double val = std::strtod(numStr.c_str(), &endPtr);
        if (endPtr == numStr.c_str() || !std::isfinite(val)) return false;
        out = Value{};
        out.type = Value::Type::Number;
        out.numVal = val;
        return true;
    }

    bool parseObject(Value& out) {
        ++depth_;
        ++pos_;
        out = Value{};
        out.type = Value::Type::Object;
        skipWs();
        if (pos_ < s_.size() && s_[pos_] == '}') {
            ++pos_;
            --depth_;
            return true;
        }
        while (pos_ < s_.size()) {
            skipWs();
            std::string key;
            if (!parseString(key)) { --depth_; return false; }
            skipWs();
            if (pos_ >= s_.size() || s_[pos_] != ':') { --depth_; return false; }
            ++pos_;
            Value val;
            if (!parseValue(val)) { --depth_; return false; }
            out.objVal.emplace(std::move(key), std::move(val));
            skipWs();
            if (pos_ >= s_.size()) { --depth_; return false; }
            if (s_[pos_] == '}') {
                ++pos_;
                --depth_;
                return true;
            }
            if (s_[pos_] != ',') { --depth_; return false; }
            ++pos_;
        }
        --depth_;
        return false;
    }

    bool parseArray(Value& out) {
        ++depth_;
        ++pos_;
        out = Value{};
        out.type = Value::Type::Array;
        skipWs();
        if (pos_ < s_.size() && s_[pos_] == ']') {
            ++pos_;
            --depth_;
            return true;
        }
        while (pos_ < s_.size()) {
            Value val;
            if (!parseValue(val)) { --depth_; return false; }
            out.arrVal.push_back(std::move(val));
            skipWs();
            if (pos_ >= s_.size()) { --depth_; return false; }
            if (s_[pos_] == ']') {
                ++pos_;
                --depth_;
                return true;
            }
            if (s_[pos_] != ',') { --depth_; return false; }
            ++pos_;
        }
        --depth_;
        return false;
    }

    std::string_view s_;
    std::size_t pos_ = 0;
    int depth_ = 0;
};

inline std::string escape(std::string_view s) {
    std::string out;
    out.reserve(s.size() + 4);
    for (const char c : s) {
        switch (c) {
        case '"': out += "\\\""; break;
        case '\\': out += "\\\\"; break;
        case '\n': out += "\\n"; break;
        case '\r': out += "\\r"; break;
        case '\t': out += "\\t"; break;
        default:
            if (static_cast<unsigned char>(c) >= 0x20) out.push_back(c);
            break;
        }
    }
    return out;
}

} // namespace json

inline std::string handleIpcCommand(std::string_view request, EngineIpcState& state) {
    json::Value root;
    json::Parser parser(request);
    if (!parser.parse(root) || root.type != json::Value::Type::Object) {
        return "{\"version\":1,\"ok\":false,\"error\":\"invalid_json\"}\n";
    }

    const auto cmdIt = root.objVal.find("cmd");
    if (cmdIt == root.objVal.end() || cmdIt->second.type != json::Value::Type::String) {
        return "{\"version\":1,\"ok\":false,\"error\":\"missing_cmd\"}\n";
    }
    const std::string& cmd = cmdIt->second.strVal;

    auto getStr = [&](const char* key) -> std::string {
        const auto it = root.objVal.find(key);
        return (it != root.objVal.end() && it->second.type == json::Value::Type::String) ? it->second.strVal : "";
    };

    if (cmd == "get_state") {
        std::string preset, mode, gErr, mErr, dfnErr;
        RouteConfig gCfg, mCfg;
        {
            std::lock_guard lock(state.metaMutex);
            preset = state.preset;
            mode = state.latencyMode;
            gCfg = state.gameConfig;
            mCfg = state.micConfig;
            gErr = state.gameHealth.lastError;
            mErr = state.micHealth.lastError;
            dfnErr = state.dfnLastError;
        }
        auto devStateStr = [](int s) -> const char* {
            if (s == 1) return "missing";
            if (s == 2) return "reopening";
            return "ok";
        };
        auto physicalCpuCores = []() -> unsigned {
            static const unsigned cached = []() -> unsigned {
                DWORD len = 0;
                GetLogicalProcessorInformationEx(RelationProcessorCore, nullptr, &len);
                if (len == 0) return std::max(1u, std::thread::hardware_concurrency());
                std::vector<std::uint8_t> buf(len);
                if (!GetLogicalProcessorInformationEx(
                        RelationProcessorCore,
                        reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buf.data()), &len)) {
                    return std::max(1u, std::thread::hardware_concurrency());
                }
                unsigned cores = 0;
                for (DWORD off = 0; off < len;) {
                    auto* info = reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(buf.data() + off);
                    if (info->Relationship == RelationProcessorCore) ++cores;
                    off += info->Size;
                }
                return cores ? cores : std::max(1u, std::thread::hardware_concurrency());
            }();
            return cached;
        };
        const int cleanState = state.micCleanState.load();
        const bool dfnReady = (state.dfnMaxPtr.load(std::memory_order_acquire) != nullptr);
        const bool isMaxReady = (cleanState == 2 && dfnReady);
        const bool isFailed = state.dfnLoadFailed.load(std::memory_order_acquire);
        const char* cleanModeStr = isMaxReady ? "max" : (cleanState == 1 ? "loading" : "standard");
        const char* cleanStateStr = isMaxReady ? "max" : (cleanState == 1 ? "loading" : (isFailed ? "failed" : "standard"));
        std::ostringstream os;
        os << "{\"version\":1,\"ok\":true,\"running\":" << (state.running.load() ? "true" : "false")
           << ",\"game_bypass\":" << (state.gameBypass.load() ? "true" : "false")
           << ",\"mic_bypass\":" << (state.micBypass.load() ? "true" : "false")
           << ",\"mic_clean_mode\":\"" << cleanModeStr << "\""
           << ",\"mic_clean_state\":\"" << cleanStateStr << "\""
           << ",\"mic_clean_error\":\"" << json::escape(dfnErr) << "\""
           << ",\"mic_mode_latency_ms\":" << (isMaxReady ? 42.9f : 23.0f)
           << ",\"mic_dfn_cpu_pct\":" << state.micDfnCpuPct.load()
           << ",\"cpu_cores_physical\":" << physicalCpuCores()
           << ",\"preset\":\"" << json::escape(preset) << "\""
           << ",\"latency_mode\":\"" << json::escape(mode) << "\""
           << ",\"game_trim_db\":" << state.gameTrimDb.load()
           << ",\"game_footsteps\":" << state.gameFootsteps.load()
           << ",\"game_bass\":" << state.gameBass.load()
           << ",\"game_clarity\":" << state.gameClarity.load()
           << ",\"game_gunshots\":" << state.gameGunshots.load()
           << ",\"game_jumpscare\":" << state.gameJumpscare.load()
           << ",\"mic_trim_db\":" << state.micTrimDb.load()
           << ",\"mic_threshold_db\":" << state.micThresholdDb.load()
           << ",\"mic_gate_hold_ms\":" << state.micGateHoldMs.load()
           << ",\"mic_eq_enabled\":" << (state.micEqEnabled.load() ? "true" : "false")
           << ",\"mic_highpass_hz\":" << state.micHighPassHz.load()
           << ",\"mic_body_db\":" << state.micBodyDb.load()
           << ",\"mic_presence_db\":" << state.micPresenceDb.load()
           << ",\"game_route\":{\"active\":" << (state.gameRouteRunning.load() ? "true" : "false")
           << ",\"input\":\"" << json::escape(gCfg.input) << "\",\"output\":\"" << json::escape(gCfg.output) << "\""
           << ",\"input_id\":\"" << json::escape(gCfg.inputId) << "\",\"output_id\":\"" << json::escape(gCfg.outputId) << "\""
           << ",\"underruns\":" << state.gameHealth.underruns.load()
           << ",\"hard_gaps\":" << state.gameHealth.hardGaps.load()
           << ",\"concealed_events\":" << state.gameHealth.concealedEvents.load()
           << ",\"engine_p50_ms\":" << state.gameHealth.engineP50Ms.load()
           << ",\"engine_p95_ms\":" << state.gameHealth.engineP95Ms.load()
           << ",\"reserve_percentile\":" << state.gameHealth.reservePercentile.load()
           << ",\"reserve_ms\":" << state.gameHealth.reserveMs.load()
           << ",\"device_state\":\"" << devStateStr(state.gameHealth.deviceState.load()) << "\""
           << ",\"last_error\":\"" << json::escape(gErr) << "\"}"
           << ",\"mic_route\":{\"active\":" << (state.micRouteRunning.load() ? "true" : "false")
           << ",\"input\":\"" << json::escape(mCfg.input) << "\",\"output\":\"" << json::escape(mCfg.output) << "\""
           << ",\"input_id\":\"" << json::escape(mCfg.inputId) << "\",\"output_id\":\"" << json::escape(mCfg.outputId) << "\""
           << ",\"underruns\":" << state.micHealth.underruns.load()
           << ",\"hard_gaps\":" << state.micHealth.hardGaps.load()
           << ",\"concealed_events\":" << state.micHealth.concealedEvents.load()
           << ",\"dfn_fallback_blocks\":" << state.micHealth.dfnFallbackBlocks.load()
           << ",\"mic_clean_mode\":\"" << cleanModeStr << "\""
           << ",\"mic_clean_state\":\"" << cleanStateStr << "\""
           << ",\"mic_dfn_cpu_pct\":" << state.micDfnCpuPct.load()
           << ",\"mic_algo_latency_ms\":" << state.micHealth.algoLatencyMs.load()
           << ",\"dsp_block_max_ms\":" << state.micHealth.dspBlockMaxMs.load()
           << ",\"engine_p50_ms\":" << state.micHealth.engineP50Ms.load()
           << ",\"engine_p95_ms\":" << state.micHealth.engineP95Ms.load()
           << ",\"reserve_percentile\":null"
           << ",\"reserve_ms\":" << state.micHealth.reserveMs.load()
           << ",\"device_state\":\"" << devStateStr(state.micHealth.deviceState.load()) << "\""
           << ",\"last_error\":\"" << json::escape(mErr) << "\"}"
           << "}\n";
        return os.str();
    }
    if (cmd == "list_devices") {
        if (state.listDevicesCallback) {
            return state.listDevicesCallback();
        }
        return "{\"version\":1,\"ok\":true,\"capture\":[],\"render\":[]}\n";
    }
    if (cmd == "start_route") {
        const std::string route = getStr("route");
        if (route != "game" && route != "mic") {
            return "{\"version\":1,\"ok\":false,\"error\":\"invalid_route\"}\n";
        }
        const std::string input = getStr("input");
        const std::string output = getStr("output");
        const std::string inputId = getStr("input_id");
        const std::string outputId = getStr("output_id");
        if ((input.empty() && inputId.empty()) || (output.empty() && outputId.empty())) {
            return "{\"version\":1,\"ok\":false,\"error\":\"missing_device\"}\n";
        }
        const std::string preset = getStr("preset");
        const std::string mode = getStr("latency_mode");
        if (!preset.empty() && preset != "competitive-fps" && preset != "immersive" && preset != "music-flat") {
            return "{\"version\":1,\"ok\":false,\"error\":\"unknown_preset\"}\n";
        }
        if (!mode.empty() && mode != "stable" && mode != "minimum") {
            return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
        }
        auto& health = (route == "game") ? state.gameHealth : state.micHealth;
        auto& runningFlag = (route == "game") ? state.gameRouteRunning : state.micRouteRunning;
        auto& desiredFlag = (route == "game") ? state.gameRouteDesired : state.micRouteDesired;
        const bool wasActive = desiredFlag.load() && runningFlag.load();

        // Validar antes de detener la ruta actual (F4.5).
        if (state.validateRouteCallback) {
            const std::string preErr = state.validateRouteCallback(route, input, output, inputId, outputId);
            if (!preErr.empty()) {
                return "{\"version\":1,\"ok\":false,\"error\":\"" + json::escape(preErr)
                    + "\",\"restored_previous\":" + (wasActive ? "true" : "false") + "}\n";
            }
        }

        RouteConfig prevCfg;
        {
            std::lock_guard lock(state.metaMutex);
            prevCfg = (route == "game") ? state.gameConfig : state.micConfig;
        }

        // Si estaba corriendo, detener primero para que el reinicio sea limpio.
        if (desiredFlag.load() || runningFlag.load()) {
            desiredFlag.store(false);
            state.routeControlVersion.fetch_add(1);
            for (int w = 0; w < 50 && runningFlag.load(); ++w) Sleep(20);
        }
        {
            std::lock_guard lock(state.metaMutex);
            auto& cfg = (route == "game") ? state.gameConfig : state.micConfig;
            cfg.active = true;
            cfg.input = !input.empty() ? input : inputId;
            cfg.output = !output.empty() ? output : outputId;
            cfg.inputId = inputId;
            cfg.outputId = outputId;
            if (!preset.empty()) {
                cfg.preset = preset;
                if (route == "game") state.preset = preset;
            }
            if (!mode.empty()) {
                cfg.latencyMode = mode;
                if (route == "game") state.latencyMode = mode;
            }
            health.lastError.clear();
        }
        health.generation.fetch_add(1);
        health.phase.store(1); // starting
        desiredFlag.store(true);
        state.routeControlVersion.fetch_add(1);

        if (state.supervisorActive.load()) {
            for (int w = 0; w < 150; ++w) {
                const int ph = health.phase.load();
                if (ph == 2) {
                    return "{\"version\":1,\"ok\":true}\n";
                }
                if (ph == 3) {
                    std::string err;
                    {
                        std::lock_guard lock(state.metaMutex);
                        err = health.lastError;
                    }
                    if (err.empty()) err = "Error al abrir la ruta";
                    bool restored = false;
                    if (wasActive) {
                        {
                            std::lock_guard lock(state.metaMutex);
                            auto& cfg = (route == "game") ? state.gameConfig : state.micConfig;
                            cfg = prevCfg;
                            health.lastError.clear();
                        }
                        health.phase.store(1);
                        desiredFlag.store(true);
                        state.routeControlVersion.fetch_add(1);
                        for (int rw = 0; rw < 100 && health.phase.load() == 1; ++rw) Sleep(20);
                        restored = (health.phase.load() == 2);
                    } else {
                        desiredFlag.store(false);
                        {
                            std::lock_guard lock(state.metaMutex);
                            auto& cfg = (route == "game") ? state.gameConfig : state.micConfig;
                            cfg.active = false;
                        }
                        state.routeControlVersion.fetch_add(1);
                    }
                    return "{\"version\":1,\"ok\":false,\"error\":\"" + json::escape(err)
                        + "\",\"restored_previous\":" + (restored ? "true" : "false") + "}\n";
                }
                Sleep(20);
            }
            return "{\"version\":1,\"ok\":false,\"error\":\"timeout_starting\"}\n";
        }
        return "{\"version\":1,\"ok\":true}\n";
    }
    if (cmd == "stop_route") {
        const std::string route = getStr("route");
        if (route != "game" && route != "mic") {
            return "{\"version\":1,\"ok\":false,\"error\":\"invalid_route\"}\n";
        }
        auto& health = (route == "game") ? state.gameHealth : state.micHealth;
        auto& runningFlag = (route == "game") ? state.gameRouteRunning : state.micRouteRunning;
        auto& desiredFlag = (route == "game") ? state.gameRouteDesired : state.micRouteDesired;
        desiredFlag.store(false);
        {
            std::lock_guard lock(state.metaMutex);
            auto& cfg = (route == "game") ? state.gameConfig : state.micConfig;
            cfg.active = false;
            health.lastError.clear();
        }
        state.routeControlVersion.fetch_add(1);
        if (state.supervisorActive.load()) {
            for (int w = 0; w < 50 && runningFlag.load(); ++w) Sleep(20);
        }
        health.phase.store(0);
        return "{\"version\":1,\"ok\":true}\n";
    }
    if (cmd == "bypass") {
        const auto valIt = root.objVal.find("value");
        if (valIt == root.objVal.end() || valIt->second.type != json::Value::Type::Bool) {
            return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
        }
        const bool val = valIt->second.boolVal;
        const std::string target = getStr("target");
        if (target == "mic") state.micBypass.store(val);
        else if (target == "game") state.gameBypass.store(val);
        else {
            state.gameBypass.store(val);
            state.micBypass.store(val);
        }
        state.paramVersion.fetch_add(1);
        return "{\"version\":1,\"ok\":true}\n";
    }
    if (cmd == "load_preset") {
        const std::string preset = getStr("preset");
        if (preset == "competitive-fps" || preset == "immersive" || preset == "music-flat") {
            {
                std::lock_guard lock(state.metaMutex);
                state.preset = preset;
                state.gameConfig.preset = preset;
            }
            state.presetVersion.fetch_add(1);
            return "{\"version\":1,\"ok\":true}\n";
        }
        return "{\"version\":1,\"ok\":false,\"error\":\"unknown_preset\"}\n";
    }
    if (cmd == "set_param") {
        const std::string target = getStr("target");
        const std::string name = getStr("name");
        const auto valIt = root.objVal.find("value");
        if (valIt == root.objVal.end()) {
            return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
        }
        if (name == "bypass") {
            if (valIt->second.type != json::Value::Type::Bool) {
                return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
            }
            const bool val = valIt->second.boolVal;
            if (target == "mic") state.micBypass.store(val);
            else state.gameBypass.store(val);
        } else if (name == "eq_enabled" && target == "mic") {
            if (valIt->second.type != json::Value::Type::Bool) {
                return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
            }
            state.micEqEnabled.store(valIt->second.boolVal);
        } else if (name == "mic_clean_mode" && target == "mic") {
            bool wantMax = false;
            if (valIt->second.type == json::Value::Type::String) {
                if (valIt->second.strVal == "max") wantMax = true;
                else if (valIt->second.strVal == "standard") wantMax = false;
                else return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
            } else if (valIt->second.type == json::Value::Type::Number) {
                wantMax = (valIt->second.numVal != 0.0);
            } else {
                return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
            }
            auto setDfnError = [&](const std::string& msg) {
                std::lock_guard lock(state.metaMutex);
                state.dfnLastError = msg;
                if (msg.empty()) {
                    if (state.micHealth.lastError == "No se pudo cargar la limpieza máxima") {
                        state.micHealth.lastError.clear();
                    }
                } else {
                    state.micHealth.lastError = msg;
                }
            };
            if (!wantMax) {
                state.micCleanState.store(0);
                state.dfnLoadFailed.store(false);
                state.micDfnCpuPct.store(0.0f);
                setDfnError("");
            } else if (state.dfnMaxPtr.load(std::memory_order_acquire) != nullptr) {
                state.dfnLoadFailed.store(false);
                setDfnError("");
                state.micCleanState.store(2);
            } else {
                if (state.canLoadDfnCallback && !state.canLoadDfnCallback()) {
                    state.micCleanState.store(0);
                    state.dfnLoadFailed.store(true);
                    setDfnError("No se pudo cargar la limpieza máxima");
                    return "{\"version\":1,\"ok\":false,\"error\":\"No se pudo cargar la limpieza máxima\"}\n";
                }
                std::lock_guard lock(state.dfnLoaderMutex);
                if (state.dfnMaxPtr.load(std::memory_order_acquire) != nullptr) {
                    state.dfnLoadFailed.store(false);
                    setDfnError("");
                    state.micCleanState.store(2);
                } else if (state.micCleanState.load() != 1) {
                    state.dfnLoadFailed.store(false);
                    setDfnError("");
                    state.micCleanState.store(1);
                    state.dfnLoaderThread = std::jthread([&state] {
                        void* proc = state.createDfnCallback ? state.createDfnCallback() : nullptr;
                        if (proc) {
                            state.dfnMaxPtr.store(proc, std::memory_order_release);
                            state.dfnLoadFailed.store(false);
                            {
                                std::lock_guard mlock(state.metaMutex);
                                state.dfnLastError.clear();
                                if (state.micHealth.lastError == "No se pudo cargar la limpieza máxima") {
                                    state.micHealth.lastError.clear();
                                }
                            }
                            if (state.micCleanState.load() == 1) {
                                state.micCleanState.store(2);
                                state.paramVersion.fetch_add(1);
                            }
                        } else {
                            state.dfnLoadFailed.store(true);
                            {
                                std::lock_guard mlock(state.metaMutex);
                                state.dfnLastError = "No se pudo cargar la limpieza máxima";
                                state.micHealth.lastError = state.dfnLastError;
                            }
                            state.micCleanState.store(0);
                        }
                    });
                }
            }
        } else {
            if (valIt->second.type != json::Value::Type::Number || !std::isfinite(valIt->second.numVal)) {
                return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
            }
            const double val = valIt->second.numVal;
            if (target == "mic") {
                if (name == "trim") {
                    if (val < -12.0 || val > 12.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.micTrimDb.store(static_cast<float>(val));
                } else if (name == "threshold") {
                    if (val < -80.0 || val > 0.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.micThresholdDb.store(static_cast<float>(val));
                } else if (name == "gate_hold") {
                    if (val < 0.0 || val > 1000.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.micGateHoldMs.store(static_cast<float>(val));
                } else if (name == "highpass_hz") {
                    if (val < 60.0 || val > 160.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.micHighPassHz.store(static_cast<float>(val));
                } else if (name == "body_db") {
                    if (val < -6.0 || val > 6.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.micBodyDb.store(static_cast<float>(val));
                } else if (name == "presence_db") {
                    if (val < -6.0 || val > 6.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.micPresenceDb.store(static_cast<float>(val));
                } else {
                    return "{\"version\":1,\"ok\":false,\"error\":\"unknown_param\"}\n";
                }
            } else {
                if (name == "trim") {
                    if (val < -12.0 || val > 12.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.gameTrimDb.store(static_cast<float>(val));
                } else if (name == "footsteps") {
                    if (val < 0.0 || val > 100.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.gameFootsteps.store(static_cast<float>(val));
                } else if (name == "bass") {
                    if (val < 0.0 || val > 100.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.gameBass.store(static_cast<float>(val));
                } else if (name == "clarity") {
                    if (val < 0.0 || val > 100.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.gameClarity.store(static_cast<float>(val));
                } else if (name == "gunshots") {
                    if (val < 0.0 || val > 100.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.gameGunshots.store(static_cast<float>(val));
                } else if (name == "jumpscare") {
                    if (val < 0.0 || val > 100.0) return "{\"version\":1,\"ok\":false,\"error\":\"invalid_value\"}\n";
                    state.gameJumpscare.store(static_cast<float>(val));
                } else {
                    return "{\"version\":1,\"ok\":false,\"error\":\"unknown_param\"}\n";
                }
            }
        }
        state.paramVersion.fetch_add(1);
        return "{\"version\":1,\"ok\":true}\n";
    }
    if (cmd == "shutdown") {
        // No marcar las rutas como inactivas en engine.json; solo detener el servicio.
        state.running.store(false);
        return "{\"version\":1,\"ok\":true}\n";
    }
    return "{\"version\":1,\"ok\":false,\"error\":\"unknown_cmd\"}\n";
}

class CurrentUserPipeSecurity {
public:
    CurrentUserPipeSecurity() noexcept {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return;
        DWORD size = 0;
        GetTokenInformation(token, TokenUser, nullptr, 0, &size);
        if (size > 0) {
            userBuf_.resize(size);
            if (GetTokenInformation(token, TokenUser, userBuf_.data(), size, &size)) {
                auto* tu = reinterpret_cast<TOKEN_USER*>(userBuf_.data());
                EXPLICIT_ACCESSW ea{};
                ea.grfAccessPermissions = GENERIC_ALL;
                ea.grfAccessMode = SET_ACCESS;
                ea.grfInheritance = NO_INHERITANCE;
                ea.Trustee.TrusteeForm = TRUSTEE_IS_SID;
                ea.Trustee.TrusteeType = TRUSTEE_IS_USER;
                ea.Trustee.ptstrName = static_cast<LPWSTR>(tu->User.Sid);
                if (SetEntriesInAclW(1, &ea, nullptr, &acl_) == ERROR_SUCCESS) {
                    if (InitializeSecurityDescriptor(&sd_, SECURITY_DESCRIPTOR_REVISION) &&
                        SetSecurityDescriptorDacl(&sd_, TRUE, acl_, FALSE)) {
                        sa_.nLength = sizeof(SECURITY_ATTRIBUTES);
                        sa_.lpSecurityDescriptor = &sd_;
                        sa_.bInheritHandle = FALSE;
                        valid_ = true;
                    }
                }
            }
        }
        CloseHandle(token);
    }

    ~CurrentUserPipeSecurity() {
        if (acl_) LocalFree(acl_);
    }

    SECURITY_ATTRIBUTES* get() noexcept { return valid_ ? &sa_ : nullptr; }

private:
    std::vector<std::uint8_t> userBuf_;
    PACL acl_ = nullptr;
    SECURITY_DESCRIPTOR sd_{};
    SECURITY_ATTRIBUTES sa_{};
    bool valid_ = false;
};

class IpcServer {
public:
    explicit IpcServer(EngineIpcState& state, const wchar_t* pipeName = ipcPipeName)
        : state_(state), pipeName_(pipeName) {
        stopEvent_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        thread_ = std::jthread([this](std::stop_token token) { run(token); });
    }

    ~IpcServer() {
        stop();
    }

    void stop() {
        if (stopEvent_) SetEvent(stopEvent_);
        if (thread_.joinable()) {
            thread_.request_stop();
            HANDLE wake = CreateFileW(pipeName_.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
            if (wake != INVALID_HANDLE_VALUE) CloseHandle(wake);
            thread_.join();
        }
        {
            std::lock_guard lock(clientsMutex_);
            for (auto& t : clients_) {
                if (t.joinable()) t.request_stop();
            }
            clients_.clear();
        }
        if (stopEvent_) {
            CloseHandle(stopEvent_);
            stopEvent_ = nullptr;
        }
    }

private:
    void handleClient(HANDLE pipe) {
        char buf[4096]{};
        DWORD read = 0;
        std::string pending;
        while (WaitForSingleObject(stopEvent_, 0) == WAIT_TIMEOUT &&
               ReadFile(pipe, buf, sizeof(buf), &read, nullptr) && read > 0) {
            if (pending.size() + read > maxIpcLineBytes) {
                const char* err = "{\"version\":1,\"ok\":false,\"error\":\"line_too_long\"}\n";
                DWORD written = 0;
                WriteFile(pipe, err, static_cast<DWORD>(std::strlen(err)), &written, nullptr);
                break;
            }
            pending.append(buf, read);
            std::size_t nl = 0;
            while ((nl = pending.find('\n')) != std::string::npos) {
                const std::string line = pending.substr(0, nl);
                pending.erase(0, nl + 1);
                if (line.empty()) continue;
                const std::string reply = handleIpcCommand(line, state_);
                DWORD written = 0;
                WriteFile(pipe, reply.data(), static_cast<DWORD>(reply.size()), &written, nullptr);
            }
        }
        FlushFileBuffers(pipe);
        DisconnectNamedPipe(pipe);
        CloseHandle(pipe);
    }

    void run(std::stop_token token) {
        CurrentUserPipeSecurity sec;
        bool firstInstance = true;
        while (!token.stop_requested() && WaitForSingleObject(stopEvent_, 0) == WAIT_TIMEOUT) {
            DWORD openMode = PIPE_ACCESS_DUPLEX;
            if (firstInstance) openMode |= FILE_FLAG_FIRST_PIPE_INSTANCE;
            HANDLE pipe = CreateNamedPipeW(
                pipeName_.c_str(),
                openMode,
                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                PIPE_UNLIMITED_INSTANCES,
                8192, 8192, 0, sec.get());
            if (pipe == INVALID_HANDLE_VALUE) {
                if (firstInstance) {
                    const DWORD err = GetLastError();
                    if (err == ERROR_ACCESS_DENIED || err == ERROR_PIPE_BUSY || err == ERROR_ALREADY_EXISTS) {
                        state_.pipeConflict.store(true);
                        state_.running.store(false);
                        break;
                    }
                }
                Sleep(50);
                continue;
            }
            firstInstance = false;
            const BOOL connected = ConnectNamedPipe(pipe, nullptr) ? TRUE : (GetLastError() == ERROR_PIPE_CONNECTED);
            if (connected && !token.stop_requested() && WaitForSingleObject(stopEvent_, 0) == WAIT_TIMEOUT) {
                std::lock_guard lock(clientsMutex_);
                clients_.erase(
                    std::remove_if(clients_.begin(), clients_.end(), [](std::jthread& t) { return !t.joinable(); }),
                    clients_.end());
                clients_.emplace_back([this, pipe](std::stop_token) { handleClient(pipe); });
            } else {
                CloseHandle(pipe);
            }
        }
    }

    EngineIpcState& state_;
    std::wstring pipeName_;
    HANDLE stopEvent_ = nullptr;
    std::mutex clientsMutex_;
    std::vector<std::jthread> clients_;
    std::jthread thread_;
};

} // namespace audiohd::engine
