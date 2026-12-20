// PatchSchema: строгий (ограниченный) JSON-парсер .glasspatch без Win32 и исключений.
// C++17-clean: этот TU собирается g++ -std=c++17 -pedantic для мок-тестов
// (GlassSetup/tests/glasspatch_schema_mock.py), а в WndCompat — без PCH.
#include "PatchSchema.h"

#include <utility>

namespace WndCompat::PatchSchema
{
namespace
{
    constexpr int kMaxDepth = 32;
    constexpr std::size_t kMaxRules = 1024;
    constexpr std::size_t kMaxClassLen = 260;   // имя класса/exe (≤MAX_PATH-подобного буфера)
    constexpr std::size_t kMaxKindLen = 64;
    constexpr std::size_t kMaxMetaLen = 512;    // name/author

    struct Value
    {
        enum class Type { Null, Bool, Number, String, Array, Object };
        Type type{ Type::Null };
        bool boolean{ false };
        long long number{ 0 };
        std::string str;
        std::vector<Value> arr;
        std::vector<std::pair<std::string, Value>> obj;  // порядок сохраняется
    };

    struct Parser
    {
        std::string_view in;
        std::size_t pos{ 0 };
        std::string error;
        bool failed{ false };

        bool Fail(const char* msg)
        {
            if (!failed)
            {
                failed = true;
                error = "offset ";
                error += std::to_string(pos);
                error += ": ";
                error += msg;
            }
            return false;
        }

        void SkipWs()
        {
            while (pos < in.size())
            {
                const char c = in[pos];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r')
                    ++pos;
                else
                    break;
            }
        }

        [[nodiscard]] bool Peek(char c) const { return pos < in.size() && in[pos] == c; }

        static void AppendUtf8(std::string& out, unsigned cp)
        {
            if (cp < 0x80u)
            {
                out.push_back(static_cast<char>(cp));
            }
            else if (cp < 0x800u)
            {
                out.push_back(static_cast<char>(0xC0u | (cp >> 6)));
                out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
            }
            else if (cp < 0x10000u)
            {
                out.push_back(static_cast<char>(0xE0u | (cp >> 12)));
                out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
                out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
            }
            else
            {
                out.push_back(static_cast<char>(0xF0u | (cp >> 18)));
                out.push_back(static_cast<char>(0x80u | ((cp >> 12) & 0x3Fu)));
                out.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
                out.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
            }
        }

        bool ParseHex4(unsigned& out)
        {
            if (in.size() - pos < 4)
                return Fail("bad \\u escape");
            unsigned v = 0;
            for (int i = 0; i < 4; ++i)
            {
                const char h = in[pos + static_cast<std::size_t>(i)];
                int d = -1;
                if (h >= '0' && h <= '9') d = h - '0';
                else if (h >= 'a' && h <= 'f') d = h - 'a' + 10;
                else if (h >= 'A' && h <= 'F') d = h - 'A' + 10;
                if (d < 0)
                    return Fail("bad \\u escape");
                v = (v << 4) | static_cast<unsigned>(d);
            }
            out = v;
            pos += 4;
            return true;
        }

        bool ParseUnicodeEscape(std::string& out)
        {
            unsigned cp = 0;
            if (!ParseHex4(cp))
                return false;
            if (cp >= 0xD800u && cp <= 0xDBFFu)
            {
                // Высокий суррогат: обязателен парный низкий \uXXXX.
                if (in.size() - pos < 2 || in[pos] != '\\' || in[pos + 1] != 'u')
                    return Fail("lone surrogate");
                pos += 2;
                unsigned lo = 0;
                if (!ParseHex4(lo))
                    return false;
                if (lo < 0xDC00u || lo > 0xDFFFu)
                    return Fail("bad surrogate pair");
                cp = 0x10000u + ((cp - 0xD800u) << 10) + (lo - 0xDC00u);
            }
            else if (cp >= 0xDC00u && cp <= 0xDFFFu)
            {
                return Fail("lone surrogate");
            }
            AppendUtf8(out, cp);
            return true;
        }

