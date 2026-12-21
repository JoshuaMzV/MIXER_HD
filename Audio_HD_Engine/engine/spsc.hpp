#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <type_traits>

namespace audiohd::engine {

template <typename Item, std::size_t Capacity>
class SpscQueue {
    static_assert(Capacity >= 2 && (Capacity & (Capacity - 1)) == 0);
    static_assert(std::is_trivially_copyable_v<Item>);
    static_assert(std::atomic<std::size_t>::is_always_lock_free);

public:
    bool push(const Item& item) noexcept {
        const auto next = head_.load(std::memory_order_relaxed);
        if (next - tail_.load(std::memory_order_acquire) == Capacity) return false;
        data_[next & (Capacity - 1)] = item;
        head_.store(next + 1, std::memory_order_release);
        return true;
    }

    bool pop(Item& item) noexcept {
        const auto next = tail_.load(std::memory_order_relaxed);
        if (next == head_.load(std::memory_order_acquire)) return false;
        item = data_[next & (Capacity - 1)];
        tail_.store(next + 1, std::memory_order_release);
        return true;
    }

private:
    std::array<Item, Capacity> data_{};
    alignas(64) std::atomic<std::size_t> head_{0};
    alignas(64) std::atomic<std::size_t> tail_{0};
};

} // namespace audiohd::engine
