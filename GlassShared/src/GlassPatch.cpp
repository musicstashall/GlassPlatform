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
#include <map>
#include <set>
#include <string>
#include <utility>

namespace GlassShared
{
    namespace
    {
        constexpr size_t kMaxBytes = 256 * 1024;
        constexpr size_t kMaxRules = 128;
        constexpr size_t kMaxHooks = 32;
        constexpr size_t kMaxHooksPerGroup = 16;
        constexpr int kMaxCallerDepth = 32;

        bool Ci(std::wstring_view a, std::wstring_view b) noexcept
        {
            return a.size() == b.size() &&
                   (a.empty() || _wcsnicmp(a.data(), b.data(), a.size()) == 0);
        }

        bool Ci(std::wstring_view a, const wchar_t* b) noexcept
        {
            const size_t n = wcslen(b);
            return a.size() == n && _wcsnicmp(a.data(), b, n) == 0;
        }

        void Err(std::wstring* error, std::wstring text)
        {
            if (error)
                *error = std::move(text);
        }

        // ── Строгая схема: примитивы ──────────────────────────────────────────
        bool IsAlnum(wchar_t c) noexcept
        {
            return (c >= L'a' && c <= L'z') || (c >= L'A' && c <= L'Z') ||
                   (c >= L'0' && c <= L'9');
        }

        bool ValidId(std::wstring_view id) noexcept
        {
            if (id.empty() || id.size() > 80 || !IsAlnum(id.front()))
                return false;
            return std::all_of(id.begin(), id.end(), [](wchar_t c) noexcept
            {
                return IsAlnum(c) || c == L'.' || c == L'_' || c == L'-';
            });
        }