        // Копирует сырые байты строки до " или \, валидируя UTF-8 построчно.
        bool CopyRawUtf8(std::string& out)
        {
            while (pos < in.size())
            {
                const unsigned char c = static_cast<unsigned char>(in[pos]);
                if (c == '"' || c == '\\')
                    return true;
                if (c < 0x20u)
                    return Fail("raw control char in string");
                if (c < 0x80u)
                {
                    out.push_back(static_cast<char>(c));
                    ++pos;
                    continue;
                }
                std::size_t need = 0;       // байт-продолжений
                unsigned char lo = 0x80, hi = 0xBF;
                if (c >= 0xC2u && c <= 0xDFu) need = 1;
                else if (c == 0xE0u) { need = 2; lo = 0xA0; }
                else if (c >= 0xE1u && c <= 0xECu) need = 2;
                else if (c == 0xEDu) { need = 2; hi = 0x9F; }   // суррогаты запрещены
                else if (c >= 0xEEu && c <= 0xEFu) need = 2;
                else if (c == 0xF0u) { need = 3; lo = 0x90; }
                else if (c >= 0xF1u && c <= 0xF3u) need = 3;
                else if (c == 0xF4u) { need = 3; hi = 0x8F; }
                else return Fail("invalid utf-8");
                if (in.size() - pos <= need)
                    return Fail("truncated utf-8");
                const unsigned char c1 = static_cast<unsigned char>(in[pos + 1]);
                if (c1 < lo || c1 > hi)
                    return Fail("invalid utf-8");
                for (std::size_t k = 2; k <= need; ++k)
                {
                    const unsigned char cc = static_cast<unsigned char>(in[pos + k]);
                    if (cc < 0x80u || cc > 0xBFu)
                        return Fail("invalid utf-8");
                }
                out.append(in.substr(pos, need + 1));
                pos += need + 1;
                if (out.size() > 8192)
                    return Fail("string too long");
            }
            return true;
        }

        bool ParseString(std::string& out)
        {
            ++pos;  // открывающая кавычка (проверена вызывающим)
            out.clear();
            for (;;)
            {
                if (pos >= in.size())
                    return Fail("unterminated string");
                const unsigned char c = static_cast<unsigned char>(in[pos]);
                if (c == '"')
                {
                    ++pos;
                    return true;
                }
                if (c == '\\')
                {
                    ++pos;
                    if (pos >= in.size())
                        return Fail("unterminated escape");
                    const char e = in[pos++];
                    switch (e)
                    {
                    case '"': out.push_back('"'); break;
                    case '\\': out.push_back('\\'); break;
                    case '/': out.push_back('/'); break;
                    case 'b': out.push_back('\b'); break;
                    case 'f': out.push_back('\f'); break;
                    case 'n': out.push_back('\n'); break;
                    case 'r': out.push_back('\r'); break;
                    case 't': out.push_back('\t'); break;
                    case 'u':
                        if (!ParseUnicodeEscape(out))
                            return false;
                        break;
                    default:
                        return Fail("bad escape");
                    }
                    if (out.size() > 8192)
                        return Fail("string too long");
                    continue;
                }
                if (!CopyRawUtf8(out))
                    return false;
            }
        }

        // Только целые (без . и e/E, без ведущих нулей), с защитой от переполнения.
        bool ParseInt(long long& out)
        {
            SkipWs();
            const std::size_t start = pos;
            bool neg = false;
            if (Peek('-'))
            {
                neg = true;
                ++pos;
            }
            if (pos >= in.size() || in[pos] < '0' || in[pos] > '9')
                return Fail("expected number");
            if (in[pos] == '0')
            {
                ++pos;
                if (pos < in.size() && in[pos] >= '0' && in[pos] <= '9')
                    return Fail("leading zero");
            }
            else
            {
                while (pos < in.size() && in[pos] >= '0' && in[pos] <= '9')
                    ++pos;
            }
            if (pos < in.size() && (in[pos] == '.' || in[pos] == 'e' || in[pos] == 'E'))
                return Fail("integer only");
            unsigned long long acc = 0;
            const std::size_t digitsStart = neg ? start + 1 : start;
            for (std::size_t i = digitsStart; i < pos; ++i)
            {
                const unsigned d = static_cast<unsigned>(in[i] - '0');
                if (acc > (0xFFFFFFFFFFFFFFFFULL - d) / 10ull)
                    return Fail("number overflow");
                acc = acc * 10ull + d;
            }
            constexpr unsigned long long kMaxPos = 9223372036854775807ULL;
            constexpr unsigned long long kMaxNeg = 9223372036854775808ULL;
            if ((!neg && acc > kMaxPos) || (neg && acc > kMaxNeg))
                return Fail("number overflow");
            if (neg)
            {
                out = (acc == kMaxNeg) ? (-9223372036854775807LL - 1)
                                       : -static_cast<long long>(acc);
            }
            else
            {
                out = static_cast<long long>(acc);
            }
            return true;
        }

        bool ParseLiteral(Value& v, const char* word, Value::Type type, bool boolean)
        {
            const std::size_t len = std::char_traits<char>::length(word);
            if (in.size() - pos < len || in.compare(pos, len, word) != 0)
                return Fail("bad literal");
            pos += len;
            v.type = type;
            v.boolean = boolean;
            return true;
        }

        bool ParseValue(Value& v, int depth);

