#ifndef NOMINMAX
#define NOMINMAX
#endif

#include "NativeHost.h"
#include "GlassSync.h"

#include <DbgHelp.h>
#include <Softpub.h>
#include <wincrypt.h>
#include <wintrust.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <mutex>
#include <string>
#include <string_view>
#include <unordered_set>
#include <vector>

#pragma comment(lib, "DbgHelp.lib")
#pragma comment(lib, "wintrust.lib")
#pragma comment(lib, "crypt32.lib")

#ifndef SYM_STKWALK_DEFAULT
#define SYM_STKWALK_DEFAULT 0
#endif

namespace
{
    constexpr DWORD kMaxFramesPerThread = 64;
    constexpr DWORD kMaxGlassRelatedThreads = 12;
    constexpr DWORD kMaxInlineFramesPerFrame = 4;
    constexpr DWORD kMaxRawStackCandidates = 24;
    constexpr DWORD kRawStackScanBytes = 4096;
    constexpr DWORD kCodeBytesHalfWindow = 16;

    // Cross-arch POD CONTEXT layouts matching Windows SDK winnt.h.
    struct alignas(16) DumpContextAmd64
    {
        uint64_t P1Home;
        uint64_t P2Home;
        uint64_t P3Home;
        uint64_t P4Home;
        uint64_t P5Home;
        uint64_t P6Home;
        uint32_t ContextFlags;
        uint32_t MxCsr;
        uint16_t SegCs;
        uint16_t SegDs;
        uint16_t SegEs;
        uint16_t SegFs;
        uint16_t SegGs;
        uint16_t SegSs;
        uint32_t EFlags;
        uint64_t Dr0;
        uint64_t Dr1;
        uint64_t Dr2;
        uint64_t Dr3;
        uint64_t Dr6;
        uint64_t Dr7;
        uint64_t Rax;
        uint64_t Rcx;
        uint64_t Rdx;
        uint64_t Rbx;
        uint64_t Rsp;
        uint64_t Rbp;
        uint64_t Rsi;
        uint64_t Rdi;
        uint64_t R8;
        uint64_t R9;
        uint64_t R10;
        uint64_t R11;
        uint64_t R12;
        uint64_t R13;
        uint64_t R14;
        uint64_t R15;
        uint64_t Rip;
        uint8_t Tail[0x4D0 - 0x100];
    };
    static_assert(sizeof(DumpContextAmd64) == 0x4D0, "AMD64 CONTEXT size mismatch");
    static_assert(offsetof(DumpContextAmd64, Rax) == 0x78, "AMD64 Rax offset mismatch");
    static_assert(offsetof(DumpContextAmd64, Rsp) == 0x98, "AMD64 Rsp offset mismatch");
    static_assert(offsetof(DumpContextAmd64, Rbp) == 0xA0, "AMD64 Rbp offset mismatch");
    static_assert(offsetof(DumpContextAmd64, Rip) == 0xF8, "AMD64 Rip offset mismatch");
#if defined(_M_AMD64)
    static_assert(sizeof(CONTEXT) == sizeof(DumpContextAmd64), "CONTEXT size mismatch on x64");
    static_assert(offsetof(CONTEXT, Rip) == offsetof(DumpContextAmd64, Rip), "CONTEXT.Rip offset mismatch");
#endif

    struct DumpContextX86
    {
        uint32_t ContextFlags;
        uint32_t Dr0;
        uint32_t Dr1;
        uint32_t Dr2;
        uint32_t Dr3;
        uint32_t Dr6;
        uint32_t Dr7;
        uint8_t FloatSave[112];
        uint32_t SegGs;
        uint32_t SegFs;
        uint32_t SegEs;
        uint32_t SegDs;
        uint32_t Edi;
        uint32_t Esi;
        uint32_t Ebx;
        uint32_t Edx;
        uint32_t Ecx;
        uint32_t Eax;
        uint32_t Ebp;
        uint32_t Eip;
        uint32_t SegCs;
        uint32_t EFlags;
        uint32_t Esp;
        uint32_t SegSs;
        uint8_t ExtendedRegisters[512];
    };
    static_assert(sizeof(DumpContextX86) == 0x2CC, "X86 CONTEXT size mismatch");
    static_assert(offsetof(DumpContextX86, Edi) == 0x9C, "X86 Edi offset mismatch");
    static_assert(offsetof(DumpContextX86, Ebp) == 0xB4, "X86 Ebp offset mismatch");
    static_assert(offsetof(DumpContextX86, Eip) == 0xB8, "X86 Eip offset mismatch");
    static_assert(offsetof(DumpContextX86, Esp) == 0xC4, "X86 Esp offset mismatch");
#if defined(_M_IX86)
    static_assert(sizeof(CONTEXT) == sizeof(DumpContextX86), "CONTEXT size mismatch on x86");
    static_assert(offsetof(CONTEXT, Eip) == offsetof(DumpContextX86, Eip), "CONTEXT.Eip offset mismatch");
#endif

    struct PdataRuntimeFunction
    {
        uint32_t BeginAddress;
        uint32_t EndAddress;
        uint32_t UnwindInfoAddress;
    };
    static_assert(sizeof(PdataRuntimeFunction) == 12, "RUNTIME_FUNCTION size mismatch");

    using FnStackWalkEx = BOOL(WINAPI*)(
        DWORD MachineType,
        HANDLE hProcess,
        HANDLE hThread,
        LPSTACKFRAME_EX StackFrame,
        PVOID ContextRecord,
        PREAD_PROCESS_MEMORY_ROUTINE64 ReadMemoryRoutine,
        PFUNCTION_TABLE_ACCESS_ROUTINE64 FunctionTableAccessRoutine,
        PGET_MODULE_BASE_ROUTINE64 GetModuleBaseRoutine,
        PTRANSLATE_ADDRESS_ROUTINE64 TranslateAddress,
        DWORD Flags);

    using FnSymAddrIncludeInlineTrace = DWORD(WINAPI*)(HANDLE hProcess, DWORD64 Address);

    using FnSymQueryInlineTrace = BOOL(WINAPI*)(
        HANDLE hProcess,
        DWORD64 StartAddress,
        DWORD StartContext,
        DWORD64 StartRetAddress,
        DWORD64 CurAddress,
        LPDWORD CurContext,
        LPDWORD CurFrameIndex);

    using FnSymFromInlineContextW = BOOL(WINAPI*)(
        HANDLE hProcess,
        DWORD64 Address,
        ULONG InlineContext,
        PDWORD64 Displacement,
        PSYMBOL_INFOW Symbol);

    using FnSymGetLineFromInlineContextW = BOOL(WINAPI*)(
        HANDLE hProcess,
        DWORD64 qwAddr,
        ULONG InlineContext,
        DWORD64 qwModuleBaseAddress,
        PDWORD pdwDisplacement,
        PIMAGEHLP_LINEW64 Line);

    struct MemRange
    {
        uint64_t startVa;
        uint64_t size;
        uint64_t fileOffset;
    };

    struct LocalPeSection
    {
        uint32_t virtualAddress;
        uint32_t virtualSize;
        uint32_t rawOffset;
        uint32_t rawSize;
        uint32_t characteristics;
    };

    struct DumpModuleEntry
    {
        uint64_t base;
        uint32_t size;
        uint32_t timeDateStamp;
        uint32_t checkSum;
        std::wstring fullPath;
        std::wstring baseName;
        std::wstring pdbFileName;
        std::wstring pdbId;
        bool isGlass;

        // Verified local image mapping (TimeDateStamp + SizeOfImage matched).
        HANDLE hFile = INVALID_HANDLE_VALUE;
        HANDLE hMap = nullptr;
        const uint8_t* fileView = nullptr;
        size_t fileSize = 0;
        std::vector<LocalPeSection> sections;
        std::vector<PdataRuntimeFunction> pdata;

        void CloseLocalImage() noexcept
        {
            if (fileView)
            {
                UnmapViewOfFile(fileView);
                fileView = nullptr;
            }
            if (hMap)
            {
                CloseHandle(hMap);
                hMap = nullptr;
            }
            if (hFile != INVALID_HANDLE_VALUE)
            {
                CloseHandle(hFile);
                hFile = INVALID_HANDLE_VALUE;
            }
            fileSize = 0;
            sections.clear();
            pdata.clear();
        }
    };

    struct NativeProgressSink
    {
        GlassSettingsCrashProgressCallback callback = nullptr;
        void* context = nullptr;
    };

    struct DumpAnalysisContext
    {
        const uint8_t* dumpBase = nullptr;
        size_t dumpSize = 0;
        bool is64 = true;
        HANDLE symHandle = nullptr;
        NativeProgressSink progress;
        mutable const wchar_t* currentSymbolName = nullptr;
        std::vector<MemRange> memRanges;
        std::vector<DumpModuleEntry> modules;

        ~DumpAnalysisContext()
        {
            for (auto& m : modules)
                m.CloseLocalImage();
        }
    };

    GlassMutex g_dbgHelpMutex;
    DumpAnalysisContext* g_activeCtx = nullptr;

    void EmitNativeProgress(const DumpAnalysisContext& ctx, GlassSettingsCrashProgressKind kind,
        DWORD current = 0, DWORD total = 0, const wchar_t* name = nullptr) noexcept
    {
        if (ctx.progress.callback)
            ctx.progress.callback(ctx.progress.context, kind, current, total, name);
    }

    BOOL CALLBACK SymbolProgressCallback(HANDLE /*hProcess*/, ULONG action, ULONG64 /*data*/, ULONG64 userContext)
    {
        auto* ctx = reinterpret_cast<DumpAnalysisContext*>(static_cast<uintptr_t>(userContext));
        if (ctx && ctx->currentSymbolName)
        {
            switch (action)
            {
            case CBA_DEFERRED_SYMBOL_LOAD_START:
                EmitNativeProgress(*ctx, GlassSettingsCrashProgressSymbolStart, 0, 0, ctx->currentSymbolName);
                break;
            case CBA_DEFERRED_SYMBOL_LOAD_COMPLETE:
                EmitNativeProgress(*ctx, GlassSettingsCrashProgressSymbolComplete, 0, 0, ctx->currentSymbolName);
                break;
            case CBA_DEFERRED_SYMBOL_LOAD_FAILURE:
#ifdef CBA_DEFERRED_SYMBOL_LOAD_PARTIAL
            case CBA_DEFERRED_SYMBOL_LOAD_PARTIAL:
#endif
#ifdef CBA_DEFERRED_SYMBOL_LOAD_CANCEL
            case CBA_DEFERRED_SYMBOL_LOAD_CANCEL:
#endif
                EmitNativeProgress(*ctx, GlassSettingsCrashProgressSymbolFailure, 0, 0, ctx->currentSymbolName);
                break;
            default:
                break;
            }
        }
        return FALSE;
    }

    [[nodiscard]] std::wstring WideBaseName(const std::wstring& path)
    {
        const size_t pos = path.find_last_of(L"\\/");
        return (pos == std::wstring::npos) ? path : path.substr(pos + 1);
    }

    [[nodiscard]] bool EqualsIgnoreCase(std::wstring_view a, std::wstring_view b) noexcept
    {
        if (a.size() != b.size())
            return false;
        return _wcsnicmp(a.data(), b.data(), a.size()) == 0;
    }

    [[nodiscard]] bool StartsWithIgnoreCase(std::wstring_view text, std::wstring_view prefix) noexcept
    {
        if (text.size() < prefix.size())
            return false;
        return _wcsnicmp(text.data(), prefix.data(), prefix.size()) == 0;
    }

