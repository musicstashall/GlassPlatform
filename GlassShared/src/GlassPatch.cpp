#include "SharedPch.h"

#include <GlassPatch.h>

#include <algorithm>
#include <cerrno>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwctype>
#include <fstream>
#include <initializer_list>
#include <iterator>
#include <set>
#include <string>
#include <utility>

// ─────────────────────────────────────────────────────────────────────────────
//  GlassPatch — строгий разбор, проверка и сериализация *.glasspatch.
//  JSON-парсер минимальный, без исключений; строки UTF-8 → UTF-16.
// ─────────────────────────────────────────────────────────────────────────────
namespace GlassShared
{
    namespace
    {
        constexpr size_t kMaxFileBytes = 256 * 1024;
        constexpr size_t kMaxRules = 128;
        constexpr size_t kMaxHooksPerRule = 32;
        constexpr size_t kMaxHooksPerGroup = 16;
        constexpr int kMaxCallerDepth = 32;

        [[nodiscard]] bool EqualsI(std::wstring_view a, const wchar_t* b) noexcept
        {
            const size_t len = wcslen(b);
            return a.size() == len && _wcsnicmp(a.data(), b, len) == 0;
        }

        [[nodiscard]] bool EqualsI(std::wstring_view a, std::wstring_view b) noexcept
        {
            return a.size() == b.size() &&
                   (a.empty() || _wcsnicmp(a.data(), b.data(), a.size()) == 0);
        }

        void SetError(std::wstring* error, const wchar_t* msg)
        {
            if (error)
                *error = msg ? msg : L"invalid patch";
        }

        void SetError(std::wstring* error, const std::wstring& msg)
        {
            if (error)
                *error = msg;
        }

        [[nodiscard]] bool ValidateId(std::wstring_view id)
        {
            if (id.empty() || id.size() > 80)
                return false;
            auto isAlnum = [](wchar_t c) noexcept
            {
                return (c >= L'a' && c <= L'z') || (c >= L'A' && c <= L'Z') ||
                       (c >= L'0' && c <= L'9');
            };
            if (!isAlnum(id.front()))
                return false;
            for (const wchar_t c : id)
            {
                if (!isAlnum(c) && c != L'.' && c != L'_' && c != L'-')
                    return false;
            }
            return true;
        }

