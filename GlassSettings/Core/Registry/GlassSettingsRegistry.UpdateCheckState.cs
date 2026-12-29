using System.Buffers.Binary;

namespace GlassSettings.Core.Registry;

/// <summary>
/// Консолидированное состояние проверок обновлений (REG_BINARY «UpdateCheckState», 32 байта,
/// little-endian): версия структуры, битовые флаги продуктов с найденной новой версией
/// и метки последней успешной проверки по трём группам (FILETIME; 0 = ещё не проверяли).
///
/// Биты флагов: 0 — комплект Glass целиком (любой platform*), 1 — platform64,
/// 2 — platform32, 3 — settings64, 4 — settings32, 5 — OpenGlass, 6 — SecureUxTheme.
/// Флаги — зеркало наличия pending-предложений: пересчитываются при каждой записи
/// pending у продуктов и при reconcile. Детали предложений (версии, URL, блоб offers,
/// канал OpenGlass) остаются отдельными ключами-нагрузкой.
///
/// Та же структура читается/пишется GlassSettings.Native и предфильтром хоста платформы
/// (смещения полей фиксированы версией=1). Прежние ISO-метки
/// *UpdateLastCheckUtc мигрируют сюда один раз при первом чтении отсутствующей структуры.
/// </summary>
public readonly record struct UpdateCheckState(
    uint Version,
    uint Flags,
    long LastCheckGlassUtc,
    long LastCheckOpenGlassUtc,
    long LastCheckSecureUxThemeUtc);

public static partial class GlassSettingsRegistry
{
    public const string UpdateCheckStateValue = "UpdateCheckState";

    public const uint UpdateFlagBundle = 1u << 0;
    public const uint UpdateFlagPlatform64 = 1u << 1;
    public const uint UpdateFlagPlatform32 = 1u << 2;
    public const uint UpdateFlagSettings64 = 1u << 3;
    public const uint UpdateFlagSettings32 = 1u << 4;
    public const uint UpdateFlagOpenGlass = 1u << 5;
    public const uint UpdateFlagSecureUxTheme = 1u << 6;

    private const uint UpdateCheckStateVersion = 1;
    private const int UpdateCheckStateByteCount = 32;

    internal static UpdateCheckState ReadUpdateCheckState()
    {
        var bytes = GlassRegistry.ReadBinary(SubKey, UpdateCheckStateValue);
        if (bytes is not null && bytes.Length >= UpdateCheckStateByteCount)
        {
            var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
            if (version == UpdateCheckStateVersion)
            {
                return new UpdateCheckState(
                    version,
                    BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4)),
                    BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(8, 8)),
                    BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(16, 8)),
                    BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(24, 8)));
            }
        }

        // Одноразовая миграция: метки — из прежних ISO-ключей, флаги — из наличия pending.
        var migrated = new UpdateCheckState(
            UpdateCheckStateVersion,
            0,
            ToUpdateCheckFileTime(ReadUpdateCheckUtc(GlassUpdateLastCheckUtcValue)),
            ToUpdateCheckFileTime(ReadUpdateCheckUtc(OpenGlassUpdateLastCheckUtcValue)),
            ToUpdateCheckFileTime(ReadUpdateCheckUtc(SecureUxThemeUpdateLastCheckUtcValue)))
            with { Flags = ComputeUpdateCheckFlags() };
        WriteUpdateCheckState(migrated);
        GlassRegistry.DeleteValue(SubKey, GlassUpdateLastCheckUtcValue);
        GlassRegistry.DeleteValue(SubKey, OpenGlassUpdateLastCheckUtcValue);
        GlassRegistry.DeleteValue(SubKey, SecureUxThemeUpdateLastCheckUtcValue);
        return migrated;
    }

    private static void WriteUpdateCheckState(UpdateCheckState state)
    {
        var bytes = new byte[UpdateCheckStateByteCount];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), state.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), state.Flags);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8, 8), state.LastCheckGlassUtc);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16, 8), state.LastCheckOpenGlassUtc);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(24, 8), state.LastCheckSecureUxThemeUtc);
        GlassRegistry.WriteBinary(SubKey, UpdateCheckStateValue, bytes);
    }

    private static void MutateUpdateCheckState(Func<UpdateCheckState, UpdateCheckState> mutate) =>
        WriteUpdateCheckState(mutate(ReadUpdateCheckState()));

    private static long ToUpdateCheckFileTime(DateTime? utc) =>
        utc.HasValue ? utc.Value.ToFileTimeUtc() : 0;

    private static DateTime? FromUpdateCheckFileTime(long fileTime) =>
        fileTime > 0 ? DateTime.FromFileTimeUtc(fileTime) : null;

    private static uint ComputeUpdateCheckFlags()
    {
        uint flags = 0;
        foreach (var token in SplitOfferTokens(ReadGlassUpdatePendingOffers()))
        {
            var separator = token.IndexOf('|');
            var id = separator > 0 ? token[..separator] : token;
            flags |= id switch
            {
                "platform64" => UpdateFlagPlatform64,
                "platform32" => UpdateFlagPlatform32,
                "settings64" => UpdateFlagSettings64,
                "settings32" => UpdateFlagSettings32,
                _ => 0u
            };
        }

        // Legacy pending без списка offers трактовался UI как обновление комплекта.
        if ((flags & (UpdateFlagPlatform64 | UpdateFlagPlatform32)) != 0
            || (flags == 0 && HasGlassUpdatePending()))
            flags |= UpdateFlagBundle;
        if (HasOpenGlassUpdatePending())
            flags |= UpdateFlagOpenGlass;
        if (HasSecureUxThemeUpdatePending())
            flags |= UpdateFlagSecureUxTheme;
        return flags;
    }

    /// <summary>
    /// Пересчитать флаги «есть новая версия» из фактических pending-предложений.
    /// Вызывается после каждой записи/очистки pending у продуктов.
    /// </summary>
    internal static void RefreshUpdateCheckFlags()
    {
        var state = ReadUpdateCheckState();
        var flags = ComputeUpdateCheckFlags();
        if (flags != state.Flags)
            WriteUpdateCheckState(state with { Flags = flags });
    }

    /// <summary>
    /// Запрет проверок (UpdateCheckInterval=Never): сбросить все флаги и pending-предложения.
    /// Метки последней проверки сохраняются — при повторном включении проверка сразу просрочена.
    /// </summary>
    internal static void ClearAllUpdateCheckFlagsAndPending()
    {
        ClearGlassUpdatePending();
        ClearOpenGlassUpdatePending();
        ClearSecureUxThemeUpdatePending();
        // Каждый Clear* уже пересчитал флаги (RefreshUpdateCheckFlags) — все биты сброшены.
    }
}