    [[nodiscard]] bool IsGlassModuleName(std::wstring_view baseName) noexcept
    {
        return EqualsIgnoreCase(baseName, L"GlassCompat.dll")
            || EqualsIgnoreCase(baseName, L"GlassCore.dll")
            || EqualsIgnoreCase(baseName, L"WndCompat.dll")
            || EqualsIgnoreCase(baseName, L"ExplorerCompat.dll")
            || EqualsIgnoreCase(baseName, L"TaskbarCompat.dll")
            || EqualsIgnoreCase(baseName, L"UICompat.dll")
            || EqualsIgnoreCase(baseName, L"GlassHost.exe")
            || EqualsIgnoreCase(baseName, L"GlassSettings.exe")
            || EqualsIgnoreCase(baseName, L"GlassSettings.Native.dll")
            || EqualsIgnoreCase(baseName, L"GlassShellExt.dll")
            || EqualsIgnoreCase(baseName, L"GlassSetup.exe")
            || EqualsIgnoreCase(baseName, L"OpenGlass.dll")
            || EqualsIgnoreCase(baseName, L"GlassShellHost.exe");
    }

    [[nodiscard]] std::string WideToUtf8(std::wstring_view w)
    {
        if (w.empty())
            return {};
        const int needed = WideCharToMultiByte(
            CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
        if (needed <= 0)
            return {};
        std::string out(static_cast<size_t>(needed), '\0');
        WideCharToMultiByte(
            CP_UTF8, 0, w.data(), static_cast<int>(w.size()), out.data(), needed, nullptr, nullptr);
        return out;
    }

    [[nodiscard]] std::wstring Utf8ToWide(std::string_view s)
    {
        if (s.empty())
            return {};
        const int needed = MultiByteToWideChar(
            CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
        if (needed <= 0)
            return {};
        std::wstring out(static_cast<size_t>(needed), L'\0');
        MultiByteToWideChar(
            CP_UTF8, 0, s.data(), static_cast<int>(s.size()), out.data(), needed);
        return out;
    }

    [[nodiscard]] bool IsSafeFlatPdbName(std::wstring_view name) noexcept
    {
        if (name.size() < 5 || name.size() > 128)
            return false;
        if (!EqualsIgnoreCase(name.substr(name.size() - 4), L".pdb"))
            return false;
        if (name.find(L"..") != std::wstring_view::npos)
            return false;
        for (const wchar_t ch : name)
        {
            if (ch == L'\\' || ch == L'/' || ch == L':' || ch == L'*' || ch == L'?' ||
                ch == L'"' || ch == L'<' || ch == L'>' || ch == L'|' || ch < 0x20)
                return false;
        }
        return true;
    }

    void ParseModuleRsds(
        const DumpAnalysisContext& ctx,
        const MINIDUMP_LOCATION_DESCRIPTOR& cvLoc,
        std::wstring& outPdbName,
        std::wstring& outPdbId)
    {
        outPdbName.clear();
        outPdbId.clear();
        if (cvLoc.DataSize < 25 || cvLoc.DataSize > 4096)
            return;
        const uint64_t endOff = static_cast<uint64_t>(cvLoc.Rva) + cvLoc.DataSize;
        if (!ctx.dumpBase || endOff > ctx.dumpSize)
            return;

        const uint8_t* cv = ctx.dumpBase + cvLoc.Rva;
        uint32_t sig = 0;
        std::memcpy(&sig, cv, sizeof(sig));
        if (sig != 0x53445352u) // 'RSDS'
            return;

        uint32_t d1 = 0;
        uint16_t d2 = 0;
        uint16_t d3 = 0;
        uint32_t age = 0;
        std::memcpy(&d1, cv + 4, 4);
        std::memcpy(&d2, cv + 8, 2);
        std::memcpy(&d3, cv + 10, 2);
        const uint8_t* d4 = cv + 12;
        std::memcpy(&age, cv + 20, 4);

        const size_t nameMax = static_cast<size_t>(cvLoc.DataSize) - 24;
        size_t nameLen = 0;
        while (nameLen < nameMax && cv[24 + nameLen] != 0)
            ++nameLen;
        if (nameLen == 0)
            return;

        const std::wstring rawName = Utf8ToWide(std::string_view(reinterpret_cast<const char*>(cv + 24), nameLen));
        const std::wstring basePdb = WideBaseName(rawName);
        if (!IsSafeFlatPdbName(basePdb))
            return;

        wchar_t idBuf[48]{};
        const int written = swprintf_s(
            idBuf,
            std::size(idBuf),
            L"%08X%04X%04X%02X%02X%02X%02X%02X%02X%02X%02X%X",
            d1,
            static_cast<unsigned>(d2),
            static_cast<unsigned>(d3),
            static_cast<unsigned>(d4[0]),
            static_cast<unsigned>(d4[1]),
            static_cast<unsigned>(d4[2]),
            static_cast<unsigned>(d4[3]),
            static_cast<unsigned>(d4[4]),
            static_cast<unsigned>(d4[5]),
            static_cast<unsigned>(d4[6]),
            static_cast<unsigned>(d4[7]),
            age);
        if (written < 33)
            return;

        outPdbName = basePdb;
        outPdbId.assign(idBuf, static_cast<size_t>(written));
    }

    [[nodiscard]] std::wstring ExtractSymbolCacheRoot(const wchar_t* symbolPath)
    {
        if (!symbolPath || !symbolPath[0])
            return {};

        const std::wstring_view full(symbolPath);
        size_t pos = 0;
        while (pos < full.size())
        {
            const size_t semi = full.find(L';', pos);
            const std::wstring_view seg = (semi == std::wstring_view::npos)
                ? full.substr(pos)
                : full.substr(pos, semi - pos);
            pos = (semi == std::wstring_view::npos) ? full.size() : (semi + 1);

            if (seg.empty())
                continue;

            std::wstring_view candidate;
            if (StartsWithIgnoreCase(seg, L"srv*") || StartsWithIgnoreCase(seg, L"cache*"))
            {
                const size_t firstStar = seg.find(L'*');
                const size_t secondStar = seg.find(L'*', firstStar + 1);
                candidate = (secondStar == std::wstring_view::npos)
                    ? seg.substr(firstStar + 1)
                    : seg.substr(firstStar + 1, secondStar - (firstStar + 1));
            }
            else if (seg.find(L'*') == std::wstring_view::npos)
            {
                candidate = seg;
            }

            if (candidate.empty())
                continue;

            std::wstring dir(candidate);
            while (dir.size() > 3 && (dir.back() == L'\\' || dir.back() == L'/'))
                dir.pop_back();

            const DWORD attrs = GetFileAttributesW(dir.c_str());
            if (attrs != INVALID_FILE_ATTRIBUTES &&
                (attrs & FILE_ATTRIBUTE_DIRECTORY) != 0 &&
                (attrs & FILE_ATTRIBUTE_REPARSE_POINT) == 0)
            {
                return dir;
            }
        }
        return {};
    }

    [[nodiscard]] std::wstring TryFindCachedPdbPath(
        const std::wstring& cacheRoot,
        const DumpModuleEntry& m)
    {
        if (cacheRoot.empty() || m.pdbFileName.empty() || m.pdbId.empty())
            return {};

        std::wstring path = cacheRoot;
        if (!path.empty() && path.back() != L'\\' && path.back() != L'/')
            path.push_back(L'\\');
        path += m.pdbFileName;
        path.push_back(L'\\');
        path += m.pdbId;
        path.push_back(L'\\');
        path += m.pdbFileName;

        const DWORD attrs = GetFileAttributesW(path.c_str());
        if (attrs == INVALID_FILE_ATTRIBUTES ||
            (attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) != 0)
        {
            return {};
        }
        return path;
    }

    void AppendJsonEscaped(std::string& out, std::string_view s)
    {
        out.push_back('"');
        for (const unsigned char c : s)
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
                if (c < 0x20)
                {
                    char buf[8];
                    std::snprintf(buf, sizeof(buf), "\\u%04x", static_cast<unsigned>(c));
                    out += buf;
                }
                else
                {
                    out.push_back(static_cast<char>(c));
                }
                break;
            }
        }
        out.push_back('"');
    }

    void AppendJsonHex(std::string& out, uint64_t value, bool is64)
    {
        char buf[32];
        if (is64)
            std::snprintf(buf, sizeof(buf), "\"0x%016llX\"", static_cast<unsigned long long>(value));
        else
            std::snprintf(buf, sizeof(buf), "\"0x%08X\"", static_cast<unsigned>(value & 0xFFFFFFFFu));
        out += buf;
    }

    [[nodiscard]] bool ReadDumpString(
        const DumpAnalysisContext& ctx,
        RVA rva,
        std::wstring& out) noexcept
    {
        out.clear();
        if (rva == 0 || static_cast<size_t>(rva) + sizeof(ULONG32) > ctx.dumpSize)
            return false;
        ULONG32 byteLen = 0;
        std::memcpy(&byteLen, ctx.dumpBase + rva, sizeof(byteLen));
        if (byteLen == 0 || byteLen > 65536 || (byteLen % 2) != 0)
            return false;
        const size_t strOff = static_cast<size_t>(rva) + sizeof(ULONG32);
        if (strOff + byteLen > ctx.dumpSize)
            return false;
        out.assign(
            reinterpret_cast<const wchar_t*>(ctx.dumpBase + strOff),
            byteLen / sizeof(wchar_t));
        while (!out.empty() && out.back() == L'\0')
            out.pop_back();
        return !out.empty();
    }

    [[nodiscard]] bool RvaToFileOffset(
        const DumpModuleEntry& mod,
        uint32_t rva,
        size_t& outFileOff,
        size_t& outAvail) noexcept
    {
        for (const auto& s : mod.sections)
        {
            const uint32_t span = (s.virtualSize > 0) ? s.virtualSize : s.rawSize;
            if (rva >= s.virtualAddress && rva < s.virtualAddress + span)
            {
                const uint32_t delta = rva - s.virtualAddress;
                if (delta >= s.rawSize)
                    return false;
                const size_t foff = static_cast<size_t>(s.rawOffset) + delta;
                if (foff >= mod.fileSize)
                    return false;
                outFileOff = foff;
                outAvail = std::min<size_t>(s.rawSize - delta, mod.fileSize - foff);
                return true;
            }
        }
        return false;
    }

