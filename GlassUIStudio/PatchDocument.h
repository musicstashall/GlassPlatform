#pragma once

#include <windows.h>

#include <GlassPatch.h>

#include <optional>
#include <string>
#include <vector>

// ─────────────────────────────────────────────────────────────────────────────
//  PatchDocument — рабочий документ патча в GlassUIStudio.
//  Хранит область действия (процесс/все процессы), classification-правила,
//  фоновые и текстовые хуки с вызывающим модулем, проверку и *.glasspatch.
// ─────────────────────────────────────────────────────────────────────────────
class PatchDocument
{
public:
    struct Entry
    {
        std::wstring cls;
        std::wstring role;
        std::wstring kind;
        std::wstring parentClass;
        bool hasStyleMask = false;
        UINT styleMask = 0;
        std::vector<GlassShared::GlassPatchHook> hooks;
        std::wstring origin = L"manual";
        bool verified = false;
    };

    void Reset(std::wstring exeBaseName);

    [[nodiscard]] const std::wstring& Id() const noexcept { return m_id; }
    [[nodiscard]] const std::wstring& Name() const noexcept { return m_name; }
    void SetName(std::wstring name) { m_name = std::move(name); m_dirty = true; }
    [[nodiscard]] const std::wstring& Exe() const noexcept { return m_exe; }
    [[nodiscard]] bool HasExe() const noexcept { return !m_exe.empty(); }

    [[nodiscard]] bool AllProcesses() const noexcept
    {
        return m_scope == GlassShared::GlassPatchScope::All;
    }
    void SetAllProcesses(bool all)
    {
        const auto next = all ? GlassShared::GlassPatchScope::All
                              : GlassShared::GlassPatchScope::Process;
        if (m_scope != next)
        {
            m_scope = next;
            m_dirty = true;
        }
    }

    [[nodiscard]] const std::vector<Entry>& Entries() const noexcept { return m_entries; }
    [[nodiscard]] bool Empty() const noexcept { return m_entries.empty(); }
    [[nodiscard]] bool Dirty() const noexcept { return m_dirty; }

    [[nodiscard]] std::optional<size_t> FindMatch(HWND hwnd) const;
    [[nodiscard]] bool Matches(HWND hwnd) const { return FindMatch(hwnd).has_value(); }

    [[nodiscard]] size_t UpsertForHwnd(
        HWND hwnd, const std::wstring& role, const std::wstring& kind,
        const std::wstring& parentClass, bool hasStyleMask, UINT styleMask,
        std::vector<GlassShared::GlassPatchHook> hooks, std::wstring origin,
        bool verified);

    [[nodiscard]] GlassShared::GlassPatchDocument ToDocument() const;
    [[nodiscard]] std::string ToJson() const;
    [[nodiscard]] bool Save(const std::wstring& path, std::wstring& error);
    [[nodiscard]] bool LoadFrom(const std::wstring& path, std::wstring& error);

    [[nodiscard]] std::wstring VerdictText(HWND hwnd) const;

private:
    [[nodiscard]] static bool EntryMatches(const Entry& e, HWND hwnd);

    std::wstring m_id;
    std::wstring m_name;
    std::wstring m_description;
    std::wstring m_exe;
    GlassShared::GlassPatchScope m_scope = GlassShared::GlassPatchScope::Process;
    GlassShared::GlassPatchProcess m_process;
    std::vector<Entry> m_entries;
    bool m_dirty = false;
};
