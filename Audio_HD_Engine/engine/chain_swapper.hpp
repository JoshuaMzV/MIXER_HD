#pragma once

#include "spsc.hpp"
#include <audiohd/dsp.hpp>

#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <memory>
#include <numbers>
#include <vector>

namespace audiohd::engine {

class ChainSwapper {
public:
    static constexpr unsigned fadeFrames = 15 * 48; // 15 ms a 48 kHz = 720 muestras

    explicit ChainSwapper(std::unique_ptr<Chain> initial, std::size_t maxBlockFrames = 4096)
        : active_(initial.release()), temp_(maxBlockFrames * 2, 0.0f) {
        for (unsigned i = 0; i < fadeFrames; ++i) {
            const double t = static_cast<double>(i) / fadeFrames;
            hann_[i] = static_cast<float>(0.5 * (1.0 - std::cos(std::numbers::pi * t)));
        }
    }

    ~ChainSwapper() {
        delete active_;
        delete fadingOut_;
        delete pending_.load(std::memory_order_relaxed);
        reclaimRetired();
    }

    ChainSwapper(const ChainSwapper&) = delete;
    ChainSwapper& operator=(const ChainSwapper&) = delete;

    // Llamado SOLO desde el hilo de control (nunca desde el hilo de audio).
    void submit(std::unique_ptr<Chain> next) noexcept {
        reclaimRetired();
        Chain* prevPending = pending_.exchange(next.release(), std::memory_order_acq_rel);
        delete prevPending;
    }

    void reclaimRetired() noexcept {
        Chain* c = nullptr;
        while (retired_.pop(c)) {
            delete c;
        }
    }

    // Llamado SOLO desde el hilo de audio: cero allocs, cero mutex, cero delete.
    void process(float* stereo, unsigned frames, bool bypass, float trimDb, float footsteps,
                 float bass = 0.0f, float clarity = 0.0f,
                 float gunshots = 0.0f, float jumpscare = 0.0f) noexcept {
        if (Chain* next = pending_.exchange(nullptr, std::memory_order_acq_rel)) {
            if (fadingOut_ == nullptr) {
                fadingOut_ = active_;
                active_ = next;
                fadePos_ = 0;
            } else {
                (void)retired_.push(active_);
                active_ = next;
            }
        }

        active_->setBypass(bypass);
        active_->setTrim(trimDb);
        active_->setFootsteps(footsteps);
        active_->setBass(bass);
        active_->setClarity(clarity);
        active_->setGunshots(gunshots);
        active_->setJumpscare(jumpscare);

        if (fadingOut_ != nullptr && frames * 2 <= temp_.size()) {
            std::copy_n(stereo, frames * 2, temp_.data());
            fadingOut_->setBypass(bypass);
            fadingOut_->setTrim(trimDb);
            fadingOut_->setFootsteps(footsteps);
            fadingOut_->setBass(bass);
            fadingOut_->setClarity(clarity);
            fadingOut_->setGunshots(gunshots);
            fadingOut_->setJumpscare(jumpscare);
            fadingOut_->process(temp_.data(), temp_.data(), frames);
            active_->process(stereo, stereo, frames);

            for (unsigned i = 0; i < frames; ++i) {
                const float alpha = (fadePos_ < fadeFrames) ? hann_[fadePos_++] : 1.0f;
                const float inv = 1.0f - alpha;
                stereo[2 * i] = temp_[2 * i] * inv + stereo[2 * i] * alpha;
                stereo[2 * i + 1] = temp_[2 * i + 1] * inv + stereo[2 * i + 1] * alpha;
            }
            if (fadePos_ >= fadeFrames) {
                (void)retired_.push(fadingOut_);
                fadingOut_ = nullptr;
            }
        } else {
            active_->process(stereo, stereo, frames);
        }
    }

    [[nodiscard]] unsigned latencyFrames() const noexcept { return active_->latencyFrames(); }
    [[nodiscard]] float outputLufs() const noexcept { return active_->outputLufs(); }

private:
    Chain* active_ = nullptr;
    Chain* fadingOut_ = nullptr;
    std::atomic<Chain*> pending_{nullptr};
    SpscQueue<Chain*, 32> retired_;
    std::vector<float> temp_;
    std::array<float, fadeFrames> hann_{};
    unsigned fadePos_ = 0;
};

} // namespace audiohd::engine