    void TryAttachLocalImage(DumpModuleEntry& mod) noexcept
    {
        if (mod.fullPath.empty())
            return;

        HANDLE hFile = CreateFileW(
            mod.fullPath.c_str(),
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (hFile == INVALID_HANDLE_VALUE)
            return;

        LARGE_INTEGER li{};
        if (!GetFileSizeEx(hFile, &li) || li.QuadPart < 512 || li.QuadPart > (256ll * 1024 * 1024))
        {
            CloseHandle(hFile);
            return;
        }

        HANDLE hMap = CreateFileMappingW(hFile, nullptr, PAGE_READONLY, 0, 0, nullptr);
        if (!hMap)
        {
            CloseHandle(hFile);
            return;
        }

        const auto* view = static_cast<const uint8_t*>(MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, 0));
        if (!view)
        {
            CloseHandle(hMap);
            CloseHandle(hFile);
            return;
        }

        const size_t fileSize = static_cast<size_t>(li.QuadPart);
        bool matched = false;
        uint32_t pdataRva = 0;
        uint32_t pdataSize = 0;
        std::vector<LocalPeSection> sections;

        if (fileSize >= sizeof(IMAGE_DOS_HEADER))
        {
            const auto* dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(view);
            if (dos->e_magic == IMAGE_DOS_SIGNATURE && dos->e_lfanew > 0)
            {
                const size_t ntOff = static_cast<size_t>(dos->e_lfanew);
                if (ntOff + sizeof(uint32_t) + sizeof(IMAGE_FILE_HEADER) + sizeof(uint16_t) <= fileSize)
                {
                    uint32_t peSig = 0;
                    std::memcpy(&peSig, view + ntOff, sizeof(peSig));
                    if (peSig == IMAGE_NT_SIGNATURE)
                    {
                        const auto* fh = reinterpret_cast<const IMAGE_FILE_HEADER*>(view + ntOff + sizeof(uint32_t));
                        const size_t optOff = ntOff + sizeof(uint32_t) + sizeof(IMAGE_FILE_HEADER);
                        uint16_t optMagic = 0;
                        std::memcpy(&optMagic, view + optOff, sizeof(optMagic));

                        uint32_t sizeOfImage = 0;
                        if (optMagic == IMAGE_NT_OPTIONAL_HDR64_MAGIC &&
                            optOff + sizeof(IMAGE_OPTIONAL_HEADER64) <= fileSize)
                        {
                            const auto* oh = reinterpret_cast<const IMAGE_OPTIONAL_HEADER64*>(view + optOff);
                            sizeOfImage = oh->SizeOfImage;
                            if (oh->NumberOfRvaAndSizes > IMAGE_DIRECTORY_ENTRY_EXCEPTION)
                            {
                                pdataRva = oh->DataDirectory[IMAGE_DIRECTORY_ENTRY_EXCEPTION].VirtualAddress;
                                pdataSize = oh->DataDirectory[IMAGE_DIRECTORY_ENTRY_EXCEPTION].Size;
                            }
                        }
                        else if (optMagic == IMAGE_NT_OPTIONAL_HDR32_MAGIC &&
                            optOff + sizeof(IMAGE_OPTIONAL_HEADER32) <= fileSize)
                        {
                            const auto* oh = reinterpret_cast<const IMAGE_OPTIONAL_HEADER32*>(view + optOff);
                            sizeOfImage = oh->SizeOfImage;
                        }

                        if (fh->TimeDateStamp == mod.timeDateStamp && sizeOfImage == mod.size)
                        {
                            matched = true;
                            const size_t secOff = optOff + fh->SizeOfOptionalHeader;
                            const size_t secCount = std::min<size_t>(fh->NumberOfSections, 96);
                            if (secOff + secCount * sizeof(IMAGE_SECTION_HEADER) <= fileSize)
                            {
                                const auto* sh = reinterpret_cast<const IMAGE_SECTION_HEADER*>(view + secOff);
                                sections.reserve(secCount);
                                for (size_t i = 0; i < secCount; ++i)
                                {
                                    sections.push_back(LocalPeSection{
                                        sh[i].VirtualAddress,
                                        sh[i].Misc.VirtualSize,
                                        sh[i].PointerToRawData,
                                        sh[i].SizeOfRawData,
                                        sh[i].Characteristics
                                    });
                                }
                            }
                        }
                    }
                }
            }
        }

        if (!matched)
        {
            UnmapViewOfFile(view);
            CloseHandle(hMap);
            CloseHandle(hFile);
            return;
        }

        mod.hFile = hFile;
        mod.hMap = hMap;
        mod.fileView = view;
        mod.fileSize = fileSize;
        mod.sections = std::move(sections);

        if (pdataRva != 0 && pdataSize >= sizeof(PdataRuntimeFunction))
        {
            size_t foff = 0;
            size_t avail = 0;
            if (RvaToFileOffset(mod, pdataRva, foff, avail))
            {
                const size_t usable = std::min<size_t>(pdataSize, avail);
                const size_t count = usable / sizeof(PdataRuntimeFunction);
                if (count > 0 && count <= 500000)
                {
                    mod.pdata.resize(count);
                    std::memcpy(mod.pdata.data(), view + foff, count * sizeof(PdataRuntimeFunction));
                }
            }
        }
    }

    [[nodiscard]] const DumpModuleEntry* FindModuleByAddress(
        const DumpAnalysisContext& ctx,
        uint64_t addr) noexcept
    {
        for (const auto& m : ctx.modules)
        {
            if (addr >= m.base && addr < m.base + m.size)
                return &m;
        }
        return nullptr;
    }

    [[nodiscard]] bool ReadDumpMemoryExact(
        const DumpAnalysisContext& ctx,
        uint64_t addr,
        uint8_t* outBuf,
        size_t size,
        size_t& bytesRead,
        bool allowLocalImageFallback,
        bool* usedLocalImage = nullptr) noexcept
    {
        bytesRead = 0;
        if (usedLocalImage)
            *usedLocalImage = false;
        if (!outBuf || size == 0)
            return false;

        // 1. Search dump memory ranges (binary search by startVa).
        auto it = std::upper_bound(
            ctx.memRanges.begin(),
            ctx.memRanges.end(),
            addr,
            [](uint64_t a, const MemRange& r) { return a < r.startVa; });
        if (it != ctx.memRanges.begin())
        {
            --it;
            if (addr >= it->startVa && addr < it->startVa + it->size)
            {
                const uint64_t delta = addr - it->startVa;
                const uint64_t avail = it->size - delta;
                const size_t toCopy = static_cast<size_t>(std::min<uint64_t>(size, avail));
                const uint64_t foff = it->fileOffset + delta;
                if (foff + toCopy <= ctx.dumpSize)
                {
                    std::memcpy(outBuf, ctx.dumpBase + foff, toCopy);
                    bytesRead = toCopy;
                    return toCopy > 0;
                }
            }
        }

        // 2. Optional fallback to verified local PE image (critical for code bytes & x64 unwind).
        if (allowLocalImageFallback)
        {
            if (const auto* mod = FindModuleByAddress(ctx, addr); mod && mod->fileView)
            {
                const uint32_t rva = static_cast<uint32_t>(addr - mod->base);
                size_t foff = 0;
                size_t avail = 0;
                if (RvaToFileOffset(*mod, rva, foff, avail))
                {
                    const size_t toCopy = std::min<size_t>(size, avail);
                    std::memcpy(outBuf, mod->fileView + foff, toCopy);
                    bytesRead = toCopy;
                    if (usedLocalImage)
                        *usedLocalImage = true;
                    return toCopy > 0;
                }
            }
        }

        return false;
    }

    BOOL CALLBACK DumpReadMemoryCallback(
        HANDLE /*hProcess*/,
        DWORD64 lpBaseAddress,
        PVOID lpBuffer,
        DWORD nSize,
        LPDWORD lpNumberOfBytesRead)
    {
        if (lpNumberOfBytesRead)
            *lpNumberOfBytesRead = 0;
        if (!g_activeCtx || !lpBuffer || nSize == 0)
            return FALSE;

        size_t totalRead = 0;
        auto* dst = static_cast<uint8_t*>(lpBuffer);
        while (totalRead < nSize)
        {
            size_t chunk = 0;
            if (!ReadDumpMemoryExact(
                    *g_activeCtx,
                    lpBaseAddress + totalRead,
                    dst + totalRead,
                    nSize - totalRead,
                    chunk,
                    /*allowLocalImageFallback=*/true))
            {
                break;
            }
            if (chunk == 0)
                break;
            totalRead += chunk;
        }

        if (lpNumberOfBytesRead)
            *lpNumberOfBytesRead = static_cast<DWORD>(totalRead);
        return totalRead > 0 ? TRUE : FALSE;
    }

    DWORD64 CALLBACK DumpGetModuleBaseCallback(HANDLE /*hProcess*/, DWORD64 address)
    {
        if (!g_activeCtx)
            return 0;
        if (const auto* mod = FindModuleByAddress(*g_activeCtx, address))
            return mod->base;
        return 0;
    }

    PVOID CALLBACK DumpFunctionTableAccessCallback(HANDLE hProcess, DWORD64 addrBase)
    {
        if (g_activeCtx && g_activeCtx->is64)
        {
            if (const auto* mod = FindModuleByAddress(*g_activeCtx, addrBase); mod && !mod->pdata.empty())
            {
                const uint32_t rva = static_cast<uint32_t>(addrBase - mod->base);
                auto it = std::upper_bound(
                    mod->pdata.begin(),
                    mod->pdata.end(),
                    rva,
                    [](uint32_t target, const PdataRuntimeFunction& rf) { return target < rf.BeginAddress; });
                if (it != mod->pdata.begin())
                {
                    --it;
                    if (rva >= it->BeginAddress && rva < it->EndAddress)
                        return const_cast<PdataRuntimeFunction*>(&(*it));
                }
            }
        }
        return SymFunctionTableAccess64(hProcess, addrBase);
    }

    struct ResolvedFrame
    {
        uint64_t pc = 0;
        uint64_t retAddr = 0;
        uint64_t sp = 0;
        uint64_t fp = 0;
        std::wstring moduleName;
        uint64_t moduleBase = 0;
        uint64_t rva = 0;
        bool isGlass = false;
        std::wstring symbolName;
        uint64_t displacement = 0;
        std::wstring sourceFile;
        uint32_t sourceLine = 0;
        bool isInline = false;
    };

    struct RawCandidate
    {
        uint64_t stackAddr = 0;
        uint64_t targetAddr = 0;
        std::wstring moduleName;
        uint64_t rva = 0;
        bool isGlass = false;
        bool callVerified = false;
        std::wstring symbolName;
        uint64_t displacement = 0;
    };

    struct ThreadStackResult
    {
        uint32_t threadId = 0;
        bool isFaulting = false;
        bool hasGlassFrame = false;
        std::vector<ResolvedFrame> frames;
        std::vector<RawCandidate> rawCandidates;
    };

    void ResolveSymbolForAddress(
        const DumpAnalysisContext& ctx,
        uint64_t addr,
        std::wstring& outSymbol,
        uint64_t& outDisp,
        std::wstring& outFile,
        uint32_t& outLine)
    {
        outSymbol.clear();
        outDisp = 0;
        outFile.clear();
        outLine = 0;

        if (!ctx.symHandle || addr == 0)
            return;

        alignas(SYMBOL_INFOW) uint8_t symBuf[sizeof(SYMBOL_INFOW) + MAX_SYM_NAME * sizeof(wchar_t)]{};
        auto* sym = reinterpret_cast<SYMBOL_INFOW*>(symBuf);
        sym->SizeOfStruct = sizeof(SYMBOL_INFOW);
        sym->MaxNameLen = MAX_SYM_NAME;

        if (const auto* mod = FindModuleByAddress(ctx, addr))
            ctx.currentSymbolName = !mod->pdbFileName.empty() ? mod->pdbFileName.c_str() : mod->baseName.c_str();
        DWORD64 disp = 0;
        if (SymFromAddrW(ctx.symHandle, addr, &disp, sym))
        {
            outSymbol.assign(sym->Name, sym->NameLen);
            outDisp = disp;
        }

        IMAGEHLP_LINEW64 line{};
        line.SizeOfStruct = sizeof(IMAGEHLP_LINEW64);
        DWORD lineDisp = 0;
        if (SymGetLineFromAddrW64(ctx.symHandle, addr, &lineDisp, &line) && line.FileName)
        {
            outFile = line.FileName;
            outLine = line.LineNumber;
        }
        ctx.currentSymbolName = nullptr;
    }

