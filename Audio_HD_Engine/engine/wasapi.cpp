#include "wasapi.hpp"
#include "block_histogram.hpp"
#include "chain_swapper.hpp"
#include "dfn_max.hpp"
#include "ipc_server.hpp"
#include "render_recovery.hpp"
#include "render_fifo.hpp"
#include "sample_tools.hpp"
#include "spsc.hpp"
#include "wsola.hpp"

#include <presets.hpp>
#include <dr_wav.h>

#include <windows.h>
#include <audioclient.h>
#include <audiopolicy.h>
#include <avrt.h>
#include <mmdeviceapi.h>
#include <tlhelp32.h>
#include <functiondiscoverykeys_devpkey.h>
#include <wrl/client.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <cstring>
#include <cwctype>
#include <iomanip>
#include <iostream>
#include <latch>
#include <memory>
#include <stdexcept>
#include <thread>
#include <vector>

namespace audiohd::engine {
namespace {
using Microsoft::WRL::ComPtr;

void check(HRESULT hr, const char* step) {
    if (SUCCEEDED(hr)) return;
    char hex[16]{};
    std::snprintf(hex, sizeof(hex), "0x%08lX", static_cast<unsigned long>(hr));
    throw std::runtime_error(std::string(step) + ": " + hex);
}

struct ComApartment {
    ComApartment() { check(CoInitializeEx(nullptr, COINIT_MULTITHREADED), "CoInitializeEx"); }
    ~ComApartment() { CoUninitialize(); }
};

struct CloseEvent {
    void operator()(void* value) const noexcept { CloseHandle(value); }
};
using Handle = std::unique_ptr<void, CloseEvent>;

Handle event(bool manual = false) {
    Handle handle(CreateEventW(nullptr, manual, false, nullptr));
    if (!handle) throw std::runtime_error("No se pudo crear un evento WASAPI");
    return handle;
}

struct AudioPriority {
    DWORD index = 0;
    HANDLE task = AvSetMmThreadCharacteristicsW(L"Pro Audio", &index);
    explicit AudioPriority(AVRT_PRIORITY level) {
        THREAD_POWER_THROTTLING_STATE threadPower{};
        threadPower.Version = THREAD_POWER_THROTTLING_CURRENT_VERSION;
        threadPower.ControlMask = THREAD_POWER_THROTTLING_EXECUTION_SPEED;
        threadPower.StateMask = 0;
        SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, &threadPower, sizeof(threadPower));
        if (task) AvSetMmThreadPriority(task, level);
    }
    ~AudioPriority() { if (task) AvRevertMmThreadCharacteristics(task); }
};

std::wstring nameOf(IMMDevice* device) {
    ComPtr<IPropertyStore> store;
    check(device->OpenPropertyStore(STGM_READ, &store), "Propiedades del dispositivo");
    PROPVARIANT value{};
    check(store->GetValue(PKEY_Device_FriendlyName, &value), "Nombre del dispositivo");
    std::wstring name = value.vt == VT_LPWSTR ? value.pwszVal : L"";
    PropVariantClear(&value);
    return name;
}

struct FreeComMemory {
    void operator()(void* value) const noexcept { CoTaskMemFree(value); }
};

struct Device {
    ComPtr<IMMDevice> handle;
    std::wstring name, id;
};

Device describe(ComPtr<IMMDevice> handle) {
    LPWSTR string = nullptr;
    check(handle->GetId(&string), "Identificador del dispositivo");
    std::unique_ptr<wchar_t, FreeComMemory> id(string);
    return {handle, nameOf(handle.Get()), id.get()};
}

ComPtr<IMMDeviceEnumerator> enumerator() {
    ComPtr<IMMDeviceEnumerator> result;
    check(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&result)),
          "Enumerador de audio");
    return result;
}

std::vector<Device> devices(IMMDeviceEnumerator* source, EDataFlow flow) {
    ComPtr<IMMDeviceCollection> entries;
    check(source->EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE, &entries), "Enumerar dispositivos");
    UINT count = 0;
    check(entries->GetCount(&count), "Contar dispositivos");
    std::vector<Device> result;
    result.reserve(count);
    for (UINT i = 0; i < count; ++i) {
        ComPtr<IMMDevice> endpoint;
        check(entries->Item(i, &endpoint), "Leer dispositivo");
        result.push_back(describe(std::move(endpoint)));
    }
    return result;
}

std::wstring lower(std::wstring s) {
    std::transform(s.begin(), s.end(), s.begin(), [](wchar_t c) { return static_cast<wchar_t>(std::towlower(c)); });
    return s;
}

std::wstring cableKey(const std::wstring& name) {
    const auto key = lower(name);
    if (key.starts_with(L"cable ") || key.starts_with(L"cable-")) {
        const auto role = key.find(L' ');
        return key.substr(0, role);
    }
    if (!key.starts_with(L"voicemeeter")) return {};
    if (key.find(L"aux") != key.npos || key.find(L" b2") != key.npos) return L"voicemeeter-b2";
    if (key.find(L"vaio3") != key.npos || key.find(L" b3") != key.npos) return L"voicemeeter-b3";
    return L"voicemeeter-b1";
}

bool virtualAudio(const std::wstring& name) { return !cableKey(name).empty(); }

class CableRouteLease {
public:
    explicit CableRouteLease(const std::wstring& key)
        : handle_(CreateMutexW(nullptr, FALSE, (L"Local\\AudioHD-Cable-" + key).c_str())) {
        if (!handle_) throw std::runtime_error("No se pudo reservar el cable virtual.");
        const auto result = WaitForSingleObject(handle_.get(), 0);
        if (result == WAIT_TIMEOUT) throw std::runtime_error("Otra ruta de AudioHD Engine ya usa este cable virtual.");
        if (result != WAIT_OBJECT_0 && result != WAIT_ABANDONED)
            throw std::runtime_error("No se pudo verificar la reserva del cable virtual.");
    }
    ~CableRouteLease() { ReleaseMutex(handle_.get()); }

private:
    Handle handle_;
};

bool engineAlreadyRenders(IMMDevice* endpoint) {
    ComPtr<IAudioSessionManager2> manager;
    ComPtr<IAudioSessionEnumerator> sessions;
    int count = 0;
    if (FAILED(endpoint->Activate(__uuidof(IAudioSessionManager2), CLSCTX_ALL, nullptr,
            reinterpret_cast<void**>(manager.GetAddressOf()))) ||
        FAILED(manager->GetSessionEnumerator(&sessions)) || FAILED(sessions->GetCount(&count))) return false;
    for (int i = 0; i < count; ++i) {
        ComPtr<IAudioSessionControl> session;
        ComPtr<IAudioSessionControl2> processSession;
        AudioSessionState state{};
        DWORD pid = 0;
        if (FAILED(sessions->GetSession(i, &session)) || FAILED(session->GetState(&state)) ||
            state != AudioSessionStateActive || FAILED(session.As(&processSession)) ||
            FAILED(processSession->GetProcessId(&pid))) continue;
        Handle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid));
        wchar_t path[1024]{};
        DWORD length = static_cast<DWORD>(std::size(path));
        if (!process || !QueryFullProcessImageNameW(process.get(), 0, path, &length)) continue;
        const auto image = lower(path);
        if (image.ends_with(L"\\audiohd.engine.exe")) return true;
    }
    return false;
}

bool anotherEngineIsRunning() {
    const auto snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE)
        throw std::runtime_error("No se pudo comprobar que la ruta de juego use el cable de forma exclusiva.");
    Handle processes(snapshot);
    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof(entry);
    if (!Process32FirstW(processes.get(), &entry))
        throw std::runtime_error("No se pudo enumerar las rutas de AudioHD Engine.");
    do {
        if (entry.th32ProcessID != GetCurrentProcessId() && _wcsicmp(entry.szExeFile, L"AudioHD.Engine.exe") == 0)
            return true;
    } while (Process32NextW(processes.get(), &entry));
    return false;
}

Device choose(IMMDeviceEnumerator* source, EDataFlow flow, const std::wstring& selector) {
    if (selector.empty() && flow == eCapture) {
        ComPtr<IMMDevice> endpoint;
        check(source->GetDefaultAudioEndpoint(flow, eCommunications, &endpoint), "Micrófono predeterminado");
        return describe(std::move(endpoint));
    }

    auto candidates = devices(source, flow);
    const auto key = lower(selector);
    if (key.empty()) {
        for (const auto* prefix : {L"cable input (", L"voicemeeter input ("})
            for (const auto& device : candidates)
                if (lower(device.name).starts_with(prefix)) return device;
    } else {
        for (const auto& device : candidates)
            if (lower(device.name) == key || lower(device.id) == key) return device;
        const Device* match = nullptr;
        for (const auto& device : candidates) {
            if (lower(device.name).find(key) == std::wstring::npos) continue;
            if (match) throw std::runtime_error("Hay varios dispositivos que coinciden. Usa el ID de --list.");
            match = &device;
        }
        if (match) return *match;
    }
    throw std::runtime_error("No se encontró el dispositivo. Consulta AudioHD.Engine --list.");
}

class DeviceNotifier final : public IMMNotificationClient {
public:
    DeviceNotifier(std::wstring inputId, std::wstring outputId, HANDLE stopEvent)
        : inputId_(std::move(inputId)), outputId_(std::move(outputId)), stopEvent_(stopEvent) {}

