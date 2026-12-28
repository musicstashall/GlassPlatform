#!/usr/bin/env python3
"""Portable regression tests for the GlassPatchIndex wire parser."""

from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[2]


def cpp_function(source: str, signature: str) -> str:
    start = source.index(signature)
    opening = source.index("{", start)
    depth = 0
    for index in range(opening, len(source)):
        if source[index] == "{":
            depth += 1
        elif source[index] == "}":
            depth -= 1
            if depth == 0:
                return source[start : index + 1]
    raise AssertionError(f"unterminated C++ function: {signature}")


class GlassPatchIndexTests(unittest.TestCase):
    def test_wire_parser_regressions(self) -> None:
        source = (ROOT / "GlassShared/src/GlassPatchIndex.cpp").read_text(encoding="utf-8")
        structures = source[
            source.index("        struct Header") : source.index("        constexpr wchar_t kIndexBuildMutex")
        ]
        # libstdc++'s std::wstring ABI is not compatible with -fshort-wchar
        # on Linux. The production source retains its Windows UTF-16 assert;
        # these fixtures use the host wchar size to exercise parser logic.
        structures = structures.replace(
            '        static_assert(sizeof(wchar_t) == 2, "GlassPatchIndex wire keys are UTF-16");\n', ""
        )
        lower = cpp_function(source, "        std::wstring LowerCopy")
        valid_header = cpp_function(source, "        bool IsHeaderValid")
        select_slot = cpp_function(source, "        bool SelectWriteSlotA")
        parse = cpp_function(source, "        bool ParseIndexView")

        harness = r'''
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cwctype>
#include <initializer_list>
#include <string>
#include <utility>
#include <vector>

using std::uint8_t;
using std::uint16_t;
using std::uint32_t;
using std::uint64_t;

constexpr uint32_t kGlassPatchIndexMagic = 0x31504947u;
constexpr uint32_t kGlassPatchIndexVersion = 1;
constexpr uint32_t kGlassPatchIndexHeaderBytes = 40;
constexpr uint32_t kGlassPatchIndexEntryBytes = 16;

struct GlassPatchDocument
{
    std::string json;
};

bool ParseGlassPatchJson(const std::string& json, GlassPatchDocument& doc, std::wstring*)
{
    if (json == "invalid")
        return false;
    doc.json = json;
    return true;
}

__STRUCTURES__

__LOWER__

__VALID_HEADER__

__SELECT_SLOT__

__PARSE__

struct Spec
{
    std::wstring key;
    std::vector<std::string> docs;
};

static void Put32(std::vector<uint8_t>& data, size_t offset, uint32_t value)
{
    assert(offset + 4 <= data.size());
    for (size_t i = 0; i < 4; ++i)
        data[offset + i] = static_cast<uint8_t>(value >> (i * 8));
}

static uint32_t Get32(const std::vector<uint8_t>& data, size_t offset)
{
    assert(offset + 4 <= data.size());
    uint32_t value = 0;
    for (size_t i = 0; i < 4; ++i)
        value |= static_cast<uint32_t>(data[offset + i]) << (i * 8);
    return value;
}

static std::vector<uint8_t> MakeIndex(std::initializer_list<Spec> specs)
{
    size_t stringsBytes = 0;
    size_t blobsBytes = 0;
    for (const auto& spec : specs)
    {
        stringsBytes += spec.key.size() * sizeof(wchar_t);
        for (const auto& json : spec.docs)
            blobsBytes += sizeof(uint32_t) + json.size();
    }

    Header header{};
    header.magic = kGlassPatchIndexMagic;
    header.version = kGlassPatchIndexVersion;
    header.generation = 1;
    header.committed = 1;
    header.entryCount = static_cast<uint32_t>(specs.size());
    header.stringsOffset = kGlassPatchIndexHeaderBytes +
                           static_cast<uint32_t>(specs.size()) * kGlassPatchIndexEntryBytes;
    header.blobsOffset = header.stringsOffset + static_cast<uint32_t>(stringsBytes);
    header.totalSize = header.blobsOffset + static_cast<uint32_t>(blobsBytes);
    std::vector<uint8_t> data(header.totalSize, 0);
    std::memcpy(data.data(), &header, sizeof(header));

    size_t stringCursor = header.stringsOffset;
    size_t blobCursor = 0;
    size_t index = 0;
    for (const auto& spec : specs)
    {
        Entry entry{};
        entry.exeLen = static_cast<uint16_t>(spec.key.size());
        entry.docCount = static_cast<uint32_t>(spec.docs.size());
        entry.blobOffset = static_cast<uint32_t>(blobCursor);
        for (const auto& json : spec.docs)
        {
            const uint32_t len = static_cast<uint32_t>(json.size());
            std::memcpy(data.data() + header.blobsOffset + blobCursor, &len, sizeof(len));
            blobCursor += sizeof(len);
            std::memcpy(data.data() + header.blobsOffset + blobCursor, json.data(), json.size());
            blobCursor += json.size();
        }
        entry.blobBytes = static_cast<uint32_t>(blobCursor - (entry.blobOffset));
        const size_t keyBytes = spec.key.size() * sizeof(wchar_t);
        std::memcpy(data.data() + stringCursor, spec.key.data(), keyBytes);
        stringCursor += keyBytes;
        std::memcpy(data.data() + kGlassPatchIndexHeaderBytes + index * kGlassPatchIndexEntryBytes,
                    &entry, sizeof(entry));
        ++index;
    }
    assert(stringCursor == header.blobsOffset);
    assert(blobCursor == blobsBytes);
    return data;
}

static bool Parse(const std::vector<uint8_t>& data, const std::wstring& exe,
                  std::vector<GlassPatchDocument>& out)
{
    assert(data.size() >= sizeof(Header));
    Header header{};
    std::memcpy(&header, data.data(), sizeof(header));
    out.clear();
    return ParseIndexView(data.data(), header, exe, out);
}

int main()
{
    static_assert(sizeof(Header) == 40);
    static_assert(sizeof(Entry) == 16);
    static_assert(offsetof(Header, totalSize) == 32);

    // A missing/damaged slot is written instead of the active valid slot.
    assert(!SelectWriteSlotA(true, 1, false, 0, 2));
    assert(SelectWriteSlotA(false, 0, true, 1, 2));
    assert(SelectWriteSlotA(true, 1, true, 2, 3));
    assert(!SelectWriteSlotA(true, 2, true, 1, 3));
    assert(SelectWriteSlotA(true, 1, true, 1, 2));
    assert(!SelectWriteSlotA(true, 1, true, 1, 3));
    assert(!SelectWriteSlotA(false, 0, false, 0, 1));
    assert(SelectWriteSlotA(false, 0, false, 0, 2));

    auto valid = MakeIndex({
        {L"app.exe", {"{\"id\":\"app\"}"}},
        {L"*", {"{\"id\":\"global\"}"}},
    });
    std::vector<GlassPatchDocument> out;
    assert(Parse(valid, L"APP.EXE", out));
    assert(out.size() == 2);
    assert(Parse(valid, L"other.exe", out));
    assert(out.size() == 1 && out[0].json == "{\"id\":\"global\"}");

    // A key for a longer executable name is not a prefix match.
    auto prefix = MakeIndex({{L"app.exe.extra", {"{}"}}});
    assert(Parse(prefix, L"app.exe", out));
    assert(out.empty());

    auto invalidJson = MakeIndex({{L"app.exe", {"invalid"}}});
    assert(!Parse(invalidJson, L"app.exe", out));
    assert(out.empty());

    auto badBlobRange = valid;
    Put32(badBlobRange, kGlassPatchIndexHeaderBytes + 12, 0xFFFFFFFFu);
    assert(!Parse(badBlobRange, L"app.exe", out));

    auto badTableOffset = valid;
    Put32(badTableOffset, 24, kGlassPatchIndexHeaderBytes);
    assert(!Parse(badTableOffset, L"app.exe", out));

    auto trailingBlob = valid;
    trailingBlob.push_back(0);
    Put32(trailingBlob, 32, Get32(trailingBlob, 32) + 1);
    assert(!Parse(trailingBlob, L"app.exe", out));

    auto overlappingBlobs = valid;
    Put32(overlappingBlobs, kGlassPatchIndexHeaderBytes + kGlassPatchIndexEntryBytes + 8, 0);
    assert(!Parse(overlappingBlobs, L"app.exe", out));

    auto emptyBlob = valid;
    Put32(emptyBlob, kGlassPatchIndexHeaderBytes + kGlassPatchIndexEntryBytes + 12, 0);
    assert(!Parse(emptyBlob, L"app.exe", out));

    std::puts("PASS: GlassPatchIndex layout, exact keys, and malformed-stream rejection");
    return 0;
}
'''
        harness = (
            harness.replace("__STRUCTURES__", structures)
            .replace("__LOWER__", lower)
            .replace("__VALID_HEADER__", valid_header)
            .replace("__SELECT_SLOT__", select_slot)
            .replace("__PARSE__", parse)
        )

        compiler = shutil.which("g++") or shutil.which("clang++")
        if not compiler:
            self.skipTest("C++ compiler required for the patch-index regression harness")
        with tempfile.TemporaryDirectory(prefix="GlassPatchIndex-") as tmp:
            cpp = Path(tmp) / "index.cpp"
            executable = Path(tmp) / "index"
            cpp.write_text(harness, encoding="utf-8")
            subprocess.run(
                [
                    compiler,
                    "-std=c++17",
                    "-Wall",
                    "-Wextra",
                    "-Werror",
                    "-pedantic",
                    str(cpp),
                    "-o",
                    str(executable),
                ],
                check=True,
            )
            subprocess.run([str(executable)], check=True)


if __name__ == "__main__":
    unittest.main()
