#pragma once

#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <numbers>
#include <vector>

namespace audiohd::engine {

template <unsigned channels>
class WsolaConcealer {
public:
    static constexpr unsigned sampleRate = 48000;
    static constexpr unsigned fadeFrames = 5 * sampleRate / 1000;        // 5 ms = 240
    static constexpr unsigned loopFadeFrames = 120;                       // 2.5 ms = 120
    static constexpr unsigned historyFrames = 45 * sampleRate / 1000;    // 45 ms = 2160
    static constexpr unsigned maxConcealFrames = 60 * sampleRate / 1000; // 60 ms = 2880
    static constexpr unsigned minSearchLag = 12 * sampleRate / 1000;     // 12 ms = 576
    static constexpr unsigned maxSearchLag = 35 * sampleRate / 1000;     // 35 ms = 1680
    static constexpr unsigned corrFrames = 240;                          // 5 ms

    WsolaConcealer() {
        history_.resize(historyFrames * channels, 0.0f);
        for (unsigned i = 0; i < fadeFrames; ++i) {
            const double t = static_cast<double>(i) / fadeFrames;
            hannFade_[i] = static_cast<float>(0.5 * (1.0 - std::cos(std::numbers::pi * t)));
        }
        for (unsigned i = 0; i < loopFadeFrames; ++i) {
            const double t = static_cast<double>(i) / loopFadeFrames;
            loopHannFade_[i] = static_cast<float>(0.5 * (1.0 - std::cos(std::numbers::pi * t)));
        }
    }

    void reset() noexcept {
        std::fill(history_.begin(), history_.end(), 0.0f);
        writePos_ = 0;
        filled_ = 0;
        concealedRun_ = 0;
        concealCursor_ = 0;
        concealLag_ = minSearchLag;
        wasConcealing_ = false;
    }

    void pushReal(const float* interleaved, unsigned frames) noexcept {
        for (unsigned i = 0; i < frames; ++i) {
            for (unsigned c = 0; c < channels; ++c) {
                history_[writePos_ * channels + c] = interleaved[i * channels + c];
            }
            writePos_ = (writePos_ + 1) % historyFrames;
            if (filled_ < historyFrames) ++filled_;
        }
    }

    // Si veníamos de ocultar, continúa generando el bucle 5 ms más y lo funde con la señal real.
    void finishReal(float* interleaved, unsigned frames) noexcept {
        if (wasConcealing_) {
            const unsigned n = std::min(frames, fadeFrames);
            const unsigned available = static_cast<unsigned>(std::min<std::size_t>(filled_, historyFrames));
            if (available >= minSearchLag + corrFrames) {
                for (unsigned i = 0; i < n; ++i) {
                    const float alpha = hannFade_[i];
                    for (unsigned c = 0; c < channels; ++c) {
                        const float loopSample = nextLoopSample(c, available);
                        interleaved[i * channels + c] = loopSample * (1.0f - alpha) + interleaved[i * channels + c] * alpha;
                    }
                    ++concealCursor_;
                }
            }
            wasConcealing_ = false;
            concealedRun_ = 0;
        }
        pushReal(interleaved, frames);
    }

    [[nodiscard]] bool canConceal(unsigned frames) const noexcept {
        return concealedRun_ + frames <= maxConcealFrames;
    }

    bool conceal(float* outInterleaved, unsigned frames) noexcept {
        if (!canConceal(frames)) return false;

        if (!wasConcealing_) {
            concealLag_ = findBestLag();
            concealCursor_ = 0;
            wasConcealing_ = true;
            ++concealedEvents_;
        }

        const unsigned available = static_cast<unsigned>(std::min<std::size_t>(filled_, historyFrames));
        if (available < minSearchLag + corrFrames) {
            std::fill_n(outInterleaved, frames * channels, 0.0f);
            concealedRun_ += frames;
            totalConcealedFrames_ += frames;
            return true;
        }

        for (unsigned i = 0; i < frames; ++i) {
            for (unsigned c = 0; c < channels; ++c) {
                outInterleaved[i * channels + c] = nextLoopSample(c, available);
            }
            ++concealCursor_;
        }

        concealedRun_ += frames;
        totalConcealedFrames_ += frames;
        return true;
    }

