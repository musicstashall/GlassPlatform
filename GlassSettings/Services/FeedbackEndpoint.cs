using System.Reflection;

namespace GlassSettings.Services;

/// <summary>
/// Адрес приёмника заявок GlassFeedbackBot из <c>AssemblyMetadata("GlassFeedbackEndpoint")</c>.
/// Адрес — часть доверенной конфигурации сборки (HTTPS), токен бота в клиент не попадает.
/// Если адрес не задан, автоматическая отправка отключается: обращение уходит вручную
/// (буфер обмена + Telegram-группа), сторонний сервис не подставляется.
/// </summary>
internal static class FeedbackEndpoint
{
    private const string MetadataKey = "GlassFeedbackEndpoint";
    private const string Route = "/v1/reports";

    private static readonly Lazy<Uri?> LazyBase = new(ResolveBaseUri);

    /// <summary>
    /// Полный адрес приёмника или null, если сборка собрана без адреса. Метаданные принимают
    /// и корень с завершающим «/» (<c>https://host/</c> → <c>https://host/v1/reports</c>),
    /// и полный адрес маршрута.
    /// </summary>
    public static Uri? ReportsUri => LazyBase.Value is { } configured
        ? configured.AbsolutePath.EndsWith('/') ? new Uri(configured, Route.TrimStart('/')) : configured
        : null;

    public static bool IsConfigured => ReportsUri is not null;

    private static Uri? ResolveBaseUri()
    {
        try
        {
            var metadata = typeof(FeedbackEndpoint).Assembly
                .GetCustomAttributes<AssemblyMetadataAttribute>();
            foreach (var item in metadata)
            {
                if (!string.Equals(item.Key, MetadataKey, StringComparison.Ordinal))
                    continue;

                return TryParseHttps(item.Value);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"GlassSettings feedback endpoint failed: {ex}");
        }

        return null;
    }

    /// <summary>Только HTTPS, без учётных данных в URL и без фрагмента.</summary>
    private static Uri? TryParseHttps(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Fragment))
            return null;

        return uri;
    }
}
