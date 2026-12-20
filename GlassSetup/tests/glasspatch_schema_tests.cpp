// Мок-тесты WndCompat/Patch/PatchSchema.cpp — компилируется g++ -std=c++17 -pedantic
// (см. GlassSetup/tests/glasspatch_schema_mock.py). Ошибки: stderr + ненулевой код.
#include "PatchSchema.h"

#include <cstdio>
#include <string>
#include <vector>

namespace
{
    int g_failed = 0;

    void Check(bool cond, const char* what)
    {
        if (!cond)
        {
            std::fprintf(stderr, "FAIL: %s\n", what);
            ++g_failed;
        }
    }

    WndCompat::PatchSchema::ParseResult P(const std::string& s)
    {
        return WndCompat::PatchSchema::Parse(s);
    }

    void TestValidMinimal()
    {
        const auto r = P("{\"schemaVersion\":1,\"exe\":\"app.exe\","
                         "\"rules\":[{\"class\":\"Button\",\"kind\":\"Button\"}]}");
        Check(r.ok, "minimal document parses");
        Check(r.ok && r.file.exe == "app.exe", "exe captured");
        Check(r.ok && r.file.rules.size() == 1, "one rule");
        Check(r.ok && r.file.rules[0].cls == "Button", "class captured");
        Check(r.ok && r.file.rules[0].kind == "Button", "kind captured");
        Check(r.ok && r.file.rules[0].role == WndCompat::PatchSchema::Role::Control,
              "default role = control");
        Check(r.ok && r.file.rules[0].styleMask == 0, "default styleMask = 0");
        Check(r.ok && !r.file.rules[0].hasControlId, "controlId absent by default");
        Check(r.ok && r.file.rules[0].parentClass.empty(), "parentClass absent by default");
    }

    void TestValidFull()
    {
        const std::string doc =
            "\xEF\xBB\xBF{\n"
            "  \"schemaVersion\": 1,\n"
            "  \"exe\": \"explorer.EXE\",\n"
            "  \"name\": \"Desktop view\",\n"
            "  \"author\": \"tester\",\n"
            "  \"rules\": [\n"
            "    {\"class\":\"SysListView32\",\"kind\":\"ListView\",\"role\":\"control\","
            "\"styleMask\":\"0x10000\",\"styleClearMask\":3,\"controlId\":101,"
            "\"parentClass\":\"WorkerW\"},\n"
            "    {\"class\":\".NETWPF*\",\"kind\":\"NativeTopLevelRoot\",\"role\":\"root\"}\n"
            "  ]\n"
            "}";
        const auto r = P(doc);
        Check(r.ok, "full document with BOM parses");
        Check(r.ok && r.file.name == "Desktop view", "name captured");
        Check(r.ok && r.file.author == "tester", "author captured");
        if (r.ok && r.file.rules.size() == 2)
        {
            const auto& a = r.file.rules[0];
            Check(a.styleMask == 0x10000u, "hex string mask");
            Check(a.styleClearMask == 3u, "int mask");
            Check(a.hasControlId && a.controlId == 101, "controlId");
            Check(a.parentClass == "WorkerW", "parentClass");
            Check(r.file.rules[1].role == WndCompat::PatchSchema::Role::Root, "role root");
        }
        else
        {
            Check(false, "two rules");
        }
    }

    void TestVersionAndExe()
    {
        Check(!P("{\"exe\":\"a.exe\",\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "missing schemaVersion rejected");
        Check(!P("{\"schemaVersion\":2,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "schemaVersion 2 rejected");
        Check(!P("{\"schemaVersion\":\"1\",\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "string schemaVersion rejected");
        Check(!P("{\"schemaVersion\":1.0,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "float schemaVersion rejected");
        Check(!P("{\"schemaVersion\":1,\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "missing exe rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "empty exe rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"C:\\\\x\\\\app.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "exe path rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"sub/app.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "exe slash rejected");
    }

    void TestRulesShape()
    {
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\"}").ok, "missing rules rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\",\"rules\":[]}").ok,
              "empty rules rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\",\"rules\":\"x\"}").ok,
              "rules not array rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\",\"rules\":[\"x\"]}").ok,
              "rule not object rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\"}]}").ok,
              "missing kind rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"kind\":\"K\"}]}").ok,
              "missing class rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"\",\"kind\":\"K\"}]}").ok,
              "empty class rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"\"}]}").ok,
              "empty kind rejected");
    }