        bool ParseObject(Value& v, int depth)
        {
            v.type = Value::Type::Object;
            ++pos;  // '{'
            SkipWs();
            if (Peek('}'))
            {
                ++pos;
                return true;
            }
            for (;;)
            {
                SkipWs();
                if (pos >= in.size() || in[pos] != '"')
                    return Fail("expected key");
                std::string key;
                if (!ParseString(key))
                    return false;
                for (const auto& kv : v.obj)
                {
                    if (kv.first == key)
                        return Fail("duplicate key");
                }
                SkipWs();
                if (!Peek(':'))
                    return Fail("expected ':'");
                ++pos;
                Value child;
                if (!ParseValue(child, depth + 1))
                    return false;
                v.obj.emplace_back(std::move(key), std::move(child));
                SkipWs();
                if (Peek(','))
                {
                    ++pos;
                    continue;
                }
                if (Peek('}'))
                {
                    ++pos;
                    return true;
                }
                return Fail("expected ',' or '}'");
            }
        }

        bool ParseArray(Value& v, int depth)
        {
            v.type = Value::Type::Array;
            ++pos;  // '['
            SkipWs();
            if (Peek(']'))
            {
                ++pos;
                return true;
            }
            for (;;)
            {
                Value child;
                if (!ParseValue(child, depth + 1))
                    return false;
                v.arr.push_back(std::move(child));
                SkipWs();
                if (Peek(','))
                {
                    ++pos;
                    continue;
                }
                if (Peek(']'))
                {
                    ++pos;
                    return true;
                }
                return Fail("expected ',' or ']'");
            }
        }
    };

    bool Parser::ParseValue(Value& v, int depth)
    {
        if (depth > kMaxDepth)
            return Fail("depth limit");
        SkipWs();
        if (pos >= in.size())
            return Fail("unexpected end");
        const char c = in[pos];
        switch (c)
        {
        case '{': return ParseObject(v, depth);
        case '[': return ParseArray(v, depth);
        case '"':
            v.type = Value::Type::String;
            return ParseString(v.str);
        case 't': return ParseLiteral(v, "true", Value::Type::Bool, true);
        case 'f': return ParseLiteral(v, "false", Value::Type::Bool, false);
        case 'n': return ParseLiteral(v, "null", Value::Type::Null, false);
        default:
            if (c == '-' || (c >= '0' && c <= '9'))
            {
                v.type = Value::Type::Number;
                return ParseInt(v.number);
            }
            return Fail("unexpected char");
        }
    }

    // ------------------------- валидация схемы -------------------------

    [[nodiscard]] bool IsIntRange(const Value& v, long long lo, long long hi)
    {
        return v.type == Value::Type::Number && v.number >= lo && v.number <= hi;
    }

    // Маска: целое 0..0xFFFFFFFF или строка "0x" + 1..8 hex-цифр.
    bool ParseMask(const Value& v, std::uint32_t& out, std::string& err)
    {
        if (v.type == Value::Type::Number)
        {
            if (!IsIntRange(v, 0, 4294967295LL))
            {
                err = "mask out of range";
                return false;
            }
            out = static_cast<std::uint32_t>(v.number);
            return true;
        }
        if (v.type == Value::Type::String)
        {
            const std::string& s = v.str;
            if (s.size() < 3 || s.size() > 10 || s[0] != '0' || (s[1] != 'x' && s[1] != 'X'))
            {
                err = "bad hex mask";
                return false;
            }
            std::uint32_t val = 0;
            for (std::size_t i = 2; i < s.size(); ++i)
            {
                const char h = s[i];
                unsigned d;
                if (h >= '0' && h <= '9') d = static_cast<unsigned>(h - '0');
                else if (h >= 'a' && h <= 'f') d = static_cast<unsigned>(h - 'a' + 10);
                else if (h >= 'A' && h <= 'F') d = static_cast<unsigned>(h - 'A' + 10);
                else
                {
                    err = "bad hex mask";
                    return false;
                }
                val = (val << 4) | d;
            }
            out = val;
            return true;
        }
        err = "mask must be int or 0x string";
        return false;
    }

