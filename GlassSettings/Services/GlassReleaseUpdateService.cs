using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>Тип предложения каталога. Комплект и отдельные продукты не смешиваются.</summary>
public enum GlassUpdateKind
{
    Bundle,
    GlassSettings
}

public sealed class GlassProductUpdate
{
    public required string Id { get; init; }
    public required string Architecture { get; init; }
    public required string Version { get; init; }

    /// <summary>Определяется по id каталога, поэтому старые токены в реестре читаются так же.</summary>
    public GlassUpdateKind Kind => GlassReleaseUpdateService.KindForId(Id);

    public bool IsBundle => Kind == GlassUpdateKind.Bundle;

    public string Token => Id + "|" + Architecture + "|" + Version;

    public static bool TryParse(string token, out GlassProductUpdate? update)
    {
        update = null;
        var parts = token.Split('|');
        if (parts.Length != 3)
            return false;
        if (string.IsNullOrWhiteSpace(parts[0])
            || string.IsNullOrWhiteSpace(parts[1])
            || string.IsNullOrWhiteSpace(parts[2]))
            return false;

        update = new GlassProductUpdate
        {
            Id = parts[0].Trim(),
            Architecture = parts[1].Trim(),
            Version = parts[2].Trim()
        };
        return true;
    }
}

public sealed class GlassReleaseInfo
{
    public required string Version { get; init; }
    public required string HtmlUrl { get; init; }
    public IReadOnlyList<GlassProductUpdate> Updates { get; init; } = [];

    /// <summary>
    /// Обновление комплекта перекрывает отдельные продукты Glass: если есть новый билд
    /// платформы, версии Settings не показываются даже при их собственных обновлениях.
    /// </summary>
    public IReadOnlyList<GlassProductUpdate> VisibleUpdates =>
        GlassReleaseUpdateService.VisibleOffers(Updates);
}

/// <summary>
/// Чтение pending-предложений каталога Glass из реестра. Сама проверка каталога
/// (version.json, сравнение с установленными версиями, запись pending) живёт в
/// GlassSettings.Native — этот класс хранит только локальную модель предложений.
/// products[] — версии по продукту и архитектуре. Поле glass — запасной вариант
/// только для платформы. Settings не скачивает MSI: кнопка обновления открывает
/// закэшированный Setup.
/// </summary>
public static class GlassReleaseUpdateService
{
    private static readonly string[] ProductOrder =
    [
        "platform64",
        "platform32",
        "settings64",
        "settings32"
    ];

    /// <summary>
    /// platform64/platform32 — номер билда всего комплекта. Остальные id — отдельные продукты.
    /// OpenGlass и SecureUxTheme сюда не входят: у них свои каталоги и ключи checks.
    /// </summary>
    public static GlassUpdateKind KindForId(string id) => id switch
    {
        "platform64" or "platform32" => GlassUpdateKind.Bundle,
        _ => GlassUpdateKind.GlassSettings
    };

    /// <summary>Видимые предложения: комплект целиком либо только отдельные продукты.</summary>
    public static IReadOnlyList<GlassProductUpdate> VisibleOffers(IReadOnlyList<GlassProductUpdate> updates)
    {
        var bundle = updates.Where(item => item.IsBundle).ToList();
        return bundle.Count > 0 ? bundle : updates.Where(item => !item.IsBundle).ToList();
    }

    public static GlassReleaseInfo? TryReadPendingRelease()
    {
        var version = GlassSettingsRegistry.ReadGlassUpdatePendingVersion();
        var url = GlassSettingsRegistry.ReadGlassUpdatePendingUrl();
        if (string.IsNullOrWhiteSpace(version) || string.IsNullOrWhiteSpace(url))
            return null;

        return new GlassReleaseInfo
        {
            Version = version,
            HtmlUrl = url,
            Updates = ParseOffers(GlassSettingsRegistry.ReadGlassUpdatePendingOffers())
        };
    }

    public static IReadOnlyList<GlassProductUpdate> ParseOffers(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var list = new List<GlassProductUpdate>();
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (GlassProductUpdate.TryParse(part, out var update) && update is not null
                && Array.IndexOf(ProductOrder, update.Id) >= 0)
                list.Add(update);
        }

        return list;
    }

    public static string JoinOffers(IReadOnlyList<GlassProductUpdate> updates) =>
        string.Join(';', Order(updates).Select(item => item.Token));

    public static string HighestVersion(IReadOnlyList<GlassProductUpdate> updates)
    {
        string? best = null;
        foreach (var update in updates)
        {
            if (best is null || IsInstalledOlderThan(best, update.Version))
                best = update.Version;
        }

        return best ?? string.Empty;
    }

    public static bool IsInstalledOlderThan(string? installedVersion, string latestVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion) || string.IsNullOrWhiteSpace(latestVersion))
            return false;

        var installed = ParseVersionParts(installedVersion);
        var latest = ParseVersionParts(latestVersion);
        var count = Math.Max(installed.Length, latest.Length);
        for (var i = 0; i < count; i++)
        {
            var a = i < installed.Length ? installed[i] : 0;
            var b = i < latest.Length ? latest[i] : 0;
            if (a < b) return true;
            if (a > b) return false;
        }

        return false;
    }

    public static bool IsInstalledAtLeast(string? installedVersion, string pendingVersion) =>
        !IsInstalledOlderThan(installedVersion, pendingVersion);

    private static IReadOnlyList<GlassProductUpdate> Order(IEnumerable<GlassProductUpdate> updates) =>
        updates
            .OrderBy(item =>
            {
                var index = Array.IndexOf(ProductOrder, item.Id);
                return index < 0 ? ProductOrder.Length : index;
            })
            .ThenBy(item => item.Architecture, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int[] ParseVersionParts(string version)
    {
        var cleaned = version.Trim();
        if (cleaned.StartsWith('v') || cleaned.StartsWith('V'))
            cleaned = cleaned[1..];

        var cut = cleaned.IndexOfAny(['-', ' ']);
        if (cut >= 0)
            cleaned = cleaned[..cut];

        return cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, out var n) ? n : 0)
            .ToArray();
    }
}
