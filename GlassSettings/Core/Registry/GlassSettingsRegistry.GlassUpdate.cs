using System.Buffers.Binary;
using System.Text;

namespace GlassSettings.Core.Registry;

public static partial class GlassSettingsRegistry
{
    public const string GlassUpdateLastCheckUtcValue = "GlassUpdateLastCheckUtc";
    public const string GlassUpdatePendingVersionValue = "GlassUpdatePendingVersion";
    public const string GlassUpdatePendingUrlValue = "GlassUpdatePendingUrl";
    public const string GlassUpdatePendingOffersValue = "GlassUpdatePendingOffers";
    public const string GlassUpdateNoticeDismissedVersionValue = "GlassUpdateNoticeDismissedVersion";
    public const string GlassUpdateDismissedOffersValue = "GlassUpdateDismissedOffers";

    public static DateTime? ReadGlassUpdateLastCheckUtc() =>
        FromUpdateCheckFileTime(ReadUpdateCheckState().LastCheckGlassUtc);

    public static void WriteGlassUpdateLastCheckUtc(DateTime utc) =>
        MutateUpdateCheckState(state => state with { LastCheckGlassUtc = ToUpdateCheckFileTime(utc) });

    private static DateTime? ReadUpdateCheckUtc(string valueName)
    {
        // Legacy DWORD held only the low 32 bits of FILETIME and cannot be recovered.
        // Ignore it; the next successful check replaces it with a complete UTC value.
        var text = ReadString(valueName);
        return DateTime.TryParseExact(text, "O", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var value)
            && value.Kind == DateTimeKind.Utc ? value : null;
    }

    public static string? ReadGlassUpdatePendingVersion() =>
        ReadString(GlassUpdatePendingVersionValue);

    public static string? ReadGlassUpdatePendingUrl() =>
        ReadString(GlassUpdatePendingUrlValue);

    // GlassUpdatePendingOffers хранится бинарным блобом (REG_BINARY):
    // заголовок {u32 версия=1, u32 число записей} + записи по 56 байт
    // {u32 productId, u32 arch (0=x64, 1=x86), wchar version[24]}.
    // productId: 0=platform64, 1=platform32, 2=settings64, 3=settings32 —
    // тот же порядок, что в GlassReleaseUpdateService.ProductOrder.
    // Блоб пишет GlassSettings.Native (и WriteGlassUpdatePending при reconcile);
    // Native читает его же напрямую в структуру без сплита строк.
    private static readonly string[] GlassOfferProductIds = ["platform64", "platform32", "settings64", "settings32"];
    private const uint GlassOffersBlobVersion = 1;
    private const int GlassOfferRecordBytes = 56;
    private const int GlassOfferVersionChars = 24;

    /// <summary>
    /// Предложения каталога Glass строкой токенов «id|arch|version» через «;» —
    /// внутреннее представление для парсера/закрытий; в реестре это бинарный блоб
    /// (см. выше). Legacy REG_SZ-значение читается как есть и мигрирует при
    /// следующей записи.
    /// </summary>
    public static string? ReadGlassUpdatePendingOffers()
    {
        var bytes = GlassRegistry.ReadBinary(SubKey, GlassUpdatePendingOffersValue);
        if (bytes is not null && TryDecodeGlassOffersBlob(bytes, out var tokens) && tokens.Count > 0)
            return string.Join(';', tokens);

        return ReadString(GlassUpdatePendingOffersValue);
    }

    private static bool TryDecodeGlassOffersBlob(byte[] bytes, out List<string> tokens)
    {
        tokens = [];
        if (bytes.Length < 8)
            return false;

        var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
        var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        if (version != GlassOffersBlobVersion || count == 0 || count > 64)
            return false;
        if (bytes.Length < 8 + count * GlassOfferRecordBytes)
            return false;

        for (var i = 0; i < count; i++)
        {
            var offset = 8 + i * GlassOfferRecordBytes;
            var productId = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
            var arch = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset + 4, 4));
            if (productId >= GlassOfferProductIds.Length)
                return false;

