#pragma once

#include <atomic>
#include <cstddef>
#include <cstring>
#include <type_traits>

namespace Shared::InjectProcessMap::Detail
{
    // Чистое атомарное чтение: в отличие от CAS(0, 0), не пишет в FILE_MAP_READ.
    template <typename T>
    [[nodiscard]] T ReadShared32(T& value) noexcept
    {
        static_assert(std::is_integral_v<T> && !std::is_const_v<T> && !std::is_volatile_v<T>);
        static_assert(sizeof(T) == 4 && alignof(T) == 4);
        static_assert(std::atomic_ref<T>::is_always_lock_free);
        return std::atomic_ref<T>(value).load(std::memory_order_acquire);
    }

    template <typename Slot>
    void CopySlotSnapshot(Slot& src, Slot& dst, decltype(src.seq) sequence) noexcept
    {
        // seq и pid читаем атомарно; хвост защищён seqlock и не содержит атомарных полей.
        static_assert(std::is_trivially_copyable_v<Slot>);
        static_assert(offsetof(Slot, seq) == 0 && offsetof(Slot, pid) == 4 && offsetof(Slot, kind) == 8);
        dst.seq = sequence;
        dst.pid = ReadShared32(src.pid);
        std::memcpy(reinterpret_cast<unsigned char*>(&dst) + offsetof(Slot, kind),
            reinterpret_cast<const unsigned char*>(&src) + offsetof(Slot, kind),
            sizeof(Slot) - offsetof(Slot, kind));
    }
}
