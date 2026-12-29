#pragma once

#include <cstddef>
#include <cstdint>
#include <cstring>

// Консолидированное состояние проверок обновлений (REG_BINARY «UpdateCheckState»
// в HKCU\Software\StanislavKa\GlassPlatform\GlassSettings), 32 байта little-endian:
//   offset 0: u32 версия структуры (=1)
//   offset 4: u32 флаги продуктов с найденной новой версией (биты kFlag*)
//   offset 8: i64 метка последней успешной проверки Glass (FILETIME, 0 = не проверяли)
//   offset 16: i64 метка OpenGlass
//   offset 24: i64 метка SecureUxTheme
// Единственное определение раскладки для Native-проверки и предфильтра хоста;
// managed-зеркало — GlassSettingsRegistry.UpdateCheckState (record struct там же).
namespace Shared::UpdateCheckState
{
    constexpr std::uint32_t kVersion = 1;
    constexpr std::size_t kByteCount = 32;

    constexpr std::uint32_t kFlagBundle = 1u << 0;
    constexpr std::uint32_t kFlagPlatform64 = 1u << 1;
    constexpr std::uint32_t kFlagPlatform32 = 1u << 2;
    constexpr std::uint32_t kFlagSettings64 = 1u << 3;
    constexpr std::uint32_t kFlagSettings32 = 1u << 4;
    constexpr std::uint32_t kFlagOpenGlass = 1u << 5;
    constexpr std::uint32_t kFlagSecureUxTheme = 1u << 6;

    enum StampSlot : int
    {
        StampGlass = 0,
        StampOpenGlass = 1,
        StampSecureUxTheme = 2,
    };

    struct State
    {
        std::uint32_t version = 0;
        std::uint32_t flags = 0;
        std::int64_t stamps[3] = { 0, 0, 0 };
    };

    static_assert(sizeof(State) == kByteCount, "UpdateCheckState layout changed: update all readers");
    static_assert(offsetof(State, flags) == 4, "UpdateCheckState layout changed: update all readers");
    static_assert(offsetof(State, stamps) == 8, "UpdateCheckState layout changed: update all readers");

    [[nodiscard]] inline bool TryParse(const void* data, std::size_t size, State& out) noexcept
    {
        if (data == nullptr || size < kByteCount)
            return false;
        const auto* bytes = static_cast<const std::uint8_t*>(data);
        std::uint32_t version = 0;
        std::memcpy(&version, bytes, sizeof(version));
        if (version != kVersion)
            return false;
        out.version = version;
        std::memcpy(&out.flags, bytes + sizeof(std::uint32_t), sizeof(std::uint32_t));
        for (int i = 0; i < 3; ++i)
        {
            std::memcpy(&out.stamps[i], bytes + 8 + i * sizeof(std::int64_t), sizeof(std::int64_t));
        }
        return true;
    }

    inline void Serialize(const State& state, void* data) noexcept
    {
        auto* bytes = static_cast<std::uint8_t*>(data);
        std::memset(bytes, 0, kByteCount);
        std::memcpy(bytes, &state.version, sizeof(std::uint32_t));
        std::memcpy(bytes + sizeof(std::uint32_t), &state.flags, sizeof(std::uint32_t));
        for (int i = 0; i < 3; ++i)
        {
            std::memcpy(bytes + 8 + i * sizeof(std::int64_t), &state.stamps[i], sizeof(std::int64_t));
        }
    }
}
