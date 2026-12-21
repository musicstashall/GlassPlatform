#include "PatchDocument.h"

#include <GlassPatch.h>
#include <cwchar>

namespace
{
    [[nodiscard]] bool EqualsI(const std::wstring& a, const std::wstring& b) noexcept
    {
        return a.size() == b.size() && _wcsicmp(a.c_str(), b.c_str()) == 0;
    }

    [[nodiscard]] std::wstring ClassNameOf(HWND hwnd)
    {
        wchar_t buf[256]{};
        if (!hwnd || !GetClassNameW(hwnd, buf, 256))
            return {};
        return buf;
    }
}

void PatchDocument::SetExe(std::wstring exeBaseName)
{
    m_exe = std::move(exeBaseName);
}

void PatchDocument::Reset(std::wstring exeBaseName)
{
    m_exe = std::move(exeBaseName);
    m_entries.clear();
    m_dirty = false;
}

bool PatchDocument::EntryMatches(const Entry& e, HWND hwnd)
{
    const std::wstring cls = ClassNameOf(hwnd);
    if (cls.empty() || !EqualsI(e.cls, cls))
        return false;

    if (!e.parentClass.empty())
    {
        const std::wstring parent = ClassNameOf(GetParent(hwnd));
        if (!EqualsI(e.parentClass, parent))
            return false;
    }
    if (e.hasStyleMask)
    {
        const auto style = static_cast<UINT>(GetWindowLongPtrW(hwnd, GWL_STYLE));
        if ((style & e.styleMask) != e.styleMask)
            return false;
    }
    return true;
}

std::optional<size_t> PatchDocument::FindMatch(HWND hwnd) const
{
    for (size_t i = 0; i < m_entries.size(); ++i)
    {
        if (EntryMatches(m_entries[i], hwnd))
            return i;
    }
    return std::nullopt;
}

size_t PatchDocument::UpsertForHwnd(
    HWND hwnd, const std::wstring& role, const std::wstring& kind,
    const std::wstring& parentClass, bool hasStyleMask, UINT styleMask)
{
    const std::wstring cls = ClassNameOf(hwnd);
    if (cls.empty())
        return m_entries.size();

    // Заменить существующую запись с тем же классом и теми же условиями.
    for (size_t i = 0; i < m_entries.size(); ++i)
    {
        Entry& e = m_entries[i];
        if (!EqualsI(e.cls, cls))
            continue;
        if (!EqualsI(e.parentClass, parentClass))
            continue;
        if (e.hasStyleMask != hasStyleMask)
            continue;
        if (hasStyleMask && e.styleMask != styleMask)
            continue;
        e.role = role;
        e.kind = kind;
        m_dirty = true;
        return i;
    }

    Entry e;
    e.cls = cls;
    e.role = role;
    e.kind = kind;
    e.parentClass = parentClass;
    e.hasStyleMask = hasStyleMask;
    e.styleMask = styleMask;
    m_entries.push_back(std::move(e));
    m_dirty = true;
    return m_entries.size() - 1;
}

std::string PatchDocument::ToJson() const
{
    GlassShared::GlassPatchDocument doc;
    doc.exe = m_exe;
    doc.enabled = true;
    for (const auto& e : m_entries)
    {
        GlassShared::GlassPatchClassification c;
        c.cls = e.cls;
        c.role = e.role;
        c.kind = e.kind;
        c.match.parentClass = e.parentClass;
        c.match.hasStyleMask = e.hasStyleMask;
        c.match.styleMask = e.styleMask;
        doc.classification.push_back(std::move(c));
    }
    return GlassShared::SerializeGlassPatchJson(doc);
}

bool PatchDocument::Save(const std::wstring& path, std::wstring& error)
{
    GlassShared::GlassPatchDocument doc;
    doc.exe = m_exe;
    doc.enabled = true;
    for (const auto& e : m_entries)
    {
        GlassShared::GlassPatchClassification c;
        c.cls = e.cls;
        c.role = e.role;
        c.kind = e.kind;
        c.match.parentClass = e.parentClass;
        c.match.hasStyleMask = e.hasStyleMask;
        c.match.styleMask = e.styleMask;
        doc.classification.push_back(std::move(c));
    }
    if (!GlassShared::SaveGlassPatchFile(path.c_str(), doc, &error))
        return false;
    m_dirty = false;
    return true;
}

bool PatchDocument::LoadFrom(const std::wstring& path, std::wstring& error)
{
    GlassShared::GlassPatchDocument doc;
    if (!GlassShared::LoadGlassPatchFile(path.c_str(), doc, &error))
        return false;
    m_entries.clear();
    for (const auto& c : doc.classification)
    {
        Entry e;
        e.cls = c.cls;
        e.role = c.role;
        e.kind = c.kind;
        e.parentClass = c.match.parentClass;
        e.hasStyleMask = c.match.hasStyleMask;
        e.styleMask = c.match.styleMask;
        m_entries.push_back(std::move(e));
    }
    if (!doc.exe.empty())
        m_exe = doc.exe;
    m_dirty = false;
    return true;
}

std::wstring PatchDocument::VerdictText(HWND hwnd) const
{
    const auto idx = FindMatch(hwnd);
    if (!idx)
        return L"Unclassified — not in patch (amber)";
    const Entry& e = m_entries[*idx];
    std::wstring text = L"Patched: #" + std::to_wstring(*idx + 1);
    if (!e.role.empty())
        text += L" role=" + e.role;
    if (!e.kind.empty())
        text += L" kind=" + e.kind;
    return text;
}