    // Acorta in-place 'frames' muestras eliminando 'removeFrames' con crossfade Hann de 5 ms
    // alineado por correlación normalizada. Devuelve el nuevo número de frames.
    unsigned accelerate(float* interleaved, unsigned frames, unsigned removeFrames) noexcept {
        if (removeFrames == 0 || frames <= removeFrames + fadeFrames) return frames;
        unsigned bestStart = 0;
        double bestScore = -1e30;
        const unsigned limit = frames - removeFrames - fadeFrames;
        for (unsigned pos = 0; pos <= limit; pos += 4) {
            double num = 0.0, denA = 1e-12, denB = 1e-12;
            for (unsigned i = 0; i < fadeFrames; ++i) {
                const double a = interleaved[(pos + i) * channels];
                const double b = interleaved[(pos + removeFrames + i) * channels];
                num += a * b;
                denA += a * a;
                denB += b * b;
            }
            const double score = num / std::sqrt(denA * denB);
            if (score > bestScore) {
                bestScore = score;
                bestStart = pos;
            }
        }
        for (unsigned i = 0; i < fadeFrames; ++i) {
            const float alpha = hannFade_[i];
            for (unsigned c = 0; c < channels; ++c) {
                const float a = interleaved[(bestStart + i) * channels + c];
                const float b = interleaved[(bestStart + removeFrames + i) * channels + c];
                interleaved[(bestStart + i) * channels + c] = a * (1.0f - alpha) + b * alpha;
            }
        }
        const unsigned tailStart = bestStart + fadeFrames;
        const unsigned remain = frames - (bestStart + removeFrames + fadeFrames);
        for (unsigned i = 0; i < remain; ++i) {
            for (unsigned c = 0; c < channels; ++c) {
                interleaved[(tailStart + i) * channels + c] = interleaved[(tailStart + removeFrames + i) * channels + c];
            }
        }
        totalAcceleratedFrames_ += removeFrames;
        return frames - removeFrames;
    }

    [[nodiscard]] std::uint64_t concealedEvents() const noexcept { return concealedEvents_; }
    [[nodiscard]] std::uint64_t concealedFrames() const noexcept { return totalConcealedFrames_; }
    [[nodiscard]] std::uint64_t acceleratedFrames() const noexcept { return totalAcceleratedFrames_; }
    [[nodiscard]] bool isConcealing() const noexcept { return wasConcealing_; }

private:
    float nextLoopSample(unsigned channel, unsigned available) const noexcept {
        const unsigned lag = concealLag_;
        const unsigned k = concealCursor_ % lag;
        const std::size_t curIdx = (writePos_ + historyFrames - lag + k) % historyFrames;
        const float cur = history_[curIdx * channels + channel];

        // En los últimos 2.5 ms de cada ciclo, fundir con la rampa previa al inicio del ciclo
        // para eliminar saltos en cada vuelta del bucle.
        if (k + loopFadeFrames >= lag && lag + loopFadeFrames <= available) {
            const unsigned fadePos = k + loopFadeFrames - lag;
            const std::size_t wrapIdx = (writePos_ + historyFrames - lag - loopFadeFrames + fadePos) % historyFrames;
            const float wrap = history_[wrapIdx * channels + channel];
            const float alpha = loopHannFade_[fadePos];
            return cur * (1.0f - alpha) + wrap * alpha;
        }
        return cur;
    }

    unsigned findBestLag() const noexcept {
        const unsigned available = static_cast<unsigned>(std::min<std::size_t>(filled_, historyFrames));
        if (available < minSearchLag + corrFrames) return minSearchLag;
        const unsigned maxLag = std::min(maxSearchLag, available - corrFrames);

        auto scoreLag = [&](unsigned lag) -> double {
            double num = 0.0, denA = 1e-12, denB = 1e-12;
            for (unsigned i = 0; i < corrFrames; ++i) {
                const std::size_t idxA = (writePos_ + historyFrames - corrFrames + i) % historyFrames;
                const std::size_t idxB = (writePos_ + historyFrames - lag - corrFrames + i) % historyFrames;
                const double a = history_[idxA * channels];
                const double b = history_[idxB * channels];
                num += a * b;
                denA += a * a;
                denB += b * b;
            }
            return num / std::sqrt(denA * denB);
        };

        unsigned coarseLag = minSearchLag;
        double bestScore = -1e30;
        for (unsigned lag = minSearchLag; lag <= maxLag; lag += 4) {
            const double s = scoreLag(lag);
            if (s > bestScore) {
                bestScore = s;
                coarseLag = lag;
            }
        }
        unsigned bestLag = coarseLag;
        const unsigned lo = coarseLag > minSearchLag + 4 ? coarseLag - 4 : minSearchLag;
        const unsigned hi = std::min(maxLag, coarseLag + 4);
        for (unsigned lag = lo; lag <= hi; ++lag) {
            const double s = scoreLag(lag);
            if (s > bestScore) {
                bestScore = s;
                bestLag = lag;
            }
        }
        return bestLag;
    }

    std::vector<float> history_;
    std::array<float, fadeFrames> hannFade_{};
    std::array<float, loopFadeFrames> loopHannFade_{};
    std::size_t writePos_ = 0;
    std::size_t filled_ = 0;
    unsigned concealedRun_ = 0;
    unsigned concealCursor_ = 0;
    unsigned concealLag_ = minSearchLag;
    bool wasConcealing_ = false;
    std::uint64_t concealedEvents_ = 0;
    std::uint64_t totalConcealedFrames_ = 0;
    std::uint64_t totalAcceleratedFrames_ = 0;
};

} // namespace audiohd::engine
