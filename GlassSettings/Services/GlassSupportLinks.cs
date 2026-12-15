using System.Diagnostics;

namespace GlassSettings.Services;

/// <summary>
/// Единственное место с внешними ссылками поддержки GlassSettings (сайт проекта, Telegram, GitHub).
/// Меняется одна константа — меняются все строки интерфейса.
/// </summary>
internal static class GlassSupportLinks
{
    /// <summary>Группа для пользователей в Telegram («Получить помощь», отчёты об ошибках).</summary>
    public const string TelegramGroup = "https://t.me/+PPe6dQ864SEwMTRi";

    /// <summary>Инструкции (пошаговые разделы по каждой странице GlassSettings).</summary>
    public const string Help = "https://glass-platform.ru/help.html";

    /// <summary>Техническая документация (архитектура, конвейеры, контракты).</summary>
    public const string Docs = "https://glass-platform.ru/docs.html";

    /// <summary>Справочник параметров реестра.</summary>
    public const string Registry = "https://glass-platform.ru/registry.html";

    /// <summary>Корень сайта проекта (QR донатов лежат в <c>assets/</c>).</summary>
    public const string Site = "https://glass-platform.ru/";

    /// <summary>Якорь раздела отзывов на главной странице сайта.</summary>
    public const string Reviews = "https://glass-platform.ru/index.html#reviews";

    /// <summary>Якорь раздела поддержки проекта (донаты).</summary>
    public const string Support = "https://glass-platform.ru/#support";

    /// <summary>Якорь списка изменений (changelog) на сайте проекта.</summary>
    public const string Changelog = "https://glass-platform.ru/#changelog";

    public const string DonateOzon = "https://finance.ozon.ru/apps/sbp/ozonbankpay/019cbe0a-e2a6-7e6f-9761-cc7515ce4d2d";

    public const string DonateYouMoney = "https://yoomoney.ru/to/4100117452955847";

    public const string Repository = "https://github.com/musicstashall/GlassPlatform";

    public const string Wiki = "https://github.com/musicstashall/GlassPlatform/wiki";

    public const string Releases = "https://github.com/musicstashall/GlassPlatform/releases";

    /// <summary>Открыть внешнюю ссылку в браузере по умолчанию. Ошибки не пробрасываются в UI-поток.</summary>
    public static void Open(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"GlassSettings open link failed: {ex}");
        }
    }
}