        bool ValidModule(std::wstring_view name) noexcept
        {
            if (name.empty() || name.size() > 128 || name.front() == L' ' || name.back() == L' ')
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

        bool ValidVersion(std::wstring_view text) noexcept
        {
            if (text.empty())
                return false;
            int parts = 0;
            size_t start = 0;
            while (start <= text.size())
            {
                const size_t dot = text.find(L'.', start);
                const std::wstring_view piece =
                    dot == std::wstring_view::npos ? text.substr(start) : text.substr(start, dot - start);
                if (piece.empty() || piece.size() > 5 || ++parts > 4)
                    return false;
                unsigned value = 0;
                for (const wchar_t c : piece)
                {
                    if (c < L'0' || c > L'9')
                        return false;
                    value = value * 10u + static_cast<unsigned>(c - L'0');
                    if (value > 65535u)
                        return false;
                }
                if (dot == std::wstring_view::npos)
                    break;
                start = dot + 1;
            }
            return true;
        }

        bool ValidHex64(std::wstring_view text) noexcept
        {
            if (text.size() != 64)
                return false;
            return std::all_of(text.begin(), text.end(), [](wchar_t c) noexcept
            {
                return (c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f') ||
                       (c >= L'A' && c <= L'F');
            });
        }

        bool ValidClass(std::wstring_view text) noexcept
        {
            return !text.empty() && text.size() <= 256 &&
                   std::none_of(text.begin(), text.end(), [](wchar_t c) { return c < 0x20; });
        }

        const GlassPatchHookSpec* FindSpec(std::wstring_view api) noexcept
        {
            for (const auto& spec : GlassPatchHookCatalog())
            {
                if (Ci(api, spec.api))
                    return &spec;
            }
            return nullptr;
        }

        bool IsPresetKind(std::wstring_view kind)
        {
            static const wchar_t* kKinds[] = {
                L"Button", L"Static", L"Edit", L"RichEdit20W", L"RichEdit50W",
                L"ListBox", L"ComboBox", L"ComboBoxEx32", L"ListView", L"TreeView",
                L"TabControl", L"ProgressBar", L"StatusBar", L"TrackBar", L"UpDown",
                L"Header", L"Animate", L"ScrollBar", L"DateTimePicker", L"MonthCal",
                L"ReBar", L"ToolBar", L"ComboLBox",
                L"WinForms_Button", L"WinForms_Static", L"WinForms_Edit",
                L"WinForms_ListBox", L"WinForms_ListView", L"WinForms_TabControl",
                L"WinForms_DateTimePicker", L"WinForms_ComboBox",
                L"Atl_Edit", L"Atl_ListBox",
                L"Wtl_PropertyGrid", L"Wtl_InplacePropertyEdit",
                L"Wtl_InplacePropertyList", L"Wtl_SplitterWindow",
            };
            for (const auto* name : kKinds)
            {
                if (Ci(kind, name))
                    return true;
            }
            return false;
        }

        // ── JSON DOM (строгий, case-sensitive) ───────────────────────────────
        struct J
        {
            enum class K { Null, Bool, Num, Str, Arr, Obj } k = K::Null;
            bool b = false;
            double n = 0.0;
            std::wstring s;
            std::vector<J> a;
            std::map<std::wstring, J> o;

            const J* Get(const wchar_t* key) const noexcept
            {
                if (k != K::Obj)
                    return nullptr;
                const auto it = o.find(key);
                return it == o.end() ? nullptr : &it->second;
            }
        };

        std::wstring FromUtf8(std::string_view bytes)
        {
            if (bytes.empty())
                return {};
            const int need = MultiByteToWideChar(
                CP_UTF8, MB_ERR_INVALID_CHARS, bytes.data(), static_cast<int>(bytes.size()), nullptr, 0);
            if (need <= 0)
                return {};
            std::wstring out(static_cast<size_t>(need), L'\0');
            MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, bytes.data(),
                                static_cast<int>(bytes.size()), out.data(), need);
            return out;
        }

        class Reader
        {
        public:
            explicit Reader(std::string_view text) : text_(text) {}

            bool Parse(J& out)
            {
                Space();
                if (!Value(out, 0))
                    return false;
                Space();
                if (pos_ != text_.size())
                    return Fail(L"trailing characters after JSON");
                return true;
            }

            const std::wstring& Error() const noexcept { return error_; }

        private:
            std::string_view text_;
            size_t pos_ = 0;
            std::wstring error_;
            static constexpr int kDepth = 32;

            bool Fail(const wchar_t* message)
            {
                if (error_.empty())
                    error_ = message;
                return false;
            }

            void Space() noexcept
            {
                while (pos_ < text_.size() &&
                       (text_[pos_] == ' ' || text_[pos_] == '\t' || text_[pos_] == '\n' ||
                        text_[pos_] == '\r'))
                    ++pos_;
            }

            bool Take(char c) noexcept
            {
                if (pos_ < text_.size() && text_[pos_] == c)
                {
                    ++pos_;
                    return true;
                }
                return false;
            }

            bool Word(const char* word)
            {
                const size_t len = strlen(word);
                if (text_.compare(pos_, len, word) != 0)
                    return Fail(L"invalid token");
                pos_ += len;
                return true;
            }

            bool Value(J& out, int depth)
            {
                if (depth > kDepth)
                    return Fail(L"nesting is too deep");
                Space();
                if (pos_ >= text_.size())
                    return Fail(L"unexpected end of input");
                const char c = text_[pos_];
                if (c == '{') return Object(out, depth);
                if (c == '[') return Array(out, depth);
                if (c == '"') return String(out);
                if (c == 't') { out.k = J::K::Bool; out.b = true; return Word("true"); }
                if (c == 'f') { out.k = J::K::Bool; out.b = false; return Word("false"); }
                if (c == 'n') return Word("null");
                if (c == '-' || (c >= '0' && c <= '9')) return Number(out);
                return Fail(L"unexpected token");
            }

            bool Number(J& out)
            {
                const size_t start = pos_;
                if (pos_ < text_.size() && text_[pos_] == '-')
                    ++pos_;
                const size_t intStart = pos_;
                while (pos_ < text_.size() && text_[pos_] >= '0' && text_[pos_] <= '9')
                    ++pos_;
                if (pos_ == intStart)
                    return Fail(L"invalid number");
                if (pos_ < text_.size() && text_[pos_] == '.')
                {
                    ++pos_;
                    const size_t fracStart = pos_;
                    while (pos_ < text_.size() && text_[pos_] >= '0' && text_[pos_] <= '9')
                        ++pos_;
                    if (pos_ == fracStart)
                        return Fail(L"invalid number");
                }
                if (pos_ < text_.size() && (text_[pos_] == 'e' || text_[pos_] == 'E'))
                {
                    ++pos_;
                    if (pos_ < text_.size() && (text_[pos_] == '+' || text_[pos_] == '-'))
                        ++pos_;
                    const size_t expStart = pos_;
                    while (pos_ < text_.size() && text_[pos_] >= '0' && text_[pos_] <= '9')
                        ++pos_;
                    if (pos_ == expStart)
                        return Fail(L"invalid number");
                }
                const std::string token(text_.substr(start, pos_ - start));
                char* end = nullptr;
                errno = 0;
                out.k = J::K::Num;
                out.n = strtod(token.c_str(), &end);
                if (errno != 0 || !end || *end != '\0')
                    return Fail(L"invalid number");
                return true;
            }

            static void AppendUtf8CodePoint(std::wstring& out, unsigned cp)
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

            bool Hex4(unsigned& cp)
            {
                if (pos_ + 4 > text_.size())
                    return Fail(L"truncated \\u escape");
                cp = 0;
                for (int i = 0; i < 4; ++i)
                {
                    const char c = text_[pos_++];
                    unsigned d = 0;
                    if (c >= '0' && c <= '9') d = static_cast<unsigned>(c - '0');
                    else if (c >= 'a' && c <= 'f') d = static_cast<unsigned>(c - 'a' + 10);
                    else if (c >= 'A' && c <= 'F') d = static_cast<unsigned>(c - 'A' + 10);
                    else return Fail(L"invalid \\u escape");
                    cp = (cp << 4) | d;
                }
                return true;
            }

            bool String(J& out)
            {
                ++pos_; // '"'
                std::wstring value;
                while (pos_ < text_.size())
                {
                    const char c = text_[pos_];
                    if (c == '"')
                    {
                        ++pos_;
                        out.k = J::K::Str;
                        out.s = std::move(value);
                        return true;
                    }
                    if (c == '\\')
                    {
                        ++pos_;
                        if (pos_ >= text_.size())
                            return Fail(L"truncated escape");
                        const char e = text_[pos_++];
                        switch (e)
                        {
                        case '"': value.push_back(L'"'); break;
                        case '\\': value.push_back(L'\\'); break;
                        case '/': value.push_back(L'/'); break;
                        case 'b': value.push_back(L'\b'); break;
                        case 'f': value.push_back(L'\f'); break;
                        case 'n': value.push_back(L'\n'); break;
                        case 'r': value.push_back(L'\r'); break;
                        case 't': value.push_back(L'\t'); break;
                        case 'u':
                        {
                            unsigned cp = 0;
                            if (!Hex4(cp))
                                return false;
                            if (cp >= 0xD800 && cp <= 0xDBFF && pos_ + 1 < text_.size() &&
                                text_[pos_] == '\\' && text_[pos_ + 1] == 'u')
                            {
                                pos_ += 2;
                                unsigned low = 0;
                                if (!Hex4(low))
                                    return false;
                                cp = (low >= 0xDC00 && low <= 0xDFFF)
                                         ? 0x10000 + ((cp - 0xD800) << 10) + (low - 0xDC00)
                                         : 0xFFFD;
                            }
                            else if (cp >= 0xD800 && cp <= 0xDFFF)
                            {
                                cp = 0xFFFD;
                            }
                            AppendUtf8CodePoint(value, cp);
                            break;
                        }
                        default:
                            return Fail(L"invalid escape");
                        }
                        continue;
                    }
                    if (static_cast<unsigned char>(c) < 0x20)
                        return Fail(L"control character in string");
                    if (static_cast<unsigned char>(c) >= 0x80)
                    {
                        const size_t begin = pos_;
                        while (pos_ < text_.size() &&
                               static_cast<unsigned char>(text_[pos_]) >= 0x80)
                            ++pos_;
                        const std::wstring chunk = FromUtf8(text_.substr(begin, pos_ - begin));
                        if (chunk.empty())
                            return Fail(L"invalid UTF-8 in string");
                        value += chunk;
                        continue;
                    }
                    value.push_back(static_cast<wchar_t>(static_cast<unsigned char>(c)));
                    ++pos_;
                }
                return Fail(L"unterminated string");
            }

            bool Array(J& out, int depth)
            {
                ++pos_; // '['
                out.k = J::K::Arr;
                Space();
                if (Take(']'))
                    return true;
                for (;;)
                {
                    J item;
                    if (!Value(item, depth + 1))
                        return false;
                    out.a.push_back(std::move(item));
                    Space();
                    if (Take(','))
                        continue;
                    if (Take(']'))
                        return true;
                    return Fail(L"expected ',' or ']'");
                }
            }

            bool Object(J& out, int depth)
            {
                ++pos_; // '{'
                out.k = J::K::Obj;
                Space();
                if (Take('}'))
                    return true;
                for (;;)
                {
                    Space();
                    if (pos_ >= text_.size() || text_[pos_] != '"')
                        return Fail(L"object key must be a string");
                    J key;
                    if (!String(key))
                        return false;
                    Space();
                    if (!Take(':'))
                        return Fail(L"expected ':'");
                    J value;
                    if (!Value(value, depth + 1))
                        return false;
                    if (!out.o.emplace(key.s, std::move(value)).second)
                        return Fail(L"duplicate object key");
                    Space();
                    if (Take(','))
                        continue;
                    if (Take('}'))
                        return true;
                    return Fail(L"expected ',' or '}'");
                }
            }
        };

        bool NoExtra(const J& obj, const wchar_t* where,
                     std::initializer_list<const wchar_t*> allowed, std::wstring* error)
        {
            if (obj.k != J::K::Obj)
            {
                Err(error, std::wstring(where) + L" must be an object");
                return false;
            }
            for (const auto& [key, value] : obj.o)
            {
                (void)value;
                bool found = false;
                for (const auto* a : allowed)
                {
                    if (key == a)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    Err(error, std::wstring(L"unknown field ") + where + L"." + key);
                    return false;
                }
            }
            return true;
        }

        bool ReadStr(const J& obj, const wchar_t* key, const wchar_t* where, bool required,
                     bool allowNull, std::wstring& out, std::wstring* error)
        {
            const J* v = obj.Get(key);
            if (!v)
            {
                if (required)
                {
                    Err(error, std::wstring(where) + L"." + key + L" is required");
                    return false;
                }
                return true;
            }
            if (v->k == J::K::Null && allowNull && !required)
                return true;
            if (v->k != J::K::Str)
            {
                Err(error, std::wstring(where) + L"." + key + L" must be a string");
                return false;
            }
            out = v->s;
            return true;
        }

        bool ReadBool(const J& obj, const wchar_t* key, const wchar_t* where, bool& out,
                      std::wstring* error)
        {
            const J* v = obj.Get(key);
            if (!v)
                return true;
            if (v->k != J::K::Bool)
            {
                Err(error, std::wstring(where) + L"." + key + L" must be a boolean");
                return false;
            }
            out = v->b;
            return true;
        }

        bool ReadInt(const J& obj, const wchar_t* key, const wchar_t* where, int lo, int hi,
                     bool& present, int& out, std::wstring* error)
        {
            const J* v = obj.Get(key);
            present = false;
            if (!v)
                return true;
            if (v->k != J::K::Num || v->n != std::floor(v->n) || v->n < lo || v->n > hi)
            {
                Err(error, std::wstring(where) + L"." + key + L" must be an integer " +
                              std::to_wstring(lo) + L".." + std::to_wstring(hi));
                return false;
            }
            present = true;
            out = static_cast<int>(v->n);
            return true;
        }

        bool FromJsonCaller(const J& obj, GlassPatchCaller& out, std::wstring* error)
        {
            if (!NoExtra(obj, L"caller", { L"module", L"match", L"maxDepth" }, error))
                return false;
            if (!ReadStr(obj, L"module", L"caller", true, false, out.module, error))
                return false;
            std::wstring match = L"direct";
            if (!ReadStr(obj, L"match", L"caller", false, true, match, error))
                return false;
            if (Ci(match, L"direct"))
                out.match = GlassPatchCallerMatch::Direct;
            else if (Ci(match, L"stack"))
                out.match = GlassPatchCallerMatch::Stack;
            else
            {
                Err(error, L"caller.match must be 'direct' or 'stack'");
                return false;
            }
            out.maxDepth = 8;
            bool present = false;
            int depth = 8;
            if (!ReadInt(obj, L"maxDepth", L"caller", 1, kMaxCallerDepth, present, depth, error))
                return false;
            if (present)
                out.maxDepth = depth;
            if (out.match == GlassPatchCallerMatch::Direct)
                out.maxDepth = 8;
            return true;
        }

        bool FromJsonConditions(const J& obj, GlassPatchHookConditions& out,
                                std::wstring* error)
        {
            if (!NoExtra(obj, L"hook.conditions",
                         { L"requireFlag", L"forbidFlag", L"themePart", L"themeState",
                           L"opaqueFill", L"clipOffset", L"glyphIndexUseWindowText" }, error))
                return false;
            bool present = false;
            int value = 0;
            if (!ReadInt(obj, L"requireFlag", L"hook.conditions", 0, 0x7FFFFFFF, present, value, error))
                return false;
            if (present)
                out.requireFlag = static_cast<UINT>(value);
            if (!ReadInt(obj, L"forbidFlag", L"hook.conditions", 0, 0x7FFFFFFF, present, value, error))
                return false;
            if (present)
                out.forbidFlag = static_cast<UINT>(value);
            if (!ReadInt(obj, L"themePart", L"hook.conditions", -1, 0xFFFF, present, value, error))
                return false;
            if (present)
                out.themePart = value;
            if (!ReadInt(obj, L"themeState", L"hook.conditions", -1, 0xFFFF, present, value, error))
                return false;
            if (present)
                out.themeState = value;
            std::wstring fill;
            if (!ReadStr(obj, L"opaqueFill", L"hook.conditions", false, true, fill, error))
                return false;
            if (Ci(fill, L"blackness"))
                out.opaqueFill = GlassPatchOpaqueFill::Blackness;
            else if (Ci(fill, L"highlight"))
                out.opaqueFill = GlassPatchOpaqueFill::Highlight;
            else if (!fill.empty())
            {
                Err(error, L"hook.conditions.opaqueFill must be 'blackness' or 'highlight'");
                return false;
            }
            const J* clip = obj.Get(L"clipOffset");
            if (clip)
            {
                if (clip->k != J::K::Arr || clip->a.size() != 2)
                {
                    Err(error, L"hook.conditions.clipOffset must be [dx, dy]");
                    return false;
                }
                for (size_t i = 0; i < 2; ++i)
                {
                    const J& item = clip->a[i];
                    if (item.k != J::K::Num || item.n != std::floor(item.n) || item.n < -64 || item.n > 64)
                    {
                        Err(error, L"hook.conditions.clipOffset components must be integers -64..64");
                        return false;
                    }
                    (i == 0 ? out.clipDx : out.clipDy) = static_cast<int>(item.n);
                }
            }
            return ReadBool(obj, L"glyphIndexUseWindowText", L"hook.conditions",
                            out.glyphIndexUseWindowText, error);
        }

        bool FromJsonHook(const J& obj, GlassPatchHookRole role, GlassPatchHook& out,
                          std::wstring* error)
        {
            if (role == GlassPatchHookRole::Background)
            {
                if (!NoExtra(obj, L"hook", { L"api", L"mode", L"caller", L"conditions" }, error))
                    return false;
            }
            else if (!NoExtra(obj, L"hook", { L"api", L"mode", L"caller", L"conditions" }, error))
            {
                return false;
            }

            out.role = role;
            if (!ReadStr(obj, L"api", L"hook", true, false, out.api, error))
                return false;
            const GlassPatchHookSpec* spec = FindSpec(out.api);
            if (!spec)
            {
                Err(error, L"unknown hook api: " + out.api);
                return false;
            }
            if (spec->role != role)
            {
                Err(error, L"hook api has a different role in the catalog: " + out.api);
                return false;
            }
            if (role == GlassPatchHookRole::Background)
            {
                std::wstring mode;
                if (!ReadStr(obj, L"mode", L"hook", true, false, mode, error))
                    return false;
                if (!IsValidGlassPatchBackgroundMode(mode))
                {
                    Err(error, L"hook.mode must be 'opaqueBlack' or 'alphaBrush'");
                    return false;
                }
                out.mode = Ci(mode, L"alphaBrush") ? GlassPatchBackgroundMode::AlphaBrush
                                                   : GlassPatchBackgroundMode::OpaqueBlack;
                if (out.mode == GlassPatchBackgroundMode::AlphaBrush && !spec->supportsAlphaBrush)
                {
                    Err(error, L"hook api does not support alphaBrush: " + out.api);
                    return false;
                }
                if (out.mode == GlassPatchBackgroundMode::OpaqueBlack && !spec->supportsOpaqueBlack)
                {
                    Err(error, L"hook api does not support opaqueBlack: " + out.api);
                    return false;
                }
            }
            if (role == GlassPatchHookRole::Text)
            {
                std::wstring mode;
                const J* modeNode = obj.Get(L"mode");
                if (modeNode)
                {
                    if (!ReadStr(obj, L"mode", L"hook", true, false, mode, error))
                        return false;
                    if (!Ci(mode, L"alphaText"))
                    {
                        Err(error, L"text hook.mode must be 'alphaText'");
                        return false;
                    }
                    if (!spec->supportsAlphaText)
                    {
                        Err(error, L"hook api does not support alphaText: " + out.api);
                        return false;
                    }
                    out.alphaText = true;
                }
            }
            const J* conditions = obj.Get(L"conditions");
            if (conditions)
            {
                if (conditions->k != J::K::Obj ||
                    !FromJsonConditions(*conditions, out.conditions, error))
                    return false;
            }
            const J* caller = obj.Get(L"caller");
            if (!caller)
            {
                Err(error, L"hook.caller is required");
                return false;
            }
            return FromJsonCaller(*caller, out.caller, error);
        }

        bool FromJsonHooks(const J& obj, std::vector<GlassPatchHook>& hooks, std::wstring* error)
        {
            if (!NoExtra(obj, L"hooks", { L"background", L"text" }, error))
                return false;
            auto group = [&](const wchar_t* key, GlassPatchHookRole role) -> bool
            {
                const J* arr = obj.Get(key);
                if (!arr)
                    return true;
                if (arr->k != J::K::Arr)
                {
                    Err(error, std::wstring(L"hooks.") + key + L" must be an array");
                    return false;
                }
                for (const J& item : arr->a)
                {
                    GlassPatchHook hook;
                    if (!FromJsonHook(item, role, hook, error))
                        return false;
                    hooks.push_back(std::move(hook));
                }
                return true;
            };
            return group(L"background", GlassPatchHookRole::Background) &&
                   group(L"text", GlassPatchHookRole::Text);
        }

        bool FromJsonMatch(const J& obj, GlassPatchMatch& out, std::wstring* error)
        {
            if (!NoExtra(obj, L"match",
                         { L"class", L"match", L"parentClass", L"popup", L"styleMask" }, error))
                return false;
            if (!ReadStr(obj, L"class", L"match", true, false, out.cls, error))
                return false;
            std::wstring cm = L"exact";
            if (!ReadStr(obj, L"match", L"match", false, true, cm, error))
                return false;
            if (Ci(cm, L"exact"))
                out.classMatch = GlassPatchClassMatch::Exact;
            else if (Ci(cm, L"prefix"))
                out.classMatch = GlassPatchClassMatch::Prefix;
            else
            {
                Err(error, L"match.match must be 'exact' or 'prefix'");
                return false;
            }
            if (!ReadStr(obj, L"parentClass", L"match", false, true, out.parentClass, error))
                return false;
            if (const J* popup = obj.Get(L"popup"))
            {
                if (popup->k != J::K::Bool)
                {
                    Err(error, L"match.popup must be a boolean");
                    return false;
                }
                out.hasPopup = true;
                out.popup = popup->b;
            }
            if (const J* mask = obj.Get(L"styleMask"))
            {
                if (mask->k == J::K::Str)
                {
                    if (!ParseGlassPatchStyleMask(mask->s, out.styleMask))
                    {
                        Err(error, L"invalid match.styleMask string");
                        return false;
                    }
                }
                else if (mask->k == J::K::Num && mask->n >= 0 && mask->n <= 4294967295.0 &&
                         mask->n == std::floor(mask->n))
                {
                    out.styleMask = static_cast<UINT>(mask->n);
                }
                else
                {
                    Err(error, L"match.styleMask must be a string or 32-bit integer");
                    return false;
                }
                out.hasStyleMask = true;
            }
            return true;
        }

        bool FromJsonRule(const J& obj, GlassPatchRule& out, std::wstring* error)
        {
            if (!NoExtra(obj, L"rule",
                         { L"match", L"classify", L"hooks", L"origin", L"verified" },
                         error))
                return false;
            const J* match = obj.Get(L"match");
            if (!match)
            {
                Err(error, L"rule.match is required");
                return false;
            }
            if (!FromJsonMatch(*match, out.match, error))
                return false;

            const J* classify = obj.Get(L"classify");
            if (!classify)
            {
                Err(error, L"rule.classify is required");
                return false;
            }
            if (!NoExtra(*classify, L"classify", { L"role", L"kind" }, error))
                return false;
            if (!ReadStr(*classify, L"role", L"classify", true, false, out.classify.role, error) ||
                !ReadStr(*classify, L"kind", L"classify", true, false, out.classify.kind, error))
                return false;

            const J* hooks = obj.Get(L"hooks");
            if (!hooks)
            {
                Err(error, L"rule.hooks is required (use empty arrays)");
                return false;
            }
            if (!FromJsonHooks(*hooks, out.hooks, error))
                return false;

            if (!ReadStr(obj, L"origin", L"rule", false, true, out.origin, error))
                return false;
            if (!ReadBool(obj, L"verified", L"rule", out.verified, error))
                return false;
            return true;
        }

        bool FromJsonProcess(const J& obj, GlassPatchProcess& out, std::wstring* error)
        {
            if (!NoExtra(obj, L"process",
                         { L"exe", L"arch", L"product", L"version", L"sha256" }, error))
                return false;
            if (!ReadStr(obj, L"exe", L"process", true, false, out.exe, error) ||
                !ReadStr(obj, L"arch", L"process", false, true, out.arch, error) ||
                !ReadStr(obj, L"product", L"process", false, true, out.product, error) ||
                !ReadStr(obj, L"sha256", L"process", false, true, out.sha256, error))
                return false;
            if (const J* ver = obj.Get(L"version"))
            {
                if (!NoExtra(*ver, L"process.version", { L"min", L"max" }, error))
                    return false;
                if (!ReadStr(*ver, L"min", L"process.version", false, true, out.versionMin, error) ||
                    !ReadStr(*ver, L"max", L"process.version", false, true, out.versionMax, error))
                    return false;
            }
            return true;
        }

        bool FromJson(const J& root, GlassPatchDocument& doc, std::wstring* error)
        {
            if (!NoExtra(root, L"root",
                         { L"schema", L"arch", L"id", L"name", L"description", L"scope", L"process",
                           L"rules", L"notes" }, error))
                return false;
            const J* schema = root.Get(L"schema");
            if (!schema || schema->k != J::K::Str || schema->s != L"glasspatch/1")
            {
                Err(error, L"schema must be \"glasspatch/1\"");
                return false;
            }
            if (!ReadStr(root, L"arch", L"root", true, false, doc.arch, error))
                return false;
            if (!ReadStr(root, L"id", L"root", true, false, doc.id, error) ||
                !ReadStr(root, L"name", L"root", true, false, doc.name, error) ||
                !ReadStr(root, L"description", L"root", false, true, doc.description, error) ||
                !ReadStr(root, L"notes", L"root", false, true, doc.notes, error))
                return false;

            std::wstring scope;
            if (!ReadStr(root, L"scope", L"root", true, false, scope, error))
                return false;
            if (Ci(scope, L"all"))
                doc.scope = GlassPatchScope::All;
            else if (Ci(scope, L"process"))
                doc.scope = GlassPatchScope::Process;
            else
            {
                Err(error, L"scope must be 'all' or 'process'");
                return false;
            }

            if (const J* process = root.Get(L"process"))
            {
                if (process->k != J::K::Null && !FromJsonProcess(*process, doc.process, error))
                    return false;
            }

            const J* rules = root.Get(L"rules");
            if (!rules || rules->k != J::K::Arr)
            {
                Err(error, L"rules must be an array");
                return false;
            }
            for (const J& item : rules->a)
            {
                GlassPatchRule rule;
                if (!FromJsonRule(item, rule, error))
                    return false;
                doc.rules.push_back(std::move(rule));
            }

            if (!ValidateGlassPatchDocument(doc, error))
                return false;
            return true;
        }

        // ── Сериализация ─────────────────────────────────────────────────────
        std::string ToUtf8(std::wstring_view text)
        {
            if (text.empty())
                return {};
            const int need = WideCharToMultiByte(
                CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
            if (need <= 0)
                return {};
            std::string out(static_cast<size_t>(need), '\0');
            WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()),
                                out.data(), need, nullptr, nullptr);
            return out;
        }