    [[nodiscard]] bool IsExecutableAddress(const DumpModuleEntry& mod, uint64_t addr) noexcept
    {
        const uint32_t rva = static_cast<uint32_t>(addr - mod.base);
        if (!mod.sections.empty())
        {
            for (const auto& s : mod.sections)
            {
                const uint32_t span = (s.virtualSize > 0) ? s.virtualSize : s.rawSize;
                if (rva >= s.virtualAddress && rva < s.virtualAddress + span)
                    return (s.characteristics & IMAGE_SCN_MEM_EXECUTE) != 0;
            }
            return false;
        }
        return rva >= 0x1000 && rva < mod.size;
    }

    [[nodiscard]] bool LooksLikeCallSite(const DumpAnalysisContext& ctx, uint64_t retAddr) noexcept
    {
        if (retAddr < 8)
            return false;
        uint8_t bytes[7]{};
        size_t got = 0;
        if (!ReadDumpMemoryExact(ctx, retAddr - 7, bytes, sizeof(bytes), got, /*allowLocalImageFallback=*/true) || got < 7)
            return false;

        // CALL rel32: E8 xx xx xx xx (5 bytes before retAddr -> bytes[2])
        if (bytes[2] == 0xE8)
            return true;
        // CALL r/m: FF /2 at -2, -3, -4, -6 (ModRM reg bits 5..3 == 2 => (modrm & 0x38) == 0x10)
        if (bytes[5] == 0xFF && (bytes[6] & 0x38) == 0x10)
            return true;
        if (bytes[4] == 0xFF && (bytes[5] & 0x38) == 0x10)
            return true;
        if (bytes[3] == 0xFF && (bytes[4] & 0x38) == 0x10)
            return true;
        if (bytes[1] == 0xFF && (bytes[2] & 0x38) == 0x10)
            return true;
        // REX + FF /2 at -3/-4/-7 for x64
        if (ctx.is64 && (bytes[4] & 0xF0) == 0x40 && bytes[5] == 0xFF && (bytes[6] & 0x38) == 0x10)
            return true;
        return false;
    }

    void ScanRawStackCandidates(
        const DumpAnalysisContext& ctx,
        uint64_t sp,
        std::vector<RawCandidate>& out)
    {
        out.clear();
        if (sp == 0)
            return;

        uint8_t stackBuf[kRawStackScanBytes]{};
        size_t got = 0;
        if (!ReadDumpMemoryExact(ctx, sp, stackBuf, sizeof(stackBuf), got, /*allowLocalImageFallback=*/false) || got < 8)
            return;

        const size_t wordSize = ctx.is64 ? 8u : 4u;
        std::unordered_set<uint64_t> seen;
        std::vector<RawCandidate> unverified;

        for (size_t off = 0; off + wordSize <= got; off += wordSize)
        {
            uint64_t val = 0;
            if (ctx.is64)
                std::memcpy(&val, stackBuf + off, 8);
            else
            {
                uint32_t v32 = 0;
                std::memcpy(&v32, stackBuf + off, 4);
                val = v32;
            }

            if (val < 0x10000u)
                continue;

            const auto* mod = FindModuleByAddress(ctx, val);
            if (!mod || !IsExecutableAddress(*mod, val))
                continue;
            if (!seen.insert(val).second)
                continue;

            const bool verified = LooksLikeCallSite(ctx, val);
            RawCandidate cand{};
            cand.stackAddr = sp + off;
            cand.targetAddr = val;
            cand.moduleName = mod->baseName;
            cand.rva = val - mod->base;
            cand.isGlass = mod->isGlass;
            cand.callVerified = verified;

            std::wstring dummyFile;
            uint32_t dummyLine = 0;
            ResolveSymbolForAddress(ctx, val, cand.symbolName, cand.displacement, dummyFile, dummyLine);

            if (verified || cand.isGlass)
            {
                if (out.size() < kMaxRawStackCandidates)
                    out.push_back(std::move(cand));
            }
            else if (unverified.size() < kMaxRawStackCandidates)
            {
                unverified.push_back(std::move(cand));
            }
        }

        for (auto& u : unverified)
        {
            if (out.size() >= kMaxRawStackCandidates)
                break;
            out.push_back(std::move(u));
        }
    }

    ThreadStackResult WalkThreadStack(
        const DumpAnalysisContext& ctx,
        uint32_t threadId,
        const uint8_t* rawCtx,
        size_t rawCtxSize,
        bool isFaulting,
        bool includeRawFallback)
    {
        ThreadStackResult result{};
        result.threadId = threadId;
        result.isFaulting = isFaulting;

        if (!rawCtx || rawCtxSize == 0)
            return result;

        // Determine per-context architecture (handles WOW64 cleanly).
        bool ctxIs64 = ctx.is64;
        if (rawCtxSize == sizeof(DumpContextX86))
            ctxIs64 = false;
        else if (rawCtxSize >= sizeof(DumpContextAmd64))
            ctxIs64 = true;

        alignas(16) uint8_t ctxCopy[sizeof(DumpContextAmd64)]{};
        const size_t copyLen = std::min<size_t>(rawCtxSize, sizeof(ctxCopy));
        std::memcpy(ctxCopy, rawCtx, copyLen);

        STACKFRAME_EX frame{};
        frame.StackFrameSize = sizeof(STACKFRAME_EX);
        DWORD machine = IMAGE_FILE_MACHINE_AMD64;
        uint64_t initialSp = 0;

        if (ctxIs64)
        {
            const auto* c64 = reinterpret_cast<const DumpContextAmd64*>(ctxCopy);
            machine = IMAGE_FILE_MACHINE_AMD64;
            frame.AddrPC.Offset = c64->Rip;
            frame.AddrPC.Mode = AddrModeFlat;
            frame.AddrFrame.Offset = c64->Rbp;
            frame.AddrFrame.Mode = AddrModeFlat;
            frame.AddrStack.Offset = c64->Rsp;
            frame.AddrStack.Mode = AddrModeFlat;
            initialSp = c64->Rsp;
        }
        else
        {
            const auto* c32 = reinterpret_cast<const DumpContextX86*>(ctxCopy);
            machine = IMAGE_FILE_MACHINE_I386;
            frame.AddrPC.Offset = c32->Eip;
            frame.AddrPC.Mode = AddrModeFlat;
            frame.AddrFrame.Offset = c32->Ebp;
            frame.AddrFrame.Mode = AddrModeFlat;
            frame.AddrStack.Offset = c32->Esp;
            frame.AddrStack.Mode = AddrModeFlat;
            initialSp = c32->Esp;
        }

        HMODULE hDbg = GetModuleHandleW(L"DbgHelp.dll");
        const auto fnWalkEx = hDbg ? reinterpret_cast<FnStackWalkEx>(GetProcAddress(hDbg, "StackWalkEx")) : nullptr;
        const auto fnInlineCount = hDbg ? reinterpret_cast<FnSymAddrIncludeInlineTrace>(GetProcAddress(hDbg, "SymAddrIncludeInlineTrace")) : nullptr;
        const auto fnQueryInline = hDbg ? reinterpret_cast<FnSymQueryInlineTrace>(GetProcAddress(hDbg, "SymQueryInlineTrace")) : nullptr;
        const auto fnFromInline = hDbg ? reinterpret_cast<FnSymFromInlineContextW>(GetProcAddress(hDbg, "SymFromInlineContextW")) : nullptr;
        const auto fnLineInline = hDbg ? reinterpret_cast<FnSymGetLineFromInlineContextW>(GetProcAddress(hDbg, "SymGetLineFromInlineContextW")) : nullptr;

        STACKFRAME64 frame64{};
        frame64.AddrPC = frame.AddrPC;
        frame64.AddrFrame = frame.AddrFrame;
        frame64.AddrStack = frame.AddrStack;

        uint64_t prevPc = 0;
        uint64_t prevSp = 0;
        int repeatedCount = 0;

        for (DWORD idx = 0; idx < kMaxFramesPerThread; ++idx)
        {
            BOOL ok = FALSE;
            if (fnWalkEx)
            {
                ok = fnWalkEx(
                    machine,
                    ctx.symHandle,
                    nullptr,
                    &frame,
                    ctxCopy,
                    DumpReadMemoryCallback,
                    DumpFunctionTableAccessCallback,
                    DumpGetModuleBaseCallback,
                    nullptr,
                    SYM_STKWALK_DEFAULT);
            }
            else
            {
                ok = StackWalk64(
                    machine,
                    ctx.symHandle,
                    nullptr,
                    &frame64,
                    ctxCopy,
                    DumpReadMemoryCallback,
                    DumpFunctionTableAccessCallback,
                    DumpGetModuleBaseCallback,
                    nullptr);
                frame.AddrPC = frame64.AddrPC;
                frame.AddrReturn = frame64.AddrReturn;
                frame.AddrStack = frame64.AddrStack;
                frame.AddrFrame = frame64.AddrFrame;
            }

            if (!ok || frame.AddrPC.Offset == 0)
                break;

            if (frame.AddrPC.Offset == prevPc && frame.AddrStack.Offset == prevSp)
            {
                if (++repeatedCount >= 2)
                    break;
            }
            else
            {
                repeatedCount = 0;
            }
            prevPc = frame.AddrPC.Offset;
            prevSp = frame.AddrStack.Offset;

            const auto* mod = FindModuleByAddress(ctx, frame.AddrPC.Offset);

            // Emit inline frames (if available from PDBs) before the parent frame.
            if (fnInlineCount && fnQueryInline && fnFromInline && ctx.symHandle)
            {
                const DWORD inlineFrames = fnInlineCount(ctx.symHandle, frame.AddrPC.Offset);
                if (inlineFrames > 0)
                {
                    DWORD inlineCtx = 0;
                    DWORD inlineIdx = 0;
                    if (fnQueryInline(ctx.symHandle, frame.AddrPC.Offset, 0, frame.AddrPC.Offset, frame.AddrPC.Offset, &inlineCtx, &inlineIdx))
                    {
                        const DWORD limit = std::min<DWORD>(inlineFrames, kMaxInlineFramesPerFrame);
                        for (DWORD ii = 0; ii < limit; ++ii)
                        {
                            alignas(SYMBOL_INFOW) uint8_t sbuf[sizeof(SYMBOL_INFOW) + MAX_SYM_NAME * sizeof(wchar_t)]{};
                            auto* sym = reinterpret_cast<SYMBOL_INFOW*>(sbuf);
                            sym->SizeOfStruct = sizeof(SYMBOL_INFOW);
                            sym->MaxNameLen = MAX_SYM_NAME;
                            DWORD64 disp = 0;
                            if (fnFromInline(ctx.symHandle, frame.AddrPC.Offset, inlineCtx, &disp, sym))
                            {
                                ResolvedFrame inl{};
                                inl.pc = frame.AddrPC.Offset;
                                inl.retAddr = frame.AddrReturn.Offset;
                                inl.sp = frame.AddrStack.Offset;
                                inl.fp = frame.AddrFrame.Offset;
                                inl.isInline = true;
                                if (mod)
                                {
                                    inl.moduleName = mod->baseName;
                                    inl.moduleBase = mod->base;
                                    inl.rva = frame.AddrPC.Offset - mod->base;
                                    inl.isGlass = mod->isGlass;
                                }
                                inl.symbolName.assign(sym->Name, sym->NameLen);
                                inl.displacement = disp;
                                if (fnLineInline)
                                {
                                    IMAGEHLP_LINEW64 ln{};
                                    ln.SizeOfStruct = sizeof(IMAGEHLP_LINEW64);
                                    DWORD ldisp = 0;
                                    if (fnLineInline(ctx.symHandle, frame.AddrPC.Offset, inlineCtx, mod ? mod->base : 0, &ldisp, &ln) && ln.FileName)
                                    {
                                        inl.sourceFile = ln.FileName;
                                        inl.sourceLine = ln.LineNumber;
                                    }
                                }
                                if (inl.isGlass)
                                    result.hasGlassFrame = true;
                                result.frames.push_back(std::move(inl));
                            }
                            ++inlineCtx;
                        }
                    }
                }
            }

            ResolvedFrame rf{};
            rf.pc = frame.AddrPC.Offset;
            rf.retAddr = frame.AddrReturn.Offset;
            rf.sp = frame.AddrStack.Offset;
            rf.fp = frame.AddrFrame.Offset;
            if (mod)
            {
                rf.moduleName = mod->baseName;
                rf.moduleBase = mod->base;
                rf.rva = frame.AddrPC.Offset - mod->base;
                rf.isGlass = mod->isGlass;
                if (rf.isGlass)
                    result.hasGlassFrame = true;
            }
            ResolveSymbolForAddress(
                ctx,
                frame.AddrPC.Offset,
                rf.symbolName,
                rf.displacement,
                rf.sourceFile,
                rf.sourceLine);

            result.frames.push_back(std::move(rf));
        }

        const bool suspiciousStack = result.frames.size() < 4
            || !ctxIs64
            || (!result.frames.empty() && result.frames.back().moduleName.empty());
        if (includeRawFallback && suspiciousStack && initialSp != 0)
            ScanRawStackCandidates(ctx, initialSp, result.rawCandidates);

        return result;
    }

