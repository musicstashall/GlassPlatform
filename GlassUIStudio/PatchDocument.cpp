#include "PatchDocument.h"

#include <GlassPatch.h>
#include <cwchar>
#include <utility>

namespace
{
    [[nodiscard]] bool EqualsI(const std::wstring& a, const std::wstring& b) noexcept
    {
        return a.size() == b.size() && _wcsicmp(a.c_str(), b.c_str()) == 0;
    }

    [[nodiscard]] bool EqualsI(const std::wstring& a, const wchar_t* b) noexcept
    {
        const size_t len = wcslen(b);
        return a.size() == len && _wcsicmp(a.c_str(), b) == 0;
    }

    [[nodiscard]] std::wstring ClassNameOf(HWND hwnd)
    {
        wchar_t buf[256]{};
        if (!hwnd || !GetClassNameW(hwnd, buf, 256))
            return {};
        return buf;
    }

    [[nodiscard]] std::wstring SanitizeIdPart(std::wstring text)
    {
        for (auto& c : text)
        {
            const bool ok = (c >= L'a' && c <= L'z') || (c >= L'A' && c <= L'Z') ||
                            (c >= L'0' && c <= L'9') || c == L'.' || c == L'_' || c == L'-';
            if (!ok)
                c = L'_';
        }
        while (!text.empty() && !((text.front() >= L'a' && text.front() <= L'z') ||
                                  (text.front() >= L'A' && text.front() <= L'Z') ||
                                  (text.front() >= L'0' && text.front() <= L'9')))
        {
            text.erase(text.begin());
        }
        if (text.empty())
            text = L"patch";
        if (text.size() > 48)
            text.resize(48);
        return text;
    }

    [[nodiscard]] std::wstring MakeId(const std::wstring& exeBase)
    {
        std::wstring base = exeBase;
        if (base.size() > 4 && EqualsI(base.substr(base.size() - 4), L".exe"))
            base.resize(base.size() - 4);
        base = SanitizeIdPart(std::move(base));
        wchar_t suffix[16]{};
        swprintf_s(suffix, L".%08X", GetTickCount() & 0xFFFFFFFFu);
        return L"local." + base + suffix;
    }
}

void PatchDocument::Reset(std::wstring exeBaseName)
{
    m_exe = std::move(exeBaseName);
    m_id = MakeId(m_exe);
    m_name = m_exe.empty() ? L"Local patch" : (m_exe + L" — local patch");
    m_description.clear();
    m_scope = GlassShared::GlassPatchScope::Process;
    m_process = {};
    m_process.exe = m_exe;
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
    const std::wstring& parentClass, bool hasStyleMask, UINT styleMask,
    std::vector<GlassShared::GlassPatchHook> hooks, std::wstring origin,
    bool verified)
{
    const std::wstring cls = ClassNameOf(hwnd);
    if (cls.empty())
        return m_entries.size();

    for (size_t i = 0; i < m_entries.size(); ++i)
    {
        Entry& e = m_entries[i];
        if (!EqualsI(e.cls, cls) || !EqualsI(e.parentClass, parentClass))
            continue;
        if (e.hasStyleMask != hasStyleMask)
            continue;
        if (hasStyleMask && e.styleMask != styleMask)
            continue;
        e.role = role;
        e.kind = kind;
        e.hooks = std::move(hooks);
        e.origin = std::move(origin);
        e.verified = verified;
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
    e.hooks = std::move(hooks);
    e.origin = std::move(origin);
    e.verified = verified;
    m_entries.push_back(std::move(e));
    m_dirty = true;
    return m_entries.size() - 1;
}

GlassShared::GlassPatchDocument PatchDocument::ToDocument() const
{
    GlassShared::GlassPatchDocument doc;
    doc.id = m_id;
    doc.name = m_name.empty() ? m_id : m_name;
    doc.description = m_description;
    doc.scope = m_scope;
    if (m_scope == GlassShared::GlassPatchScope::Process)
    {
        doc.process = m_process;
        if (doc.process.exe.empty())
            doc.process.exe = m_exe;
    }
    for (const auto& e : m_entries)
    {
        GlassShared::GlassPatchRule rule;
        rule.match.cls = e.cls;
        rule.match.classMatch = GlassShared::GlassPatchClassMatch::Exact;
        rule.match.parentClass = e.parentClass;
        rule.match.hasStyleMask = e.hasStyleMask;
        rule.match.styleMask = e.styleMask;
        rule.classify.role = e.role;
        rule.classify.kind = e.kind;
        rule.hooks = e.hooks;
        rule.origin = e.origin;
        rule.verified = e.verified;
        doc.rules.push_back(std::move(rule));
    }
    return doc;
}

std::string PatchDocument::ToJson() const
{
    return GlassShared::SerializeGlassPatchJson(ToDocument());
}

bool PatchDocument::Save(const std::wstring& path, std::wstring& error)
{
    // Drafts may be incomplete; Save validates via GlassShared and returns the
    // first schema error without touching the destination file.
    const auto doc = ToDocument();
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

    m_id = doc.id;
    m_name = doc.name;
    m_description = doc.description;
    m_scope = doc.scope;
    m_process = doc.process;
    if (!doc.process.exe.empty())
        m_exe = doc.process.exe;
    m_entries.clear();
    for (const auto& rule : doc.rules)
    {
        Entry e;
        e.cls = rule.match.cls;
        e.role = rule.classify.role;
        e.kind = rule.classify.kind;
        e.parentClass = rule.match.parentClass;
        e.hasStyleMask = rule.match.hasStyleMask;
        e.styleMask = rule.match.styleMask;
        e.hooks = rule.hooks;
        e.origin = rule.origin;
        e.verified = rule.verified;
        m_entries.push_back(std::move(e));
    }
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
    if (e.hooks.empty())
        text += L" (classification only)";
    else
        text += L" hooks=" + std::to_wstring(e.hooks.size());
    return text;
}