        void Quote(std::string& out, std::wstring_view text)
        {
            const std::string u = ToUtf8(text);
            out.push_back('"');
            for (const char c : u)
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
                        char hex[8]{};
                        snprintf(hex, sizeof(hex), "\\u%04x", static_cast<unsigned char>(c));
                        out += hex;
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

        void EmitCaller(std::string& out, const GlassPatchCaller& caller)
        {
            out += "{ \"module\": ";
            Quote(out, caller.module);
            out += ", \"match\": ";
            Quote(out, GlassPatchCallerMatchName(caller.match));
            if (caller.match == GlassPatchCallerMatch::Stack)
                out += ", \"maxDepth\": " + std::to_string(caller.maxDepth);
            out += " }";
        }

        bool ConditionsDefault(const GlassPatchHookConditions& c)
        {
            return c.requireFlag == 0 && c.forbidFlag == 0 && c.themePart < 0 &&
                   c.themeState < 0 && c.opaqueFill == GlassPatchOpaqueFill::None &&
                   c.clipDx == 0 && c.clipDy == 0 && !c.glyphIndexUseWindowText;
        }

        void EmitConditions(std::string& out, const GlassPatchHookConditions& c)
        {
            if (ConditionsDefault(c))
                return;
            out += ", \"conditions\": {";
            bool first = true;
            auto add = [&](const std::string& piece) {
                out += first ? " " : ", ";
                first = false;
                out += piece;
            };
            if (c.requireFlag)
                add("\"requireFlag\": " + std::to_string(c.requireFlag));
            if (c.forbidFlag)
                add("\"forbidFlag\": " + std::to_string(c.forbidFlag));
            if (c.themePart >= 0)
                add("\"themePart\": " + std::to_string(c.themePart));
            if (c.themeState >= 0)
                add("\"themeState\": " + std::to_string(c.themeState));
            if (c.opaqueFill == GlassPatchOpaqueFill::Blackness)
                add("\"opaqueFill\": \"blackness\"");
            else if (c.opaqueFill == GlassPatchOpaqueFill::Highlight)
                add("\"opaqueFill\": \"highlight\"");
            if (c.clipDx != 0 || c.clipDy != 0)
                add("\"clipOffset\": [" + std::to_string(c.clipDx) + ", " +
                    std::to_string(c.clipDy) + "]");
            if (c.glyphIndexUseWindowText)
                add("\"glyphIndexUseWindowText\": true");
            out += " }";
        }

        std::wstring RootDir()
        {
            wchar_t base[MAX_PATH]{};
            const DWORD len = GetEnvironmentVariableW(L"LOCALAPPDATA", base, MAX_PATH);
            if (len == 0 || len >= MAX_PATH)
                return {};
            std::wstring root(base);
            root += L"\\GlassPlatform";
            CreateDirectoryW(root.c_str(), nullptr);
            return root;
        }

        std::wstring EnsureSubdir(const std::wstring& relative)
        {
            std::wstring root = RootDir();
            if (root.empty())
                return {};
            size_t pos = 0;
            while (pos <= relative.size())
            {
                const size_t slash = relative.find(L'\\', pos);
                root += L"\\";
                root += relative.substr(pos, slash == std::wstring::npos ? std::wstring::npos
                                                                         : slash - pos);
                CreateDirectoryW(root.c_str(), nullptr);
                if (slash == std::wstring::npos)
                    break;
                pos = slash + 1;
            }
            return root;
        }
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Справочники и каталог хуков
    // ═════════════════════════════════════════════════════════════════════════

    const std::vector<GlassPatchHookSpec>& GlassPatchHookCatalog()
    {
        // Только API с реальным IAT-слотом Root-хуков GlassCore (этап IAT-only).
        static const std::vector<GlassPatchHookSpec> kCatalog = {
            { L"user32!FillRect", GlassPatchHookRole::Background, true, true, false },
            { L"gdi32!PatBlt", GlassPatchHookRole::Background, true, false, false },
            { L"user32!DrawTextW", GlassPatchHookRole::Text, false, false, true },
            { L"user32!DrawTextExW", GlassPatchHookRole::Text, false, false, true },
            { L"gdi32!TextOutW", GlassPatchHookRole::Text, false, false, true },
            { L"gdi32!ExtTextOutW", GlassPatchHookRole::Text, false, false, true },
            { L"uxtheme!DrawThemeTextEx", GlassPatchHookRole::Text, false, false, true },
        };
        return kCatalog;
    }

    const std::vector<std::wstring>& GlassPatchRoleNames()
    {
        static const std::vector<std::wstring> kNames = {
            L"Root", L"Popup", L"Control", L"Tray", L"Special", L"Ignored",
        };
        return kNames;
    }

    const std::vector<std::wstring>& GlassPatchKindNames()
    {
        static const std::vector<std::wstring> kNames = {
            L"Unknown", L"Button", L"Static", L"Edit", L"RichEdit20W", L"RichEdit50W",
            L"ListBox", L"ComboBox", L"ComboBoxEx32", L"ListView", L"TreeView", L"TabControl",
            L"ProgressBar", L"StatusBar", L"TrackBar", L"UpDown", L"Header", L"Animate",
            L"ScrollBar", L"DateTimePicker", L"MonthCal", L"ReBar", L"CoolBar", L"ToolBar",
            L"DirectUI", L"NetUI", L"NetUiToolWindow", L"AMCCustomTab", L"DelphiContainer",
            L"GenericContainer", L"WinForms_Button", L"WinForms_Static", L"WinForms_Edit",
            L"WinForms_RichEdit20W", L"WinForms_RichEdit50W", L"WinForms_ListBox",
            L"WinForms_ListView", L"WinForms_TabControl", L"WinForms_DateTimePicker",
            L"WinForms_ComboBox", L"WinForms_Window", L"Atl_Edit", L"Atl_ToolBar",
            L"Atl_ListBox", L"Wtl_SearchBand", L"WinUiDesktopBridge", L"WinUiContentBridge",
            L"WinUiPopupBridge", L"ListviewPopup", L"ViewControl", L"ComboLBox",
            L"InternetExplorer_Server", L"ShellTray", L"ShellNotificationCore",
            L"ShellStartMenuCore", L"NativeTopLevelRoot", L"FileExplorerShellRoot",
            L"FileExplorerIslandContainer", L"PopupMenu", L"PopupTooltip", L"PopupGeneric",
            L"Wtl_PropertyGrid", L"Wtl_InplacePropertyEdit",
            L"Wtl_InplacePropertyList", L"Wtl_SplitterWindow",
        };
        return kNames;
    }

    bool IsValidGlassPatchRole(std::wstring_view name)
    {
        for (const auto& n : GlassPatchRoleNames())
        {
            if (Ci(name, n))
                return true;
        }
        return false;
    }

    bool IsValidGlassPatchKind(std::wstring_view name)
    {
        for (const auto& n : GlassPatchKindNames())
        {
            if (Ci(name, n))
                return true;
        }
        return false;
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

    bool IsValidGlassPatchBackgroundMode(std::wstring_view name)
    {
        return Ci(name, L"opaqueBlack") || Ci(name, L"alphaBrush");
    }

    bool IsValidGlassPatchCallerMatch(std::wstring_view name)
    {
        return Ci(name, L"direct") || Ci(name, L"stack");
    }

    bool ParseGlassPatchStyleMask(std::wstring_view text, UINT& outMask)
    {
        if (text.empty())
            return false;
        static const struct { const wchar_t* name; UINT mask; } kNames[] = {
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
        for (const auto& entry : kNames)
        {
            if (Ci(text, entry.name))
            {
                outMask = entry.mask;
                return true;
            }
        }
        const std::wstring copy(text);
        wchar_t* end = nullptr;
        errno = 0;
        const unsigned long long value = wcstoull(copy.c_str(), &end, 0);
        if (errno != 0 || !end || *end != L'\0' || end == copy.c_str() || value > 0xFFFFFFFFull)
            return false;
        outMask = static_cast<UINT>(value);
        return true;
    }

    std::vector<GlassPatchHook> DefaultGlassPatchHooks(
        std::wstring_view kind, const std::wstring& callerModule)
    {
        if (!ValidModule(callerModule) || !IsPresetKind(kind))
            return {};
        GlassPatchCaller caller;
        caller.module = callerModule;
        std::vector<GlassPatchHook> hooks;
        hooks.push_back({ L"user32!FillRect", GlassPatchHookRole::Background,
                          GlassPatchBackgroundMode::OpaqueBlack, caller });
        if (Ci(kind, L"Wtl_PropertyGrid"))
        {
            // BWM-эквивалент PropertyGrid: alphaText + условия по API.
            GlassPatchHookConditions ext;
            ext.forbidFlag = ETO_IGNORELANGUAGE;
            ext.opaqueFill = GlassPatchOpaqueFill::Blackness;
            ext.clipDx = 2;
            ext.clipDy = 1;
            ext.glyphIndexUseWindowText = true;
            GlassPatchHookConditions draw;
            draw.forbidFlag = DT_CALCRECT;
            draw.opaqueFill = GlassPatchOpaqueFill::Highlight;
            auto textHook = [&](const wchar_t* api, const GlassPatchHookConditions& c) {
                GlassPatchHook h;
                h.api = api;
                h.role = GlassPatchHookRole::Text;
                h.caller = caller;
                h.alphaText = true;
                h.conditions = c;
                hooks.push_back(std::move(h));
            };
            textHook(L"gdi32!ExtTextOutW", ext);
            textHook(L"user32!DrawTextW", draw);
            textHook(L"user32!DrawTextExW", draw);
            textHook(L"uxtheme!DrawThemeTextEx", {});
            return hooks;
        }
        for (const wchar_t* api : { L"gdi32!ExtTextOutW", L"uxtheme!DrawThemeTextEx",
                                    L"user32!DrawTextExW", L"user32!DrawTextW", L"gdi32!TextOutW" })
        {
            hooks.push_back({ api, GlassPatchHookRole::Text,
                              GlassPatchBackgroundMode::OpaqueBlack, caller });
        }
        return hooks;
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Каталоги на диске
    // ═════════════════════════════════════════════════════════════════════════

    static const wchar_t* CurrentPatchArch() noexcept
    {
#if defined(_WIN64)
        return L"x64";
#else
        return L"x86";
#endif
    }

    std::wstring GlassPatchEnabledDirectory()
    {
        return EnsureSubdir(std::wstring(L"Patches\\Enabled\\") + CurrentPatchArch());
    }

    std::wstring GlassPatchLocalDirectory()
    {
        return EnsureSubdir(std::wstring(L"Patches\\Local\\") + CurrentPatchArch());
    }

    std::wstring GlassPatchCacheDirectory()
    {
        return EnsureSubdir(L"Cache\\Resources\\Patches");
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Проверка
    // ═════════════════════════════════════════════════════════════════════════

    bool ValidateGlassPatchDocument(const GlassPatchDocument& doc, std::wstring* error)
    {
        if (doc.schema != 1)
        {
            Err(error, L"unsupported schema version");
            return false;
        }
        if (!Ci(doc.arch, L"x64") && !Ci(doc.arch, L"x86"))
        {
            Err(error, L"arch must be 'x64' or 'x86'");
            return false;
        }
        if (!ValidId(doc.id))
        {
            Err(error, L"id must match [A-Za-z0-9][A-Za-z0-9._-]{0,79}");
            return false;
        }
        if (doc.name.empty() || doc.name.size() > 120)
        {
            Err(error, L"name is required (1..120 characters)");
            return false;
        }
        if (doc.description.size() > 1000 || doc.notes.size() > 4000)
        {
            Err(error, L"description/notes are too long");
            return false;
        }
        if (doc.scope == GlassPatchScope::Process)
        {
            if (!ValidModule(doc.process.exe))
            {
                Err(error, L"process.exe is required for scope 'process'");
                return false;
            }
            if (!doc.process.arch.empty() && !Ci(doc.process.arch, L"x64") &&
                !Ci(doc.process.arch, L"x86") && !Ci(doc.process.arch, L"any"))
            {
                Err(error, L"process.arch must be x64, x86 or any");
                return false;
            }
            if (!doc.process.arch.empty() && !Ci(doc.process.arch, L"any") &&
                !Ci(doc.process.arch, doc.arch))
            {
                Err(error, L"process.arch must match patch arch");
                return false;
            }
            if (doc.process.product.size() > 256)
            {
                Err(error, L"process.product is too long");
                return false;
            }
            if ((!doc.process.versionMin.empty() && !ValidVersion(doc.process.versionMin)) ||
                (!doc.process.versionMax.empty() && !ValidVersion(doc.process.versionMax)))
            {
                Err(error, L"process.version.min/max must be numeric versions");
                return false;
            }
            if (!doc.process.sha256.empty() && !ValidHex64(doc.process.sha256))
            {
                Err(error, L"process.sha256 must be 64 hex characters");
                return false;
            }
        }
        else if (!doc.process.exe.empty() || !doc.process.arch.empty() ||
                 !doc.process.product.empty() || !doc.process.versionMin.empty() ||
                 !doc.process.versionMax.empty() || !doc.process.sha256.empty())
        {
            Err(error, L"process must be null for scope 'all'");
            return false;
        }

        if (doc.rules.empty() || doc.rules.size() > kMaxRules)
        {
            Err(error, L"rules must contain 1..128 entries");
            return false;
        }
        for (const auto& rule : doc.rules)
        {
            if (!ValidClass(rule.match.cls))
            {
                Err(error, L"match.class is required (max 256 characters)");
                return false;
            }
            if (!rule.match.parentClass.empty() && !ValidClass(rule.match.parentClass))
            {
                Err(error, L"match.parentClass is invalid");
                return false;
            }
            if (!IsValidGlassPatchRole(rule.classify.role))
            {
                Err(error, L"unknown WindowRole in classify.role");
                return false;
            }
            if (!IsValidGlassPatchKind(rule.classify.kind))
            {
                Err(error, L"unknown ControlKind in classify.kind");
                return false;
            }
            if (!Ci(rule.origin, L"auto") && !Ci(rule.origin, L"manual"))
            {
                Err(error, L"rule.origin must be 'auto' or 'manual'");
                return false;
            }
            if (rule.hooks.size() > kMaxHooks)
            {
                Err(error, L"too many hooks in a rule");
                return false;
            }

            size_t bg = 0;
            size_t txt = 0;
            for (size_t i = 0; i < rule.hooks.size(); ++i)
            {
                const auto& hook = rule.hooks[i];
                const GlassPatchHookSpec* spec = FindSpec(hook.api);
                if (!spec)
                {
                    Err(error, L"unknown hook api: " + hook.api);
                    return false;
                }
                if (spec->role != hook.role)
                {
                    Err(error, L"hook api has a different role in the catalog: " + hook.api);
                    return false;
                }
                if (hook.role == GlassPatchHookRole::Background)
                {
                    if (++bg > kMaxHooksPerGroup)
                    {
                        Err(error, L"too many background hooks");
                        return false;
                    }
                    if (hook.mode == GlassPatchBackgroundMode::OpaqueBlack &&
                        !spec->supportsOpaqueBlack)
                    {
                        Err(error, L"hook api does not support opaqueBlack: " + hook.api);
                        return false;
                    }
                    if (hook.mode == GlassPatchBackgroundMode::AlphaBrush &&
                        !spec->supportsAlphaBrush)
                    {
                        Err(error, L"hook api does not support alphaBrush: " + hook.api);
                        return false;
                    }
                }
                else if (++txt > kMaxHooksPerGroup)
                {
                    Err(error, L"too many text hooks");
                    return false;
                }
                if (hook.role == GlassPatchHookRole::Text && hook.alphaText &&
                    !spec->supportsAlphaText)
                {
                    Err(error, L"hook api does not support alphaText: " + hook.api);
                    return false;
                }
                if (hook.conditions.themePart < -1 || hook.conditions.themePart > 0xFFFF ||
                    hook.conditions.themeState < -1 || hook.conditions.themeState > 0xFFFF)
                {
                    Err(error, L"hook.conditions themePart/themeState out of range");
                    return false;
                }
                if (hook.conditions.clipDx < -64 || hook.conditions.clipDx > 64 ||
                    hook.conditions.clipDy < -64 || hook.conditions.clipDy > 64)
                {
                    Err(error, L"hook.conditions.clipOffset out of range");
                    return false;
                }
                if (!ValidModule(hook.caller.module))
                {
                    Err(error, L"caller.module must be a module basename (no path)");
                    return false;
                }
                if (hook.caller.maxDepth < 1 || hook.caller.maxDepth > kMaxCallerDepth)
                {
                    Err(error, L"caller.maxDepth must be 1..32");
                    return false;
                }
                for (size_t j = 0; j < i; ++j)
                {
                    const auto& other = rule.hooks[j];
                    if (Ci(other.api, hook.api) &&
                        Ci(other.caller.module, hook.caller.module) &&
                        other.caller.match == hook.caller.match)
                    {
                        Err(error, L"duplicate hook api/caller selector: " + hook.api);
                        return false;
                    }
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
        if (!Ci(doc.process.exe, exeBase))
            return false;
        return doc.process.arch.empty() || Ci(doc.process.arch, L"any") ||
               Ci(doc.process.arch, arch);
    }

    // ═════════════════════════════════════════════════════════════════════════
    //  Публичный JSON
    // ═════════════════════════════════════════════════════════════════════════

    bool ParseGlassPatchJson(std::string_view utf8, GlassPatchDocument& out, std::wstring* error)
    {
        if (utf8.size() > kMaxBytes)
        {
            Err(error, L"patch file is too large");
            return false;
        }
        Reader reader(utf8);
        J root;
        if (!reader.Parse(root))
        {
            Err(error, reader.Error().empty() ? L"invalid JSON" : reader.Error());
            return false;
        }
        GlassPatchDocument doc;
        if (!FromJson(root, doc, error))
            return false;
        out = std::move(doc);
        return true;
    }

    std::string SerializeGlassPatchJson(const GlassPatchDocument& doc)
    {
        std::string out;
        out.reserve(1024);
        out += "{\n  \"schema\": \"glasspatch/1\",\n  \"arch\": ";
        Quote(out, doc.arch);
        out += ",\n  \"id\": ";
        Quote(out, doc.id);
        out += ",\n  \"name\": ";
        Quote(out, doc.name);
        if (!doc.description.empty())
        {
            out += ",\n  \"description\": ";
            Quote(out, doc.description);
        }
        out += ",\n  \"scope\": ";
        Quote(out, GlassPatchScopeName(doc.scope));
        if (doc.scope == GlassPatchScope::All)
        {
            out += ",\n  \"process\": null";
        }
        else
        {
            out += ",\n  \"process\": {\n    \"exe\": ";
            Quote(out, doc.process.exe);
            if (!doc.process.arch.empty())
            {
                out += ",\n    \"arch\": ";
                Quote(out, doc.process.arch);
            }
            if (!doc.process.product.empty())
            {
                out += ",\n    \"product\": ";
                Quote(out, doc.process.product);
            }
            if (!doc.process.versionMin.empty() || !doc.process.versionMax.empty())
            {
                out += ",\n    \"version\": {";
                bool first = true;
                if (!doc.process.versionMin.empty())
                {
                    out += " \"min\": ";
                    Quote(out, doc.process.versionMin);
                    first = false;
                }
                if (!doc.process.versionMax.empty())
                {
                    if (!first)
                        out += ",";
                    out += " \"max\": ";
                    Quote(out, doc.process.versionMax);
                }
                out += " }";
            }
            if (!doc.process.sha256.empty())
            {
                out += ",\n    \"sha256\": ";
                Quote(out, doc.process.sha256);
            }
            out += "\n  }";
        }

        out += ",\n  \"rules\": [";
        for (size_t r = 0; r < doc.rules.size(); ++r)
        {
            const auto& rule = doc.rules[r];
            out += r ? ",\n" : "\n";
            out += "    {\n      \"match\": { \"class\": ";
            Quote(out, rule.match.cls);
            out += ", \"match\": ";
            Quote(out, GlassPatchClassMatchName(rule.match.classMatch));
            if (!rule.match.parentClass.empty())
            {
                out += ", \"parentClass\": ";
                Quote(out, rule.match.parentClass);
            }
            if (rule.match.hasPopup)
                out += std::string(", \"popup\": ") + (rule.match.popup ? "true" : "false");
            if (rule.match.hasStyleMask)
                out += ", \"styleMask\": " + std::to_string(rule.match.styleMask);
            out += " },\n      \"classify\": { \"role\": ";
            Quote(out, rule.classify.role);
            out += ", \"kind\": ";
            Quote(out, rule.classify.kind);
            out += " },\n      \"hooks\": {\n        \"background\": [";

            bool firstBg = true;
            for (const auto& hook : rule.hooks)
            {
                if (hook.role != GlassPatchHookRole::Background)
                    continue;
                out += firstBg ? "\n" : ",\n";
                firstBg = false;
                out += "          { \"api\": ";
                Quote(out, hook.api);
                out += ", \"mode\": ";
                Quote(out, GlassPatchBackgroundModeName(hook.mode));
                out += ", \"caller\": ";
                EmitCaller(out, hook.caller);
                EmitConditions(out, hook.conditions);
                out += " }";
            }
            out += firstBg ? "]" : "\n        ]";
            out += ",\n        \"text\": [";

            bool firstText = true;
            for (const auto& hook : rule.hooks)
            {
                if (hook.role != GlassPatchHookRole::Text)
                    continue;
                out += firstText ? "\n" : ",\n";
                firstText = false;
                out += "          { \"api\": ";
                Quote(out, hook.api);
                if (hook.alphaText)
                    out += ", \"mode\": \"alphaText\"";
                out += ", \"caller\": ";
                EmitCaller(out, hook.caller);
                EmitConditions(out, hook.conditions);
                out += " }";
            }
            out += firstText ? "]" : "\n        ]";
            out += "\n      },\n      \"origin\": ";
            Quote(out, rule.origin);
            out += ",\n      \"verified\": ";
            out += rule.verified ? "true" : "false";
            out += "\n    }";
        }
        out += doc.rules.empty() ? "]" : "\n  ]";
        if (!doc.notes.empty())
        {
            out += ",\n  \"notes\": ";
            Quote(out, doc.notes);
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
            Err(error, L"empty path");
            return false;
        }
        std::ifstream file(path, std::ios::binary | std::ios::ate);
        if (!file)
        {
            Err(error, L"cannot open file");
            return false;
        }
        const std::streamoff size = file.tellg();
        if (size <= 0)
        {
            Err(error, L"file is empty");
            return false;
        }
        if (static_cast<unsigned long long>(size) > kMaxBytes)
        {
            Err(error, L"patch file is too large");
            return false;
        }
        file.seekg(0, std::ios::beg);
        const std::string bytes((std::istreambuf_iterator<char>(file)),
                                std::istreambuf_iterator<char>());
        return ParseGlassPatchJson(bytes, out, error);
    }

    bool SaveGlassPatchFile(const wchar_t* path, const GlassPatchDocument& doc, std::wstring* error)
    {
        if (!path || !*path)
        {
            Err(error, L"empty path");
            return false;
        }
        if (!ValidateGlassPatchDocument(doc, error))
            return false;
        const std::string bytes = SerializeGlassPatchJson(doc);
        if (bytes.size() > kMaxBytes)
        {
            Err(error, L"serialized patch is too large");
            return false;
        }

        std::wstring temp(path);
        temp += L".write.";
        temp += std::to_wstring(GetCurrentProcessId());
        temp += L".";
        temp += std::to_wstring(GetTickCount64());
        {
            std::ofstream file(temp, std::ios::binary | std::ios::trunc);
            if (!file)
            {
                Err(error, L"cannot create temporary file");
                return false;
            }
            file.write(bytes.data(), static_cast<std::streamsize>(bytes.size()));
            file.flush();
            if (!file)
            {
                file.close();
                DeleteFileW(temp.c_str());
                Err(error, L"write failed");
                return false;
            }
        }
        if (!MoveFileExW(temp.c_str(), path, MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        {
            DeleteFileW(temp.c_str());
            Err(error, L"cannot replace destination file");
            return false;
        }
        return true;
    }
}
