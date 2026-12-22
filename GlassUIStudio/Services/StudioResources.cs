using System.Globalization;
using Microsoft.Win32;
using Microsoft.Windows.ApplicationModel.Resources;

namespace GlassUIStudio.Services;

/// <summary>
/// MRT Core string resources for GlassUIStudio (Strings/&lt;tag&gt;/Resources.resw).
/// Mirrors the GlassSettings approach: explicit language override, no literals in UI code.
/// </summary>
public static class StudioResources
{
    public sealed record LanguageOption(string Tag, string DisplayName);

    public const string RussianTag = "ru-RU";
    public const string EnglishTag = "en-US";

    private const string ProbeKey = "App_Title";

    private static ResourceManager? _manager;
    private static string? _languageTag;
    private static readonly Dictionary<string, ResourceContext> Contexts = new(StringComparer.OrdinalIgnoreCase);

    public static string CurrentLanguageTag => _languageTag ??= LoadSavedLanguage();

    public static IReadOnlyList<LanguageOption> Languages { get; } =
    [
        new(RussianTag, "Русский"),
        new(EnglishTag, "English"),
    ];

    private static string LoadSavedLanguage()
    {
        string? saved = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StudioRegistry.SubKey, writable: false);
            saved = key?.GetValue(StudioRegistry.UiLanguageValue) as string;
        }
        catch
        {
            // registry is optional
        }
        if (IsSupported(saved))
            return saved!;
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase)
            ? RussianTag
            : EnglishTag;
    }

    public static bool IsSupported(string? tag) =>
        tag is not null && (tag.Equals(RussianTag, StringComparison.OrdinalIgnoreCase) ||
                            tag.Equals(EnglishTag, StringComparison.OrdinalIgnoreCase));

    public static void SetLanguage(string tag, bool persist)
    {
        if (!IsSupported(tag))
            tag = RussianTag;
        _languageTag = tag.Equals(EnglishTag, StringComparison.OrdinalIgnoreCase) ? EnglishTag : RussianTag;
        _manager = null;
        Contexts.Clear();
        if (!persist)
            return;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(StudioRegistry.SubKey, writable: true);
            key?.SetValue(StudioRegistry.UiLanguageValue, _languageTag, RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("language persist failed: " + ex.Message);
        }
    }

    public static string Get(string key)
    {
        var value = GetRaw(key, CurrentLanguageTag);
        if (string.IsNullOrEmpty(value))
        {
            StudioLog.Warn($"missing string resource {key} for {CurrentLanguageTag}");
            return "!" + key + "!";
        }
        return value;
    }

    public static string Format(string key, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), args);

    public static bool HasLanguageBundle(string tag)
    {
        try
        {
            return !string.IsNullOrEmpty(GetRaw(ProbeKey, tag));
        }
        catch
        {
            return false;
        }
    }

    private static string GetRaw(string key, string tag)
    {
        _manager ??= new ResourceManager();
        if (!Contexts.TryGetValue(tag, out var context))
        {
            context = _manager.CreateResourceContext();
            context.QualifierValues["Language"] = tag;
            Contexts[tag] = context;
        }
        var map = _manager.MainResourceMap.GetSubtree("Resources");
        return map.TryGetValue(key, context)?.ValueAsString ?? string.Empty;
    }
}
