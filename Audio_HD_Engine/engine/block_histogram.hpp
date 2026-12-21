#pragma once

#include <algorithm>
#include <array>
#include <cstdint>

namespace audiohd::engine {

// El trabajador es el único escritor. Los percentiles se consultan después del join.
template <std::uint64_t binWidth>
class BlockHistogram {
public:
    static_assert(binWidth > 0);

    void add(std::uint64_t value) noexcept {
        const auto bin = value / binWidth + (value % binWidth != 0);
        ++bins_[std::min<std::uint64_t>(bin, bins_.size() - 1)];
        ++count_;
        maximum_ = std::max(maximum_, value);
    }

    void reset() noexcept {
        bins_.fill(0);
        count_ = 0;
        maximum_ = 0;
    }

    [[nodiscard]] std::uint64_t count() const noexcept { return count_; }
    [[nodiscard]] std::uint64_t maximum() const noexcept { return maximum_; }
    [[nodiscard]] std::uint64_t overflow() const noexcept { return bins_.back(); }

    [[nodiscard]] std::uint64_t percentile(unsigned percent) const noexcept {
        if (count_ == 0) return 0;
        const auto rank = (count_ * percent + 99) / 100;
        std::uint64_t seen = 0;
        for (std::size_t i = 0; i + 1 < bins_.size(); ++i) {
            seen += bins_[i];
            if (seen >= rank) return std::min<std::uint64_t>(maximum_, i * binWidth);
        }
        // La última celda incluye valores fuera de escala. Conserva el peor valor real.
        return maximum_;
    }

private:
    std::array<std::uint64_t, 2048> bins_{};
    std::uint64_t count_ = 0, maximum_ = 0;
};

} // namespace audiohd::engine
