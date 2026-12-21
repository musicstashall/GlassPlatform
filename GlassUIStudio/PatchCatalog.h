#pragma once

#include <string>
#include <vector>

// ─────────────────────────────────────────────────────────────────────────────
//  PatchCatalog — серверный каталог патчей на GitHub (модель ресурсов
//  OpenGlass): каталог и файлы читаются студией, кэшируются и проверяются по
//  SHA-256. Платформа сеть не использует и читает только Enabled-снимки.
// ─────────────────────────────────────────────────────────────────────────────
namespace GlassPatchCatalog
{
    struct Entry
    {
        std::wstring id;
        std::wstring title;
        std::wstring author;
        std::wstring description;
        std::wstring scope;       // all | process
        std::wstring application; // exe или «all processes»
        std::wstring minPlatformVersion;
        std::wstring file;        // путь в репозитории, Resources/Patches/...
        std::wstring sha256;
        unsigned long long size = 0;
        std::wstring changelog;
    };

    struct FetchResult
    {
        std::vector<Entry> items;
        bool fromCache = false;
    };

    // Загружает catalog.json (при ошибке сети — кэш). Не изменяет Enabled.
    [[nodiscard]] bool FetchCatalog(FetchResult& out, std::wstring& error);

    // Скачивает файл патча в кэш, проверяет размер, SHA-256 и схему.
    [[nodiscard]] bool DownloadPatch(
        const Entry& entry, std::wstring& cachedPath, std::wstring& error);

    // Включает уже скачанный патч: проверяет и атомарно кладёт снимок в Enabled.
    [[nodiscard]] bool EnablePatch(
        const Entry& entry, const std::wstring& cachedPath, std::wstring& error);

    [[nodiscard]] bool IsEnabled(const Entry& entry);

    [[nodiscard]] std::wstring CachedPathFor(const Entry& entry);
    [[nodiscard]] std::wstring CatalogCachePath();
}
