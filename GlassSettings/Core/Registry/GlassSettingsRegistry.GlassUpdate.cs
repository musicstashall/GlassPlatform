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
        ReadUpdateCheckUtc(GlassUpdateLastCheckUtcValue);

    public static void WriteGlassUpdateLastCheckUtc(DateTime utc) =>
        WriteUpdateCheckUtc(GlassUpdateLastCheckUtcValue, utc);

    private static DateTime? ReadUpdateCheckUtc(string valueName)
    {
        // Legacy DWORD held only the low 32 bits of FILETIME and cannot be recovered.
        // Ignore it; the next successful check replaces it with a complete UTC value.
        var text = ReadString(valueName);
        return DateTime.TryParseExact(text, "O", System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var value)
            && value.Kind == DateTimeKind.Utc ? value : null;
    }

    private static void WriteUpdateCheckUtc(string valueName, DateTime utc) =>
        GlassRegistry.WriteString(SubKey, valueName,
            utc.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));

    public static string? ReadGlassUpdatePendingVersion() =>
        ReadString(GlassUpdatePendingVersionValue);

    public static string? ReadGlassUpdatePendingUrl() =>
        ReadString(GlassUpdatePendingUrlValue);

    /// <summary>
    /// Предложения каталога Glass: токены «id|arch|version» через «;», напр.
    /// «platform64|x64|1.2.3;settings64|x64|1.2.4». Переменная длина и число записей
    /// делают REG_SZ правильным типом: DWORD не вмещает список, а REG_BINARY лишь
    /// прячет тот же текст. Пишется координатором, читается парсером каталога.
    /// </summary>
    public static string? ReadGlassUpdatePendingOffers() =>
        ReadString(GlassUpdatePendingOffersValue);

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
        if (string.IsNullOrWhiteSpace(offers))
            GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingOffersValue);
        else
            GlassRegistry.WriteString(SubKey, GlassUpdatePendingOffersValue, offers);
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
        GlassRegistry.DeleteValue(SubKey, "GlassUpdateLastCheckOk");
        GlassRegistry.DeleteValue(SubKey, "OpenGlassUpdateLastCheckOk");
        GlassRegistry.DeleteValue(SubKey, "SecureUxThemeUpdateLastCheckOk");
        GlassRegistry.DeleteValue(SubKey, "UpdateCheckOfflineNoticeDismissed");
    }

    public static void ClearGlassUpdatePending()
    {
        GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingVersionValue);
        GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingUrlValue);
        GlassRegistry.DeleteValue(SubKey, GlassUpdatePendingOffersValue);
        GlassRegistry.DeleteValue(SubKey, GlassUpdateDismissedOffersValue);
        ClearGlassUpdateNoticeDismissedVersion();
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