        [[nodiscard]] bool IsHexString(std::wstring_view s)
        {
            for (const wchar_t c : s)
            {
                if (!((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f') ||
                      (c >= L'A' && c <= L'F')))
                    return false;
            }
            return true;
        }

        [[nodiscard]] bool ValidateVersion(std::wstring_view s)
        {
            if (s.empty())
                return false;
            int parts = 0;
            size_t pos = 0;
            while (pos <= s.size())
            {
                const size_t dot = s.find(L'.', pos);
                const std::wstring_view part =
                    dot == std::wstring_view::npos ? s.substr(pos) : s.substr(pos, dot - pos);
                if (part.empty() || part.size() > 5 || ++parts > 4)
                    return false;
                unsigned value = 0;
                for (const wchar_t c : part)
                {
                    if (c < L'0' || c > L'9')
                        return false;
                    value = value * 10 + static_cast<unsigned>(c - L'0');
                    if (value > 65535)
                        return false;
                }
                if (dot == std::wstring_view::npos)
                    break;
                pos = dot + 1;
            }
            return parts >= 1;
        }

        [[nodiscard]] bool ValidateModuleName(std::wstring_view name)
        {
            if (name.empty() || name.size() > 128)
                return false;
            if (name.front() == L' ' || name.back() == L' ')
                return false;
            if (name == L"." || name == L"..")
                return false;
            for (const wchar_t c : name)
            {
                if (c < 0x20 || c == L'\\' || c == L'/' || c == L':' || c == L'*' ||
                    c == L'?' || c == L'"' || c == L'<' || c == L'>' || c == L'|')
                    return false;
            }
            return true;
        }

        [[nodiscard]] bool ValidateClassText(std::wstring_view s)
        {
            return !s.empty() && s.size() <= 256 &&
                   std::none_of(s.begin(), s.end(), [](wchar_t c) { return c < 0x20; });
        }

        [[nodiscard]] bool IsPresetKind(std::wstring_view kind)
        {
            static const wchar_t* kPresetKinds[] = {
                L"Button", L"Static", L"Edit", L"RichEdit20W", L"RichEdit50W",
                L"ListBox", L"ComboBox", L"ComboBoxEx32", L"ListView", L"TreeView",
                L"TabControl", L"ProgressBar", L"StatusBar", L"TrackBar", L"UpDown",
                L"Header", L"Animate", L"ScrollBar", L"DateTimePicker", L"MonthCal",
                L"ReBar", L"ToolBar", L"ComboLBox", L"WinForms_Button",
                L"WinForms_Static", L"WinForms_Edit", L"WinForms_ListBox",
                L"WinForms_ListView", L"WinForms_TabControl",
                L"WinForms_DateTimePicker", L"WinForms_ComboBox", L"Atl_Edit",
                L"Atl_ListBox",
            };
            for (const auto* name : kPresetKinds)
            {
                if (EqualsI(kind, name))
                    return true;
            }
            return false;
        }

        [[nodiscard]] bool HasDuplicateHookSelector(
            const std::vector<GlassPatchHook>& hooks, const GlassPatchHook& candidate,
            const GlassPatchHook* skip = nullptr)
        {
            for (const auto& h : hooks)
            {
                if (&h == skip)
                    continue;
                if (EqualsI(h.api, candidate.api.c_str()) &&
                    EqualsI(h.caller.module, candidate.caller.module) &&
                    h.caller.match == candidate.caller.match)
                    return true;
            }
            return false;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Каталоги имён и хуков
    // ═════════════════════════════════════════════════════════════════════════

    const std::vector<std::wstring>& GlassPatchKindNames()
    {
        // Паритет WindowClassifier::ControlKind (WndCompat/Tracker/WindowClassifier.h).
        static const std::vector<std::wstring> kNames = {
            L"Unknown",
            L"Button", L"Static", L"Edit", L"RichEdit20W", L"RichEdit50W",
            L"ListBox", L"ComboBox", L"ComboBoxEx32", L"ListView", L"TreeView",
            L"TabControl", L"ProgressBar", L"StatusBar", L"TrackBar", L"UpDown",
            L"Header", L"Animate", L"ScrollBar", L"DateTimePicker", L"MonthCal",
            L"ReBar", L"CoolBar", L"ToolBar", L"DirectUI", L"NetUI",
            L"NetUiToolWindow", L"AMCCustomTab", L"DelphiContainer", L"GenericContainer",
            L"WinForms_Button", L"WinForms_Static", L"WinForms_Edit",
            L"WinForms_RichEdit20W", L"WinForms_RichEdit50W", L"WinForms_ListBox",
            L"WinForms_ListView", L"WinForms_TabControl", L"WinForms_DateTimePicker",
            L"WinForms_ComboBox", L"WinForms_Window",
            L"Atl_Edit", L"Atl_ToolBar", L"Atl_ListBox", L"Wtl_SearchBand",
            L"WinUiDesktopBridge", L"WinUiContentBridge", L"WinUiPopupBridge",
            L"ListviewPopup", L"ViewControl", L"ComboLBox",
            L"InternetExplorer_Server",
            L"ShellTray", L"ShellNotificationCore", L"ShellStartMenuCore",
            L"NativeTopLevelRoot", L"FileExplorerShellRoot", L"FileExplorerIslandContainer",
        };
        return kNames;
    }

    const std::vector<std::wstring>& GlassPatchRoleNames()
    {
        static const std::vector<std::wstring> kNames = {
            L"Root", L"Popup", L"Control", L"Tray", L"Special", L"Ignored",
        };
        return kNames;
    }

    bool IsValidGlassPatchKind(std::wstring_view name)
    {
        for (const auto& n : GlassPatchKindNames())
        {
            if (EqualsI(name, n))
                return true;
        }
        return false;
    }

    bool IsValidGlassPatchRole(std::wstring_view name)
    {
        for (const auto& n : GlassPatchRoleNames())
        {
            if (EqualsI(name, n))
                return true;
        }
        return false;
    }

    const std::vector<GlassPatchHookSpec>& GlassPatchHookCatalog()
    {
        // Только реально поддерживаемые платформой хуки. Расширение каталога —
        // изменение GlassCore/студии, а не произвольная строка в JSON.
        static const std::vector<GlassPatchHookSpec> kCatalog = {
            { L"uxtheme!DrawThemeBackground", GlassPatchHookRole::Background, true, true },
            { L"uxtheme!DrawThemeBackgroundEx", GlassPatchHookRole::Background, true, true },
            { L"uxtheme!DrawThemeParentBackground", GlassPatchHookRole::Background, true, false },
            { L"user32!FillRect", GlassPatchHookRole::Background, true, true },
            { L"gdi32!PatBlt", GlassPatchHookRole::Background, true, false },
            { L"gdi32!GradientFill", GlassPatchHookRole::Background, false, true },
            { L"user32!DrawTextW", GlassPatchHookRole::Text, false, false },
            { L"user32!DrawTextExW", GlassPatchHookRole::Text, false, false },
            { L"gdi32!TextOutW", GlassPatchHookRole::Text, false, false },
            { L"gdi32!ExtTextOutW", GlassPatchHookRole::Text, false, false },
            { L"uxtheme!DrawThemeText", GlassPatchHookRole::Text, false, false },
            { L"uxtheme!DrawThemeTextEx", GlassPatchHookRole::Text, false, false },
        };
        return kCatalog;
    }

    const GlassPatchHookSpec* FindGlassPatchHook(std::wstring_view api) noexcept
    {
        for (const auto& spec : GlassPatchHookCatalog())
        {
            if (EqualsI(api, spec.api))
                return &spec;
        }
        return nullptr;
    }

    bool IsValidGlassPatchBackgroundMode(std::wstring_view name)
    {
        return EqualsI(name, L"opaqueBlack") || EqualsI(name, L"alphaBrush");
    }

    bool IsValidGlassPatchCallerMatch(std::wstring_view name)
    {
        return EqualsI(name, L"direct") || EqualsI(name, L"stack");
    }

    const wchar_t* GlassPatchBackgroundModeName(GlassPatchBackgroundMode mode) noexcept
    {
        return mode == GlassPatchBackgroundMode::AlphaBrush ? L"alphaBrush" : L"opaqueBlack";
    }

    const wchar_t* GlassPatchCallerMatchName(GlassPatchCallerMatch match) noexcept
    {
        return match == GlassPatchCallerMatch::Stack ? L"stack" : L"direct";
    }

    const wchar_t* GlassPatchScopeName(GlassPatchScope scope) noexcept
    {
        return scope == GlassPatchScope::All ? L"all" : L"process";
    }

    const wchar_t* GlassPatchClassMatchName(GlassPatchClassMatch match) noexcept
    {
        return match == GlassPatchClassMatch::Prefix ? L"prefix" : L"exact";
    }

    bool ParseGlassPatchStyleMask(std::wstring_view text, UINT& outMask)
    {
        if (text.empty())
            return false;

        static const struct { const wchar_t* name; UINT mask; } kWsNames[] = {
            { L"WS_CHILD", WS_CHILD }, { L"WS_CHILDWINDOW", WS_CHILDWINDOW },
            { L"WS_VISIBLE", WS_VISIBLE }, { L"WS_POPUP", WS_POPUP },
            { L"WS_DISABLED", WS_DISABLED }, { L"WS_TABSTOP", WS_TABSTOP },
            { L"WS_BORDER", WS_BORDER }, { L"WS_DLGFRAME", WS_DLGFRAME },
            { L"WS_THICKFRAME", WS_THICKFRAME }, { L"WS_CAPTION", WS_CAPTION },
            { L"WS_SYSMENU", WS_SYSMENU }, { L"WS_VSCROLL", WS_VSCROLL },
            { L"WS_HSCROLL", WS_HSCROLL }, { L"WS_MINIMIZE", WS_MINIMIZE },
            { L"WS_MAXIMIZE", WS_MAXIMIZE }, { L"WS_CLIPSIBLINGS", WS_CLIPSIBLINGS },
            { L"WS_CLIPCHILDREN", WS_CLIPCHILDREN }, { L"WS_GROUP", WS_GROUP },
        };
        for (const auto& e : kWsNames)
        {
            if (EqualsI(text, e.name))
            {
                outMask = e.mask;
                return true;
            }
        }

        const std::wstring tmp(text);
        wchar_t* end = nullptr;
        errno = 0;
        const unsigned long long value = wcstoull(tmp.c_str(), &end, 0);
        if (errno != 0 || !end || *end != L'\0' || end == tmp.c_str() || value > 0xFFFFFFFFull)
            return false;
        outMask = static_cast<UINT>(value);
        return true;
    }

    std::vector<GlassPatchHook> DefaultGlassPatchHooks(
        std::wstring_view kind, const std::wstring& callerModule)
    {
        if (!ValidateModuleName(callerModule) || !IsPresetKind(kind))
            return {};

        GlassPatchCaller caller;
        caller.module = callerModule;
        caller.match = GlassPatchCallerMatch::Direct;

        std::vector<GlassPatchHook> hooks;
        hooks.push_back({ L"uxtheme!DrawThemeBackground",
                          GlassPatchHookRole::Background,
                          GlassPatchBackgroundMode::OpaqueBlack,
                          caller });
        for (const wchar_t* textApi : { L"uxtheme!DrawThemeTextEx", L"uxtheme!DrawThemeText",
                                        L"user32!DrawTextExW", L"user32!DrawTextW" })
        {
            hooks.push_back({ textApi, GlassPatchHookRole::Text,
                              GlassPatchBackgroundMode::OpaqueBlack, caller });
        }
        return hooks;
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Каталоги на диске
    // ═════════════════════════════════════════════════════════════════════════

    namespace
    {
        void EnsureDirectory(const std::wstring& path) noexcept
        {
            if (!path.empty())
                CreateDirectoryW(path.c_str(), nullptr);
        }

        [[nodiscard]] std::wstring LocalAppData()
        {
            wchar_t base[MAX_PATH]{};
            const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", base, MAX_PATH);
            if (len == 0 || len >= MAX_PATH)
                return {};
            return std::wstring(base);
        }
    }

    std::wstring GlassPatchEnabledDirectory()
    {
        std::wstring base = LocalAppData();
        if (base.empty())
            return {};
        std::wstring root = base + L"\\GlassPlatform";
        EnsureDirectory(root);
        std::wstring patches = root + L"\\Patches";
        EnsureDirectory(patches);
        std::wstring enabled = patches + L"\\Enabled";
        EnsureDirectory(enabled);
        return enabled;
    }

    std::wstring GlassPatchLocalDirectory()
    {
        std::wstring base = LocalAppData();
        if (base.empty())
            return {};
        std::wstring root = base + L"\\GlassPlatform";
        EnsureDirectory(root);
        std::wstring patches = root + L"\\Patches";
        EnsureDirectory(patches);
        std::wstring local = patches + L"\\Local";
        EnsureDirectory(local);
        return local;
    }

    std::wstring GlassPatchCacheDirectory()
    {
        std::wstring base = LocalAppData();
        if (base.empty())
            return {};
        std::wstring root = base + L"\\GlassPlatform";
        EnsureDirectory(root);
        std::wstring cache = root + L"\\Cache";
        EnsureDirectory(cache);
        std::wstring resources = cache + L"\\Resources";
        EnsureDirectory(resources);
        std::wstring patches = resources + L"\\Patches";
        EnsureDirectory(patches);
        return patches;
    }

    std::wstring GlassPatchDirectory()
    {
        return GlassPatchEnabledDirectory();
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  UTF-8 ↔ UTF-16
    // ═════════════════════════════════════════════════════════════════════════

    static std::wstring Utf8ToWide(std::string_view s)
    {
        if (s.empty())
            return {};
        const int needed = MultiByteToWideChar(
            CP_UTF8, MB_ERR_INVALID_CHARS, s.data(), static_cast<int>(s.size()), nullptr, 0);
        if (needed <= 0)
            return {};
        std::wstring out(static_cast<size_t>(needed), L'\0');
        MultiByteToWideChar(
            CP_UTF8, MB_ERR_INVALID_CHARS, s.data(), static_cast<int>(s.size()),
            out.data(), needed);
        return out;
    }

    static std::string WideToUtf8(const std::wstring& s)
    {
        if (s.empty())
            return {};
        const int needed = WideCharToMultiByte(
            CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0, nullptr, nullptr);
        if (needed <= 0)
            return {};
        std::string out(static_cast<size_t>(needed), '\0');
        WideCharToMultiByte(
            CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), needed, nullptr, nullptr);
        return out;
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Минимальный JSON DOM + парсер
    // ═════════════════════════════════════════════════════════════════════════

    namespace
    {
        struct JValue
        {
            enum class T { Null, Bool, Number, String, Array, Object } t = T::Null;
            bool b = false;
            double num = 0.0;
            std::wstring str;
            std::vector<JValue> arr;
            std::vector<std::pair<std::wstring, JValue>> obj;

            [[nodiscard]] const JValue* Find(const wchar_t* key) const noexcept
            {
                if (t != T::Object)
                    return nullptr;
                for (const auto& [k, v] : obj)
                {
                    if (_wcsicmp(k.c_str(), key) == 0)
                        return &v;
                }
                return nullptr;
            }
        };

        class JParser
        {
        public:
            explicit JParser(std::string_view text) noexcept : m_s(text) {}

            bool Parse(JValue& out)
            {
                SkipWs();
                if (!ParseValue(out, 0))
                    return false;
                SkipWs();
                if (m_p != m_s.size())
                {
                    Fail(L"trailing characters after JSON document");
                    return false;
                }
                return true;
            }

            [[nodiscard]] const std::wstring& Error() const noexcept { return m_error; }

        private:
            static constexpr int kMaxDepth = 32;

            std::string_view m_s;
            size_t m_p = 0;
            std::wstring m_error;

            void Fail(const wchar_t* msg)
            {
                if (m_error.empty())
                    m_error = msg;
            }

            void SkipWs() noexcept
            {
                while (m_p < m_s.size())
                {
                    const char c = m_s[m_p];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r')
                        ++m_p;
                    else
                        break;
                }
            }

            bool Peek(char c) const noexcept
            {
                return m_p < m_s.size() && m_s[m_p] == c;
            }

            bool Consume(char c) noexcept
            {
                if (Peek(c))
                {
                    ++m_p;
                    return true;
                }
                return false;
            }

            bool Expect(char c)
            {
                if (!Consume(c))
                {
                    Fail(L"unexpected character");
                    return false;
                }
                return true;
            }

            bool ParseValue(JValue& out, int depth)
            {
                if (depth > kMaxDepth)
                {
                    Fail(L"nesting too deep");
                    return false;
                }
                SkipWs();
                if (m_p >= m_s.size())
                {
                    Fail(L"unexpected end of input");
                    return false;
                }
                const char c = m_s[m_p];
                if (c == '{')
                    return ParseObject(out, depth);
                if (c == '[')
                    return ParseArray(out, depth);
                if (c == '"')
                {
                    out.t = JValue::T::String;
                    return ParseString(out.str);
                }
                if (c == 't')
                    return ParseLiteral("true", out, true);
                if (c == 'f')
                    return ParseLiteral("false", out, false);
                if (c == 'n')
                {
                    JValue dummy;
                    return ParseLiteral("null", dummy, false);
                }
                if (c == '-' || (c >= '0' && c <= '9'))
                    return ParseNumber(out);
                Fail(L"unexpected token");
                return false;
            }

            bool ParseLiteral(const char* lit, JValue& out, bool value)
            {
                const size_t n = strlen(lit);
                if (m_s.compare(m_p, n, lit) != 0)
                {
                    Fail(L"invalid literal");
                    return false;
                }
                m_p += n;
                out.t = JValue::T::Bool;
                out.b = value;
                return true;
            }

            bool ParseNumber(JValue& out)
            {
                const size_t start = m_p;
                if (m_p < m_s.size() && m_s[m_p] == '-')
                    ++m_p;
                const size_t digitsStart = m_p;
                while (m_p < m_s.size() && m_s[m_p] >= '0' && m_s[m_p] <= '9')
                    ++m_p;
                if (m_p == digitsStart)
                {
                    Fail(L"invalid number");
                    return false;
                }
                if (m_p < m_s.size() && m_s[m_p] == '.')
                {
                    ++m_p;
                    const size_t fracStart = m_p;
                    while (m_p < m_s.size() && m_s[m_p] >= '0' && m_s[m_p] <= '9')
                        ++m_p;
                    if (m_p == fracStart)
                    {
                        Fail(L"invalid number");
                        return false;
                    }
                }
                if (m_p < m_s.size() && (m_s[m_p] == 'e' || m_s[m_p] == 'E'))
                {
                    ++m_p;
                    if (m_p < m_s.size() && (m_s[m_p] == '+' || m_s[m_p] == '-'))
                        ++m_p;
                    const size_t expStart = m_p;
                    while (m_p < m_s.size() && m_s[m_p] >= '0' && m_s[m_p] <= '9')
                        ++m_p;
                    if (m_p == expStart)
                    {
                        Fail(L"invalid number");
                        return false;
                    }
                }
                const std::string num(m_s.substr(start, m_p - start));
                out.t = JValue::T::Number;
                out.num = strtod(num.c_str(), nullptr);
                return true;
            }

            static void AppendCodePoint(std::wstring& out, unsigned cp)
            {
                if (cp <= 0xFFFF)
                {
                    out.push_back(static_cast<wchar_t>(cp));
                }
                else
                {
                    cp -= 0x10000;
                    out.push_back(static_cast<wchar_t>(0xD800 + (cp >> 10)));
                    out.push_back(static_cast<wchar_t>(0xDC00 + (cp & 0x3FF)));
                }
            }

            bool ParseHex4(unsigned& out)
            {
                if (m_p + 4 > m_s.size())
                {
                    Fail(L"truncated \\u escape");
                    return false;
                }
                out = 0;
                for (int i = 0; i < 4; ++i)
                {
                    const char c = m_s[m_p + i];
                    unsigned digit = 0;
                    if (c >= '0' && c <= '9') digit = static_cast<unsigned>(c - '0');
                    else if (c >= 'a' && c <= 'f') digit = static_cast<unsigned>(c - 'a' + 10);
                    else if (c >= 'A' && c <= 'F') digit = static_cast<unsigned>(c - 'A' + 10);
                    else
                    {
                        Fail(L"invalid \\u escape");
                        return false;
                    }
                    out = (out << 4) | digit;
                }
                m_p += 4;
                return true;
            }

            bool ParseString(std::wstring& out)
            {
                if (!Expect('"'))
                    return false;
                out.clear();
                while (m_p < m_s.size())
                {
                    const char c = m_s[m_p];
                    if (c == '"')
                    {
                        ++m_p;
                        return true;
                    }
                    if (c == '\\')
                    {
                        ++m_p;
                        if (m_p >= m_s.size())
                        {
                            Fail(L"truncated escape");
                            return false;
                        }
                        const char e = m_s[m_p++];
                        switch (e)
                        {
                        case '"': out.push_back(L'"'); break;
                        case '\\': out.push_back(L'\\'); break;
                        case '/': out.push_back(L'/'); break;
                        case 'b': out.push_back(L'\b'); break;
                        case 'f': out.push_back(L'\f'); break;
                        case 'n': out.push_back(L'\n'); break;
                        case 'r': out.push_back(L'\r'); break;
                        case 't': out.push_back(L'\t'); break;
                        case 'u':
                        {
                            unsigned cp = 0;
                            if (!ParseHex4(cp))
                                return false;
                            if (cp >= 0xD800 && cp <= 0xDBFF && m_p + 1 < m_s.size() &&
                                m_s[m_p] == '\\' && m_s[m_p + 1] == 'u')
                            {
                                m_p += 2;
                                unsigned low = 0;
                                if (!ParseHex4(low))
                                    return false;
                                if (low >= 0xDC00 && low <= 0xDFFF)
                                    cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00);
                                else
                                    cp = 0xFFFD;
                            }
                            else if (cp >= 0xD800 && cp <= 0xDFFF)
                            {
                                cp = 0xFFFD;
                            }
                            AppendCodePoint(out, cp);
                            break;
                        }
                        default:
                            Fail(L"invalid escape");
                            return false;
                        }
                        continue;
                    }
                    if (static_cast<unsigned char>(c) < 0x20)
                    {
                        Fail(L"unescaped control character in string");
                        return false;
                    }
                    if (static_cast<unsigned char>(c) >= 0x80)
                    {
                        size_t start = m_p;
                        while (m_p < m_s.size() && static_cast<unsigned char>(m_s[m_p]) >= 0x80)
                            ++m_p;
                        const std::wstring piece = Utf8ToWide(m_s.substr(start, m_p - start));
                        if (piece.empty())
                        {
                            Fail(L"invalid UTF-8 in string");
                            return false;
                        }
                        out += piece;
                        continue;
                    }
                    out.push_back(static_cast<wchar_t>(static_cast<unsigned char>(c)));
                    ++m_p;
                }
                Fail(L"unterminated string");
                return false;
            }

            bool ParseObject(JValue& out, int depth)
            {
                Expect('{');
                out.t = JValue::T::Object;
                SkipWs();
                if (Consume('}'))
                    return true;
                for (;;)
                {
                    SkipWs();
                    std::wstring key;
                    if (!ParseString(key))
                        return false;
                    for (const auto& [existing, ignored] : out.obj)
                    {
                        (void)ignored;
                        if (_wcsicmp(existing.c_str(), key.c_str()) == 0)
                        {
                            Fail(L"duplicate object key");
                            return false;
                        }
                    }
                    SkipWs();
                    if (!Expect(':'))
                        return false;
                    JValue value;
                    if (!ParseValue(value, depth + 1))
                        return false;
                    out.obj.emplace_back(std::move(key), std::move(value));
                    SkipWs();
                    if (Consume(','))
                        continue;
                    if (Consume('}'))
                        return true;
                    Fail(L"expected ',' or '}'");
                    return false;
                }
            }

            bool ParseArray(JValue& out, int depth)
            {
                Expect('[');
                out.t = JValue::T::Array;
                SkipWs();
                if (Consume(']'))
                    return true;
                for (;;)
                {
                    JValue item;
                    if (!ParseValue(item, depth + 1))
                        return false;
                    out.arr.push_back(std::move(item));
                    SkipWs();
                    if (Consume(','))
                        continue;
                    if (Consume(']'))
                        return true;
                    Fail(L"expected ',' or ']'");
                    return false;
                }
            }
        };

        // ── Строгие помощники извлечения ──────────────────────────────────────
        bool CheckAllowedKeys(
            const JValue& obj, const wchar_t* where,
            std::initializer_list<const wchar_t*> allowed, std::wstring* error)
        {
            if (obj.t != JValue::T::Object)
            {
                SetError(error, std::wstring(where) + L" must be an object");
                return false;
            }
            for (const auto& [key, value] : obj.obj)
            {
                (void)value;
                bool ok = false;
                for (const auto* a : allowed)
                {
                    if (_wcsicmp(key.c_str(), a) == 0)
                    {
                        ok = true;
                        break;
                    }
                }
                if (!ok)
                {
                    SetError(error, std::wstring(L"unknown field ") + where + L"." + key);
                    return false;
                }
            }
            return true;
        }

        bool ReadString(
            const JValue& obj, const wchar_t* key, bool required, std::wstring& out,
            const wchar_t* where, std::wstring* error)
        {
            const JValue* v = obj.Find(key);
            if (!v)
            {
                if (required)
                {
                    SetError(error, std::wstring(where) + L"." + key + L" is required");
                    return false;
                }
                return true;
            }
            if (v->t == JValue::T::Null && !required)
                return true;
            if (v->t != JValue::T::String)
            {
                SetError(error, std::wstring(where) + L"." + key + L" must be a string");
                return false;
            }
            out = v->str;
            return true;
        }

        bool ReadBool(
            const JValue& obj, const wchar_t* key, bool& out, const wchar_t* where,
            std::wstring* error)
        {
            const JValue* v = obj.Find(key);
            if (!v)
                return true;
            if (v->t != JValue::T::Bool)
            {
                SetError(error, std::wstring(where) + L"." + key + L" must be a boolean");
                return false;
            }
            out = v->b;
            return true;
        }

        bool ParseCaller(const JValue& obj, GlassPatchCaller& out, std::wstring* error)
        {
            if (!CheckAllowedKeys(obj, L"caller", { L"module", L"match", L"maxDepth" }, error))
                return false;
            if (!ReadString(obj, L"module", true, out.module, L"caller", error))
                return false;
            std::wstring match = L"direct";
            if (!ReadString(obj, L"match", false, match, L"caller", error))
                return false;
            if (!IsValidGlassPatchCallerMatch(match))
            {
                SetError(error, L"caller.match must be 'direct' or 'stack'");
                return false;
            }
            out.match = EqualsI(match, L"stack") ? GlassPatchCallerMatch::Stack
                                                  : GlassPatchCallerMatch::Direct;
            out.maxDepth = 8;
            if (const JValue* depth = obj.Find(L"maxDepth"))
            {
                if (depth->t != JValue::T::Number ||
                    depth->num != std::floor(depth->num) ||
                    depth->num < 1.0 || depth->num > kMaxCallerDepth)
                {
                    SetError(error, L"caller.maxDepth must be an integer 1..32");
                    return false;
                }
                out.maxDepth = static_cast<int>(depth->num);
            }
            if (out.match == GlassPatchCallerMatch::Direct)
                out.maxDepth = 8;
            return true;
        }

        bool ParseHook(
            const JValue& obj, GlassPatchHookRole role, GlassPatchHook& out,
            std::wstring* error)
        {
            if (role == GlassPatchHookRole::Background)
            {
                if (!CheckAllowedKeys(obj, L"hook", { L"api", L"mode", L"caller" }, error))
                    return false;
            }
            else
            {
                if (!CheckAllowedKeys(obj, L"hook", { L"api", L"caller" }, error))
                    return false;
            }

            out.role = role;
            if (!ReadString(obj, L"api", true, out.api, L"hook", error))
                return false;
            const GlassPatchHookSpec* spec = FindGlassPatchHook(out.api);
            if (!spec)
            {
                SetError(error, L"unknown hook api: " + out.api);
                return false;
            }
            if (spec->role != role)
            {
                SetError(error, L"hook api has a different role in the catalog: " + out.api);
                return false;
            }

            if (role == GlassPatchHookRole::Background)
            {
                std::wstring mode;
                if (!ReadString(obj, L"mode", true, mode, L"hook", error))
                    return false;
                if (!IsValidGlassPatchBackgroundMode(mode))
                {
                    SetError(error, L"hook.mode must be 'opaqueBlack' or 'alphaBrush'");
                    return false;
                }
                if (EqualsI(mode, L"alphaBrush"))
                {
                    if (!spec->supportsAlphaBrush)
                    {
                        SetError(error, L"hook api does not support alphaBrush: " + out.api);
                        return false;
                    }
                    out.mode = GlassPatchBackgroundMode::AlphaBrush;
                }
                else
                {
                    if (!spec->supportsOpaqueBlack)
                    {
                        SetError(error, L"hook api does not support opaqueBlack: " + out.api);
                        return false;
                    }
                    out.mode = GlassPatchBackgroundMode::OpaqueBlack;
                }
            }

            const JValue* caller = obj.Find(L"caller");
            if (!caller)
            {
                SetError(error, L"hook.caller is required");
                return false;
            }
            return ParseCaller(*caller, out.caller, error);
        }

        bool ParseHooks(const JValue& obj, GlassPatchRule& rule, std::wstring* error)
        {
            if (!CheckAllowedKeys(obj, L"hooks", { L"background", L"text" }, error))
                return false;

            size_t total = 0;
            auto parseGroup = [&](const wchar_t* key, GlassPatchHookRole role) -> bool
            {
                const JValue* group = obj.Find(key);
                if (!group)
                    return true;
                if (group->t != JValue::T::Array)
                {
                    SetError(error, std::wstring(L"hooks.") + key + L" must be an array");
                    return false;
                }
                if (group->arr.size() > kMaxHooksPerGroup)
                {
                    SetError(error, std::wstring(L"hooks.") + key + L" has too many entries");
                    return false;
                }
                for (const auto& item : group->arr)
                {
                    GlassPatchHook hook;
                    if (!ParseHook(item, role, hook, error))
                        return false;
                    if (HasDuplicateHookSelector(rule.hooks, hook))
                    {
                        SetError(error, L"duplicate hook api/caller selector: " + hook.api);
                        return false;
                    }
                    rule.hooks.push_back(std::move(hook));
                    if (++total > kMaxHooksPerRule)
                    {
                        SetError(error, L"too many hooks in a rule");
                        return false;
                    }
                }
                return true;
            };

            return parseGroup(L"background", GlassPatchHookRole::Background) &&
                   parseGroup(L"text", GlassPatchHookRole::Text);
        }

        bool ParseMatch(const JValue& obj, GlassPatchMatch& out, std::wstring* error)
        {
            if (!CheckAllowedKeys(
                    obj, L"match", { L"class", L"match", L"parentClass", L"popup", L"styleMask" },
                    error))
                return false;
            if (!ReadString(obj, L"class", true, out.cls, L"match", error))
                return false;
            std::wstring classMatch = L"exact";
            if (!ReadString(obj, L"match", false, classMatch, L"match", error))
                return false;
            if (EqualsI(classMatch, L"exact"))
                out.classMatch = GlassPatchClassMatch::Exact;
            else if (EqualsI(classMatch, L"prefix"))
                out.classMatch = GlassPatchClassMatch::Prefix;
            else
            {
                SetError(error, L"match.match must be 'exact' or 'prefix'");
                return false;
            }
            if (!ReadString(obj, L"parentClass", false, out.parentClass, L"match", error))
                return false;

            const JValue* popup = obj.Find(L"popup");
            if (popup)
            {
                if (popup->t != JValue::T::Bool)
                {
                    SetError(error, L"match.popup must be a boolean");
                    return false;
                }
                out.hasPopup = true;
                out.popup = popup->b;
            }

            const JValue* mask = obj.Find(L"styleMask");
            if (mask)
            {
                if (mask->t == JValue::T::String)
                {
                    if (!ParseGlassPatchStyleMask(mask->str, out.styleMask))
                    {
                        SetError(error, L"invalid match.styleMask string");
                        return false;
                    }
                    out.hasStyleMask = true;
                }
                else if (mask->t == JValue::T::Number &&
                         mask->num >= 0.0 && mask->num <= 4294967295.0 &&
                         mask->num == std::floor(mask->num))
                {
                    out.styleMask = static_cast<UINT>(mask->num);
                    out.hasStyleMask = true;
                }
                else
                {
                    SetError(error, L"match.styleMask must be a string or 32-bit integer");
                    return false;
                }
            }
            return true;
        }

        bool ParseRule(const JValue& obj, GlassPatchRule& out, std::wstring* error)
        {
            if (!CheckAllowedKeys(
                    obj, L"rule", { L"match", L"classify", L"hooks", L"origin", L"verified" },
                    error))
                return false;

            const JValue* match = obj.Find(L"match");
            if (!match)
            {
                SetError(error, L"rule.match is required");
                return false;
            }
            if (!ParseMatch(*match, out.match, error))
                return false;

            const JValue* classify = obj.Find(L"classify");
            if (!classify)
            {
                SetError(error, L"rule.classify is required");
                return false;
            }
            if (!CheckAllowedKeys(*classify, L"classify", { L"role", L"kind" }, error))
                return false;
            if (!ReadString(*classify, L"role", true, out.classify.role, L"classify", error) ||
                !ReadString(*classify, L"kind", true, out.classify.kind, L"classify", error))
                return false;

            const JValue* hooks = obj.Find(L"hooks");
            if (!hooks)
            {
                SetError(error, L"rule.hooks is required (use empty arrays)");
                return false;
            }
            if (!ParseHooks(*hooks, out, error))
                return false;

            if (!ReadString(obj, L"origin", false, out.origin, L"rule", error))
                return false;
            if (!EqualsI(out.origin, L"auto") && !EqualsI(out.origin, L"manual"))
            {
                SetError(error, L"rule.origin must be 'auto' or 'manual'");
                return false;
            }
            if (!ReadBool(obj, L"verified", out.verified, L"rule", error))
                return false;
            return true;
        }

        bool ParseProcess(const JValue& obj, GlassPatchProcess& out, std::wstring* error)
        {
            if (!CheckAllowedKeys(
                    obj, L"process", { L"exe", L"arch", L"product", L"version", L"sha256" },
                    error))
                return false;
            if (!ReadString(obj, L"exe", true, out.exe, L"process", error) ||
                !ReadString(obj, L"arch", false, out.arch, L"process", error) ||
                !ReadString(obj, L"product", false, out.product, L"process", error) ||
                !ReadString(obj, L"sha256", false, out.sha256, L"process", error))
                return false;

            if (const JValue* version = obj.Find(L"version"))
            {
                if (!CheckAllowedKeys(*version, L"process.version", { L"min", L"max" }, error))
                    return false;
                if (!ReadString(*version, L"min", false, out.versionMin, L"process.version", error) ||
                    !ReadString(*version, L"max", false, out.versionMax, L"process.version", error))
                    return false;
            }
            return true;
        }

        bool ExtractDocument(const JValue& root, GlassPatchDocument& out, std::wstring* error)
        {
            if (!CheckAllowedKeys(
                    root, L"root",
                    { L"schema", L"id", L"name", L"description", L"scope", L"process",
                      L"rules", L"notes" },
                    error))
                return false;

            const JValue* schema = root.Find(L"schema");
            if (!schema || schema->t != JValue::T::String || schema->str != L"glasspatch/1")
            {
                SetError(error, L"schema must be \"glasspatch/1\"");
                return false;
            }

            if (!ReadString(root, L"id", true, out.id, L"root", error) ||
                !ReadString(root, L"name", true, out.name, L"root", error) ||
                !ReadString(root, L"description", false, out.description, L"root", error) ||
                !ReadString(root, L"notes", false, out.notes, L"root", error))
                return false;

            std::wstring scope;
            if (!ReadString(root, L"scope", true, scope, L"root", error))
                return false;
            if (EqualsI(scope, L"all"))
                out.scope = GlassPatchScope::All;
            else if (EqualsI(scope, L"process"))
                out.scope = GlassPatchScope::Process;
            else
            {
                SetError(error, L"scope must be 'all' or 'process'");
                return false;
            }

            const JValue* process = root.Find(L"process");
            if (process && process->t != JValue::T::Null)
            {
                if (!ParseProcess(*process, out.process, error))
                    return false;
            }

            const JValue* rules = root.Find(L"rules");
            if (!rules || rules->t != JValue::T::Array)
            {
                SetError(error, L"rules must be an array");
                return false;
            }
            if (rules->arr.size() > kMaxRules)
            {
                SetError(error, L"too many rules");
                return false;
            }
            for (const auto& item : rules->arr)
            {
                GlassPatchRule rule;
                if (!ParseRule(item, rule, error))
                    return false;
                out.rules.push_back(std::move(rule));
            }

            return ValidateGlassPatchDocument(out, error);
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Семантическая проверка
    // ═════════════════════════════════════════════════════════════════════════

    bool ValidateGlassPatchDocument(const GlassPatchDocument& doc, std::wstring* error)
    {
        if (doc.schema != 1)
        {
            SetError(error, L"unsupported schema version");
            return false;
        }
        if (!ValidateId(doc.id))
        {
            SetError(error, L"id must match [A-Za-z0-9][A-Za-z0-9._-]{0,79}");
            return false;
        }
        if (doc.name.empty() || doc.name.size() > 120)
        {
            SetError(error, L"name is required (max 120 characters)");
            return false;
        }
        if (doc.description.size() > 1000 || doc.notes.size() > 4000)
        {
            SetError(error, L"description/notes are too long");
            return false;
        }

        if (doc.scope == GlassPatchScope::Process)
        {
            if (!ValidateModuleName(doc.process.exe))
            {
                SetError(error, L"process.exe is required for scope 'process'");
                return false;
            }
            if (!doc.process.arch.empty() && !EqualsI(doc.process.arch, L"x64") &&
                !EqualsI(doc.process.arch, L"x86") && !EqualsI(doc.process.arch, L"any"))
            {
                SetError(error, L"process.arch must be x64, x86, or any");
                return false;
            }
            if (doc.process.product.size() > 256)
            {
                SetError(error, L"process.product is too long");
                return false;
            }
            if ((!doc.process.versionMin.empty() && !ValidateVersion(doc.process.versionMin)) ||
                (!doc.process.versionMax.empty() && !ValidateVersion(doc.process.versionMax)))
            {
                SetError(error, L"process.version.min/max must be numeric versions");
                return false;
            }
            if (!doc.process.sha256.empty() &&
                (doc.process.sha256.size() != 64 || !IsHexString(doc.process.sha256)))
            {
                SetError(error, L"process.sha256 must be 64 hex characters");
                return false;
            }
        }
        else if (!doc.process.exe.empty())
        {
            SetError(error, L"process must be empty for scope 'all'");
            return false;
        }

        if (doc.rules.empty() || doc.rules.size() > kMaxRules)
        {
            SetError(error, L"rules must contain 1..128 entries");
            return false;
        }

        for (const auto& rule : doc.rules)
        {
            if (!ValidateClassText(rule.match.cls))
            {
                SetError(error, L"match.class is required (max 256 characters)");
                return false;
            }
            if (!rule.match.parentClass.empty() && !ValidateClassText(rule.match.parentClass))
            {
                SetError(error, L"match.parentClass is invalid");
                return false;
            }
            if (!IsValidGlassPatchRole(rule.classify.role))
            {
                SetError(error, L"unknown WindowRole in classify.role");
                return false;
            }
            if (!IsValidGlassPatchKind(rule.classify.kind))
            {
                SetError(error, L"unknown ControlKind in classify.kind");
                return false;
            }
            if (!EqualsI(rule.origin, L"auto") && !EqualsI(rule.origin, L"manual"))
            {
                SetError(error, L"rule.origin must be 'auto' or 'manual'");
                return false;
            }
            if (rule.hooks.size() > kMaxHooksPerRule)
            {
                SetError(error, L"too many hooks in a rule");
                return false;
            }

            size_t backgroundCount = 0;
            size_t textCount = 0;
            for (const auto& hook : rule.hooks)
            {
                const GlassPatchHookSpec* spec = FindGlassPatchHook(hook.api);
                if (!spec)
                {
                    SetError(error, L"unknown hook api: " + hook.api);
                    return false;
                }
                if (spec->role != hook.role)
                {
                    SetError(error, L"hook api has a different role in the catalog: " + hook.api);
                    return false;
                }
                if (hook.role == GlassPatchHookRole::Background)
                {
                    if (++backgroundCount > kMaxHooksPerGroup)
                    {
                        SetError(error, L"too many background hooks");
                        return false;
                    }
                    if (hook.mode == GlassPatchBackgroundMode::OpaqueBlack &&
                        !spec->supportsOpaqueBlack)
                    {
                        SetError(error, L"hook api does not support opaqueBlack: " + hook.api);
                        return false;
                    }
                    if (hook.mode == GlassPatchBackgroundMode::AlphaBrush &&
                        !spec->supportsAlphaBrush)
                    {
                        SetError(error, L"hook api does not support alphaBrush: " + hook.api);
                        return false;
                    }
                }
                else if (++textCount > kMaxHooksPerGroup)
                {
                    SetError(error, L"too many text hooks");
                    return false;
                }

                if (!ValidateModuleName(hook.caller.module))
                {
                    SetError(error, L"caller.module must be a module basename");
                    return false;
                }
                if (hook.caller.maxDepth < 1 || hook.caller.maxDepth > kMaxCallerDepth)
                {
                    SetError(error, L"caller.maxDepth must be 1..32");
                    return false;
                }
                if (HasDuplicateHookSelector(rule.hooks, hook, &hook))
                {
                    SetError(error, L"duplicate hook api/caller selector: " + hook.api);
                    return false;
                }
            }
        }
        return true;
    }

    bool GlassPatchMatchesProcessIdentity(
        const GlassPatchDocument& doc, const std::wstring& exeBase, const std::wstring& arch)
    {
        if (doc.scope == GlassPatchScope::All)
            return true;
        if (!EqualsI(doc.process.exe, exeBase))
            return false;
        if (!doc.process.arch.empty() && !EqualsI(doc.process.arch, L"any") &&
            !EqualsI(doc.process.arch, arch))
            return false;
        return true;
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Публичный разбор / сериализация
    // ═════════════════════════════════════════════════════════════════════════

    bool ParseGlassPatchJson(std::string_view utf8, GlassPatchDocument& out, std::wstring* error)
    {
        if (utf8.size() > kMaxFileBytes)
        {
            SetError(error, L"patch file is too large");
            return false;
        }
        GlassPatchDocument doc;
        JParser parser(utf8);
        JValue root;
        if (!parser.Parse(root))
        {
            if (error)
                *error = parser.Error().empty() ? L"invalid JSON" : parser.Error();
            return false;
        }
        if (!ExtractDocument(root, doc, error))
            return false;
        out = std::move(doc);
        return true;
    }

    static void AppendEscaped(std::string& out, const std::wstring& s)
    {
        const std::string utf8 = WideToUtf8(s);
        out.push_back('"');
        for (const char c : utf8)
        {
            switch (c)
            {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\b': out += "\\b"; break;
            case '\f': out += "\\f"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if (static_cast<unsigned char>(c) < 0x20)
                {
                    char buf[8]{};
                    snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned char>(c));
                    out += buf;
                }
                else
                {
                    out.push_back(c);
                }
                break;
            }
        }
        out.push_back('"');
    }

    static void AppendCaller(std::string& out, const GlassPatchCaller& caller)
    {
        out += "{ \"module\": ";
        AppendEscaped(out, caller.module);
        out += ", \"match\": ";
        AppendEscaped(out, GlassPatchCallerMatchName(caller.match));
        if (caller.match == GlassPatchCallerMatch::Stack)
            out += ", \"maxDepth\": " + std::to_string(caller.maxDepth);
        out += " }";
    }

    std::string SerializeGlassPatchJson(const GlassPatchDocument& doc)
    {
        std::string out;
        out.reserve(1024);
        out += "{\n  \"schema\": \"glasspatch/1\",\n  \"id\": ";
        AppendEscaped(out, doc.id);
        out += ",\n  \"name\": ";
        AppendEscaped(out, doc.name);
        if (!doc.description.empty())
        {
            out += ",\n  \"description\": ";
            AppendEscaped(out, doc.description);
        }
        out += ",\n  \"scope\": ";
        AppendEscaped(out, GlassPatchScopeName(doc.scope));

        if (doc.scope == GlassPatchScope::Process)
        {
            out += ",\n  \"process\": {\n    \"exe\": ";
            AppendEscaped(out, doc.process.exe);
            if (!doc.process.arch.empty())
            {
                out += ",\n    \"arch\": ";
                AppendEscaped(out, doc.process.arch);
            }
            if (!doc.process.product.empty())
            {
                out += ",\n    \"product\": ";
                AppendEscaped(out, doc.process.product);
            }
            if (!doc.process.versionMin.empty() || !doc.process.versionMax.empty())
            {
                out += ",\n    \"version\": {";
                bool first = true;
                if (!doc.process.versionMin.empty())
                {
                    out += " \"min\": ";
                    AppendEscaped(out, doc.process.versionMin);
                    first = false;
                }
                if (!doc.process.versionMax.empty())
                {
                    if (!first)
                        out += ",";
                    out += " \"max\": ";
                    AppendEscaped(out, doc.process.versionMax);
                }
                out += " }";
            }
            if (!doc.process.sha256.empty())
            {
                out += ",\n    \"sha256\": ";
                AppendEscaped(out, doc.process.sha256);
            }
            out += "\n  }";
        }
        else
        {
            out += ",\n  \"process\": null";
        }

        out += ",\n  \"rules\": [";
        for (size_t i = 0; i < doc.rules.size(); ++i)
        {
            const auto& rule = doc.rules[i];
            out += (i == 0) ? "\n" : ",\n";
            out += "    {\n      \"match\": { \"class\": ";
            AppendEscaped(out, rule.match.cls);
            out += ", \"match\": ";
            AppendEscaped(out, GlassPatchClassMatchName(rule.match.classMatch));
            if (!rule.match.parentClass.empty())
            {
                out += ", \"parentClass\": ";
                AppendEscaped(out, rule.match.parentClass);
            }
            if (rule.match.hasPopup)
                out += std::string(", \"popup\": ") + (rule.match.popup ? "true" : "false");
            if (rule.match.hasStyleMask)
                out += ", \"styleMask\": " + std::to_string(rule.match.styleMask);
            out += " },\n      \"classify\": { \"role\": ";
            AppendEscaped(out, rule.classify.role);
            out += ", \"kind\": ";
            AppendEscaped(out, rule.classify.kind);
            out += " },\n      \"hooks\": {";

            bool firstGroup = true;
            for (const GlassPatchHookRole role :
                 { GlassPatchHookRole::Background, GlassPatchHookRole::Text })
            {
                const bool background = role == GlassPatchHookRole::Background;
                std::vector<const GlassPatchHook*> group;
                for (const auto& h : rule.hooks)
                {
                    if (h.role == role)
                        group.push_back(&h);
                }
                if (group.empty())
                    continue;
                out += firstGroup ? "\n" : ",\n";
                firstGroup = false;
                out += background ? "        \"background\": [" : "        \"text\": [";
                for (size_t j = 0; j < group.size(); ++j)
                {
                    const auto& h = *group[j];
                    out += (j == 0) ? "\n" : ",\n";
                    out += "          { \"api\": ";
                    AppendEscaped(out, h.api);
                    if (background)
                    {
                        out += ", \"mode\": ";
                        AppendEscaped(out, GlassPatchBackgroundModeName(h.mode));
                    }
                    out += ", \"caller\": ";
                    AppendCaller(out, h.caller);
                    out += " }";
                }
                out += "\n        ]";
            }
            if (!firstGroup)
                out += "\n      ";
            out += "},\n      \"origin\": ";
            AppendEscaped(out, rule.origin);
            out += ",\n      \"verified\": ";
            out += rule.verified ? "true" : "false";
            out += "\n    }";
        }
        out += doc.rules.empty() ? "]" : "\n  ]";

        if (!doc.notes.empty())
        {
            out += ",\n  \"notes\": ";
            AppendEscaped(out, doc.notes);
        }
        out += "\n}\n";
        return out;
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Файлы
    // ═════════════════════════════════════════════════════════════════════════

    bool LoadGlassPatchFile(const wchar_t* path, GlassPatchDocument& out, std::wstring* error)
    {
        if (!path || !*path)
        {
            SetError(error, L"empty path");
            return false;
        }
        std::ifstream f(path, std::ios::binary | std::ios::ate);
        if (!f)
        {
            SetError(error, L"cannot open file");
            return false;
        }
        const std::streamoff size = f.tellg();
        if (size <= 0)
        {
            SetError(error, L"file is empty");
            return false;
        }
        if (static_cast<unsigned long long>(size) > kMaxFileBytes)
        {
            SetError(error, L"patch file is too large");
            return false;
        }
        f.seekg(0, std::ios::beg);
        const std::string text(
            (std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        return ParseGlassPatchJson(text, out, error);
    }

    bool SaveGlassPatchFile(const wchar_t* path, const GlassPatchDocument& doc, std::wstring* error)
    {
        if (!path || !*path)
        {
            SetError(error, L"empty path");
            return false;
        }
        if (!ValidateGlassPatchDocument(doc, error))
            return false;

        const std::string text = SerializeGlassPatchJson(doc);
        if (text.size() > kMaxFileBytes)
        {
            SetError(error, L"serialized patch is too large");
            return false;
        }

        std::wstring temp = path;
        temp += L".tmp.";
        temp += std::to_wstring(GetCurrentProcessId());
        temp += L".";
        temp += std::to_wstring(GetTickCount64());

        {
            std::ofstream f(temp, std::ios::binary | std::ios::trunc);
            if (!f)
            {
                SetError(error, L"cannot write temporary file");
                return false;
            }
            f.write(text.data(), static_cast<std::streamsize>(text.size()));
            f.flush();
            if (!f)
            {
                f.close();
                DeleteFileW(temp.c_str());
                SetError(error, L"write failed");
                return false;
            }
        }

        if (!MoveFileExW(temp.c_str(), path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        {
            DeleteFileW(temp.c_str());
            SetError(error, L"cannot replace target file");
            return false;
        }
        return true;
    }
}
