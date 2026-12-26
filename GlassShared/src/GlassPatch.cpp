#include "SharedPch.h"

#include <GlassPatch.h>
#include <GlassPatchApiCatalog.h>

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

        bool ValidClass(std::wstring_view text) noexcept
        {
            return !text.empty() && text.size() <= 256 &&
                   std::none_of(text.begin(), text.end(), [](wchar_t c) { return c < 0x20; });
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
            if (!NoExtra(obj, L"caller", { L"module", L"match" }, error))
                return false;
            if (!ReadStr(obj, L"module", L"caller", true, false, out.module, error))
                return false;
            std::wstring match = L"direct";
            if (!ReadStr(obj, L"match", L"caller", false, true, match, error))
                return false;
            if (!Ci(match, L"direct"))
            {
                Err(error, L"caller.match must be 'direct' in glasspatch/2");
                return false;
            }
            out.match = GlassPatchCallerMatch::Direct;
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

        bool FromJsonHook(const J& obj, GlassPatchSessionKind session, GlassPatchHook& out,
                          std::wstring* error)
        {
            if (!NoExtra(obj, L"hook", { L"api", L"mode", L"caller", L"conditions" }, error))
                return false;
            out.session = session;
            if (!ReadStr(obj, L"api", L"hook", true, false, out.api, error))
                return false;
            const GlassPatchHookSpec* spec = GlassPatchFindHookSpec(out.api);
            if (!spec)
            {
                Err(error, L"unknown hook api: " + out.api);
                return false;
            }
            if (spec->kind == GlassPatchApiKind::Fill)
            {
                std::wstring mode;
                if (!ReadStr(obj, L"mode", L"hook", true, false, mode, error))
                    return false;
                if (Ci(mode, L"black"))
                {
                    if (!spec->supportsBlack)
                    {
                        Err(error, L"hook api does not support black: " + out.api);
                        return false;
                    }
                    out.mode = GlassPatchFillMode::Black;
                }
                else if (Ci(mode, L"opaqueBrush"))
                {
                    if (!spec->supportsOpaqueBrush)
                    {
                        Err(error, L"hook api does not support opaqueBrush: " + out.api);
                        return false;
                    }
                    out.mode = GlassPatchFillMode::OpaqueBrush;
                }
                else
                {
                    Err(error, L"hook.mode must be 'black' or 'opaqueBrush'");
                    return false;
                }
            }
            else if (obj.Get(L"mode"))
            {
                Err(error, L"text hook must not have mode (text is opaque by default)");
                return false;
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

        bool FromJsonSessions(const J& obj, std::vector<GlassPatchHook>& hooks,
                              std::wstring* error)
        {
            if (!NoExtra(obj, L"sessions",
                         { L"paint", L"postpaint", L"getdc", L"compatdc" }, error))
                return false;
            static const struct { const wchar_t* key; GlassPatchSessionKind session; } kSessions[] = {
                { L"paint", GlassPatchSessionKind::Paint },
                { L"postpaint", GlassPatchSessionKind::PostPaint },
                { L"getdc", GlassPatchSessionKind::GetDC },
                { L"compatdc", GlassPatchSessionKind::CompatDC },
            };
            for (const auto& entry : kSessions)
            {
                const J* arr = obj.Get(entry.key);
                if (!arr)
                    continue; // отсутствующий ключ — пустая сессия
                if (arr->k != J::K::Arr)
                {
                    Err(error, std::wstring(L"sessions.") + entry.key + L" must be an array");
                    return false;
                }
                for (const J& item : arr->a)
                {
                    GlassPatchHook hook;
                    if (!FromJsonHook(item, entry.session, hook, error))
                        return false;
                    hooks.push_back(std::move(hook));
                }
            }
            return true;
        }

        bool FromJsonMatch(const J& obj, GlassPatchMatch& out, std::wstring* error)
        {
            if (!NoExtra(obj, L"match",
                         { L"class", L"parentClass", L"popup", L"styleMask" }, error))
                return false;
            if (!ReadStr(obj, L"class", L"match", true, false, out.cls, error))
                return false;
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
                         { L"match", L"classify", L"sessions", L"origin", L"verified" },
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

            const J* sessions = obj.Get(L"sessions");
            if (!sessions)
            {
                Err(error, L"rule.sessions is required");
                return false;
            }
            if (!FromJsonSessions(*sessions, out.hooks, error))
                return false;

            if (!ReadStr(obj, L"origin", L"rule", false, true, out.origin, error))
                return false;
            if (!ReadBool(obj, L"verified", L"rule", out.verified, error))
                return false;
            return true;
        }

        bool FromJsonProcess(const J& obj, GlassPatchProcess& out, std::wstring* error)
        {
            if (!NoExtra(obj, L"process", { L"exe" }, error))
                return false;
            return ReadStr(obj, L"exe", L"process", true, false, out.exe, error);
        }

        bool FromJson(const J& root, GlassPatchDocument& doc, std::wstring* error)
        {
            if (!NoExtra(root, L"root",
                         { L"schema", L"id", L"name", L"description", L"scope", L"process",
                           L"rules", L"notes" }, error))
                return false;
            const J* schema = root.Get(L"schema");
            if (!schema || schema->k != J::K::Str || schema->s != L"glasspatch/2")
            {
                Err(error, L"schema must be \"glasspatch/2\"");
                return false;
            }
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

    const std::vector<std::wstring>& GlassPatchRoleNames()
    {
        static const std::vector<std::wstring> kNames = {
            L"Root", L"Popup", L"Control", L"Special", L"Other",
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
            L"Custom",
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

    const wchar_t* GlassPatchFillModeName(GlassPatchFillMode mode) noexcept
    {
        return mode == GlassPatchFillMode::OpaqueBrush ? L"opaqueBrush" : L"black";
    }

    const wchar_t* GlassPatchCallerMatchName(GlassPatchCallerMatch match) noexcept
    {
        (void)match;
        return L"direct";
    }

    const wchar_t* GlassPatchScopeName(GlassPatchScope scope) noexcept
    {
        return scope == GlassPatchScope::All ? L"all" : L"process";
    }

    bool IsValidGlassPatchFillMode(std::wstring_view name)
    {
        return Ci(name, L"black") || Ci(name, L"opaqueBrush");
    }

    bool IsValidGlassPatchCallerMatch(std::wstring_view name)
    {
        return Ci(name, L"direct");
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

    // ═════════════════════════════════════════════════════════════════════════
    //  Каталоги на диске
    // ═════════════════════════════════════════════════════════════════════════

    std::wstring GlassPatchEnabledDirectory()
    {
        return EnsureSubdir(L"Patches\\Enabled");
    }

    std::wstring GlassPatchLocalDirectory()
    {
        return EnsureSubdir(L"Patches\\Local");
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
        if (doc.schema != 2)
        {
            Err(error, L"unsupported schema version (expected glasspatch/2)");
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
        }
        else if (!doc.process.exe.empty())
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

            size_t perSession[4] = {};
            for (size_t i = 0; i < rule.hooks.size(); ++i)
            {
                const auto& hook = rule.hooks[i];
                const GlassPatchHookSpec* spec = GlassPatchFindHookSpec(hook.api);
                if (!spec)
                {
                    Err(error, L"unknown hook api: " + hook.api);
                    return false;
                }
                if (spec->kind == GlassPatchApiKind::Fill)
                {
                    if (hook.mode == GlassPatchFillMode::Black && !spec->supportsBlack)
                    {
                        Err(error, L"hook api does not support black: " + hook.api);
                        return false;
                    }
                    if (hook.mode == GlassPatchFillMode::OpaqueBrush && !spec->supportsOpaqueBrush)
                    {
                        Err(error, L"hook api does not support opaqueBrush: " + hook.api);
                        return false;
                    }
                }
                // Поля условий — только объявленные каталогом для этого API.
                const auto& c = hook.conditions;
                if ((c.requireFlag != 0 || c.forbidFlag != 0) &&
                    !(spec->conditionFields & CondFlags))
                {
                    Err(error, L"hook api does not allow flag conditions: " + hook.api);
                    return false;
                }
                if ((c.themePart >= 0 || c.themeState >= 0) &&
                    !(spec->conditionFields & CondTheme))
                {
                    Err(error, L"hook api does not allow theme conditions: " + hook.api);
                    return false;
                }
                if (c.opaqueFill != GlassPatchOpaqueFill::None &&
                    !(spec->conditionFields & CondOpaqueFill))
                {
                    Err(error, L"hook api does not allow opaqueFill: " + hook.api);
                    return false;
                }
                if ((c.clipDx != 0 || c.clipDy != 0) &&
                    !(spec->conditionFields & CondClip))
                {
                    Err(error, L"hook api does not allow clipOffset: " + hook.api);
                    return false;
                }
                if (c.glyphIndexUseWindowText &&
                    !(spec->conditionFields & CondGlyph))
                {
                    Err(error, L"hook api does not allow glyphIndexUseWindowText: " + hook.api);
                    return false;
                }
                if (c.themePart < -1 || c.themePart > 0xFFFF ||
                    c.themeState < -1 || c.themeState > 0xFFFF)
                {
                    Err(error, L"hook.conditions themePart/themeState out of range");
                    return false;
                }
                if (c.clipDx < -64 || c.clipDx > 64 || c.clipDy < -64 || c.clipDy > 64)
                {
                    Err(error, L"hook.conditions.clipOffset out of range");
                    return false;
                }
                if (!ValidModule(hook.caller.module))
                {
                    Err(error, L"caller.module must be a module basename (no path)");
                    return false;
                }
                if (++perSession[static_cast<size_t>(hook.session)] > kMaxHooksPerGroup)
                {
                    Err(error, L"too many hooks in one session");
                    return false;
                }
                for (size_t k = 0; k < i; ++k)
                {
                    const auto& other = rule.hooks[k];
                    if (other.session == hook.session && Ci(other.api, hook.api) &&
                        Ci(other.caller.module, hook.caller.module))
                    {
                        Err(error, L"duplicate hook api/caller in session: " + hook.api);
                        return false;
                    }
                }
            }
        }
        return true;
    }

    bool GlassPatchMatchesProcessIdentity(
        const GlassPatchDocument& doc, const std::wstring& exeBase)
    {
        if (doc.scope == GlassPatchScope::All)
            return true;
        return Ci(doc.process.exe, exeBase);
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
        out += "{\n  \"schema\": \"glasspatch/2\",\n  \"id\": ";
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
            out += ",\n  \"process\": { \"exe\": ";
            Quote(out, doc.process.exe);
            out += " }";
        }

        out += ",\n  \"rules\": [";
        for (size_t r = 0; r < doc.rules.size(); ++r)
        {
            const auto& rule = doc.rules[r];
            out += r ? ",\n" : "\n";
            out += "    {\n      \"match\": { \"class\": ";
            Quote(out, rule.match.cls);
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
            out += " },\n      \"sessions\": {";

            static const GlassPatchSessionKind kSessions[] = {
                GlassPatchSessionKind::Paint, GlassPatchSessionKind::PostPaint,
                GlassPatchSessionKind::GetDC, GlassPatchSessionKind::CompatDC,
            };
            bool firstSession = true;
            for (const GlassPatchSessionKind session : kSessions)
            {
                out += firstSession ? "\n        " : ",\n        ";
                firstSession = false;
                out += "\"";
                out += GlassPatchSessionName(session);
                out += "\": [";
                bool firstHook = true;
                for (const auto& hook : rule.hooks)
                {
                    if (hook.session != session)
                        continue;
                    out += firstHook ? "\n" : ",\n";
                    firstHook = false;
                    out += "          { \"api\": ";
                    Quote(out, hook.api);
                    const GlassPatchHookSpec* spec = GlassPatchFindHookSpec(hook.api);
                    if (spec && spec->kind == GlassPatchApiKind::Fill)
                    {
                        out += ", \"mode\": ";
                        Quote(out, GlassPatchFillModeName(hook.mode));
                    }
                    out += ", \"caller\": ";
                    EmitCaller(out, hook.caller);
                    EmitConditions(out, hook.conditions);
                    out += " }";
                }
                out += firstHook ? "]" : "\n        ]";
            }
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