    void AppendFramesJson(std::string& json, const std::vector<ResolvedFrame>& frames, bool is64)
    {
        json += '[';
        for (size_t i = 0; i < frames.size(); ++i)
        {
            if (i > 0)
                json += ',';
            const auto& f = frames[i];
            json += "{\"pc\":";
            AppendJsonHex(json, f.pc, is64);
            json += ",\"ret\":";
            AppendJsonHex(json, f.retAddr, is64);
            json += ",\"sp\":";
            AppendJsonHex(json, f.sp, is64);
            json += ",\"module\":";
            AppendJsonEscaped(json, WideToUtf8(f.moduleName));
            json += ",\"rva\":";
            AppendJsonHex(json, f.rva, false);
            json += ",\"isGlass\":";
            json += f.isGlass ? "true" : "false";
            json += ",\"isInline\":";
            json += f.isInline ? "true" : "false";
            json += ",\"symbol\":";
            AppendJsonEscaped(json, WideToUtf8(f.symbolName));
            json += ",\"disp\":";
            AppendJsonHex(json, f.displacement, false);
            if (!f.sourceFile.empty())
            {
                json += ",\"file\":";
                AppendJsonEscaped(json, WideToUtf8(f.sourceFile));
                json += ",\"line\":";
                json += std::to_string(f.sourceLine);
            }
            json += '}';
        }
        json += ']';
    }

    HRESULT AnalyzeDumpImpl(
        const wchar_t* dumpPath,
        const wchar_t* symbolPath,
        BOOL allowRemoteSymbols,
        NativeProgressSink progress,
        std::string& outJson)
    {
        outJson.clear();
        if (!dumpPath || !dumpPath[0])
            return E_INVALIDARG;

        HANDLE hFile = CreateFileW(
            dumpPath,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            nullptr);
        if (hFile == INVALID_HANDLE_VALUE)
            return HRESULT_FROM_WIN32(GetLastError());

        LARGE_INTEGER li{};
        if (!GetFileSizeEx(hFile, &li) || li.QuadPart < static_cast<LONGLONG>(sizeof(MINIDUMP_HEADER)))
        {
            CloseHandle(hFile);
            return HRESULT_FROM_WIN32(ERROR_BAD_FORMAT);
        }

        HANDLE hMap = CreateFileMappingW(hFile, nullptr, PAGE_READONLY, 0, 0, nullptr);
        if (!hMap)
        {
            const DWORD gle = GetLastError();
            CloseHandle(hFile);
            return HRESULT_FROM_WIN32(gle);
        }

        void* view = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, 0);
        if (!view)
        {
            const DWORD gle = GetLastError();
            CloseHandle(hMap);
            CloseHandle(hFile);
            return HRESULT_FROM_WIN32(gle);
        }

        auto cleanupMap = [&]() noexcept {
            UnmapViewOfFile(view);
            CloseHandle(hMap);
            CloseHandle(hFile);
        };

        const auto* hdr = static_cast<const MINIDUMP_HEADER*>(view);
        if (hdr->Signature != MINIDUMP_SIGNATURE)
        {
            cleanupMap();
            return HRESULT_FROM_WIN32(ERROR_BAD_FORMAT);
        }

        DumpAnalysisContext ctx{};
        ctx.progress = progress;
        ctx.dumpBase = static_cast<const uint8_t*>(view);
        ctx.dumpSize = static_cast<size_t>(li.QuadPart);

        // 1. SystemInfo -> architecture
        MINIDUMP_DIRECTORY* dir = nullptr;
        void* streamPtr = nullptr;
        ULONG streamSize = 0;
        if (MiniDumpReadDumpStream(view, SystemInfoStream, &dir, &streamPtr, &streamSize) &&
            streamPtr && streamSize >= sizeof(MINIDUMP_SYSTEM_INFO))
        {
            const auto* si = static_cast<const MINIDUMP_SYSTEM_INFO*>(streamPtr);
            ctx.is64 = (si->ProcessorArchitecture == PROCESSOR_ARCHITECTURE_AMD64 ||
                        si->ProcessorArchitecture == PROCESSOR_ARCHITECTURE_ARM64);
        }

        // 2. MemoryList + Memory64List
        if (MiniDumpReadDumpStream(view, MemoryListStream, &dir, &streamPtr, &streamSize) &&
            streamPtr && streamSize >= sizeof(ULONG32))
        {
            const auto* ml = static_cast<const MINIDUMP_MEMORY_LIST*>(streamPtr);
            const size_t maxEntries = (streamSize - offsetof(MINIDUMP_MEMORY_LIST, MemoryRanges)) / sizeof(MINIDUMP_MEMORY_DESCRIPTOR);
            const size_t count = std::min<size_t>(ml->NumberOfMemoryRanges, maxEntries);
            ctx.memRanges.reserve(count);
            for (size_t i = 0; i < count; ++i)
            {
                const auto& r = ml->MemoryRanges[i];
                if (r.Memory.DataSize > 0 && static_cast<uint64_t>(r.Memory.Rva) + r.Memory.DataSize <= ctx.dumpSize)
                {
                    ctx.memRanges.push_back(MemRange{
                        r.StartOfMemoryRange,
                        r.Memory.DataSize,
                        r.Memory.Rva
                    });
                }
            }
        }
        if (MiniDumpReadDumpStream(view, Memory64ListStream, &dir, &streamPtr, &streamSize) &&
            streamPtr && streamSize >= sizeof(MINIDUMP_MEMORY64_LIST))
        {
            const auto* ml64 = static_cast<const MINIDUMP_MEMORY64_LIST*>(streamPtr);
            const size_t maxEntries = (streamSize - offsetof(MINIDUMP_MEMORY64_LIST, MemoryRanges)) / sizeof(MINIDUMP_MEMORY_DESCRIPTOR64);
            const size_t count = std::min<size_t>(static_cast<size_t>(ml64->NumberOfMemoryRanges), maxEntries);
            uint64_t curOff = ml64->BaseRva;
            ctx.memRanges.reserve(ctx.memRanges.size() + count);
            for (size_t i = 0; i < count; ++i)
            {
                const auto& r = ml64->MemoryRanges[i];
                if (r.DataSize > 0 && curOff + r.DataSize <= ctx.dumpSize)
                {
                    ctx.memRanges.push_back(MemRange{
                        r.StartOfMemoryRange,
                        r.DataSize,
                        curOff
                    });
                }
                curOff += r.DataSize;
            }
        }
        std::sort(ctx.memRanges.begin(), ctx.memRanges.end(),
            [](const MemRange& a, const MemRange& b) { return a.startVa < b.startVa; });

        // 3. ModuleList + local verified PE images (.pdata & code fallback)
        if (MiniDumpReadDumpStream(view, ModuleListStream, &dir, &streamPtr, &streamSize) &&
            streamPtr && streamSize >= sizeof(ULONG32))
        {
            const auto* mods = static_cast<const MINIDUMP_MODULE_LIST*>(streamPtr);
            const size_t maxMods = (streamSize - offsetof(MINIDUMP_MODULE_LIST, Modules)) / sizeof(MINIDUMP_MODULE);
            const size_t count = std::min<size_t>(mods->NumberOfModules, maxMods);
            ctx.modules.reserve(count);
            for (size_t i = 0; i < count; ++i)
            {
                const auto& m = mods->Modules[i];
                DumpModuleEntry entry{};
                entry.base = m.BaseOfImage;
                entry.size = m.SizeOfImage;
                entry.timeDateStamp = m.TimeDateStamp;
                entry.checkSum = m.CheckSum;
                (void)ReadDumpString(ctx, m.ModuleNameRva, entry.fullPath);
                entry.baseName = WideBaseName(entry.fullPath);
                entry.isGlass = IsGlassModuleName(entry.baseName);
                ParseModuleRsds(ctx, m.CvRecord, entry.pdbFileName, entry.pdbId);
                TryAttachLocalImage(entry);
                ctx.modules.push_back(std::move(entry));
            }
        }

        // 4. ExceptionStream
        uint32_t faultingTid = 0;
        uint32_t exceptionCode = 0;
        uint32_t exceptionFlags = 0;
        uint64_t exceptionAddress = 0;
        std::vector<uint64_t> exceptionParams;
        const uint8_t* exceptionCtxPtr = nullptr;
        size_t exceptionCtxSize = 0;

        if (MiniDumpReadDumpStream(view, ExceptionStream, &dir, &streamPtr, &streamSize) &&
            streamPtr && streamSize >= sizeof(MINIDUMP_EXCEPTION_STREAM))
        {
            const auto* ex = static_cast<const MINIDUMP_EXCEPTION_STREAM*>(streamPtr);
            faultingTid = ex->ThreadId;
            exceptionCode = ex->ExceptionRecord.ExceptionCode;
            exceptionFlags = ex->ExceptionRecord.ExceptionFlags;
            exceptionAddress = ex->ExceptionRecord.ExceptionAddress;
            const uint32_t nParams = std::min<uint32_t>(ex->ExceptionRecord.NumberParameters, EXCEPTION_MAXIMUM_PARAMETERS);
            for (uint32_t i = 0; i < nParams; ++i)
                exceptionParams.push_back(ex->ExceptionRecord.ExceptionInformation[i]);

            if (ex->ThreadContext.DataSize > 0 &&
                static_cast<uint64_t>(ex->ThreadContext.Rva) + ex->ThreadContext.DataSize <= ctx.dumpSize)
            {
                exceptionCtxPtr = ctx.dumpBase + ex->ThreadContext.Rva;
                exceptionCtxSize = ex->ThreadContext.DataSize;
                if (exceptionCtxSize == sizeof(DumpContextX86))
                    ctx.is64 = false;
                else if (exceptionCtxSize >= sizeof(DumpContextAmd64))
                    ctx.is64 = true;
            }
        }

