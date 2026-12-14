using GlassSettings.Core.Platform;
using GlassSettings.Core.Registry;

namespace GlassSettings.Services;

/// <summary>Коллекция онлайн-ресурсов OpenGlass.</summary>
public enum ThemeResourceCollection
{
    GlassReflection,
    ThemeMaterial,
    AtlasTheme
}

/// <summary>
/// Политика доступа, путей кэша и активности тумблеров коллекций онлайн-ресурсов OpenGlass.
/// При отсутствии OpenGlass (<see cref="OpenGlassUiPolicy.IsFeatureExposedInUi"/> == false)
/// никакие операции с ресурсами не выполняются.
/// </summary>
public static class ThemeResourcePolicy
{
    public const string ReflectionRegistryKey = "CustomThemeReflection";
    public const string ReflectionIntensityKey = "ColorizationGlassReflectionIntensity";
    public const string MaterialRegistryKey = "CustomThemeMaterial";
    public const string MaterialOpacityKey = "MaterialOpacity";
    public const string AtlasRegistryKey = "CustomThemeAtlas";
    public const string LegacyAtlasRegistryKey = "AtlasThemeImage";

    public static readonly ThemeResourceCollection[] AllCollections =
    [
        ThemeResourceCollection.GlassReflection,
        ThemeResourceCollection.ThemeMaterial,
        ThemeResourceCollection.AtlasTheme
    ];

    /// <summary>Канонический гейт: OpenGlass установлен и виден в UI.</summary>
    public static bool IsOpenGlassAvailable() => OpenGlassUiPolicy.IsFeatureExposedInUi();

    /// <summary>Имя папки коллекции в кэше и репозитории <c>Resources/</c>.</summary>
    public static string GetFolderName(ThemeResourceCollection collection) => collection switch
    {
        ThemeResourceCollection.GlassReflection => "GlassReflection",
        ThemeResourceCollection.ThemeMaterial => "ThemeMaterial",
        ThemeResourceCollection.AtlasTheme => "AtlasTheme",
        _ => throw new ArgumentOutOfRangeException(nameof(collection), collection, null)
    };

    public static bool TryParseCollection(string? text, out ThemeResourceCollection collection)
    {
        if (string.Equals(text, "GlassReflection", StringComparison.Ordinal))
        {
            collection = ThemeResourceCollection.GlassReflection;
            return true;
        }
        if (string.Equals(text, "ThemeMaterial", StringComparison.Ordinal))
        {
            collection = ThemeResourceCollection.ThemeMaterial;
            return true;
        }
        if (string.Equals(text, "AtlasTheme", StringComparison.Ordinal))
        {
            collection = ThemeResourceCollection.AtlasTheme;
            return true;
        }

        collection = default;
        return false;
    }

    public static string GetCacheDirectory(ThemeResourceCollection collection) =>
        Path.Combine(PlatformPaths.OnlineResourcesCacheDirectory, GetFolderName(collection));

    public static string GetIgnoreFilePath(ThemeResourceCollection collection) =>
        Path.Combine(GetCacheDirectory(collection), ".ignore");

    public static string GetAppliedDirectory(ThemeResourceCollection collection) =>
        Path.Combine(PlatformPaths.AppliedResourcesDirectory, GetFolderName(collection));

    public static bool IsCollectionEnabledInHive(ThemeResourceCollection collection, DwmRegistryHive hive) =>
        collection switch
        {
            ThemeResourceCollection.GlassReflection =>
                DwmRegistryStore.HasAnyPresentForPage(hive, [ReflectionRegistryKey, ReflectionIntensityKey]),
            ThemeResourceCollection.ThemeMaterial =>
                DwmRegistryStore.HasAnyPresentForPage(hive, [MaterialRegistryKey, MaterialOpacityKey]),
            ThemeResourceCollection.AtlasTheme =>
                DwmRegistryStore.HasAnyPresentForPage(hive, [AtlasRegistryKey, LegacyAtlasRegistryKey]),
            _ => false
        };

    public static bool IsCollectionEnabledInAnyHive(ThemeResourceCollection collection) =>
        IsCollectionEnabledInHive(collection, DwmRegistryHive.Hkcu)
        || IsCollectionEnabledInHive(collection, DwmRegistryHive.Hklm);

    public static bool ShouldSyncOnStartup(ThemeResourceCollection collection) =>
        IsOpenGlassAvailable() && IsCollectionEnabledInAnyHive(collection);

    public static IReadOnlyList<ThemeResourceCollection> GetStartupEnabledCollections()
    {
        if (!IsOpenGlassAvailable())
            return Array.Empty<ThemeResourceCollection>();

        var result = new List<ThemeResourceCollection>(AllCollections.Length);
        foreach (var collection in AllCollections)
        {
            if (IsCollectionEnabledInAnyHive(collection))
                result.Add(collection);
        }

        return result;
    }
}
