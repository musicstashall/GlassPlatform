#include "CompatPch.h"
#include "GlassSync.h"

#include "PatchStore.h"

#include <GlassPatchIndex.h>

#include <atomic>
#include <cstring>
#include <cwctype>
#include <mutex>
#include <string>

#include <DebugLog.h>

namespace GlassCompat::PatchStore
{
    namespace
    {
        GlassMutex g_mutex;
        std::shared_ptr<const Snapshot> g_permanent; // из индекса хоста
        std::shared_ptr<const Snapshot> g_active;    // постоянный или временный

        std::wstring CurrentExeLower()
        {
            wchar_t path[MAX_PATH * 4]{};
            const DWORD n = GetModuleFileNameW(nullptr, path, _countof(path));
            if (!n)
                return {};
            std::wstring full(path, n);
            const size_t slash = full.find_last_of(L"\\/");
            std::wstring name = slash == std::wstring::npos ? full : full.substr(slash + 1);
            for (auto& c : name)
                c = static_cast<wchar_t>(towlower(static_cast<wint_t>(c)));
            return name;
        }

        bool IsUnderTempPath(const wchar_t* path)
        {
            wchar_t tempDir[MAX_PATH]{};
            const DWORD n = GetTempPathW(_countof(tempDir), tempDir);
            if (!n || n >= _countof(tempDir))
                return false;
            return _wcsnicmp(path, tempDir, n) == 0;
        }

        bool DocMatchesCurrentProcess(const GlassShared::GlassPatchDocument& doc,
                                      const std::wstring& exeLower)
        {
            if (doc.scope == GlassShared::GlassPatchScope::All)
                return true;
            if (doc.process.exe.empty())
                return false;
            std::wstring exe = doc.process.exe;
            for (auto& c : exe)
                c = static_cast<wchar_t>(towlower(static_cast<wint_t>(c)));
            return exe == exeLower;
        }
    } // namespace

    void LoadForCurrentProcess()
    {
        auto snapshot = std::make_shared<Snapshot>();
        const std::wstring exe = CurrentExeLower();
        if (!exe.empty() && GlassShared::GlassPatchIndexLoadForProcess(exe, snapshot->docs, &snapshot->generation))
        {
            DebugLog(L"[GlassCompat][Patch] loaded %u patch docs from host index (generation=%llu)",
                     static_cast<unsigned>(snapshot->docs.size()),
                     static_cast<unsigned long long>(snapshot->generation));
        }
        else
        {
            // Индекс отсутствует/устарел/версия не совпадает: пустой снимок,
            // процесс работает штатно без патчей. Локального разбора нет.
            DebugLog(L"[GlassCompat][Patch] no valid host patch index — empty snapshot");
        }
        GlassLockGuard lock(g_mutex);
        g_permanent = snapshot;
        g_active = snapshot;
    }

    std::shared_ptr<const Snapshot> GetSnapshot() noexcept
    {
        GlassLockGuard lock(g_mutex);
        return g_active;
    }

    bool ApplyTemp(const wchar_t* path)
    {
        if (!path || !*path || !IsUnderTempPath(path))
            return false;
        GlassShared::GlassPatchDocument doc;
        std::wstring error;
        if (!GlassShared::LoadGlassPatchFile(path, doc, &error))
            return false;
        const std::wstring exe = CurrentExeLower();
        if (exe.empty() || !DocMatchesCurrentProcess(doc, exe))
            return false;
        auto snapshot = std::make_shared<Snapshot>();
        snapshot->temp = true;
        snapshot->docs.push_back(std::move(doc));
        GlassLockGuard lock(g_mutex);
        g_active = snapshot;
        return true;
    }

    void ClearTemp()
    {
        GlassLockGuard lock(g_mutex);
        g_active = g_permanent;
    }

    bool ProcessMatches() noexcept
    {
        GlassLockGuard lock(g_mutex);
        return g_active && !g_active->docs.empty();
    }
} // namespace GlassCompat::PatchStore

// Экспорты для WndCompat и GlassCore (GlassCompat.def). Возвращают JSON
// документов UTF-8 байтами: потребители парсят сами, без shared_ptr через
// границу DLL и без чтения файлов. nullptr/0 — запрос размера.
extern "C"
{
    __declspec(dllexport) size_t WINAPI GlassCompat_PatchCount()
    {
        auto snapshot = GlassCompat::PatchStore::GetSnapshot();
        return snapshot ? snapshot->docs.size() : 0;
    }

    __declspec(dllexport) size_t WINAPI GlassCompat_PatchGetJsonUtf8(size_t index, char* buffer, size_t capacityBytes)
    {
        auto snapshot = GlassCompat::PatchStore::GetSnapshot();
        if (!snapshot || index >= snapshot->docs.size())
            return 0;
        const std::string json = GlassShared::SerializeGlassPatchJson(snapshot->docs[index]);
        if (!buffer || capacityBytes == 0)
            return json.size();
        if (capacityBytes < json.size())
            return 0;
        std::memcpy(buffer, json.data(), json.size());
        return json.size();
    }

    __declspec(dllexport) BOOL WINAPI GlassCompat_PatchIsTemp()
    {
        auto snapshot = GlassCompat::PatchStore::GetSnapshot();
        return (snapshot && snapshot->temp) ? TRUE : FALSE;
    }

    __declspec(dllexport) BOOL WINAPI GlassCompat_PatchApplyTemp(const wchar_t* path)
    {
        return GlassCompat::PatchStore::ApplyTemp(path) ? TRUE : FALSE;
    }

    __declspec(dllexport) void WINAPI GlassCompat_PatchClearTemp()
    {
        GlassCompat::PatchStore::ClearTemp();
    }

    __declspec(dllexport) BOOL WINAPI GlassCompat_PatchProcessMatches()
    {
        return GlassCompat::PatchStore::ProcessMatches() ? TRUE : FALSE;
    }

    // Хост: перестроить индекс патчей (этап 6 — студия уведомляет хост при
    // добавлении патча и загрузке с сервера; здесь — сам хост).
    __declspec(dllexport) BOOL WINAPI GlassCompat_PatchRebuildIndex()
    {
        std::wstring error;
        return GlassShared::GlassPatchIndexBuild(GlassShared::GlassPatchEnabledDirectory(), &error) ? TRUE : FALSE;
    }
}