    void TestUnknownAndDupKeys()
    {
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],\"junk\":1}").ok,
              "unknown top key rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\",\"zz\":1}]}").ok,
              "unknown rule key rejected");
        Check(!P("{\"schemaVersion\":1,\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "duplicate top key rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"class\":\"D\",\"kind\":\"K\"}]}").ok,
              "duplicate rule key rejected");
    }

    void TestDepth()
    {
        std::string deep = "{\"schemaVersion\":1,\"exe\":\"a.exe\","
                           "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],\"junk\":";
        for (int i = 0; i < 34; ++i)
            deep += "[";
        for (int i = 0; i < 34; ++i)
            deep += "]";
        deep += "}";
        const auto r = P(deep);
        Check(!r.ok, "depth 34 rejected");
        Check(!r.ok && r.error.find("depth") != std::string::npos,
              "depth error message");
    }

    void TestUtf8()
    {
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"\xFF\",\"kind\":\"K\"}]}").ok,
              "invalid byte 0xFF rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"\xE2\x82\",\"kind\":\"K\"}]}").ok,
              "truncated utf-8 rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"\xC0\x80\",\"kind\":\"K\"}]}").ok,
              "overlong utf-8 rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"\xED\xA0\x80\",\"kind\":\"K\"}]}").ok,
              "raw surrogate rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],"
                 "\"name\":\"\\uD800\"}").ok,
              "lone \\uD800 escape rejected");
        const auto r = P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                         "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],"
                         "\"name\":\"\\uD83D\\uDE00\"}");
        Check(r.ok, "valid surrogate pair accepted");
        Check(r.ok && r.file.name == "\xF0\x9F\x98\x80", "surrogate pair -> UTF-8");
    }

    void TestEscapesAndControl()
    {
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],"
                 "\"name\":\"a\\qb\"}").ok,
              "bad escape rejected");
        const std::string rawCtrl = "{\"schemaVersion\":1,\"exe\":\"a.exe\","
                                   "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],"
                                   "\"name\":\"a" "\x01" "b\"}";
        Check(!P(rawCtrl).ok, "raw control char rejected");
        const auto r = P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                         "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],"
                         "\"name\":\"a\\nb\\t\\\"c\\\\\"}");
        Check(r.ok, "standard escapes accepted");
        Check(r.ok && r.file.name == "a\nb\t\"c\\", "escape decoding");
    }

    void TestTrailingAndSyntax()
    {
        Check(!P("{}").ok, "empty object rejected (missing required)");
        Check(!P("").ok, "empty input rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]} x").ok,
              "trailing data rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}],}").ok,
              "trailing comma rejected");
        Check(!P("{'schemaVersion':1}").ok, "single quotes rejected");
        Check(!P("// comment\n{\"schemaVersion\":1}").ok, "comments rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}").ok,
              "unterminated object rejected");
    }

    void TestNumbers()
    {
        Check(!P("{\"schemaVersion\":01,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\"}]}").ok,
              "leading zero rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"styleMask\":1.5}]}").ok,
              "float mask rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"styleMask\":1e3}]}").ok,
              "exponent mask rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"styleMask\":-1}]}").ok,
              "negative mask rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"styleMask\":4294967296}]}").ok,
              "mask overflow rejected");
        const auto r = P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                         "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                         "\"styleMask\":\"0xFFFFFFFF\"}]}");
        Check(r.ok && r.ok && r.file.rules[0].styleMask == 0xFFFFFFFFu,
              "0xFFFFFFFF mask");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"styleMask\":\"0x\"}]}").ok,
              "\"0x\" mask rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"styleMask\":\"0xZZ\"}]}").ok,
              "non-hex mask rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"styleMask\":\"0x100000000\"}]}").ok,
              "9-digit hex mask rejected");
        const auto neg = P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                           "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                           "\"controlId\":-5}]}");
        Check(neg.ok && neg.ok && neg.file.rules[0].controlId == -5,
              "negative controlId allowed");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\","
                 "\"controlId\":2147483648}]}").ok,
              "controlId int32 overflow rejected");
    }

    void TestRole()
    {
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\",\"role\":\"menu\"}]}").ok,
              "unknown role rejected");
        Check(!P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                 "\"rules\":[{\"class\":\"C\",\"kind\":\"K\",\"role\":\"Root\"}]}").ok,
              "role case-sensitive (Root rejected)");
        const auto r = P("{\"schemaVersion\":1,\"exe\":\"a.exe\","
                         "\"rules\":[{\"class\":\"C\",\"kind\":\"K\",\"role\":\"popup\"}]}");
        Check(r.ok && r.ok &&
              r.file.rules[0].role == WndCompat::PatchSchema::Role::Popup,
              "role popup");
    }

    void TestManyRules()
    {
        std::string doc = "{\"schemaVersion\":1,\"exe\":\"a.exe\",\"rules\":[";
        for (int i = 0; i < 1000; ++i)
        {
            if (i)
                doc += ",";
            doc += "{\"class\":\"C\",\"kind\":\"K\"}";
        }
        doc += "]}";
        const auto r = P(doc);
        Check(r.ok && r.ok && r.file.rules.size() == 1000, "1000 rules accepted");

        std::string tooMany = "{\"schemaVersion\":1,\"exe\":\"a.exe\",\"rules\":[";
        for (int i = 0; i < 1025; ++i)
        {
            if (i)
                tooMany += ",";
            tooMany += "{\"class\":\"C\",\"kind\":\"K\"}";
        }
        tooMany += "]}";
        Check(!P(tooMany).ok, "1025 rules rejected");
    }
}

int main()
{
    TestValidMinimal();
    TestValidFull();
    TestVersionAndExe();
    TestRulesShape();
    TestUnknownAndDupKeys();
    TestDepth();
    TestUtf8();
    TestEscapesAndControl();
    TestTrailingAndSyntax();
    TestNumbers();
    TestRole();
    TestManyRules();

    if (g_failed != 0)
    {
        std::fprintf(stderr, "glasspatch_schema_tests: %d check(s) FAILED\n", g_failed);
        return 1;
    }
    std::printf("glasspatch_schema_tests: OK\n");
    return 0;
}
