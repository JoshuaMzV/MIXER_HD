#pragma once

// El adaptador sincroniza el acceso desde los dos streams WaveRT.
class SondaPcmFifo
{
public:
    static constexpr unsigned Capacity = 2048;

    void WriteStereo(const short* samples, unsigned frames) noexcept
    {
        if (frames > Capacity)
        {
            samples += (frames - Capacity) * 2;
            frames = Capacity;
        }

        const unsigned free = Capacity - count_;
        if (frames > free)
        {
            const unsigned discarded = frames - free;
            head_ = (head_ + discarded) & Mask;
            count_ -= discarded;
        }

        auto tail = (head_ + count_) & Mask;
        for (unsigned i = 0; i < frames; ++i)
        {
            const int mono = (static_cast<int>(samples[0]) + samples[1]) / 2;
            samples += 2;
            frames_[tail] = static_cast<short>(mono);
            tail = (tail + 1) & Mask;
        }
        count_ += frames;
    }

    void ReadMono(short* samples, unsigned frames) noexcept
    {
        const unsigned available = count_ < frames ? count_ : frames;
        for (unsigned i = 0; i < available; ++i)
        {
            samples[i] = frames_[head_];
            head_ = (head_ + 1) & Mask;
        }
        count_ -= available;
        for (unsigned i = available; i < frames; ++i)
            samples[i] = 0;
    }

    void Clear() noexcept
    {
        head_ = 0;
        count_ = 0;
    }

private:
    static constexpr unsigned Mask = Capacity - 1;
    static_assert((Capacity & Mask) == 0);
    static_assert(sizeof(short) == 2);
    short frames_[Capacity];
    unsigned head_ = 0;
    unsigned count_ = 0;
};