            var versionText = Encoding.Unicode.GetString(bytes, offset + 8, GlassOfferVersionChars * 2)
                .TrimEnd('\0')
                .Trim();
            if (versionText.Length == 0)
                return false;

            tokens.Add(GlassOfferProductIds[productId] + "|" + (arch == 1 ? "x86" : "x64") + "|" + versionText);
        }

        return true;
    }

    private static bool TryEncodeGlassOffersBlob(IReadOnlyList<string> tokens, out byte[] bytes)
    {
        bytes = [];
        if (tokens.Count == 0 || tokens.Count > 64)
            return false;

        bytes = new byte[8 + tokens.Count * GlassOfferRecordBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0, 4), GlassOffersBlobVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)tokens.Count);

        for (var i = 0; i < tokens.Count; i++)
        {
            var parts = tokens[i].Split('|');
            if (parts.Length != 3)
                return false;
            var productId = Array.IndexOf(GlassOfferProductIds, parts[0].Trim());
            var versionText = parts[2].Trim();
            if (productId < 0 || versionText.Length == 0)
                return false;

            var offset = 8 + i * GlassOfferRecordBytes;
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), (uint)productId);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4, 4),
                string.Equals(parts[1].Trim(), "x86", StringComparison.OrdinalIgnoreCase) ? 1u : 0u);
            var versionBytes = Encoding.Unicode.GetBytes(versionText);
            Array.Copy(versionBytes, 0, bytes, offset + 8,
                Math.Min(versionBytes.Length, (GlassOfferVersionChars - 1) * 2));
        }

        return true;
    }

    public static bool HasGlassUpdatePending()
    {
        var url = ReadGlassUpdatePendingUrl();
        var version = ReadGlassUpdatePendingVersion();
        return !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(version);
    }

    /// <summary>
    /// Закрытые токены продукт|архитектура|версия не сбрасываются: новая версия того же
    /// продукта получает другой токен и уведомляет снова.
    /// </summary>
    public static void WriteGlassUpdatePending(string version, string htmlUrl, string? offers)
    {
        GlassRegistry.WriteString(SubKey, GlassUpdatePendingVersionValue, version);
        GlassRegistry.WriteString(SubKey, GlassUpdatePendingUrlValue, htmlUrl);
        var tokens = SplitOfferTokens(offers);
        if (tokens.Count == 0 || !TryEncodeGlassOffersBlob(tokens, out var bytes))
            GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingOffersValue);
        else
            GlassRegistry.WriteBinary(SubKey, GlassUpdatePendingOffersValue, bytes);
        RefreshUpdateCheckFlags();
    }

    public static string? ReadGlassUpdateNoticeDismissedVersion() =>
        ReadString(GlassUpdateNoticeDismissedVersionValue);

    public static string? ReadGlassUpdateDismissedOffers() =>
        ReadString(GlassUpdateDismissedOffersValue);

    /// <summary>
    /// Закрываем только видимые токены: скрытый обновлением комплекта продукт должен
    /// появиться после установки комплекта, даже если комплект был закрыт крестиком.
    /// </summary>
    public static void WriteGlassUpdateDismissedOffers(IEnumerable<string> tokens)
    {
        var merged = new HashSet<string>(SplitOfferTokens(ReadGlassUpdateDismissedOffers()), StringComparer.OrdinalIgnoreCase);
        foreach (var token in tokens)
        {
            if (!string.IsNullOrWhiteSpace(token))
                merged.Add(token.Trim());
        }

        GlassRegistry.WriteString(SubKey, GlassUpdateDismissedOffersValue,
            string.Join(';', merged.OrderBy(token => token, StringComparer.OrdinalIgnoreCase)));
    }

    public static void WriteGlassUpdateNoticeDismissedVersion(string version) =>
        GlassRegistry.WriteString(SubKey, GlassUpdateNoticeDismissedVersionValue, version);

    public static void ClearGlassUpdateNoticeDismissedVersion() =>
        GlassRegistry.DeleteValue(SubKey, GlassUpdateNoticeDismissedVersionValue);

    public static void DismissGlassPendingOffers()
    {
        var pending = ReadGlassUpdatePendingOffers();
        if (string.IsNullOrWhiteSpace(pending))
        {
            var version = ReadGlassUpdatePendingVersion();
            if (!string.IsNullOrWhiteSpace(version))
                WriteGlassUpdateNoticeDismissedVersion(version);
            return;
        }

        var merged = new HashSet<string>(SplitOfferTokens(ReadGlassUpdateDismissedOffers()), StringComparer.OrdinalIgnoreCase);
        foreach (var token in SplitOfferTokens(pending))
            merged.Add(token);

        var ordered = merged.OrderBy(token => token, StringComparer.OrdinalIgnoreCase);
        GlassRegistry.WriteString(SubKey, GlassUpdateDismissedOffersValue, string.Join(';', ordered));
    }

    public static bool IsGlassUpdateNoticeDismissedForPending()
    {
        var pending = SplitOfferTokens(ReadGlassUpdatePendingOffers());
        var dismissed = new HashSet<string>(SplitOfferTokens(ReadGlassUpdateDismissedOffers()), StringComparer.OrdinalIgnoreCase);
        var legacy = ReadGlassUpdateNoticeDismissedVersion();
        if (pending.Count == 0)
        {
            var version = ReadGlassUpdatePendingVersion();
            return !string.IsNullOrWhiteSpace(version)
                && string.Equals(version, legacy, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var token in pending)
        {
            if (dismissed.Contains(token))
                continue;
            if (pending.Count == 1
                && !string.IsNullOrWhiteSpace(legacy)
                && token.EndsWith("|" + legacy, StringComparison.OrdinalIgnoreCase))
                continue;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Удаляет мёртвые write-only ключи прежних версий: *UpdateLastCheckOk фиксировали
    /// только исход последней сетевой проверки и никем не читались, а
    /// UpdateCheckOfflineNoticeDismissed не управлял уже никакими уведомлениями.
    /// Неудача проверки и так не обновляет LastCheckUtc, поэтому отдельная метка не нужна.
    /// </summary>
    internal static void ClearLegacyUpdateCheckState()
    {
        // Сначала миграция меток в структуру (если ещё не выполнена), потом чистка ключей.
        _ = ReadUpdateCheckState();
        GlassRegistry.DeleteValue(SubKey, "GlassUpdateLastCheckOk");
        GlassRegistry.DeleteValue(SubKey, "OpenGlassUpdateLastCheckOk");
        GlassRegistry.DeleteValue(SubKey, "SecureUxThemeUpdateLastCheckOk");
        GlassRegistry.DeleteValue(SubKey, "UpdateCheckOfflineNoticeDismissed");
        // Метки проверок переехали в бинарную структуру UpdateCheckState (миграция при чтении).
        GlassRegistry.DeleteValue(SubKey, GlassUpdateLastCheckUtcValue);
        GlassRegistry.DeleteValue(SubKey, OpenGlassUpdateLastCheckUtcValue);
        GlassRegistry.DeleteValue(SubKey, SecureUxThemeUpdateLastCheckUtcValue);
        // Notified-маркеры упразднены: тост повторяется при каждой проверке,
        // пока пользователь не отреагирует (dismissed-маркеры остаются).
        GlassRegistry.DeleteValue(SubKey, "GlassUpdateNotifiedVersion");
        GlassRegistry.DeleteValue(SubKey, "OpenGlassUpdateNotifiedVersion");
        GlassRegistry.DeleteValue(SubKey, "SecureUxThemeUpdateNotifiedVersion");
    }

    public static void ClearGlassUpdatePending()
    {
        GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingVersionValue);
        GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingUrlValue);
        GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingOffersValue);
        GlassRegistry.DeleteValue(SubKey, GlassUpdateDismissedOffersValue);
        ClearGlassUpdateNoticeDismissedVersion();
        RefreshUpdateCheckFlags();
    }

    private static List<string> SplitOfferTokens(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        return text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length > 0)
            .ToList();
    }
}