        // 5. Initialize DbgHelp session (serialized by caller under g_dbgHelpMutex)
        g_activeCtx = &ctx;

        static std::atomic<ULONG_PTR> s_symHandleSeq{ 0x474C5359u };
        HANDLE hSym = reinterpret_cast<HANDLE>(s_symHandleSeq.fetch_add(1u, std::memory_order_relaxed));
        DWORD opts = SYMOPT_UNDNAME | SYMOPT_DEFERRED_LOADS | SYMOPT_LOAD_LINES |
                     SYMOPT_FAIL_CRITICAL_ERRORS | SYMOPT_NO_PROMPTS | SYMOPT_EXACT_SYMBOLS;
        if (!allowRemoteSymbols)
            opts |= SYMOPT_IGNORE_NT_SYMPATH;
        SymSetOptions(opts);

        const wchar_t* effectiveSymPath = (symbolPath && symbolPath[0]) ? symbolPath : nullptr;
        const bool symOk = SymInitializeW(hSym, effectiveSymPath, FALSE) != FALSE;
        ctx.symHandle = symOk ? hSym : nullptr;

        if (symOk)
        {
            if (ctx.progress.callback)
                (void)SymRegisterCallbackW64(hSym, SymbolProgressCallback, static_cast<ULONG64>(reinterpret_cast<uintptr_t>(&ctx)));
            const std::wstring cacheRoot = ExtractSymbolCacheRoot(effectiveSymPath);
            const DWORD total = static_cast<DWORD>(ctx.modules.size());
            for (size_t i = 0; i < ctx.modules.size(); ++i)
            {
                const auto& m = ctx.modules[i];
                const DWORD current = static_cast<DWORD>(i + 1);
                if (i == 0 || i + 1 == ctx.modules.size() || m.isGlass || current % 16 == 0)
                    EmitNativeProgress(ctx, GlassSettingsCrashProgressModule, current, total, m.baseName.c_str());
                ctx.currentSymbolName = !m.pdbFileName.empty() ? m.pdbFileName.c_str() : m.baseName.c_str();
                DWORD64 loadedBase = 0;
                const std::wstring cachedPdb = TryFindCachedPdbPath(cacheRoot, m);
                if (!cachedPdb.empty())
                {
                    loadedBase = SymLoadModuleExW(
                        hSym,
                        nullptr,
                        cachedPdb.c_str(),
                        !m.baseName.empty() ? m.baseName.c_str() : nullptr,
                        m.base,
                        m.size,
                        nullptr,
                        0);
                }
                if (loadedBase == 0)
                {
                    const wchar_t* imgName = !m.fullPath.empty() ? m.fullPath.c_str() : m.baseName.c_str();
                    (void)SymLoadModuleExW(hSym, nullptr, imgName, nullptr, m.base, m.size, nullptr, 0);
                }
                ctx.currentSymbolName = nullptr;
            }
            EmitNativeProgress(ctx, GlassSettingsCrashProgressModulesDone, total, total);
        }

        EmitNativeProgress(ctx, GlassSettingsCrashProgressWalking);
        // 6. Walk faulting thread + Glass-related threads
        ThreadStackResult faultingStack{};
        std::vector<ThreadStackResult> relatedStacks;

        // Locate faulting thread context in ThreadList if ExceptionStream lacked one.
        struct RawThreadInfo
        {
            uint32_t tid;
            const uint8_t* ctxPtr;
            size_t ctxSize;
        };
        std::vector<RawThreadInfo> threads;
        if (MiniDumpReadDumpStream(view, ThreadListStream, &dir, &streamPtr, &streamSize) &&
            streamPtr && streamSize >= sizeof(ULONG32))
        {
            const auto* tl = static_cast<const MINIDUMP_THREAD_LIST*>(streamPtr);
            const size_t maxThreads = (streamSize - offsetof(MINIDUMP_THREAD_LIST, Threads)) / sizeof(MINIDUMP_THREAD);
            const size_t count = std::min<size_t>(tl->NumberOfThreads, maxThreads);
            threads.reserve(count);
            for (size_t i = 0; i < count; ++i)
            {
                const auto& t = tl->Threads[i];
                if (t.ThreadContext.DataSize > 0 &&
                    static_cast<uint64_t>(t.ThreadContext.Rva) + t.ThreadContext.DataSize <= ctx.dumpSize)
                {
                    threads.push_back(RawThreadInfo{
                        t.ThreadId,
                        ctx.dumpBase + t.ThreadContext.Rva,
                        t.ThreadContext.DataSize
                    });
                }
            }
        }

        if (!exceptionCtxPtr && faultingTid != 0)
        {
            for (const auto& t : threads)
            {
                if (t.tid == faultingTid)
                {
                    exceptionCtxPtr = t.ctxPtr;
                    exceptionCtxSize = t.ctxSize;
                    break;
                }
            }
        }

        if (exceptionCtxPtr)
        {
            faultingStack = WalkThreadStack(
                ctx,
                faultingTid,
                exceptionCtxPtr,
                exceptionCtxSize,
                /*isFaulting=*/true,
                /*includeRawFallback=*/true);
        }

        for (const auto& t : threads)
        {
            if (t.tid == faultingTid)
                continue;
            if (relatedStacks.size() >= kMaxGlassRelatedThreads)
                break;
            auto walked = WalkThreadStack(
                ctx,
                t.tid,
                t.ctxPtr,
                t.ctxSize,
                /*isFaulting=*/false,
                /*includeRawFallback=*/false);
            if (walked.hasGlassFrame)
                relatedStacks.push_back(std::move(walked));
        }

        EmitNativeProgress(ctx, GlassSettingsCrashProgressComplete);

        // 7. Code bytes around faulting IP
        std::string codeBytesHex;
        std::string codeBytesSource = "unavailable";
        if (exceptionAddress >= kCodeBytesHalfWindow)
        {
            uint8_t codeBuf[kCodeBytesHalfWindow * 2]{};
            size_t got = 0;
            bool usedLocal = false;
            if (ReadDumpMemoryExact(
                    ctx,
                    exceptionAddress - kCodeBytesHalfWindow,
                    codeBuf,
                    sizeof(codeBuf),
                    got,
                    /*allowLocalImageFallback=*/true,
                    &usedLocal) && got > 0)
            {
                codeBytesSource = usedLocal ? "local-image" : "dump";
                char hbuf[4];
                for (size_t i = 0; i < got; ++i)
                {
                    if (i > 0)
                        codeBytesHex.push_back(' ');
                    std::snprintf(hbuf, sizeof(hbuf), "%02X", codeBuf[i]);
                    codeBytesHex += hbuf;
                }
            }
        }

        // 8. Build JSON output
        outJson.reserve(16384);
        outJson += "{\"ok\":true,\"arch\":\"";
        outJson += ctx.is64 ? "x64" : "x86";
        outJson += "\",\"threadCount\":";
        outJson += std::to_string(threads.size());
        outJson += ",\"faultingTid\":";
        outJson += std::to_string(faultingTid);
        outJson += ",\"exceptionCode\":";
        AppendJsonHex(outJson, exceptionCode, false);
        outJson += ",\"exceptionFlags\":";
        AppendJsonHex(outJson, exceptionFlags, false);
        outJson += ",\"exceptionAddress\":";
        AppendJsonHex(outJson, exceptionAddress, ctx.is64);
        outJson += ",\"exceptionParams\":[";
        for (size_t i = 0; i < exceptionParams.size(); ++i)
        {
            if (i > 0)
                outJson += ',';
            AppendJsonHex(outJson, exceptionParams[i], ctx.is64);
        }
        outJson += "],\"codeBytesSource\":";
        AppendJsonEscaped(outJson, codeBytesSource);
        outJson += ",\"codeBytes\":";
        AppendJsonEscaped(outJson, codeBytesHex);

        // Registers
        outJson += ",\"registers\":{";
        if (exceptionCtxPtr)
        {
            if (exceptionCtxSize >= sizeof(DumpContextAmd64))
            {
                const auto* r = reinterpret_cast<const DumpContextAmd64*>(exceptionCtxPtr);
                auto addReg = [&](const char* name, uint64_t val, bool first) {
                    if (!first) outJson += ',';
                    outJson += '"'; outJson += name; outJson += "\":";
                    AppendJsonHex(outJson, val, true);
                };
                addReg("RIP", r->Rip, true);
                addReg("RSP", r->Rsp, false);
                addReg("RBP", r->Rbp, false);
                addReg("RAX", r->Rax, false);
                addReg("RBX", r->Rbx, false);
                addReg("RCX", r->Rcx, false);
                addReg("RDX", r->Rdx, false);
                addReg("RSI", r->Rsi, false);
                addReg("RDI", r->Rdi, false);
                addReg("R8", r->R8, false);
                addReg("R9", r->R9, false);
                addReg("R10", r->R10, false);
                addReg("R11", r->R11, false);
                addReg("R12", r->R12, false);
                addReg("R13", r->R13, false);
                addReg("R14", r->R14, false);
                addReg("R15", r->R15, false);
                outJson += ",\"EFlags\":";
                AppendJsonHex(outJson, r->EFlags, false);
            }
            else if (exceptionCtxSize >= sizeof(DumpContextX86))
            {
                const auto* r = reinterpret_cast<const DumpContextX86*>(exceptionCtxPtr);
                auto addReg = [&](const char* name, uint32_t val, bool first) {
                    if (!first) outJson += ',';
                    outJson += '"'; outJson += name; outJson += "\":";
                    AppendJsonHex(outJson, val, false);
                };
                addReg("EIP", r->Eip, true);
                addReg("ESP", r->Esp, false);
                addReg("EBP", r->Ebp, false);
                addReg("EAX", r->Eax, false);
                addReg("EBX", r->Ebx, false);
                addReg("ECX", r->Ecx, false);
                addReg("EDX", r->Edx, false);
                addReg("ESI", r->Esi, false);
                addReg("EDI", r->Edi, false);
                addReg("EFlags", r->EFlags, false);
            }
        }
        outJson += '}';

        // Faulting thread stack
        outJson += ",\"faultingStack\":";
        AppendFramesJson(outJson, faultingStack.frames, ctx.is64);

        // Raw stack candidates
        outJson += ",\"rawStackCandidates\":[";
        for (size_t i = 0; i < faultingStack.rawCandidates.size(); ++i)
        {
            if (i > 0)
                outJson += ',';
            const auto& c = faultingStack.rawCandidates[i];
            outJson += "{\"sp\":";
            AppendJsonHex(outJson, c.stackAddr, ctx.is64);
            outJson += ",\"target\":";
            AppendJsonHex(outJson, c.targetAddr, ctx.is64);
            outJson += ",\"module\":";
            AppendJsonEscaped(outJson, WideToUtf8(c.moduleName));
            outJson += ",\"rva\":";
            AppendJsonHex(outJson, c.rva, false);
            outJson += ",\"isGlass\":";
            outJson += c.isGlass ? "true" : "false";
            outJson += ",\"callVerified\":";
            outJson += c.callVerified ? "true" : "false";
            outJson += ",\"symbol\":";
            AppendJsonEscaped(outJson, WideToUtf8(c.symbolName));
            outJson += ",\"disp\":";
            AppendJsonHex(outJson, c.displacement, false);
            outJson += '}';
        }
        outJson += ']';