    std::atomic<bool> invalidated{false};

    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IMMNotificationClient)) {
            *ppv = static_cast<IMMNotificationClient*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs_; }
    ULONG STDMETHODCALLTYPE Release() override {
        const ULONG r = --refs_;
        if (r == 0) delete this;
        return r;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceStateChanged(LPCWSTR pwstrDeviceId, DWORD) override {
        checkMatch(pwstrDeviceId);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceAdded(LPCWSTR pwstrDeviceId) override {
        checkMatch(pwstrDeviceId);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDeviceRemoved(LPCWSTR pwstrDeviceId) override {
        checkMatch(pwstrDeviceId);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnDefaultDeviceChanged(EDataFlow, ERole, LPCWSTR) override {
        invalidated.store(true, std::memory_order_relaxed);
        if (stopEvent_) SetEvent(stopEvent_);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnPropertyValueChanged(LPCWSTR, const PROPERTYKEY) override { return S_OK; }

private:
    void checkMatch(LPCWSTR id) {
        if (!id) return;
        const std::wstring_view w(id);
        if (w == inputId_ || w == outputId_) {
            invalidated.store(true, std::memory_order_relaxed);
            if (stopEvent_) SetEvent(stopEvent_);
        }
    }

    std::atomic<ULONG> refs_{1};
    std::wstring inputId_, outputId_;
    HANDLE stopEvent_ = nullptr;
};

struct Stream {
    Stream(const Device& device, HANDLE ready, REFERENCE_TIME bufferDuration = 0) {
        auto activate = [&] {
            client.Reset();
            check(device.handle->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr,
                reinterpret_cast<void**>(client.GetAddressOf())), "Abrir dispositivo WASAPI");
        };
        activate();
        WAVEFORMATEX* mixRaw = nullptr;
        check(client->GetMixFormat(&mixRaw), "Formato de Windows");
        std::unique_ptr<WAVEFORMATEX, FreeComMemory> mix(mixRaw);
        channels = mix->nChannels;
        if (!channels || channels > 8) throw std::runtime_error("Cantidad de canales incompatible");
        sampleRate = mix->nSamplesPerSec;
        if (!sampleRate || sampleRate < 8000 || sampleRate > 384000)
            throw std::runtime_error("Frecuencia de muestreo incompatible");

        WAVEFORMATEX format{WAVE_FORMAT_IEEE_FLOAT, static_cast<WORD>(channels), sampleRate,
            static_cast<DWORD>(sampleRate * channels * sizeof(float)), static_cast<WORD>(channels * sizeof(float)), 32, 0};
        WAVEFORMATEXTENSIBLE extended{};
        extended.Format = format;
        extended.Format.wFormatTag = WAVE_FORMAT_EXTENSIBLE;
        extended.Format.cbSize = sizeof(WAVEFORMATEXTENSIBLE) - sizeof(WAVEFORMATEX);
        extended.Samples.wValidBitsPerSample = 32;
        if (mix->wFormatTag == WAVE_FORMAT_EXTENSIBLE)
            extended.dwChannelMask = reinterpret_cast<const WAVEFORMATEXTENSIBLE*>(mix.get())->dwChannelMask;
        if (!extended.dwChannelMask) extended.dwChannelMask = defaultChannelMask(channels);
        channelMask = extended.dwChannelMask;
        extended.SubFormat = {0x00000003, 0x0000, 0x0010, {0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71}};
        constexpr DWORD eventDriven = AUDCLNT_STREAMFLAGS_EVENTCALLBACK;
        ComPtr<IAudioClient3> client3;
        UINT normal = 0, fundamental = 0, minimum = 0, maximum = 0;
        bool lowLatency = false;
        if (bufferDuration == 0 && SUCCEEDED(client.As(&client3)) && SUCCEEDED(client3->GetSharedModeEnginePeriod(
                &extended.Format, &normal, &fundamental, &minimum, &maximum)) && minimum != 0) {
            minimumPeriod = minimum;
            period = minimum;
            lowLatency = SUCCEEDED(client3->InitializeSharedAudioStream(eventDriven, period, &extended.Format, nullptr));
        }
        if (!lowLatency) {
            client3.Reset();
            activate();
            check(client->Initialize(AUDCLNT_SHAREMODE_SHARED, eventDriven,
                bufferDuration, 0, &extended.Format, nullptr), "Inicializar WASAPI compartido en formato nativo");
            REFERENCE_TIME length = 0;
            check(client->GetDevicePeriod(&length, nullptr), "Periodo WASAPI");
            period = static_cast<unsigned>(length * sampleRate / 10000000);
        }
        check(client->GetBufferSize(&buffer), "Tamaño de búfer WASAPI");
        check(client->SetEventHandle(ready), "Evento WASAPI");
    }

    ~Stream() { if (started) client->Stop(); }
    HRESULT start() noexcept {
        const HRESULT hr = client->Start();
        started = SUCCEEDED(hr);
        return hr;
    }

    ComPtr<IAudioClient> client;
    UINT buffer = 0, period = 0, minimumPeriod = 0, channels = 0, sampleRate = 0;
    DWORD channelMask = 0;
    bool started = false;
};

using Clock = std::uint64_t;

Clock ticks() noexcept {
    LARGE_INTEGER value;
    QueryPerformanceCounter(&value);
    return static_cast<Clock>(value.QuadPart);
}

Clock frequency() noexcept {
    LARGE_INTEGER value;
    QueryPerformanceFrequency(&value);
    return static_cast<Clock>(value.QuadPart);
}

Clock cpuTime(bool thread = false) noexcept {
    FILETIME created{}, finished{}, kernel{}, user{};
    const auto read = thread ? GetThreadTimes(GetCurrentThread(), &created, &finished, &kernel, &user)
        : GetProcessTimes(GetCurrentProcess(), &created, &finished, &kernel, &user);
    if (!read) return 0;
    auto value = [](FILETIME t) { return (static_cast<Clock>(t.dwHighDateTime) << 32) | t.dwLowDateTime; };
    return value(kernel) + value(user);
}

struct Stats {
    unsigned underruns = 0, startupUnderruns = 0, overruns = 0, captureGaps = 0;
    std::atomic<unsigned> dspDrops{0}, apmErrors{0};
    std::atomic<bool> workerMmcss{false};
    std::atomic<Clock> dspCpu{0};
    std::array<unsigned, 1000> delayHistogram{};
    unsigned long long samples = 0;
    unsigned long long renderedFrames = 0;
    Clock firstUnderrun = 0;

    void recordLatency(Clock scheduled, Clock capture) noexcept {
        if (!capture || scheduled < capture) return;
        const auto bin = std::min<std::size_t>((scheduled - capture) / 1000, delayHistogram.size() - 1);
        ++delayHistogram[bin];
        ++samples;
    }

    [[nodiscard]] double percentile(unsigned percent) const noexcept {
        if (!samples) return -1;
        const auto target = (samples * percent + 99) / 100;
        unsigned long long seen = 0;
        for (std::size_t i = 0; i < delayHistogram.size(); ++i)
            if ((seen += delayHistogram[i]) >= target) return static_cast<double>(i) / 10;
        return -1;
    }
};

struct StereoRecordChunk {
    static constexpr unsigned maxFrames = 480;
    std::array<float, 2 * maxFrames> samples{};
    unsigned frames = 0;
};

class InputRecorder {
public:
    InputRecorder(const std::wstring& path, unsigned sampleRate) {
        if (path.empty()) return;
        const drwav_data_format format{drwav_container_riff, DR_WAVE_FORMAT_IEEE_FLOAT, 2, sampleRate, 32};
        if (!drwav_init_file_write_w(&wav_, path.c_str(), &format, nullptr))
            throw std::runtime_error("No se pudo crear el WAV para --record-input");
        open_ = true;
        queue_ = std::make_unique<SpscQueue<StereoRecordChunk, 1024>>();
        active_.store(true, std::memory_order_release);
        writer_ = std::jthread([this](std::stop_token token) {
            StereoRecordChunk chunk;
            while (!token.stop_requested()) {
                bool wrote = false;
                while (queue_->pop(chunk)) {
                    drwav_write_pcm_frames(&wav_, chunk.frames, chunk.samples.data());
                    wrote = true;
                }
                if (!wrote) std::this_thread::sleep_for(std::chrono::milliseconds(5));
            }
            while (queue_->pop(chunk)) {
                drwav_write_pcm_frames(&wav_, chunk.frames, chunk.samples.data());
            }
        });
    }

    ~InputRecorder() { finish(); }

    void push(const float* samples, unsigned inputChannels, unsigned frames, const DownmixMatrix& matrix) noexcept {
        if (!active_.load(std::memory_order_relaxed) || !frames) return;
        unsigned offset = 0;
        while (offset < frames) {
            StereoRecordChunk chunk;
            chunk.frames = std::min(StereoRecordChunk::maxFrames, frames - offset);
            if (!samples) {
                std::fill_n(chunk.samples.data(), chunk.frames * 2, 0.0f);
            } else {
                for (unsigned i = 0; i < chunk.frames; ++i) {
                    const auto pair = matrix.mix(samples + (offset + i) * inputChannels);
                    chunk.samples[2 * i] = pair[0];
                    chunk.samples[2 * i + 1] = pair[1];
                }
            }
            if (!queue_->push(chunk)) {
                overflows_.fetch_add(1, std::memory_order_relaxed);
                break;
            }
            offset += chunk.frames;
        }
    }

    void finish() {
        if (writer_.joinable()) {
            writer_.request_stop();
            writer_.join();
        }
        if (open_) {
            open_ = false;
            drwav_uninit(&wav_);
        }
    }

    [[nodiscard]] bool enabled() const noexcept { return active_.load(std::memory_order_relaxed); }
    [[nodiscard]] unsigned overflows() const noexcept { return overflows_.load(std::memory_order_relaxed); }

private:
    drwav wav_{};
    bool open_ = false;
    std::unique_ptr<SpscQueue<StereoRecordChunk, 1024>> queue_;
    std::atomic<bool> active_{false};
    std::atomic<unsigned> overflows_{0};
    std::jthread writer_;
};

std::atomic<HANDLE> stopSignal{nullptr};
BOOL WINAPI stopHandler(DWORD code) {
    if (code != CTRL_C_EVENT && code != CTRL_BREAK_EVENT) return FALSE;
    if (const auto handle = stopSignal.load(std::memory_order_relaxed)) SetEvent(handle);
    return TRUE;
}

struct ConsoleStop {
    explicit ConsoleStop(HANDLE stop) {
        stopSignal.store(stop, std::memory_order_relaxed);
        SetConsoleCtrlHandler(stopHandler, TRUE);
    }
    ~ConsoleStop() {
        SetConsoleCtrlHandler(stopHandler, FALSE);
        stopSignal.store(nullptr, std::memory_order_relaxed);
    }
};

} // namespace

void listDevices() {
    ComApartment com;
    auto source = enumerator();
    for (const auto flow : {eCapture, eRender}) {
        std::wcout << (flow == eCapture ? L"Captura:\n" : L"Reproduccion:\n");
        for (const auto& device : devices(source.Get(), flow))
            std::wcout << L"  " << device.name << L"\n    " << device.id << L'\n';
    }
}

int runRoute(const RouteOptions& options) {
    ComApartment com;
    auto source = enumerator();
    const auto input = choose(source.Get(), eCapture, options.input);
    const auto output = choose(source.Get(), eRender, options.output);
    if (virtualAudio(input.name)) throw std::runtime_error("Usa un micrófono físico para evitar realimentación.");
    if (!virtualAudio(output.name)) throw std::runtime_error("La salida debe ser VB-CABLE o Voicemeeter.");
    for (const auto role : {eConsole, eMultimedia, eCommunications}) {
        ComPtr<IMMDevice> current;
        if (SUCCEEDED(source->GetDefaultAudioEndpoint(eRender, role, &current)) &&
            describe(std::move(current)).id == output.id)
            throw std::runtime_error("Reserva el cable virtual para la voz. Selecciona otra salida predeterminada en Windows.");
    }

    CableRouteLease cable(cableKey(output.name));
    auto captureReady = event(), renderReady = event(), work = event(), stop = event(true);
    ConsoleStop consoleStop(stop.get());
    Stream capture(input, captureReady.get()), render(output, renderReady.get());
    ComPtr<IAudioCaptureClient> reader;
    ComPtr<IAudioRenderClient> writer;
    check(capture.client->GetService(IID_PPV_ARGS(&reader)), "Servicio de captura");
    check(render.client->GetService(IID_PPV_ARGS(&writer)), "Servicio de reproducción");

    std::unique_ptr<MicPipeline> pipeline;
    std::atomic<bool> maxModeActive{false};
    std::atomic<bool> resetMicLatencyHist{false};
    unsigned warmupBlocks = 0;
    if (!options.latencyReference)
        pipeline = std::make_unique<MicPipeline>(options.microphone);
    SpscQueue<MicBlock, 8> incoming, outgoing;
    SpscQueue<Parameter, 16> parameters;
    Stats stats;
    BlockHistogram<10> blockMicroseconds;
    BlockHistogram<100> micEngineMicroseconds;
    BlockHistogram<16384> blockCycles;
    Clock slowestTicks = 0, slowestCycles = 0;
    const auto qpcFrequency = frequency();
    const auto maxDuration = static_cast<Clock>(options.seconds) * qpcFrequency;
    const auto toMicFrames = [](UINT frames, UINT rate) {
        return static_cast<unsigned>((static_cast<std::uint64_t>(frames) * micRate + rate - 1) / rate);
    };
    const auto capturePeriodMic = toMicFrames(capture.period, capture.sampleRate);
    const auto renderPeriodMic = toMicFrames(render.period, render.sampleRate);
    // Con DSP se reserva un periodo de captura y dos de reproducción (en frames de 48 kHz).
    const auto baseQueue = pipeline ? capturePeriodMic + 2 * renderPeriodMic :
        std::max(blockSize, renderPeriodMic) + renderPeriodMic;
    RenderReserve reserve(baseQueue, qpcFrequency);
    RenderFade fade;
    std::wcout << L"Entrada: " << input.name << L" (" << capture.sampleRate << L" Hz)\nSalida: "
               << output.name << L" (" << render.sampleRate << L" Hz)\nPeriodos captura/render: "
               << capture.period << L"/" << render.period
               << L" frames. DSP: " << (pipeline ? pipeline->latencyFrames() : 0) << L" frames.\n"
               << L"Ctrl+C para terminar. Teclas +/- ajustan el trim, [/] ajustan el gate.\n" << std::flush;

    // APM puede usar sus propios locks internos. Solo el trabajador DSP lo llama;
    // el hilo WASAPI nunca espera al trabajador y se comunica por colas SPSC.
    std::latch warmed(1);
    std::jthread worker([&](std::stop_token token) {
        // El trabajador debe completar cada bloque antes de que se agote la reserva de render.
        AudioPriority priority(AVRT_PRIORITY_HIGH);
        stats.workerMmcss.store(priority.task != nullptr, std::memory_order_relaxed);
        const HANDLE events[] = {stop.get(), work.get()};
        const HANDLE currentThread = GetCurrentThread();
        if (pipeline) {
            for (; warmupBlocks < 10; ++warmupBlocks) {
                MicBlock silence{};
                pipeline->process(silence);
            }
        }
        warmed.count_down();
        const auto cpuStart = cpuTime(true);
        MicBlock frame;
        int lastMicParamVer = options.ipc ? options.ipc->paramVersion.load(std::memory_order_relaxed) : 0;
        bool prevWantMax = false;
        unsigned dfnWarmupLeft = 0;
        bool maxActiveOutput = false;
        std::uint64_t modeBlockMaxUs = 0;
        auto applyIpcParams = [&](auto& proc) {
            if (!options.ipc) return;
            proc.apply({ParameterId::bypass, options.ipc->micBypass.load(std::memory_order_relaxed) ? 1.0f : 0.0f});
            proc.apply({ParameterId::trim, options.ipc->micTrimDb.load(std::memory_order_relaxed)});
            proc.apply({ParameterId::threshold, options.ipc->micThresholdDb.load(std::memory_order_relaxed)});
            proc.apply({ParameterId::gateHold, options.ipc->micGateHoldMs.load(std::memory_order_relaxed)});
            proc.apply({ParameterId::eqEnabled, options.ipc->micEqEnabled.load(std::memory_order_relaxed) ? 1.0f : 0.0f});
            proc.apply({ParameterId::highPassHz, options.ipc->micHighPassHz.load(std::memory_order_relaxed)});
            proc.apply({ParameterId::bodyDb, options.ipc->micBodyDb.load(std::memory_order_relaxed)});
            proc.apply({ParameterId::presenceDb, options.ipc->micPresenceDb.load(std::memory_order_relaxed)});
        };
        while (!token.stop_requested()) {
            if (WaitForMultipleObjects(2, events, FALSE, 100) == WAIT_OBJECT_0) break;
            if (options.externalStopEvent && WaitForSingleObject(static_cast<HANDLE>(options.externalStopEvent), 0) == WAIT_OBJECT_0) break;
            DfnMaxProcessor* dfnMax = options.ipc
                ? static_cast<DfnMaxProcessor*>(options.ipc->dfnMaxPtr.load(std::memory_order_acquire))
                : nullptr;
            if (options.ipc) {
                const int ver = options.ipc->paramVersion.load(std::memory_order_relaxed);
                if (ver != lastMicParamVer) {
                    lastMicParamVer = ver;
                    if (pipeline) applyIpcParams(*pipeline);
                    if (dfnMax) applyIpcParams(*dfnMax);
                }
            }
            Parameter parameter{};
            while (parameters.pop(parameter)) {
                if (pipeline) pipeline->apply(parameter);
                if (dfnMax) dfnMax->apply(parameter);
            }
            while (!token.stop_requested() && incoming.pop(frame)) {
                float inPeak = 0.0f;
                for (float s : frame.samples) inPeak = std::max(inPeak, std::abs(s));
                if (pipeline) {
                    dfnMax = options.ipc
                        ? static_cast<DfnMaxProcessor*>(options.ipc->dfnMaxPtr.load(std::memory_order_acquire))
                        : nullptr;
                    const bool wantMax = options.ipc &&
                        (options.ipc->micCleanState.load(std::memory_order_relaxed) == 2) &&
                        (dfnMax != nullptr);
                    if (wantMax != prevWantMax) {
                        if (wantMax) {
                            dfnMax->resetState();
                            applyIpcParams(*dfnMax);
                            // R41: llenar la línea de retardo de alineación (2 bloques ≈ 20 ms) antes del fundido.
                            dfnWarmupLeft = 2;
                        } else {
                            dfnWarmupLeft = 0;
                        }
                        prevWantMax = wantMax;
                    }

                    const bool targetOutputMax = wantMax && (dfnWarmupLeft == 0);
                    const bool outputChanged = (targetOutputMax != maxActiveOutput);
                    if (outputChanged) {
                        maxActiveOutput = targetOutputMax;
                        maxModeActive.store(maxActiveOutput, std::memory_order_relaxed);
                        resetMicLatencyHist.store(true, std::memory_order_release);
                        modeBlockMaxUs = 0;
                    }

                    ULONG64 cyclesBefore = 0, cyclesAfter = 0;
                    const BOOL measuredCycles = QueryThreadCycleTime(currentThread, &cyclesBefore);
                    const Clock begin = ticks();
                    if (wantMax && dfnWarmupLeft > 0) {
                        // Mantener la salida de pipeline mientras DFN3/RNNoise llenan su retardo de alineación.
                        MicBlock warmFrame = frame;
                        (void)dfnMax->process(warmFrame);
                        pipeline->process(frame);
                        --dfnWarmupLeft;
                    } else if (outputChanged) {
                        // R41: fundido de 10 ms (480 muestras) en cada cambio de salida efectivo.
                        MicBlock altFrame = frame;
                        if (maxActiveOutput) {
                            pipeline->process(altFrame);
                            if (dfnMax->process(frame) && options.ipc) {
                                options.ipc->micHealth.dfnFallbackBlocks.fetch_add(1, std::memory_order_relaxed);
                            }
                        } else {
                            if (dfnMax && dfnMax->process(altFrame) && options.ipc) {
                                options.ipc->micHealth.dfnFallbackBlocks.fetch_add(1, std::memory_order_relaxed);
                            }
                            pipeline->process(frame);
                        }
                        for (size_t i = 0; i < blockSize; ++i) {
                            const float a = static_cast<float>(i + 1) / static_cast<float>(blockSize);
                            frame.samples[i] = (1.0f - a) * altFrame.samples[i] + a * frame.samples[i];
                        }
                    } else if (maxActiveOutput) {
                        if (dfnMax->process(frame) && options.ipc) {
                            options.ipc->micHealth.dfnFallbackBlocks.fetch_add(1, std::memory_order_relaxed);
                        }
                    } else {
                        pipeline->process(frame);
                    }
                    if (wantMax && options.ipc) {
                        options.ipc->micDfnCpuPct.store(dfnMax->cpuPercent(), std::memory_order_relaxed);
                    }
                    const Clock duration = ticks() - begin;
                    frame.arrivalTick = duration;
                    const bool haveCycles = measuredCycles && QueryThreadCycleTime(currentThread, &cyclesAfter)
                        && cyclesAfter >= cyclesBefore;
                    if (haveCycles) blockCycles.add(cyclesAfter - cyclesBefore);
                    if (duration > slowestTicks) {
                        slowestTicks = duration;
                        slowestCycles = haveCycles ? cyclesAfter - cyclesBefore : 0;
                    }
                    // Redondea hacia arriba al microsegundo para conservar los excesos de plazo.
                    const std::uint64_t blockUs = (duration * 1000000 + qpcFrequency - 1) / qpcFrequency;
                    blockMicroseconds.add(blockUs);
                    if (blockUs > modeBlockMaxUs) {
                        modeBlockMaxUs = blockUs;
                        if (options.ipc) {
                            options.ipc->micHealth.dspBlockMaxMs.store(
                                static_cast<float>(modeBlockMaxUs) / 1000.0f, std::memory_order_relaxed);
                        }
                    }
                    if (options.ipc) {
                        const float algoMs = maxActiveOutput
                            ? 32.9f
                            : static_cast<float>(pipeline->latencyFrames()) * 1000.0f / micRate;
                        options.ipc->micHealth.algoLatencyMs.store(algoMs, std::memory_order_relaxed);
                    }
                }
                if (options.externalMeters) {
                    float outPeak = 0.0f;
                    double sumSq = 0.0;
                    for (float s : frame.samples) {
                        outPeak = std::max(outPeak, std::abs(s));
                        sumSq += static_cast<double>(s) * s;
                    }
                    options.externalMeters->micInputPeak = inPeak;
                    options.externalMeters->micOutputPeak = outPeak;
                    options.externalMeters->micRms = static_cast<float>(std::sqrt(sumSq / frame.samples.size()));
                    if (inPeak > outPeak && inPeak > 1e-6f && outPeak > 1e-6f) {
                        options.externalMeters->micGainReductionDb = 20.0f * std::log10(inPeak / outPeak);
                    } else {
                        options.externalMeters->micGainReductionDb = 0.0f;
                    }
                }
                if (!outgoing.push(frame)) stats.dspDrops.fetch_add(1, std::memory_order_relaxed);
            }
        }
        stats.apmErrors.store(pipeline ? pipeline->apmErrors() : 0, std::memory_order_relaxed);
        stats.dspCpu.store(cpuTime(true) - cpuStart, std::memory_order_relaxed);
    });

    std::jthread control([&](std::stop_token token) {
        const HANDLE terminal = GetStdHandle(STD_INPUT_HANDLE);
        DWORD mode = 0;
        if (!GetConsoleMode(terminal, &mode)) return;
        const HANDLE events[] = {stop.get(), terminal};
        float trim = 0, threshold = options.microphone.threshold;
        while (!token.stop_requested()) {
            const auto waiting = WaitForMultipleObjects(2, events, FALSE, 100);
            if (waiting == WAIT_OBJECT_0) break;
            if (waiting != WAIT_OBJECT_0 + 1) continue;
            INPUT_RECORD inputRecord{};
            DWORD received = 0;
            if (!ReadConsoleInputW(terminal, &inputRecord, 1, &received) || !received ||
                inputRecord.EventType != KEY_EVENT || !inputRecord.Event.KeyEvent.bKeyDown) continue;
            const auto key = inputRecord.Event.KeyEvent.uChar.UnicodeChar;
            if (key == L'+' || key == L'-') {
                trim = std::clamp(trim + (key == L'+' ? 1 : -1), -12.0f, 12.0f);
                parameters.push({ParameterId::trim, trim});
            } else if (key == L'[' || key == L']') {
                threshold = std::clamp(threshold + (key == L']' ? 1 : -1), -70.0f, -15.0f);
                parameters.push({ParameterId::threshold, threshold});
            }
        }
    });

    BYTE* startup = nullptr;
    warmed.wait();
    check(writer->GetBuffer(render.buffer, &startup), "Preparar reproducción");
    check(writer->ReleaseBuffer(render.buffer, AUDCLNT_BUFFERFLAGS_SILENT), "Preparar silencio");
    const auto start = ticks(), startCpu = cpuTime();
    check(capture.start(), "Iniciar captura");
    check(render.start(), "Iniciar reproducción");

    HRESULT result = S_OK;
    bool primed = false;
    bool recovering = false;
    unsigned recoveredUnderruns = 0;
    unsigned filled = 0;
    auto fifo = std::make_unique<RenderFifo<1>>();
    fifo->setRates(micRate, render.sampleRate);
    std::unique_ptr<RenderFifo<1>> captureResampler;
    std::vector<float> captureMono;
    if (capture.sampleRate != micRate) {
        captureResampler = std::make_unique<RenderFifo<1>>();
        captureResampler->setRates(capture.sampleRate, micRate);
        captureMono.resize(capture.buffer);
    }
    const double captureStep = static_cast<double>(capture.sampleRate) / micRate;
    MicBlock batch{};
    ActiveChannel channelSelector(capture.channels);
    std::uint64_t lastMicTransitUs = 0;
    const HANDLE events[] = {stop.get(), captureReady.get(), renderReady.get()};
    bool ioMmcss = false;
    const auto ioCpuStart = cpuTime(true);
    if (options.ipc) {
        options.ipc->micHealth.engineP50Ms.store(
            static_cast<float>(baseQueue + (pipeline ? pipeline->latencyFrames() : 0)) * 1000.0f / micRate,
            std::memory_order_relaxed);
        options.ipc->micHealth.reserveMs.store(
            static_cast<float>(baseQueue) * 1000.0f / micRate,
            std::memory_order_relaxed);
        {
            std::lock_guard lock(options.ipc->metaMutex);
            options.ipc->micHealth.lastError.clear();
        }
        options.ipc->micHealth.deviceState.store(0, std::memory_order_relaxed);
        options.ipc->micHealth.phase.store(2, std::memory_order_release);
    }
    {
        AudioPriority priority(AVRT_PRIORITY_HIGH);
        ioMmcss = priority.task != nullptr;
        while (SUCCEEDED(result)) {
            if (options.externalStopEvent && WaitForSingleObject(static_cast<HANDLE>(options.externalStopEvent), 0) == WAIT_OBJECT_0) break;
            if (options.ipc && !options.ipc->micRouteDesired.load(std::memory_order_relaxed)) break;
            if (maxDuration && ticks() - start >= maxDuration) break;
            const auto active = WaitForMultipleObjects(3, events, FALSE, 50);
            if (active == WAIT_OBJECT_0) break;
            if (active == WAIT_FAILED) { result = HRESULT_FROM_WIN32(GetLastError()); break; }

            UINT packet = 0;
            while (active == WAIT_OBJECT_0 + 1 && SUCCEEDED(result = reader->GetNextPacketSize(&packet)) && packet) {
                BYTE* data = nullptr;
                UINT frames = 0;
                DWORD flags = 0;
                UINT64 timestamp = 0;
                result = reader->GetBuffer(&data, &frames, &flags, nullptr, &timestamp);
                if (FAILED(result)) break;
                if (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY) {
                    if (primed) ++stats.captureGaps;
                    filled = 0;
                }
                if (flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) timestamp = 0;
                const auto* interleaved = reinterpret_cast<const float*>(data);
                if (captureResampler) {
                    for (unsigned frame = 0; frame < frames; ++frame) {
                        captureMono[frame] = flags & AUDCLNT_BUFFERFLAGS_SILENT ? 0 :
                            channelSelector.next(interleaved + frame * capture.channels);
                    }
                    if (!captureResampler->push(captureMono.data(), 1, frames, timestamp)) ++stats.overruns;
                    while (captureResampler->canRender(1, captureStep)) {
                        if (filled == 0) {
                            batch.qpc100ns = captureResampler->timestamp();
                            batch.arrivalTick = ticks();
                        }
                        batch.samples[filled++] = captureResampler->next(captureStep)[0];
                        if (filled == blockSize) {
                            if (incoming.push(batch)) SetEvent(work.get());
                            else ++stats.overruns;
                            filled = 0;
                        }
                    }
                } else {
                    for (unsigned frame = 0; frame < frames; ++frame) {
                        if (filled == 0) {
                            batch.qpc100ns = timestamp ? timestamp + frame * 10000000ULL / micRate : 0;
                            batch.arrivalTick = ticks();
                        }
                        batch.samples[filled++] = flags & AUDCLNT_BUFFERFLAGS_SILENT ? 0 :
                            channelSelector.next(interleaved + frame * capture.channels);
                        if (filled == blockSize) {
                            if (incoming.push(batch)) SetEvent(work.get());
                            else ++stats.overruns;
                            filled = 0;
                        }
                    }
                }
                result = reader->ReleaseBuffer(frames);
                if (FAILED(result)) break;
            }
            if (FAILED(result)) break;
            if (active != WAIT_OBJECT_0 + 2) continue;

            MicBlock completed{};
            while (outgoing.pop(completed)) {
                if (completed.arrivalTick) {
                    lastMicTransitUs = completed.arrivalTick * 1000000ULL / qpcFrequency;
                }
                if (!fifo->push(completed.samples.data(), 1, blockSize, completed.qpc100ns)) ++stats.overruns;
            }
            UINT padding = 0;
            if (FAILED(result = render.client->GetCurrentPadding(&padding))) break;
            if (padding == render.buffer) continue;
            const auto frames = render.buffer - padding;
            BYTE* data = nullptr;
            if (FAILED(result = writer->GetBuffer(frames, &data))) break;
            const auto now = ticks();
            const auto sinceStart = now - start;
            reserve.update(sinceStart);
            const double stride = fifo->step(reserve.target());
            const bool ready = fifo->canRender(frames, stride);
            if (!primed && fade.silent() && fifo->size() >= reserve.target() && ready) primed = true;
            if (primed && !ready) {
                if (sinceStart < qpcFrequency) ++stats.startupUnderruns;
                else if (stats.underruns++ == 0) stats.firstUnderrun = sinceStart;
                if (options.ipc) options.ipc->micHealth.underruns.store(stats.underruns, std::memory_order_relaxed);
                reserve.underrun(sinceStart);
                primed = false;
                recovering = true;
            }

            DWORD flags = AUDCLNT_BUFFERFLAGS_SILENT;
            auto* target = reinterpret_cast<float*>(data);
            if (primed) {
                const auto renderTime = static_cast<Clock>(now * (10000000.0 / qpcFrequency));
                const auto stamp = fifo->timestamp();
                stats.recordLatency(renderTime + padding * 10000000ULL / render.sampleRate, stamp);
                for (unsigned frame = 0; frame < frames; ++frame) {
                    const float mono = fade.audio(fifo->next(stride)[0]);
                    std::fill_n(target + frame * render.channels, render.channels, mono);
                }
                if (resetMicLatencyHist.exchange(false, std::memory_order_acquire)) {
                    micEngineMicroseconds.reset();
                }
                const auto toMicMicros = [](std::uint64_t f) { return (f * 1000000ULL + micRate - 1) / micRate; };
                const auto fifoUs = toMicMicros(fifo->size());
                const auto algoUs = maxModeActive.load(std::memory_order_relaxed)
                    ? 32900ULL
                    : ((pipeline && pipeline->latencyFrames() > blockSize)
                        ? toMicMicros(pipeline->latencyFrames() - blockSize) : 0ULL);
                micEngineMicroseconds.add(lastMicTransitUs + fifoUs + algoUs);
                if (options.ipc && ((micEngineMicroseconds.count() & 31u) == 0u || micEngineMicroseconds.count() <= 8u)) {
                    options.ipc->micHealth.engineP50Ms.store(
                        static_cast<float>(micEngineMicroseconds.percentile(50)) / 1000.0f,
                        std::memory_order_relaxed);
                    options.ipc->micHealth.engineP95Ms.store(
                        static_cast<float>(micEngineMicroseconds.percentile(95)) / 1000.0f,
                        std::memory_order_relaxed);
                }
                stats.renderedFrames += frames;
                flags = 0;
            } else if (!fade.silent()) {
                for (unsigned frame = 0; frame < frames; ++frame) {
                    const float mono = fade.gap();
                    std::fill_n(target + frame * render.channels, render.channels, mono);
                }
                flags = 0;
            }
            result = writer->ReleaseBuffer(frames, flags);
            if (SUCCEEDED(result) && primed && recovering && fade.atFullLevel()) {
                ++recoveredUnderruns;
                recovering = false;
            }
        }
    }

    const auto ioCpu = cpuTime(true) - ioCpuStart;
    SetEvent(stop.get());
    worker.join();
    control.join();
    const double elapsed = static_cast<double>(ticks() - start) / static_cast<double>(qpcFrequency);
    const double cpu = static_cast<double>(cpuTime() - startCpu) / 100000.0 / elapsed;
    std::wcout << std::fixed << std::setprecision(3)
        << L"RESULT seconds=" << elapsed << L" cpu_core_percent=" << cpu
        << L" cpu_io_percent=" << static_cast<double>(ioCpu) / 100000.0 / elapsed
        << L" cpu_dsp_percent=" << static_cast<double>(stats.dspCpu.load()) / 100000.0 / elapsed
        << L" dsp_blocks=" << blockMicroseconds.count()
        << L" dsp_block_p50_ms=" << blockMicroseconds.percentile(50) / 1000.0
        << L" dsp_block_p99_ms=" << blockMicroseconds.percentile(99) / 1000.0
        << L" dsp_block_max_ms=" << blockMicroseconds.maximum() / 1000.0
        << L" dsp_cycle_samples=" << blockCycles.count()
        << L" dsp_block_p50_cycles=" << blockCycles.percentile(50)
        << L" dsp_block_p99_cycles=" << blockCycles.percentile(99)
        << L" dsp_block_max_cycles=" << blockCycles.maximum()
        << L" dsp_slowest_block_cycles=" << slowestCycles
        << L" underruns=" << stats.underruns << L" startup_underruns=" << stats.startupUnderruns
        << L" recovered_underruns=" << recoveredUnderruns << L" warmup_blocks=" << warmupBlocks
        << L" capture_period_frames=" << capture.period << L" render_period_frames=" << render.period
        << L" render_min_period_frames=" << render.minimumPeriod
        << L" first_underrun_ms="
        << static_cast<double>(stats.firstUnderrun) * 1000 / qpcFrequency << L" overruns=" << stats.overruns
        << L" capture_gaps=" << stats.captureGaps << L" dsp_drops=" << stats.dspDrops.load()
        << L" apm_errors=" << stats.apmErrors.load() << L" rendered_frames=" << stats.renderedFrames
        << L" fifo_target_frames=" << reserve.target() << L" max_fifo_target_frames=" << reserve.peak()
        << L" timing_samples=" << stats.samples << L" input_to_render_p50_ms=" << stats.percentile(50)
        << L" input_to_render_p95_ms=" << stats.percentile(95)
        << L" mmcss_io=" << ioMmcss << L" mmcss_dsp=" << stats.workerMmcss.load() << L'\n';
    check(result, "Procesamiento WASAPI");
    return (stats.underruns || stats.overruns || stats.captureGaps || stats.dspDrops.load() ||
        stats.apmErrors.load() || !stats.renderedFrames || !ioMmcss || !stats.workerMmcss.load()) ? 1 : 0;
}

int runGameRoute(const GameRouteOptions& options) {
    ComApartment com;
    auto endpoints = enumerator();
    const auto input = choose(endpoints.Get(), eCapture, options.input);
    const auto gameCable = cableKey(input.name);
    if (gameCable.empty()) throw std::runtime_error("--game requiere la salida de captura de un cable virtual.");

    if (!options.gameOnly) {
        const auto microphone = choose(endpoints.Get(), eRender, options.microphoneOutput);
        const auto microphoneCable = cableKey(microphone.name);
        if (microphoneCable.empty()) throw std::runtime_error("--mic-output requiere la entrada de reproducción de un cable virtual.");
        if (microphoneCable == gameCable) throw std::runtime_error("El juego y el micrófono requieren cables virtuales distintos.");
    } else if (!options.ipc && anotherEngineIsRunning()) {
        throw std::runtime_error("Hay otro AudioHD Engine activo. --game-only requiere usar el cable de forma exclusiva.");
    }
    CableRouteLease cable(gameCable);
    for (const auto& endpoint : devices(endpoints.Get(), eRender)) {
        if (cableKey(endpoint.name) == gameCable && engineAlreadyRenders(endpoint.handle.Get()))
            throw std::runtime_error("Una ruta de micrófono de AudioHD Engine ya está usando el cable de juego.");
    }

    ComPtr<IMMDevice> defaultOutput;
    Device output;
    if (options.output.empty()) {
        check(endpoints->GetDefaultAudioEndpoint(eRender, eMultimedia, &defaultOutput), "Salida predeterminada para juegos");
        output = describe(std::move(defaultOutput));
    } else {
        output = choose(endpoints.Get(), eRender, options.output);
    }
    if (virtualAudio(output.name)) throw std::runtime_error("Selecciona la salida de los audífonos para evitar realimentación.");

    auto captureReady = event(), renderReady = event(), stop = event(true);
    std::unique_ptr<ConsoleStop> consoleStop;
    if (!options.externalStopEvent) consoleStop = std::make_unique<ConsoleStop>(stop.get());
    ComPtr<DeviceNotifier> notifier(new DeviceNotifier(input.id, output.id, stop.get()));
    endpoints->RegisterEndpointNotificationCallback(notifier.Get());
    struct UnregisterNotifier {
        IMMDeviceEnumerator* e;
        IMMNotificationClient* n;
        ~UnregisterNotifier() { if (e && n) e->UnregisterEndpointNotificationCallback(n); }
    } unregisterNotifier{endpoints.Get(), notifier.Get()};
    Stream capture(input, captureReady.get(), 1000000), render(output, renderReady.get());
    ComPtr<IAudioCaptureClient> reader;
    ComPtr<IAudioRenderClient> writer;
    check(capture.client->GetService(IID_PPV_ARGS(&reader)), "Servicio de captura del juego");
    check(render.client->GetService(IID_PPV_ARGS(&writer)), "Servicio de reproducción del juego");

    const auto preset = referencePreset(options.preset);
    ChainSwapper chainSwapper(std::make_unique<Chain>(micRate, 2, preset));
    std::atomic<bool> bypass{options.bypass};
    std::unique_ptr<EngineIpcState> ownedIpc;
    if (!options.ipc) {
        ownedIpc = std::make_unique<EngineIpcState>();
        ownedIpc->gameBypass.store(options.bypass);
        ownedIpc->preset = options.preset;
        ownedIpc->latencyMode = options.minimumLatency ? "minimum" : "stable";
    }
    EngineIpcState& ipcState = options.ipc ? *options.ipc : *ownedIpc;
    std::unique_ptr<IpcServer> ownedIpcServer;
    if (!options.ipc) ownedIpcServer = std::make_unique<IpcServer>(ipcState);
    std::unique_ptr<SharedMetersWriter> ownedMetersWriter;
    if (!options.externalMeters) ownedMetersWriter = std::make_unique<SharedMetersWriter>();
    int lastPresetVer = ipcState.presetVersion.load();
    std::jthread presetControl([&](std::stop_token token) {
        while (!token.stop_requested()) {
            chainSwapper.reclaimRetired();
            const int cur = ipcState.presetVersion.load(std::memory_order_relaxed);
            if (cur != lastPresetVer) {
                lastPresetVer = cur;
                std::string nextPreset;
                {
                    std::lock_guard lock(ipcState.metaMutex);
                    nextPreset = ipcState.preset;
                }
                chainSwapper.submit(std::make_unique<Chain>(micRate, 2, referencePreset(nextPreset)));
            }
            Sleep(20);
        }
    });
    const auto toMicFrames = [](UINT frames, UINT rate) {
        return static_cast<unsigned>((static_cast<std::uint64_t>(frames) * micRate + rate - 1) / rate);
    };
    const auto toCaptureFrames = [&](unsigned micFrames) {
        return static_cast<unsigned>((static_cast<std::uint64_t>(micFrames) * capture.sampleRate + micRate - 1) / micRate);
    };
    const auto capturePeriodMic = toMicFrames(capture.period, capture.sampleRate);
    const auto renderPeriodMic = toMicFrames(render.period, render.sampleRate);
    const auto baseReserve = std::clamp(capturePeriodMic * 3 / 4, 240u, 360u);
    const auto jitterFilePath = []() -> std::filesystem::path {
        wchar_t buf[MAX_PATH]{};
        const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", buf, MAX_PATH);
        if (!len || len >= MAX_PATH) return {};
        return std::filesystem::path(buf) / L"AudioHD" / L"jitter.json";
    }();
    auto loadWarmReserve = [&]() -> unsigned {
        const unsigned defaultWarm = 15 * micRate / 1000;
        if (options.minimumLatency || jitterFilePath.empty()) return defaultWarm;
        std::ifstream in(jitterFilePath);
        if (!in) return defaultWarm;
        std::string content((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        const std::string key = "\"" + std::string(input.id.begin(), input.id.end()) + "\":";
        const auto pos = content.find(key);
        if (pos == std::string::npos) return defaultWarm;
        try {
            const unsigned val = static_cast<unsigned>(std::stoul(content.substr(pos + key.size())));
            return std::clamp(val * 8 / 10, baseReserve, 25u * micRate / 1000u);
        } catch (...) {
            return defaultWarm;
        }
    };
    std::vector<float> stereo(static_cast<std::size_t>(std::max<UINT>(render.buffer, toMicFrames(render.buffer, render.sampleRate) + 64)) * 2);
    const auto qpcFrequency = frequency();
    const auto maxDuration = static_cast<Clock>(options.seconds) * qpcFrequency;
    JitterReserve reserve(baseReserve, qpcFrequency, options.minimumLatency, loadWarmReserve());
    std::array<RenderFade, 2> fade;
    auto fifo = std::make_unique<RenderFifo<2>>();
    fifo->setChannelMask(capture.channels, capture.channelMask);
    fifo->setRates(capture.sampleRate, micRate);
    std::unique_ptr<RenderFifo<2>> outputFifo;
    if (render.sampleRate != micRate) {
        outputFifo = std::make_unique<RenderFifo<2>>();
        outputFifo->setRates(micRate, render.sampleRate);
    }
    const double outStep = static_cast<double>(micRate) / render.sampleRate;
    InputRecorder recorder(options.recordInput, capture.sampleRate);
    Stats stats;
    BlockHistogram<100> engineMicroseconds;
    BlockHistogram<10> dspMicroseconds;
    BlockHistogram<100> reserveMicroseconds;
    BlockHistogram<100> captureLateMicroseconds;
    BlockHistogram<100> marginMicroseconds;
    BlockHistogram<16384> dspCycles;
    const auto toMicros = [](std::uint64_t frames) { return (frames * 1000000ULL + micRate - 1) / micRate; };
    const auto toCaptureMicros = [&](std::uint64_t frames) {
        return (frames * 1000000ULL + capture.sampleRate - 1) / capture.sampleRate;
    };
    const auto deviceFloor = toMicros(capturePeriodMic + renderPeriodMic);
    const auto dspLatency = chainSwapper.latencyFrames();
    std::wcout << L"Juego: " << input.name << L" (" << capture.sampleRate << L" Hz) → "
               << output.name << L" (" << render.sampleRate << L" Hz)"
               << L"\nPeriodos captura/render: " << capture.period << L"/" << render.period
               << L" muestras (bufer captura: " << capture.buffer << L")."
               << L"\nB alterna el A/B. Ctrl+C termina la ruta.\n" << std::flush;

    std::jthread control([&](std::stop_token token) {
        const HANDLE terminal = GetStdHandle(STD_INPUT_HANDLE);
        DWORD mode = 0;
        if (!GetConsoleMode(terminal, &mode)) return;
        const HANDLE events[] = {stop.get(), terminal};
        while (!token.stop_requested()) {
            const auto waiting = WaitForMultipleObjects(2, events, FALSE, 100);
            if (waiting == WAIT_OBJECT_0 || waiting == WAIT_FAILED) break;
            if (waiting != WAIT_OBJECT_0 + 1) continue;
            INPUT_RECORD record{};
            DWORD read = 0;
            if (ReadConsoleInputW(terminal, &record, 1, &read) && read && record.EventType == KEY_EVENT &&
                record.Event.KeyEvent.bKeyDown && record.Event.KeyEvent.wVirtualKeyCode == 'B')
                bypass.store(!bypass.load(std::memory_order_relaxed), std::memory_order_relaxed);
        }
    });

    BYTE* startup = nullptr;
    check(writer->GetBuffer(render.buffer, &startup), "Preparar salida del juego");
    check(writer->ReleaseBuffer(render.buffer, AUDCLNT_BUFFERFLAGS_SILENT), "Preparar silencio");
    const auto start = ticks(), startCpu = cpuTime();
    check(capture.start(), "Iniciar captura del juego");
    check(render.start(), "Iniciar reproducción del juego");
    const HANDLE events[] = {stop.get(), captureReady.get(), renderReady.get()};
    HRESULT result = S_OK;
    unsigned recovered = 0;
    unsigned hardGaps = 0;
    unsigned primingDiscardedFrames = 0;
    bool primed = false, recovering = false;
    bool mmcss = false;
    WsolaConcealer<2> wsola;
    struct UnderrunTrace {
        std::size_t fifoFrames = 0;
        std::size_t requiredFrames = 0;
        unsigned reserveTarget = 0;
        double msSinceCapture = 0.0;
        double msSinceRender = 0.0;
        double elapsedSec = 0.0;
        bool gapWithin50ms = false;
    };
    std::array<UnderrunTrace, 32> underrunTraces{};
    std::size_t underrunTraceCount = 0;
    Clock lastCaptureTick = start;
    Clock lastRenderTick = start;
    Clock lastGapTick = 0;
    Clock excessStartElapsed = 0;
    Clock lastConcealElapsed = 0;
    Clock lastAccelElapsed = 0;
    bool excessActive = false;
    DropReserveP99 dropReserve(
        toCaptureFrames(baseReserve),
        toCaptureFrames(2 * micRate / 1000),
        toCaptureFrames(25 * micRate / 1000),
        toCaptureFrames(reserve.target()));
    struct FifoTraceEntry {
        double elapsedSec = 0.0;
        std::size_t fifo = 0;
        std::size_t target = 0;
        double correction = 0.0;
        bool captureArrived = false;
    };
    std::array<FifoTraceEntry, 200> fifoTrace{};
    std::size_t fifoTraceIdx = 0;
    bool fifoTraceWrapped = false;
    bool captureArrivedThisCycle = false;
    if (options.ipc) {
        {
            std::lock_guard lock(options.ipc->metaMutex);
            options.ipc->gameHealth.lastError.clear();
        }
        options.ipc->gameHealth.deviceState.store(0, std::memory_order_relaxed);
        options.ipc->gameHealth.phase.store(2, std::memory_order_release);
    }
    {
        // Captura, deriva y GameChain comparten el hilo que entrega al dispositivo.
        AudioPriority priority(AVRT_PRIORITY_HIGH);
        mmcss = priority.task != nullptr;
        const HANDLE currentThread = GetCurrentThread();
        while (SUCCEEDED(result) && ipcState.running.load(std::memory_order_relaxed)) {
            if (options.externalStopEvent && WaitForSingleObject(static_cast<HANDLE>(options.externalStopEvent), 0) == WAIT_OBJECT_0) break;
            if (options.ipc && !options.ipc->gameRouteDesired.load(std::memory_order_relaxed)) break;
            if (notifier && notifier->invalidated.load(std::memory_order_relaxed)) {
                result = AUDCLNT_E_DEVICE_INVALIDATED;
                break;
            }
            if (maxDuration && ticks() - start >= maxDuration) break;
            const auto active = WaitForMultipleObjects(3, events, FALSE, 50);
            if (active == WAIT_OBJECT_0) break;
            if (active == WAIT_FAILED) { result = HRESULT_FROM_WIN32(GetLastError()); break; }

            UINT packet = 0;
            bool firstPacketInBurst = true;
            const double capturePeriodMs = static_cast<double>(capture.period) * 1000.0 / capture.sampleRate;
            while ((active == WAIT_OBJECT_0 + 1 || active == WAIT_OBJECT_0 + 2) &&
                   SUCCEEDED(result = reader->GetNextPacketSize(&packet)) && packet) {
                BYTE* data = nullptr;
                UINT frames = 0;
                DWORD flags = 0;
                UINT64 timestamp = 0;
                result = reader->GetBuffer(&data, &frames, &flags, nullptr, &timestamp);
                if (FAILED(result)) break;
                const auto capNow = ticks();
                if (firstPacketInBurst) {
                    firstPacketInBurst = false;
                    captureArrivedThisCycle = true;
                    if (primed) {
                        const double sinceCapMs = static_cast<double>(capNow - lastCaptureTick) * 1000.0 / qpcFrequency;
                        const double lateMs = std::max(0.0, sinceCapMs - capturePeriodMs);
                        captureLateMicroseconds.add(static_cast<std::uint64_t>(lateMs * 1000.0));
                    }
                }
                lastCaptureTick = capNow;
                if (primed && (flags & AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY)) {
                    ++stats.captureGaps;
                    lastGapTick = capNow;
                }
                if (flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) timestamp = 0;
                const auto* samples = flags & AUDCLNT_BUFFERFLAGS_SILENT ? nullptr : reinterpret_cast<float*>(data);
                recorder.push(samples, capture.channels, frames, fifo->matrix());
                if (!fifo->push(samples, capture.channels, frames, timestamp)) ++stats.overruns;
                result = reader->ReleaseBuffer(frames);
                if (FAILED(result)) break;
            }
            if (FAILED(result)) break;
            if (active != WAIT_OBJECT_0 + 2) continue;

            UINT padding = 0;
            if (FAILED(result = render.client->GetCurrentPadding(&padding))) break;
            if (padding == render.buffer) continue;
            const auto frames = render.buffer - padding;
            BYTE* data = nullptr;
            if (FAILED(result = writer->GetBuffer(frames, &data))) break;

            const auto now = ticks();
            const auto elapsed = now - start;
            reserve.update(elapsed);
            unsigned chainFrames = frames;
            if (outputFifo) {
                const auto outNeeded = outputFifo->needed(frames, outStep);
                chainFrames = outNeeded > outputFifo->size() ? static_cast<unsigned>(outNeeded - outputFifo->size()) : 0;
            }
            const auto reserveCapture = options.minimumLatency ? toCaptureFrames(reserve.target()) : dropReserve.target();
            const auto lookahead = fifo->needed(1, static_cast<double>(capture.sampleRate) / micRate);
            const auto nominalChainFrames = outputFifo ? toMicFrames(frames, render.sampleRate) : frames;
            const auto targetInFifo = fifo->needed(nominalChainFrames, static_cast<double>(capture.sampleRate) / micRate) + reserveCapture;
            const double stride = fifo->step(static_cast<unsigned>(targetInFifo));
            const auto required = chainFrames ? fifo->needed(chainFrames, stride) : 0;
            if (!options.traceFifo.empty()) {
                fifoTrace[fifoTraceIdx] = {
                    static_cast<double>(elapsed) / qpcFrequency,
                    fifo->size(),
                    targetInFifo,
                    fifo->correction(),
                    captureArrivedThisCycle
                };
                if (++fifoTraceIdx == fifoTrace.size()) {
                    fifoTraceIdx = 0;
                    fifoTraceWrapped = true;
                }
                captureArrivedThisCycle = false;
            }
            if (primed) {
                const auto marginFrames = fifo->size() > required ? fifo->size() - required : 0;
                marginMicroseconds.add(toCaptureMicros(marginFrames));
            }
            if (!primed && fade[0].silent() && fifo->size() >= required + reserveCapture) {
                // Descarta la cola excedente únicamente al arrancar o re-cebar después de un corte.
                primingDiscardedFrames += fifo->prime(required + reserveCapture);
                primed = true;
            }
            bool concealingThisBlock = false;
            if (primed && fifo->size() < required) {
                if (chainFrames > 0 && wsola.canConceal(chainFrames)) {
                    concealingThisBlock = wsola.conceal(stereo.data(), chainFrames);
                    if (concealingThisBlock) {
                        lastConcealElapsed = elapsed;
                        excessActive = false;
                        dropReserve.observe(-static_cast<int>(toCaptureFrames(chainFrames)), capture.period, wsola.concealedEvents());
                        if (options.ipc) options.ipc->gameHealth.concealedEvents.store(wsola.concealedEvents(), std::memory_order_relaxed);
                    }
                }
                if (!concealingThisBlock) {
                    if (elapsed < qpcFrequency) ++stats.startupUnderruns;
                    else {
                        if (stats.underruns++ == 0) stats.firstUnderrun = elapsed;
                        ++hardGaps;
                        if (options.ipc) {
                            options.ipc->gameHealth.underruns.store(stats.underruns, std::memory_order_relaxed);
                            options.ipc->gameHealth.hardGaps.store(hardGaps, std::memory_order_relaxed);
                        }
                    }
                    if (underrunTraceCount < underrunTraces.size()) {
                        underrunTraces[underrunTraceCount++] = {
                            fifo->size(),
                            required,
                            reserve.target(),
                            static_cast<double>(now - lastCaptureTick) * 1000.0 / qpcFrequency,
                            static_cast<double>(now - lastRenderTick) * 1000.0 / qpcFrequency,
                            static_cast<double>(elapsed) / qpcFrequency,
                            lastGapTick != 0 && (now - lastGapTick) * 1000.0 / qpcFrequency <= 50.0
                        };
                    }
                    reserve.underrun(elapsed);
                    wsola.reset();
                    primed = false;
                    recovering = true;
                }
            }
            lastRenderTick = now;

            DWORD flags = AUDCLNT_BUFFERFLAGS_SILENT;
            auto* destination = reinterpret_cast<float*>(data);
            if (primed) {
                const auto renderTime = static_cast<Clock>(now * (10000000.0 / qpcFrequency));
                const auto delay = dspLatency * 10000000ULL / micRate;
                const auto stamp = fifo->timestamp();
                stats.recordLatency(renderTime + padding * 10000000ULL / render.sampleRate, stamp > delay ? stamp - delay : 0);
                if (chainFrames > 0) {
                    if (!concealingThisBlock) {
                        constexpr unsigned accelFrames = 96; // 2 ms
                        unsigned readFrames = chainFrames;
                        if (fifo->size() > targetInFifo + toCaptureFrames(5 * micRate / 1000)) {
                            if (!excessActive) {
                                excessActive = true;
                                excessStartElapsed = elapsed;
                            }
                        } else {
                            excessActive = false;
                        }
                        const bool doAccel = !wsola.isConcealing()
                            && excessActive
                            && (elapsed - excessStartElapsed >= qpcFrequency)
                            && (elapsed - lastConcealElapsed >= 2 * qpcFrequency)
                            && (elapsed - lastAccelElapsed >= 2 * qpcFrequency)
                            && chainFrames + accelFrames <= stereo.size() / 2
                            && fifo->canRender(chainFrames + accelFrames, stride);
                        if (doAccel) {
                            readFrames += accelFrames;
                            lastAccelElapsed = elapsed;
                            excessActive = false;
                        }
                        for (unsigned frame = 0; frame < readFrames; ++frame) {
                            const auto pair = fifo->next(stride);
                            stereo[2 * frame] = std::isfinite(pair[0]) ? pair[0] : 0;
                            stereo[2 * frame + 1] = std::isfinite(pair[1]) ? pair[1] : 0;
                        }
                        if (doAccel) {
                            wsola.accelerate(stereo.data(), readFrames, accelFrames);
                        }
                        wsola.finishReal(stereo.data(), chainFrames);
                        const int marginAfter = static_cast<int>(fifo->size()) - static_cast<int>(lookahead);
                        dropReserve.observe(marginAfter, capture.period, wsola.concealedEvents());
                    }
                    reserveMicroseconds.add(toCaptureMicros(fifo->size() > lookahead ? fifo->size() - lookahead : 0));
                    // El exceso sobre las muestras que acaba de pedir el endpoint es la reserva propia.
                    engineMicroseconds.add(toMicros(dspLatency) + toCaptureMicros(fifo->size()));
                    if (options.ipc && (stats.samples & 31u) == 0u) {
                        options.ipc->gameHealth.engineP50Ms.store(
                            static_cast<float>(engineMicroseconds.percentile(50)) / 1000.0f,
                            std::memory_order_relaxed);
                        options.ipc->gameHealth.engineP95Ms.store(
                            static_cast<float>(engineMicroseconds.percentile(95)) / 1000.0f,
                            std::memory_order_relaxed);
                        options.ipc->gameHealth.reservePercentile.store(
                            dropReserve.percentile(),
                            std::memory_order_relaxed);
                        options.ipc->gameHealth.reserveMs.store(
                            options.minimumLatency
                                ? static_cast<float>(reserve.target()) * 1000.0f / micRate
                                : static_cast<float>(toCaptureMicros(dropReserve.target())) / 1000.0f,
                            std::memory_order_relaxed);
                    }
                    const bool gameBypass = options.ipc
                        ? ipcState.gameBypass.load(std::memory_order_relaxed)
                        : (bypass.load(std::memory_order_relaxed) || ipcState.gameBypass.load(std::memory_order_relaxed));
                    const float gameTrim = ipcState.gameTrimDb.load(std::memory_order_relaxed);
                    const float gameFootsteps = ipcState.gameFootsteps.load(std::memory_order_relaxed);
                    const float gameBass = ipcState.gameBass.load(std::memory_order_relaxed);
                    const float gameClarity = ipcState.gameClarity.load(std::memory_order_relaxed);
                    const float gameGunshots = ipcState.gameGunshots.load(std::memory_order_relaxed);
                    const float gameJumpscare = ipcState.gameJumpscare.load(std::memory_order_relaxed);
                    float inPeakL = 0.0f, inPeakR = 0.0f;
                    for (unsigned f = 0; f < chainFrames; ++f) {
                        inPeakL = std::max(inPeakL, std::abs(stereo[2 * f]));
                        inPeakR = std::max(inPeakR, std::abs(stereo[2 * f + 1]));
                    }
                    ULONG64 cyclesBefore = 0, cyclesAfter = 0;
                    const BOOL measured = QueryThreadCycleTime(currentThread, &cyclesBefore);
                    const auto begin = ticks();
                    chainSwapper.process(stereo.data(), chainFrames, gameBypass, gameTrim, gameFootsteps, gameBass, gameClarity, gameGunshots, gameJumpscare);
                    const auto dspTicks = ticks() - begin;
                    if (measured && QueryThreadCycleTime(currentThread, &cyclesAfter) && cyclesAfter >= cyclesBefore)
                        dspCycles.add(cyclesAfter - cyclesBefore);
                    dspMicroseconds.add((dspTicks * 1000000 + qpcFrequency - 1) / qpcFrequency);
                    float outPeakL = 0.0f, outPeakR = 0.0f;
                    double sumSqL = 0.0, sumSqR = 0.0;
                    for (unsigned f = 0; f < chainFrames; ++f) {
                        const float l = stereo[2 * f];
                        const float r = stereo[2 * f + 1];
                        outPeakL = std::max(outPeakL, std::abs(l));
                        outPeakR = std::max(outPeakR, std::abs(r));
                        sumSqL += static_cast<double>(l) * l;
                        sumSqR += static_cast<double>(r) * r;
                    }
                    const float inMax = std::max(inPeakL, inPeakR);
                    const float outMax = std::max(outPeakL, outPeakR);
                    const float grDb = (!gameBypass && inMax > outMax && inMax > 1e-6f && outMax > 1e-6f)
                        ? 20.0f * std::log10(inMax / outMax) : 0.0f;
                    if (options.externalMeters) {
                        options.externalMeters->gameInputPeakL = inPeakL;
                        options.externalMeters->gameInputPeakR = inPeakR;
                        options.externalMeters->gameOutputPeakL = outPeakL;
                        options.externalMeters->gameOutputPeakR = outPeakR;
                        options.externalMeters->gameRmsL = static_cast<float>(std::sqrt(sumSqL / chainFrames));
                        options.externalMeters->gameRmsR = static_cast<float>(std::sqrt(sumSqR / chainFrames));
                        options.externalMeters->gameGainReductionDb = grDb;
                        options.externalMeters->gameOutputLufs = chainSwapper.outputLufs();
                    } else if (ownedMetersWriter) {
                        SharedMeters m{};
                        m.gameInputPeakL = inPeakL;
                        m.gameInputPeakR = inPeakR;
                        m.gameOutputPeakL = outPeakL;
                        m.gameOutputPeakR = outPeakR;
                        m.gameRmsL = static_cast<float>(std::sqrt(sumSqL / chainFrames));
                        m.gameRmsR = static_cast<float>(std::sqrt(sumSqR / chainFrames));
                        m.gameGainReductionDb = grDb;
                        m.gameOutputLufs = chainSwapper.outputLufs();
                        ownedMetersWriter->publish(m, elapsed * 1000ULL / qpcFrequency);
                    }
                    if (outputFifo) {
                        if (!outputFifo->push(stereo.data(), 2, chainFrames, 0)) ++stats.overruns;
                    }
                }
                if (outputFifo) {
                    for (unsigned frame = 0; frame < frames; ++frame) {
                        const auto pair = outputFifo->next(outStep);
                        stereo[2 * frame] = pair[0];
                        stereo[2 * frame + 1] = pair[1];
                    }
                }
                stats.renderedFrames += frames;
            }

            if (primed || !fade[0].silent()) {
                for (unsigned frame = 0; frame < frames; ++frame) {
                    const float left = primed ? fade[0].audio(stereo[2 * frame]) : fade[0].gap();
                    const float right = primed ? fade[1].audio(stereo[2 * frame + 1]) : fade[1].gap();
                    auto* target = destination + frame * render.channels;
                    if (render.channels == 1) target[0] = 0.5f * (left + right);
                    else {
                        target[0] = left;
                        target[1] = right;
                        std::fill(target + 2, target + render.channels, 0.0f);
                    }
                }
                flags = 0;
            }
            result = writer->ReleaseBuffer(frames, flags);
            if (SUCCEEDED(result) && primed && recovering && fade[0].atFullLevel()) {
                ++recovered;
                recovering = false;
            }
        }
    }
    SetEvent(stop.get());
    control.join();
    recorder.finish();

    const double seconds = static_cast<double>(ticks() - start) / qpcFrequency;
    std::wcout << std::fixed << std::setprecision(3)
        << L"RESULT mode=game seconds=" << seconds
        << L" device_floor_ms=" << deviceFloor / 1000.0
        << L" capture_period_frames=" << capture.period << L" render_period_frames=" << render.period
        << L" engine_dsp_ms=" << toMicros(dspLatency) / 1000.0
        << L" engine_reserve_target_ms=" << toMicros(reserve.target() + 2) / 1000.0
        << L" reserve_p50_ms=" << reserveMicroseconds.percentile(50) / 1000.0
        << L" reserve_max_ms=" << reserveMicroseconds.maximum() / 1000.0
        << L" capture_late_p99_ms=" << captureLateMicroseconds.percentile(99) / 1000.0
        << L" capture_late_max_ms=" << captureLateMicroseconds.maximum() / 1000.0
        << L" margin_p1_ms=" << marginMicroseconds.percentile(1) / 1000.0
        << L" engine_overflow=" << engineMicroseconds.overflow()
        << L" reserve_overflow=" << reserveMicroseconds.overflow()
        << L" margin_overflow=" << marginMicroseconds.overflow()
        << L" capture_late_overflow=" << captureLateMicroseconds.overflow()
        << L" engine_p50_ms=" << engineMicroseconds.percentile(50) / 1000.0
        << L" engine_p95_ms=" << engineMicroseconds.percentile(95) / 1000.0
        << L" engine_max_ms=" << engineMicroseconds.maximum() / 1000.0
        << L" input_to_render_p95_ms=" << stats.percentile(95)
        << L" dsp_blocks=" << dspMicroseconds.count()
        << L" dsp_block_p50_ms=" << dspMicroseconds.percentile(50) / 1000.0
        << L" dsp_block_p99_ms=" << dspMicroseconds.percentile(99) / 1000.0
        << L" dsp_block_max_ms=" << dspMicroseconds.maximum() / 1000.0
        << L" dsp_cycle_samples=" << dspCycles.count()
        << L" dsp_block_p99_cycles=" << dspCycles.percentile(99)
        << L" output_lufs=" << chainSwapper.outputLufs()
        << L" cpu_core_percent=" << static_cast<double>(cpuTime() - startCpu) / 100000.0 / seconds
        << L" underruns=" << stats.underruns << L" startup_underruns=" << stats.startupUnderruns
        << L" concealed_events=" << wsola.concealedEvents()
        << L" concealed_ms=" << toMicros(wsola.concealedFrames()) / 1000.0
        << L" accelerated_ms=" << toMicros(wsola.acceleratedFrames()) / 1000.0
        << L" hard_gaps=" << hardGaps
        << L" recovered_underruns=" << recovered << L" overruns=" << stats.overruns
        << L" priming_discarded_frames=" << primingDiscardedFrames
        << L" capture_gaps=" << stats.captureGaps << L" mmcss_io=" << mmcss
        << L" rendered_frames=" << stats.renderedFrames << L" timing_samples=" << stats.samples;
    if (recorder.enabled()) std::wcout << L" record_overflows=" << recorder.overflows();
    std::wcout << L'\n';
    for (std::size_t i = 0; i < underrunTraceCount; ++i) {
        const auto& t = underrunTraces[i];
        std::wcout << L"UNDERRUN #" << (i + 1)
                   << L" t=" << t.elapsedSec << L"s"
                   << L" fifo=" << t.fifoFrames
                   << L" required=" << t.requiredFrames
                   << L" reserve_target=" << t.reserveTarget
                   << L" since_capture_ms=" << t.msSinceCapture
                   << L" since_render_ms=" << t.msSinceRender
                   << L" gap_50ms=" << (t.gapWithin50ms ? 1 : 0) << L'\n';
    }
    if (!options.traceFifo.empty()) {
        std::ofstream csv(options.traceFifo);
        if (csv) {
            csv << "elapsed_s,fifo,target_in_fifo,correction,capture_arrived\n";
            const std::size_t count = fifoTraceWrapped ? fifoTrace.size() : fifoTraceIdx;
            const std::size_t startIdx = fifoTraceWrapped ? fifoTraceIdx : 0;
            for (std::size_t i = 0; i < count; ++i) {
                const auto& e = fifoTrace[(startIdx + i) % fifoTrace.size()];
                csv << e.elapsedSec << ',' << e.fifo << ',' << e.target << ',' << e.correction << ',' << (e.captureArrived ? 1 : 0) << '\n';
            }
        }
    }
    if (!options.minimumLatency && !jitterFilePath.empty()) {
        std::vector<std::pair<std::string, unsigned>> entries;
        if (std::ifstream in(jitterFilePath); in) {
            std::string content((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
            std::size_t pos = 0;
            while ((pos = content.find('"', pos)) != std::string::npos) {
                const auto endKey = content.find('"', pos + 1);
                if (endKey == std::string::npos) break;
                const std::string k = content.substr(pos + 1, endKey - pos - 1);
                const auto colon = content.find(':', endKey);
                if (colon == std::string::npos) break;
                try {
                    const unsigned v = static_cast<unsigned>(std::stoul(content.substr(colon + 1)));
                    entries.emplace_back(k, v);
                } catch (...) {}
                pos = colon + 1;
            }
        }
        const std::string currentKey(input.id.begin(), input.id.end());
        const unsigned p90Frames = std::clamp(
            static_cast<unsigned>(reserveMicroseconds.percentile(90) * micRate / 1000000ULL),
            baseReserve, 25u * micRate / 1000u);
        bool updated = false;
        for (auto& [k, v] : entries) {
            if (k == currentKey) { v = p90Frames; updated = true; break; }
        }
        if (!updated) entries.emplace_back(currentKey, p90Frames);
        std::error_code ec;
        std::filesystem::create_directories(jitterFilePath.parent_path(), ec);
        std::ofstream out(jitterFilePath);
        if (out) {
            out << '{';
            for (std::size_t i = 0; i < entries.size(); ++i) {
                if (i) out << ',';
                out << '"' << entries[i].first << "\":" << entries[i].second;
            }
            out << "}\n";
        }
    }
    if (options.ipc && result == AUDCLNT_E_DEVICE_INVALIDATED) {
        return 2; // Señala al supervisor de --serve que reabra la ruta (R14)
    }
    check(result, "Procesamiento WASAPI del juego");
    return (hardGaps || stats.overruns || stats.captureGaps || !stats.renderedFrames || !mmcss) ? 1 : 0;
}

int runServeMode() {
    ComApartment com;
    auto endpoints = enumerator();

    auto toUtf8 = [](std::wstring_view w) {
        if (w.empty()) return std::string{};
        const int len = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
        std::string out(len, '\0');
        WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), out.data(), len, nullptr, nullptr);
        return out;
    };
    auto toWide = [](std::string_view s) {
        if (s.empty()) return std::wstring{};
        const int len = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
        std::wstring out(len, L'\0');
        MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), len);
        return out;
    };

    const auto engineConfigPath = []() -> std::filesystem::path {
        wchar_t buf[MAX_PATH]{};
        const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", buf, MAX_PATH);
        if (!len || len >= MAX_PATH) return {};
        return std::filesystem::path(buf) / L"AudioHD" / L"engine.json";
    }();

    EngineIpcState ipcState;
    ipcState.canLoadDfnCallback = []() -> bool {
        return DfnMaxProcessor::checkFilesAvailable();
    };
    ipcState.createDfnCallback = []() -> void* {
        auto proc = DfnMaxProcessor::createAndWarmup(MicSettings{});
        return proc.release();
    };
    ipcState.destroyDfnCallback = [](void* p) {
        delete static_cast<DfnMaxProcessor*>(p);
    };
    ipcState.listDevicesCallback = [&]() -> std::string {
        ComApartment localCom;
        auto localEnum = enumerator();
        std::ostringstream os;
        os << "{\"version\":1,\"ok\":true,\"capture\":[";
        auto cap = devices(localEnum.Get(), eCapture);
        for (std::size_t i = 0; i < cap.size(); ++i) {
            if (i) os << ',';
            os << "{\"id\":\"" << json::escape(toUtf8(cap[i].id)) << "\",\"name\":\"" << json::escape(toUtf8(cap[i].name)) << "\"}";
        }
        os << "],\"render\":[";
        auto ren = devices(localEnum.Get(), eRender);
        for (std::size_t i = 0; i < ren.size(); ++i) {
            if (i) os << ',';
            os << "{\"id\":\"" << json::escape(toUtf8(ren[i].id)) << "\",\"name\":\"" << json::escape(toUtf8(ren[i].name)) << "\"}";
        }
        os << "]}\n";
        return os.str();
    };

    ipcState.validateRouteCallback = [&](const std::string& route, const std::string& input,
        const std::string& output, const std::string& inputId, const std::string& outputId) -> std::string {
        try {
            ComApartment localCom;
            auto localEnum = enumerator();
            const auto inDev = choose(localEnum.Get(), eCapture, toWide(!inputId.empty() ? inputId : input));
            const auto outDev = choose(localEnum.Get(), eRender, toWide(!outputId.empty() ? outputId : output));
            if (route == "game") {
                const auto gCable = cableKey(inDev.name);
                if (gCable.empty()) return "--game requiere la salida de captura de un cable virtual.";
                if (virtualAudio(outDev.name)) return "Selecciona la salida de los audífonos para evitar realimentación.";
                if (ipcState.micRouteDesired.load()) {
                    std::lock_guard lock(ipcState.metaMutex);
                    if (cableKey(toWide(ipcState.micConfig.output)) == gCable) {
                        return "Una ruta de micrófono de AudioHD Engine ya está usando el cable de juego.";
                    }
                }
            } else {
                const auto mCable = cableKey(outDev.name);
                if (mCable.empty()) return "Selecciona la entrada de reproducción de un cable virtual.";
                if (ipcState.gameRouteDesired.load()) {
                    std::lock_guard lock(ipcState.metaMutex);
                    if (cableKey(toWide(ipcState.gameConfig.input)) == mCable) {
                        return "Otra ruta de AudioHD Engine ya usa este cable virtual.";
                    }
                }
            }
            return {};
        } catch (const std::exception& ex) {
            return ex.what();
        } catch (...) {
            return "Error validando dispositivos";
        }
    };

    auto loadConfig = [&]() {
        if (engineConfigPath.empty()) return;
        std::ifstream in(engineConfigPath);
        if (!in) return;
        std::string content((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        json::Value root;
        if (!json::Parser(content).parse(root) || root.type != json::Value::Type::Object) return;
        auto loadRoute = [&](const char* key, RouteConfig& cfg, std::atomic<bool>& desired) {
            const auto it = root.objVal.find(key);
            if (it == root.objVal.end() || it->second.type != json::Value::Type::Object) return;
            const auto& obj = it->second.objVal;
            if (auto a = obj.find("active"); a != obj.end() && a->second.type == json::Value::Type::Bool) cfg.active = a->second.boolVal;
            if (auto i = obj.find("input"); i != obj.end() && i->second.type == json::Value::Type::String) cfg.input = i->second.strVal;
            if (auto o = obj.find("output"); o != obj.end() && o->second.type == json::Value::Type::String) cfg.output = o->second.strVal;
            if (auto ii = obj.find("input_id"); ii != obj.end() && ii->second.type == json::Value::Type::String) cfg.inputId = ii->second.strVal;
            if (auto oi = obj.find("output_id"); oi != obj.end() && oi->second.type == json::Value::Type::String) cfg.outputId = oi->second.strVal;
            if (auto p = obj.find("preset"); p != obj.end() && p->second.type == json::Value::Type::String) cfg.preset = p->second.strVal;
            if (auto m = obj.find("latency_mode"); m != obj.end() && m->second.type == json::Value::Type::String) cfg.latencyMode = m->second.strVal;
            desired.store(cfg.active && (!cfg.input.empty() || !cfg.inputId.empty()) && (!cfg.output.empty() || !cfg.outputId.empty()));
        };
        loadRoute("game", ipcState.gameConfig, ipcState.gameRouteDesired);
        loadRoute("mic", ipcState.micConfig, ipcState.micRouteDesired);
        ipcState.preset = ipcState.gameConfig.preset;
        ipcState.latencyMode = ipcState.gameConfig.latencyMode;
    };

    auto saveConfig = [&]() {
        if (engineConfigPath.empty()) return;
        RouteConfig g, m;
        {
            std::lock_guard lock(ipcState.metaMutex);
            g = ipcState.gameConfig;
            m = ipcState.micConfig;
        }
        std::error_code ec;
        std::filesystem::create_directories(engineConfigPath.parent_path(), ec);
        std::ofstream out(engineConfigPath);
        if (!out) return;
        out << "{\"game\":{\"active\":" << (g.active ? "true" : "false")
            << ",\"input\":\"" << json::escape(g.input) << "\",\"output\":\"" << json::escape(g.output)
            << "\",\"input_id\":\"" << json::escape(g.inputId) << "\",\"output_id\":\"" << json::escape(g.outputId)
            << "\",\"preset\":\"" << json::escape(g.preset) << "\",\"latency_mode\":\"" << json::escape(g.latencyMode) << "\"}"
            << ",\"mic\":{\"active\":" << (m.active ? "true" : "false")
            << ",\"input\":\"" << json::escape(m.input) << "\",\"output\":\"" << json::escape(m.output)
            << "\",\"input_id\":\"" << json::escape(m.inputId) << "\",\"output_id\":\"" << json::escape(m.outputId) << "\"}}\n";
    };

    loadConfig();

    SharedMeters sharedMeters{};
    SharedMetersWriter metersWriter;
    auto serviceStop = event(true);
    ConsoleStop consoleStop(serviceStop.get());
    ipcState.supervisorActive.store(true);
    IpcServer ipcServer(ipcState);

    std::jthread gameSupervisor([&](std::stop_token token) {
        ComApartment localCom;
        while (!token.stop_requested() && ipcState.running.load() && WaitForSingleObject(serviceStop.get(), 0) == WAIT_TIMEOUT) {
            if (!ipcState.gameRouteDesired.load()) {
                ipcState.gameRouteRunning.store(false);
                if (ipcState.gameHealth.phase.load() == 2) ipcState.gameHealth.phase.store(0);
                Sleep(50);
                continue;
            }
            RouteConfig cfg;
            {
                std::lock_guard lock(ipcState.metaMutex);
                cfg = ipcState.gameConfig;
            }
            GameRouteOptions opts;
            opts.input = toWide(!cfg.inputId.empty() ? cfg.inputId : cfg.input);
            opts.output = toWide(!cfg.outputId.empty() ? cfg.outputId : cfg.output);
            opts.preset = cfg.preset.empty() ? "competitive-fps" : cfg.preset;
            opts.minimumLatency = (cfg.latencyMode == "minimum");
            opts.gameOnly = true;
            opts.ipc = &ipcState;
            opts.externalStopEvent = serviceStop.get();
            opts.externalMeters = &sharedMeters;
            ipcState.gameRouteRunning.store(true);
            bool failedAtOpen = false;
            try {
                const int rc = runGameRoute(opts);
                if (rc == 2) {
                    ipcState.gameHealth.deviceState.store(1, std::memory_order_relaxed);
                } else {
                    ipcState.gameHealth.phase.store(0, std::memory_order_release);
                }
            } catch (const std::exception& ex) {
                ipcState.gameHealth.deviceState.store(1, std::memory_order_relaxed);
                {
                    std::lock_guard lock(ipcState.metaMutex);
                    ipcState.gameHealth.lastError = ex.what();
                }
                if (ipcState.gameHealth.phase.load() == 1) failedAtOpen = true;
                ipcState.gameHealth.phase.store(3, std::memory_order_release);
            } catch (...) {
                ipcState.gameHealth.deviceState.store(1, std::memory_order_relaxed);
                if (ipcState.gameHealth.phase.load() == 1) failedAtOpen = true;
                ipcState.gameHealth.phase.store(3, std::memory_order_release);
            }
            ipcState.gameRouteRunning.store(false);
            if (failedAtOpen) {
                ipcState.gameRouteDesired.store(false);
            } else if (ipcState.gameRouteDesired.load() && ipcState.running.load()) {
                Sleep(250);
                ipcState.gameHealth.deviceState.store(2, std::memory_order_relaxed);
            }
        }
    });

    std::jthread micSupervisor([&](std::stop_token token) {
        ComApartment localCom;
        while (!token.stop_requested() && ipcState.running.load() && WaitForSingleObject(serviceStop.get(), 0) == WAIT_TIMEOUT) {
            if (!ipcState.micRouteDesired.load()) {
                ipcState.micRouteRunning.store(false);
                if (ipcState.micHealth.phase.load() == 2) ipcState.micHealth.phase.store(0);
                Sleep(50);
                continue;
            }
            RouteConfig cfg;
            {
                std::lock_guard lock(ipcState.metaMutex);
                cfg = ipcState.micConfig;
            }
            RouteOptions opts;
            opts.input = toWide(!cfg.inputId.empty() ? cfg.inputId : cfg.input);
            opts.output = toWide(!cfg.outputId.empty() ? cfg.outputId : cfg.output);
            opts.ipc = &ipcState;
            opts.externalStopEvent = serviceStop.get();
            opts.externalMeters = &sharedMeters;
            ipcState.micRouteRunning.store(true);
            bool failedAtOpen = false;
            try {
                const int rc = runRoute(opts);
                if (rc == 2) {
                    ipcState.micHealth.deviceState.store(1, std::memory_order_relaxed);
                } else {
                    ipcState.micHealth.phase.store(0, std::memory_order_release);
                }
            } catch (const std::exception& ex) {
                ipcState.micHealth.deviceState.store(1, std::memory_order_relaxed);
                {
                    std::lock_guard lock(ipcState.metaMutex);
                    ipcState.micHealth.lastError = ex.what();
                }
                if (ipcState.micHealth.phase.load() == 1) failedAtOpen = true;
                ipcState.micHealth.phase.store(3, std::memory_order_release);
            } catch (...) {
                ipcState.micHealth.deviceState.store(1, std::memory_order_relaxed);
                if (ipcState.micHealth.phase.load() == 1) failedAtOpen = true;
                ipcState.micHealth.phase.store(3, std::memory_order_release);
            }
            ipcState.micRouteRunning.store(false);
            if (failedAtOpen) {
                ipcState.micRouteDesired.store(false);
            } else if (ipcState.micRouteDesired.load() && ipcState.running.load()) {
                Sleep(250);
                ipcState.micHealth.deviceState.store(2, std::memory_order_relaxed);
            }
        }
    });

    int lastCtrlVer = ipcState.routeControlVersion.load();
    int lastPresetVer = ipcState.presetVersion.load();
    while (ipcState.running.load() && WaitForSingleObject(serviceStop.get(), 0) == WAIT_TIMEOUT) {
        metersWriter.publish(sharedMeters, GetTickCount64());
        const int cv = ipcState.routeControlVersion.load();
        const int pv = ipcState.presetVersion.load();
        if (cv != lastCtrlVer || pv != lastPresetVer) {
            lastCtrlVer = cv;
            lastPresetVer = pv;
            saveConfig();
        }
        Sleep(33);
    }

    SetEvent(serviceStop.get());
    if (ipcState.pipeConflict.load()) {
        std::wcerr << L"Otro servidor AudioHD.Engine ya está activo en el pipe.\n";
        return 1;
    }
    return 0;
}

} // namespace audiohd::engine
