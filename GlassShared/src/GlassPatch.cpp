#include "SharedPch.h"

#include <GlassPatch.h>

#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iterator>

// ─────────────────────────────────────────────────────────────────────────────
//  GlassPatch — разбор/сериализация *.glasspatch (JSON, схема 1).
//  Парсер минимальный: объекты, массивы, строки, числа, bool, null.
//  Строки JSON → std::wstring (UTF-8 → UTF-16), без исключений.
// ─────────────────────────────────────────────────────────────────────────────
namespace GlassShared
{
    // ═════════════════════════════════════════════════════════════════════════
    //  Каталоги имён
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
        // Паритет WindowClassifier::WindowRole.
        static const std::vector<std::wstring> kNames = {
            L"Root", L"Popup", L"Control", L"Tray", L"Special", L"Ignored",
        };
        return kNames;
    }

    bool IsValidGlassPatchKind(std::wstring_view name)
    {
        const auto& names = GlassPatchKindNames();
        for (const auto& n : names)
        {
            if (n.size() == name.size() && _wcsnicmp(n.c_str(), name.data(), name.size()) == 0)
                return true;
        }
        return false;
    }

    bool IsValidGlassPatchRole(std::wstring_view name)
    {
        const auto& names = GlassPatchRoleNames();
        for (const auto& n : names)
        {
            if (n.size() == name.size() && _wcsnicmp(n.c_str(), name.data(), name.size()) == 0)
                return true;
        }
        return false;
    }

    static bool EqualsI(std::wstring_view a, const wchar_t* b) noexcept
    {
        const size_t len = wcslen(b);
        return a.size() == len && _wcsnicmp(a.data(), b, len) == 0;
    }

    bool IsValidGlassPatchChannel(std::wstring_view name)
    {
        return EqualsI(name, L"Paint") || EqualsI(name, L"DC") || EqualsI(name, L"CompatDC");
    }

    bool ParseGlassPatchStyleMask(std::wstring_view text, UINT& outMask)
    {
        if (text.empty())
            return false;

        // Имена WS_* — через макросы windows.h (значения не дублируем вручную).
        static const struct { const wchar_t* name; UINT mask; } kWsNames[] = {
            { L"WS_CHILD",        WS_CHILD },
            { L"WS_CHILDWINDOW",  WS_CHILDWINDOW },
            { L"WS_VISIBLE",      WS_VISIBLE },
            { L"WS_POPUP",        WS_POPUP },
            { L"WS_DISABLED",     WS_DISABLED },
            { L"WS_TABSTOP",      WS_TABSTOP },
            { L"WS_BORDER",       WS_BORDER },
            { L"WS_DLGFRAME",     WS_DLGFRAME },
            { L"WS_THICKFRAME",   WS_THICKFRAME },
            { L"WS_CAPTION",      WS_CAPTION },
            { L"WS_SYSMENU",      WS_SYSMENU },
            { L"WS_VSCROLL",      WS_VSCROLL },
            { L"WS_HSCROLL",      WS_HSCROLL },
            { L"WS_MINIMIZE",     WS_MINIMIZE },
            { L"WS_MAXIMIZE",     WS_MAXIMIZE },
            { L"WS_CLIPSIBLINGS", WS_CLIPSIBLINGS },
            { L"WS_CLIPCHILDREN", WS_CLIPCHILDREN },
            { L"WS_GROUP",        WS_GROUP },
        };
        for (const auto& e : kWsNames)
        {
            const size_t len = wcslen(e.name);
            if (text.size() == len && _wcsnicmp(e.name, text.data(), len) == 0)
            {
                outMask = e.mask;
                return true;
            }
        }

        // Число: «0x…» (hex) или десятичное.
        std::wstring tmp(text);
        wchar_t* end = nullptr;
        const unsigned long value = wcstoul(tmp.c_str(), &end, 0);
        if (!end || *end != L'\0' || end == tmp.c_str())
            return false;
        outMask = static_cast<UINT>(value);
        return true;
    }

    std::wstring GlassPatchDirectory()
    {
        wchar_t base[MAX_PATH]{};
        const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", base, MAX_PATH);
        if (len == 0 || len >= MAX_PATH)
            return L"";

        std::wstring dir(base);
        if (dir.back() != L'\\')
            dir += L'\\';
        dir += L"GlassPlatform";

        // Сначала родитель, затем каталог патчей (create_directories-эквивалент).
        CreateDirectoryW(dir.c_str(), nullptr);
        dir += L"\\Patches";
        CreateDirectoryW(dir.c_str(), nullptr);
        return dir;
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
                return m_p == m_s.size();
            }

            [[nodiscard]] const std::wstring& Error() const noexcept { return m_error; }

        private:
            static constexpr int kMaxDepth = 64;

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
                while (m_p < m_s.size())
                {
                    const char c = m_s[m_p];
                    if ((c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E' ||
                        c == '+' || c == '-')
                        ++m_p;
                    else
                        break;
                }
                if (m_p == start)
                {
                    Fail(L"invalid number");
                    return false;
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
                                {
                                    cp = 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00);
                                }
                                else
                                {
                                    cp = 0xFFFD;
                                }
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
                    // Сырые байты UTF-8 → wchar через конвертацию куска.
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
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Извлечение документа из DOM
    // ═════════════════════════════════════════════════════════════════════════

    static bool ExtractDocument(const JValue& root, GlassPatchDocument& out, std::wstring* error)
    {
        auto fail = [error](const wchar_t* msg) -> bool
        {
            if (error)
                *error = msg;
            return false;
        };

        if (root.t != JValue::T::Object)
            return fail(L"root must be an object");

        if (const JValue* schema = root.Find(L"schema"))
        {
            if (schema->t == JValue::T::Number)
                out.schema = static_cast<int>(schema->num);
        }
        if (out.schema != 1)
            return fail(L"unsupported schema version");

        if (const JValue* app = root.Find(L"app"))
        {
            if (const JValue* exe = app->Find(L"exe"))
            {
                if (exe->t != JValue::T::String)
                    return fail(L"app.exe must be a string");
                out.exe = exe->str;
            }
        }
        if (out.exe.empty())
            return fail(L"app.exe is required");

        if (const JValue* enabled = root.Find(L"enabled"))
        {
            if (enabled->t != JValue::T::Bool)
                return fail(L"enabled must be a boolean");
            out.enabled = enabled->b;
        }

        if (const JValue* cls = root.Find(L"classification"))
        {
            if (cls->t != JValue::T::Array)
                return fail(L"classification must be an array");
            for (const auto& item : cls->arr)
            {
                if (item.t != JValue::T::Object)
                    return fail(L"classification entry must be an object");
                GlassPatchClassification entry;
                const JValue* name = item.Find(L"class");
                if (!name || name->t != JValue::T::String || name->str.empty())
                    return fail(L"classification entry requires 'class'");
                entry.cls = name->str;

                const JValue* role = item.Find(L"role");
                if (role && role->t == JValue::T::String)
                    entry.role = role->str;
                const JValue* kind = item.Find(L"kind");
                if (kind && kind->t == JValue::T::String)
                    entry.kind = kind->str;

                if (!entry.role.empty() && !IsValidGlassPatchRole(entry.role))
                    return fail(L"unknown WindowRole in classification entry");
                if (!entry.kind.empty() && !IsValidGlassPatchKind(entry.kind))
                    return fail(L"unknown ControlKind in classification entry");
                if (entry.role.empty() && entry.kind.empty())
                    return fail(L"classification entry needs role and/or kind");

                if (const JValue* match = item.Find(L"match"))
                {
                    if (match->t != JValue::T::Object)
                        return fail(L"match must be an object");
                    if (const JValue* parent = match->Find(L"parentClass"))
                    {
                        if (parent->t != JValue::T::String)
                            return fail(L"match.parentClass must be a string");
                        entry.match.parentClass = parent->str;
                    }
                    if (const JValue* mask = match->Find(L"styleMask"))
                    {
                        if (mask->t == JValue::T::String)
                        {
                            if (!ParseGlassPatchStyleMask(mask->str, entry.match.styleMask))
                                return fail(L"invalid match.styleMask string");
                            entry.match.hasStyleMask = true;
                        }
                        else if (mask->t == JValue::T::Number)
                        {
                            entry.match.styleMask = static_cast<UINT>(mask->num);
                            entry.match.hasStyleMask = true;
                        }
                        else
                        {
                            return fail(L"match.styleMask must be a string or number");
                        }
                    }
                }
                out.classification.push_back(std::move(entry));
            }
        }

        if (const JValue* paths = root.Find(L"drawPaths"))
        {
            if (paths->t != JValue::T::Array)
                return fail(L"drawPaths must be an array");
            for (const auto& item : paths->arr)
            {
                if (item.t != JValue::T::Object)
                    return fail(L"drawPaths entry must be an object");
                GlassPatchDrawPath entry;
                const JValue* name = item.Find(L"class");
                if (!name || name->t != JValue::T::String || name->str.empty())
                    return fail(L"drawPaths entry requires 'class'");
                entry.cls = name->str;
                if (const JValue* kind = item.Find(L"kind"))
                    entry.kind = kind->t == JValue::T::String ? kind->str : L"";
                if (const JValue* channel = item.Find(L"channel"))
                    entry.channel = channel->t == JValue::T::String ? channel->str : L"";
                if (const JValue* profile = item.Find(L"profile"))
                    entry.profile = profile->t == JValue::T::String ? profile->str : L"";
                if (!entry.channel.empty() && !IsValidGlassPatchChannel(entry.channel))
                    return fail(L"unknown drawPaths channel");
                out.drawPaths.push_back(std::move(entry));
            }
        }

        if (const JValue* notes = root.Find(L"notes"))
        {
            if (notes->t != JValue::T::String)
                return fail(L"notes must be a string");
            out.notes = notes->str;
        }

        return true;
    }

    bool ParseGlassPatchJson(std::string_view utf8, GlassPatchDocument& out, std::wstring* error)
    {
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

    // ═════════════════════════════════════════════════════════════════════════
    //  Сериализатор
    // ═════════════════════════════════════════════════════════════════════════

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

    std::string SerializeGlassPatchJson(const GlassPatchDocument& doc)
    {
        std::string out;
        out.reserve(512);
        out += "{\n  \"schema\": 1,\n  \"app\": { \"exe\": ";
        AppendEscaped(out, doc.exe);
        out += " },\n  \"enabled\": ";
        out += doc.enabled ? "true" : "false";

        out += ",\n  \"classification\": [";
        for (size_t i = 0; i < doc.classification.size(); ++i)
        {
            const auto& e = doc.classification[i];
            out += (i == 0) ? "\n" : ",\n";
            out += "    { \"class\": ";
            AppendEscaped(out, e.cls);
            if (!e.role.empty())
            {
                out += ", \"role\": ";
                AppendEscaped(out, e.role);
            }
            if (!e.kind.empty())
            {
                out += ", \"kind\": ";
                AppendEscaped(out, e.kind);
            }
            if (!e.match.parentClass.empty() || e.match.hasStyleMask)
            {
                out += ", \"match\": {";
                bool first = true;
                if (!e.match.parentClass.empty())
                {
                    out += " \"parentClass\": ";
                    AppendEscaped(out, e.match.parentClass);
                    first = false;
                }
                if (e.match.hasStyleMask)
                {
                    if (!first)
                        out += ",";
                    out += " \"styleMask\": " + std::to_string(e.match.styleMask);
                }
                out += " }";
            }
            out += " }";
        }
        if (!doc.classification.empty())
            out += "\n  ]";
        else
            out += "]";

        out += ",\n  \"drawPaths\": [";
        for (size_t i = 0; i < doc.drawPaths.size(); ++i)
        {
            const auto& e = doc.drawPaths[i];
            out += (i == 0) ? "\n" : ",\n";
            out += "    { \"class\": ";
            AppendEscaped(out, e.cls);
            if (!e.kind.empty())
            {
                out += ", \"kind\": ";
                AppendEscaped(out, e.kind);
            }
            if (!e.channel.empty())
            {
                out += ", \"channel\": ";
                AppendEscaped(out, e.channel);
            }
            if (!e.profile.empty())
            {
                out += ", \"profile\": ";
                AppendEscaped(out, e.profile);
            }
            out += " }";
        }
        if (!doc.drawPaths.empty())
            out += "\n  ]";
        else
            out += "]";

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
        std::ifstream f(path, std::ios::binary);
        if (!f)
        {
            if (error)
                *error = L"cannot open file";
            return false;
        }
        const std::string text(
            (std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        if (text.empty())
        {
            if (error)
                *error = L"file is empty";
            return false;
        }
        return ParseGlassPatchJson(text, out, error);
    }

    bool SaveGlassPatchFile(const wchar_t* path, const GlassPatchDocument& doc, std::wstring* error)
    {
        const std::string text = SerializeGlassPatchJson(doc);
        std::ofstream f(path, std::ios::binary | std::ios::trunc);
        if (!f)
        {
            if (error)
                *error = L"cannot write file";
            return false;
        }
        f.write(text.data(), static_cast<std::streamsize>(text.size()));
        f.flush();
        if (!f)
        {
            if (error)
                *error = L"write failed";
            return false;
        }
        return true;
    }
}