        // Glass-related threads
        outJson += ",\"glassThreads\":[";
        for (size_t i = 0; i < relatedStacks.size(); ++i)
        {
            if (i > 0)
                outJson += ',';
            outJson += "{\"tid\":";
            outJson += std::to_string(relatedStacks[i].threadId);
            outJson += ",\"frames\":";
            AppendFramesJson(outJson, relatedStacks[i].frames, ctx.is64);
            outJson += '}';
        }
        outJson += "]}";

        if (symOk)
            SymCleanup(hSym);
        g_activeCtx = nullptr;
        cleanupMap();
        return S_OK;
    }

    HRESULT AnalyzeDumpAlloc(
        const wchar_t* dumpPath,
        const wchar_t* symbolPath,
        BOOL allowRemoteSymbols,
        NativeProgressSink progress,
        char** outUtf8Json,
        DWORD* outByteLen)
    {
        std::string json;
        const HRESULT hr = AnalyzeDumpImpl(dumpPath, symbolPath, allowRemoteSymbols, progress, json);
        if (FAILED(hr))
            return hr;

        auto* copy = static_cast<char*>(std::malloc(json.size() + 1));
        if (!copy)
            return E_OUTOFMEMORY;
        std::memcpy(copy, json.data(), json.size());
        copy[json.size()] = '\0';
        *outUtf8Json = copy;
        *outByteLen = static_cast<DWORD>(json.size());
        return S_OK;
    }

    // Plain C SEH wrapper (no C++ objects with destructors -> no MSVC C2712):
    // catches AV/in-page errors on truncated or corrupted dumps.
    HRESULT AnalyzeDumpSehGuarded(
        const wchar_t* dumpPath,
        const wchar_t* symbolPath,
        BOOL allowRemoteSymbols,
        NativeProgressSink progress,
        char** outUtf8Json,
        DWORD* outByteLen) noexcept
    {
        __try
        {
            return AnalyzeDumpAlloc(dumpPath, symbolPath, allowRemoteSymbols, progress, outUtf8Json, outByteLen);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            g_activeCtx = nullptr;
            return HRESULT_FROM_NT(GetExceptionCode());
        }
    }
} // namespace