    bool ValidateRule(const Value& v, Rule& out, std::string& err)
    {
        if (v.type != Value::Type::Object)
        {
            err = "rule must be object";
            return false;
        }
        bool hasClass = false;
        bool hasKind = false;
        for (const auto& kv : v.obj)
        {
            const std::string& k = kv.first;
            const Value& c = kv.second;
            if (k == "class")
            {
                if (c.type != Value::Type::String || c.str.empty() || c.str.size() > kMaxClassLen)
                {
                    err = "bad class";
                    return false;
                }
                out.cls = c.str;
                hasClass = true;
            }
            else if (k == "kind")
            {
                if (c.type != Value::Type::String || c.str.empty() || c.str.size() > kMaxKindLen)
                {
                    err = "bad kind";
                    return false;
                }
                out.kind = c.str;
                hasKind = true;
            }
            else if (k == "role")
            {
                if (c.type != Value::Type::String)
                {
                    err = "bad role";
                    return false;
                }
                if (c.str == "control") out.role = Role::Control;
                else if (c.str == "root") out.role = Role::Root;
                else if (c.str == "popup") out.role = Role::Popup;
                else
                {
                    err = "role must be control|root|popup";
                    return false;
                }
            }
            else if (k == "styleMask")
            {
                if (!ParseMask(c, out.styleMask, err))
                    return false;
            }
            else if (k == "styleClearMask")
            {
                if (!ParseMask(c, out.styleClearMask, err))
                    return false;
            }
            else if (k == "controlId")
            {
                if (!IsIntRange(c, -2147483648LL, 2147483647LL))
                {
                    err = "bad controlId";
                    return false;
                }
                out.hasControlId = true;
                out.controlId = static_cast<int>(c.number);
            }
            else if (k == "parentClass")
            {
                if (c.type != Value::Type::String || c.str.empty() || c.str.size() > kMaxClassLen)
                {
                    err = "bad parentClass";
                    return false;
                }
                out.parentClass = c.str;
            }
            else
            {
                err = "unknown rule key: " + k;
                return false;
            }
        }
        if (!hasClass)
        {
            err = "rule missing class";
            return false;
        }
        if (!hasKind)
        {
            err = "rule missing kind";
            return false;
        }
        return true;
    }

    bool ValidateRoot(const Value& root, PatchFile& out, std::string& err)
    {
        if (root.type != Value::Type::Object)
        {
            err = "top-level must be object";
            return false;
        }
        bool hasVersion = false;
        bool hasExe = false;
        bool hasRules = false;
        for (const auto& kv : root.obj)
        {
            const std::string& k = kv.first;
            const Value& c = kv.second;
            if (k == "schemaVersion")
            {
                if (!IsIntRange(c, 1, 1))
                {
                    err = "schemaVersion must be 1";
                    return false;
                }
                hasVersion = true;
            }
            else if (k == "exe")
            {
                if (c.type != Value::Type::String || c.str.empty() || c.str.size() > kMaxClassLen)
                {
                    err = "bad exe";
                    return false;
                }
                // Имя образа процесса, не путь: без разделителей.
                if (c.str.find_first_of("\\/:") != std::string::npos)
                {
                    err = "exe must be a bare file name";
                    return false;
                }
                out.exe = c.str;
                hasExe = true;
            }
            else if (k == "name")
            {
                if (c.type != Value::Type::String || c.str.size() > kMaxMetaLen)
                {
                    err = "bad name";
                    return false;
                }
                out.name = c.str;
            }
            else if (k == "author")
            {
                if (c.type != Value::Type::String || c.str.size() > kMaxMetaLen)
                {
                    err = "bad author";
                    return false;
                }
                out.author = c.str;
            }
            else if (k == "rules")
            {
                if (c.type != Value::Type::Array || c.arr.empty())
                {
                    err = "rules must be a non-empty array";
                    return false;
                }
                if (c.arr.size() > kMaxRules)
                {
                    err = "too many rules";
                    return false;
                }
                out.rules.reserve(c.arr.size());
                for (const Value& rv : c.arr)
                {
                    Rule rule;
                    if (!ValidateRule(rv, rule, err))
                        return false;
                    out.rules.push_back(std::move(rule));
                }
                hasRules = true;
            }
            else
            {
                err = "unknown key: " + k;
                return false;
            }
        }
        if (!hasVersion)
        {
            err = "missing schemaVersion";
            return false;
        }
        if (!hasExe)
        {
            err = "missing exe";
            return false;
        }
        if (!hasRules)
        {
            err = "missing rules";
            return false;
        }
        return true;
    }
}

    ParseResult Parse(std::string_view json)
    {
        ParseResult result;
        // UTF-8 BOM отбрасывается (Windows-редакторы его ставят).
        if (json.size() >= 3 &&
            static_cast<unsigned char>(json[0]) == 0xEF &&
            static_cast<unsigned char>(json[1]) == 0xBB &&
            static_cast<unsigned char>(json[2]) == 0xBF)
        {
            json.remove_prefix(3);
        }

        Parser p;
        p.in = json;
        Value root;
        if (!p.ParseValue(root, 1))
        {
            result.error = std::move(p.error);
            return result;
        }
        p.SkipWs();
        if (p.pos != p.in.size())
        {
            p.Fail("trailing data");
            result.error = std::move(p.error);
            return result;
        }
        if (!ValidateRoot(root, result.file, result.error))
            return result;

        result.ok = true;
        return result;
    }
}