extern "C"
{
    __declspec(dllexport) HRESULT WINAPI GlassSettings_AnalyzeCrashDumpV1(
        const wchar_t* dumpPath,
        const wchar_t* symbolPath,
        BOOL allowRemoteSymbols,
        char** outUtf8Json,
        DWORD* outByteLen) noexcept
    {
        if (!outUtf8Json || !outByteLen)
            return E_INVALIDARG;
        *outUtf8Json = nullptr;
        *outByteLen = 0;
        if (!dumpPath || !dumpPath[0])
            return E_INVALIDARG;
        GlassLockGuard<GlassMutex> lock(g_dbgHelpMutex);
        return AnalyzeDumpSehGuarded(dumpPath, symbolPath, allowRemoteSymbols, {}, outUtf8Json, outByteLen);
    }

    __declspec(dllexport) HRESULT WINAPI GlassSettings_AnalyzeCrashDumpV2(
        const wchar_t* dumpPath,
        const wchar_t* symbolPath,
        BOOL allowRemoteSymbols,
        GlassSettingsCrashProgressCallback progress,
        void* progressContext,
        char** outUtf8Json,
        DWORD* outByteLen) noexcept
    {
        if (!outUtf8Json || !outByteLen)
            return E_INVALIDARG;
        *outUtf8Json = nullptr;
        *outByteLen = 0;
        if (!dumpPath || !dumpPath[0])
            return E_INVALIDARG;
        GlassLockGuard<GlassMutex> lock(g_dbgHelpMutex);
        return AnalyzeDumpSehGuarded(dumpPath, symbolPath, allowRemoteSymbols, {progress, progressContext}, outUtf8Json, outByteLen);
    }

    __declspec(dllexport) void WINAPI GlassSettings_FreeCrashDumpText(char* ptr) noexcept
    {
        std::free(ptr);
    }

    __declspec(dllexport) HRESULT WINAPI GlassSettings_VerifyAuthenticodeFile(
        const wchar_t* filePath,
        wchar_t* signerOut,
        DWORD cchSigner) noexcept
    {
        if (signerOut && cchSigner > 0)
            signerOut[0] = L'\0';
        if (!filePath || !filePath[0])
            return E_INVALIDARG;

        WINTRUST_FILE_INFO fileInfo{};
        fileInfo.cbStruct = sizeof(fileInfo);
        fileInfo.pcwszFilePath = filePath;

        WINTRUST_DATA wt{};
        wt.cbStruct = sizeof(wt);
        wt.dwUIChoice = WTD_UI_NONE;
        wt.fdwRevocationChecks = WTD_REVOKE_NONE;
        wt.dwUnionChoice = WTD_CHOICE_FILE;
        wt.pFile = &fileInfo;
        wt.dwStateAction = WTD_STATEACTION_VERIFY;
        wt.dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL;

        GUID action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
        const LONG status = WinVerifyTrust(static_cast<HWND>(INVALID_HANDLE_VALUE), &action, &wt);

        if (status == ERROR_SUCCESS && signerOut && cchSigner > 0 && wt.hWVTStateData)
        {
            if (CRYPT_PROVIDER_DATA* provData = WTHelperProvDataFromStateData(wt.hWVTStateData))
            {
                if (CRYPT_PROVIDER_SGNR* sgnr = WTHelperGetProvSignerFromChain(provData, 0, FALSE, 0))
                {
                    if (CRYPT_PROVIDER_CERT* provCert = WTHelperGetProvCertFromChain(sgnr, 0);
                        provCert && provCert->pCert)
                    {
                        (void)CertGetNameStringW(
                            provCert->pCert,
                            CERT_NAME_SIMPLE_DISPLAY_TYPE,
                            0,
                            nullptr,
                            signerOut,
                            cchSigner);
                    }
                }
            }
        }

        wt.dwStateAction = WTD_STATEACTION_CLOSE;
        (void)WinVerifyTrust(static_cast<HWND>(INVALID_HANDLE_VALUE), &action, &wt);

        if (status != ERROR_SUCCESS)
            return HRESULT_FROM_WIN32(static_cast<DWORD>(status));

        if (signerOut && cchSigner > 0 && signerOut[0] == L'\0')
        {
            HCERTSTORE hStore = nullptr;
            HCRYPTMSG hMsg = nullptr;
            DWORD enc = 0, contentType = 0, fmtType = 0;
            if (CryptQueryObject(
                    CERT_QUERY_OBJECT_FILE,
                    filePath,
                    CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED,
                    CERT_QUERY_FORMAT_FLAG_BINARY,
                    0,
                    &enc,
                    &contentType,
                    &fmtType,
                    &hStore,
                    &hMsg,
                    nullptr))
            {
                DWORD signerInfoSize = 0;
                if (CryptMsgGetParam(hMsg, CMSG_SIGNER_INFO_PARAM, 0, nullptr, &signerInfoSize) &&
                    signerInfoSize > 0 && signerInfoSize <= 65536)
                {
                    std::vector<uint8_t> siBuf(signerInfoSize);
                    if (CryptMsgGetParam(hMsg, CMSG_SIGNER_INFO_PARAM, 0, siBuf.data(), &signerInfoSize))
                    {
                        const auto* si = reinterpret_cast<const CMSG_SIGNER_INFO*>(siBuf.data());
                        CERT_INFO certInfo{};
                        certInfo.Issuer = si->Issuer;
                        certInfo.SerialNumber = si->SerialNumber;
                        PCCERT_CONTEXT cert = CertFindCertificateInStore(
                            hStore,
                            X509_ASN_ENCODING | PKCS_7_ASN_ENCODING,
                            0,
                            CERT_FIND_SUBJECT_CERT,
                            &certInfo,
                            nullptr);
                        if (cert)
                        {
                            (void)CertGetNameStringW(
                                cert,
                                CERT_NAME_SIMPLE_DISPLAY_TYPE,
                                0,
                                nullptr,
                                signerOut,
                                cchSigner);
                            CertFreeCertificateContext(cert);
                        }
                    }
                }
                if (hMsg)
                    CryptMsgClose(hMsg);
                if (hStore)
                    CertCloseStore(hStore, 0);
            }
        }

        return S_OK;
    }

    // ── Авто-отчёт: сбор отчёта о падении — обязанность GlassSettings.Native ──
    // Платформенный хост (GlassCompat) НЕ запускает GlassSettings.exe: он стартует
    // rundll32 с входом GlassSettings_GenerateCrashReportFileRundll этой DLL.
    // Флаги: bit0 — загружать символы с сервера Microsoft (srv*), без него только
    // локальный кэш; bit1 — маскировать пути профиля пользователя в отчёте.
    __declspec(dllexport) HRESULT WINAPI GlassSettings_GenerateCrashReportFileV1(
        const wchar_t* dumpPath,
        const wchar_t* reportPath,
        DWORD flags) noexcept
    {
        if (!dumpPath || !dumpPath[0] || !reportPath || !reportPath[0])
            return E_INVALIDARG;
        const bool allowRemote = (flags & 1u) != 0;
        const bool redact = (flags & 2u) != 0;

        struct MutexGuard
        {
            HANDLE handle = nullptr;
            ~MutexGuard()
            {
                if (handle)
                {
                    ReleaseMutex(handle);
                    CloseHandle(handle);
                }
            }
        };
        MutexGuard mutexGuard;
        mutexGuard.handle = CreateMutexW(nullptr, FALSE, L"Local\\GlassPlatform.AutoReport.Lock");
        if (!mutexGuard.handle)
            return HRESULT_FROM_WIN32(GetLastError());
        const DWORD waitResult = WaitForSingleObject(mutexGuard.handle, 240000);
        if (waitResult != WAIT_OBJECT_0 && waitResult != WAIT_ABANDONED)
            return E_FAIL;

        if (GetFileAttributesW(reportPath) != INVALID_FILE_ATTRIBUTES)
            return S_FALSE;

        // Дождаться стабильности дампа (аналог managed WaitForDumpFileStable).
        {
            long long previous = -1;
            bool stable = false;
            for (int i = 0; i < 12 && !stable; ++i)
            {
                HANDLE h = CreateFileW(dumpPath, GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                    OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
                long long len = -1;
                if (h != INVALID_HANDLE_VALUE)
                {
                    LARGE_INTEGER sz{};
                    if (GetFileSizeEx(h, &sz))
                        len = sz.QuadPart;
                    CloseHandle(h);
                }
                if (len >= 64 && len == previous)
                    stable = true;
                previous = len;
                if (!stable)
                    Sleep(500);
            }
            if (!stable && previous < 64)
                return S_FALSE;
        }

        // Символ-путь как SymbolCacheService.BuildSymbolPath: кэш %SystemDrive%\Symbols.
        std::wstring symbolPath;
        {
            wchar_t sysDir[MAX_PATH]{};
            const DWORD n = GetSystemDirectoryW(sysDir, MAX_PATH);
            std::wstring driveRoot = L"C:\\";
            if (n > 0 && n < MAX_PATH)
            {
                const std::wstring full(sysDir, n);
                if (full.size() >= 2 && full[1] == L':')
                    driveRoot = full.substr(0, 2) + L"\\";
            }
            const std::wstring cache = driveRoot + L"Symbols";
            if (allowRemote)
            {
                CreateDirectoryW(cache.c_str(), nullptr);
                symbolPath = L"srv*" + cache + L"*https://msdl.microsoft.com/download/symbols";
            }
            else if (GetFileAttributesW(cache.c_str()) != INVALID_FILE_ATTRIBUTES)
            {
                symbolPath = L"cache*" + cache;
            }
        }

        char* jsonPtr = nullptr;
        DWORD jsonLen = 0;
        HRESULT hr = E_FAIL;
        {
            GlassLockGuard<GlassMutex> lock(g_dbgHelpMutex);
            hr = AnalyzeDumpSehGuarded(dumpPath, symbolPath.c_str(),
                allowRemote ? TRUE : FALSE, {}, &jsonPtr, &jsonLen);
        }
        if (FAILED(hr) || !jsonPtr)
        {
            if (jsonPtr)
                std::free(jsonPtr);
            return FAILED(hr) ? hr : E_FAIL;
        }
        std::string json(jsonPtr, jsonLen);
        std::free(jsonPtr);

        auto trimCopy = [](std::string s) -> std::string
        {
            const size_t b = s.find_first_not_of(" \t\r\n");
            if (b == std::string::npos)
                return {};
            const size_t e = s.find_last_not_of(" \t\r\n");
            return s.substr(b, e - b + 1);
        };
        auto fieldRaw = [&](const char* key) -> std::string
        {
            const std::string pat = std::string("\"") + key + "\":";
            size_t pos = json.find(pat);
            if (pos == std::string::npos)
                return {};
            pos += pat.size();
            if (pos < json.size() && json[pos] == '"')
            {
                std::string v;
                for (size_t i = pos + 1; i < json.size(); ++i)
                {
                    const char c = json[i];
                    if (c == '\\' && i + 1 < json.size())
                    {
                        v += json[i + 1];
                        ++i;
                        continue;
                    }
                    if (c == '"')
                        break;
                    v += c;
                }
                return v;
            }
            size_t e = pos;
            while (e < json.size() && json[e] != ',' && json[e] != '}')
                ++e;
            return pos <= e ? trimCopy(json.substr(pos, e - pos)) : std::string{};
        };
        auto exceptionName = [](unsigned long code) -> std::string
        {
            switch (code)
            {
            case 0xC0000005UL: return "STATUS_ACCESS_VIOLATION";
            case 0xC0000374UL: return "STATUS_HEAP_CORRUPTION";
            case 0xC00000FDUL: return "STATUS_STACK_OVERFLOW";
            case 0xC000001DUL: return "STATUS_ILLEGAL_INSTRUCTION";
            case 0xC0000094UL: return "STATUS_INTEGER_DIVIDE_BY_ZERO";
            case 0xC0000095UL: return "STATUS_INTEGER_OVERFLOW";
            case 0xC0000409UL: return "STATUS_STACK_BUFFER_OVERRUN";
            case 0x80000003UL: return "STATUS_BREAKPOINT";
            case 0x80000004UL: return "STATUS_SINGLE_STEP";
            case 0xE06D7363UL: return "CPP_EXCEPTION";
            default: return "STATUS_UNKNOWN";
            }
        };

        const std::string excRaw = fieldRaw("exceptionCode");
        unsigned long excCode = 0;
        try { excCode = std::stoul(excRaw, nullptr, 16); } catch (...) { excCode = 0; }

        std::wstring procWide(dumpPath);
        {
            const size_t sep = procWide.find_last_of(L"\\/");
            if (sep != std::wstring::npos)
                procWide = procWide.substr(sep + 1);
            if (procWide.size() > 4 &&
                _wcsicmp(procWide.c_str() + procWide.size() - 4, L".dmp") == 0)
                procWide.resize(procWide.size() - 4);
        }
        std::string pidText;
        {
            const size_t dot = procWide.find_last_of(L'.');
            if (dot != std::wstring::npos && dot + 1 < procWide.size())
            {
                bool digits = true;
                for (size_t i = dot + 1; i < procWide.size(); ++i)
                    if (procWide[i] < L'0' || procWide[i] > L'9')
                        digits = false;
                if (digits)
                {
                    pidText = WideToUtf8(procWide.substr(dot + 1));
                    procWide.resize(dot);
                }
            }
        }

        std::string generatedUtc;
        {
            SYSTEMTIME st{};
            GetSystemTime(&st);
            wchar_t buf[64]{};
            swprintf_s(buf, L"%04u-%02d-%02dT%02d:%02d:%02dZ",
                st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
            generatedUtc = WideToUtf8(buf);
        }

        std::string paramsRaw;
        {
            const std::string pat = "\"exceptionParams\":";
            const size_t pos = json.find(pat);
            if (pos != std::string::npos)
            {
                const size_t b = json.find('[', pos + pat.size());
                const size_t e = b == std::string::npos ? b : json.find(']', b);
                if (b != std::string::npos && e != std::string::npos)
                    paramsRaw = json.substr(b, e - b + 1);
            }
        }

        std::string text;
        text += "GLASS PLATFORM CRASH REPORT (v1)\r\n";
        text += "Collector: GlassSettings.Native (GlassSettings_GenerateCrashReportFileV1)\r\n";
        text += "Engine: Built-in DbgHelp StackWalkEx\r\n";
        text += "Process: " + WideToUtf8(procWide) + " (pid " +
            (pidText.empty() ? std::string("?") : pidText) + ", arch " + fieldRaw("arch") + ")\r\n";
        text += "DumpFile: " + WideToUtf8(dumpPath) + "\r\n";
        text += "Exception: " + (excRaw.empty() ? std::string("0x00000000") : excRaw) +
            " (" + exceptionName(excCode) + ")\r\n";
        text += "ExceptionAddress: " + fieldRaw("exceptionAddress") + "\r\n";
        text += "FaultingThreadId: " + fieldRaw("faultingTid") + "\r\n";
        text += "ThreadCount: " + fieldRaw("threadCount") + "\r\n";
        text += "Arch: " + fieldRaw("arch") + "\r\n";
        text += "SymbolMode: " +
            (symbolPath.empty() ? std::string("none") : WideToUtf8(symbolPath)) + "\r\n";
        text += "GeneratedUtc: " + generatedUtc + "\r\n";
        text += "\r\n[EXCEPTION_AND_REGISTERS]\r\n";
        text += "ExceptionCode: " + excRaw + "\r\n";
        text += "ExceptionFlags: " + fieldRaw("exceptionFlags") + "\r\n";
        text += "ExceptionAddress: " + fieldRaw("exceptionAddress") + "\r\n";
        if (!paramsRaw.empty())
            text += "ExceptionParameters: " + paramsRaw + "\r\n";
        text += "\r\n[NATIVE_ANALYSIS_JSON]\r\n";
        text += json;
        text += "\r\n";

        if (redact)
        {
            auto lowerAscii = [](const std::string& s) -> std::string
            {
                std::string r = s;
                for (char& c : r)
                    if (c >= 'A' && c <= 'Z')
                        c = static_cast<char>(c - 'A' + 'a');
                return r;
            };
            auto replaceAllCI = [&](std::string& haystack, const std::string& needle,
                                    const std::string& repl)
            {
                if (needle.empty())
                    return;
                const std::string lowerNeedle = lowerAscii(needle);
                std::string lowerText = lowerAscii(haystack);
                size_t pos = 0;
                while (true)
                {
                    const size_t f = lowerText.find(lowerNeedle, pos);
                    if (f == std::string::npos)
                        break;
                    haystack.replace(f, needle.size(), repl);
                    lowerText.replace(f, needle.size(), lowerAscii(repl));
                    pos = f + repl.size();
                }
            };
            struct RedactItem { const wchar_t* envName; const char* token; };
            const RedactItem items[] = {
                { L"USERPROFILE", "%USERPROFILE%" },
                { L"LOCALAPPDATA", "%LOCALAPPDATA%" },
                { L"APPDATA", "%APPDATA%" },
            };
            for (const auto& it : items)
            {
                wchar_t buf[MAX_PATH * 4]{};
                const DWORD n = GetEnvironmentVariableW(it.envName, buf, MAX_PATH * 4);
                if (n == 0 || n >= MAX_PATH * 4)
                    continue;
                const std::string raw = WideToUtf8(std::wstring_view(buf, n));
                replaceAllCI(text, raw, it.token);
                std::string escaped;
                for (char c : raw)
                {
                    if (c == '\\')
                        escaped += "\\\\";
                    else
                        escaped += c;
                }
                replaceAllCI(text, escaped, it.token);
            }
        }

        {
            std::wstring p(reportPath);
            size_t pos = 0;
            while ((pos = p.find(L'\\', pos)) != std::wstring::npos)
            {
                if (pos > 0)
                    CreateDirectoryW(p.substr(0, pos).c_str(), nullptr);
                ++pos;
            }
        }
        const std::wstring tempPath = std::wstring(reportPath) + L".tmp." +
            std::to_wstring(GetCurrentProcessId()) + L"." + std::to_wstring(GetTickCount64());
        HANDLE hFile = CreateFileW(tempPath.c_str(), GENERIC_WRITE, 0, nullptr,
            CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hFile == INVALID_HANDLE_VALUE)
            return HRESULT_FROM_WIN32(GetLastError());
        bool ok = true;
        size_t written = 0;
        while (written < text.size())
        {
            DWORD did = 0;
            const DWORD chunk = static_cast<DWORD>(
                std::min<size_t>(text.size() - written, 1u << 20));
            if (!WriteFile(hFile, text.data() + written, chunk, &did, nullptr) || did == 0)
            {
                ok = false;
                break;
            }
            written += did;
        }
        if (ok)
            FlushFileBuffers(hFile);
        const DWORD writeError = ok ? ERROR_SUCCESS : GetLastError();
        CloseHandle(hFile);
        if (!ok)
        {
            DeleteFileW(tempPath.c_str());
            return HRESULT_FROM_WIN32(writeError);
        }
        if (!MoveFileExW(tempPath.c_str(), reportPath,
                MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        {
            const DWORD err = GetLastError();
            DeleteFileW(tempPath.c_str());
            return HRESULT_FROM_WIN32(err);
        }
        return S_OK;
    }

    // Вход для rundll32: параметры приходят ТОЛЬКО через окружение дочернего
    // процесса (GLASS_AUTOREPORT_DUMP / GLASS_AUTOREPORT_REPORT / GLASS_AUTOREPORT_FLAGS),
    // потому что rundll32 отдаёт командную строку входу в ANSI и пути с Unicode
    // в ней теряются.
    __declspec(dllexport) void WINAPI GlassSettings_GenerateCrashReportFileRundll(
        HWND, HINSTANCE, LPSTR, int) noexcept
    {
        wchar_t dumpPath[MAX_PATH * 4]{};
        wchar_t reportPath[MAX_PATH * 4]{};
        const DWORD d = GetEnvironmentVariableW(L"GLASS_AUTOREPORT_DUMP", dumpPath, MAX_PATH * 4);
        const DWORD r = GetEnvironmentVariableW(L"GLASS_AUTOREPORT_REPORT", reportPath, MAX_PATH * 4);
        if (d == 0 || r == 0 || d >= MAX_PATH * 4 || r >= MAX_PATH * 4)
            return;
        wchar_t flagsBuf[32]{};
        const DWORD f = GetEnvironmentVariableW(L"GLASS_AUTOREPORT_FLAGS", flagsBuf, 32);
        const DWORD flags = f > 0 ? static_cast<DWORD>(_wtol(flagsBuf)) : 0;
        (void)GlassSettings_GenerateCrashReportFileV1(dumpPath, reportPath, flags);
    }
}
