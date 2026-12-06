#include "InstallLog.h"
#include "InstallSupport/GlassInstallUtil.h"
#include <shlwapi.h>
#include <cstdarg>
#include <cstdio>
#include <cwchar>

namespace {

HANDLE gLogFile = INVALID_HANDLE_VALUE;
SRWLOCK gLock = SRWLOCK_INIT;
std::wstring gLogDir;
std::wstring gSessionStamp;
unsigned gMsiLogSerial = 0;

void WriteRaw(const wchar_t* text) noexcept {
    if (!text || gLogFile == INVALID_HANDLE_VALUE) return;
    AcquireSRWLockExclusive(&gLock);
    const int bytes = WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
    if (bytes > 1) {
        std::string utf8(static_cast<size_t>(bytes - 1), '\0');
        WideCharToMultiByte(CP_UTF8, 0, text, -1, utf8.data(), bytes, nullptr, nullptr);
        utf8.push_back('\n');
        DWORD written = 0;
        WriteFile(gLogFile, utf8.data(), static_cast<DWORD>(utf8.size()), &written, nullptr);
        FlushFileBuffers(gLogFile);
    }
    ReleaseSRWLockExclusive(&gLock);
}

std::wstring NowStamp() noexcept {
    SYSTEMTIME st{};
    GetLocalTime(&st);
    wchar_t buf[64]{};
    swprintf_s(buf, L"%04u-%02u-%02u %02u:%02u:%02u.%03u",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond, st.wMilliseconds);
    return buf;
}

std::wstring FileStamp() noexcept {
    SYSTEMTIME st{};
    GetLocalTime(&st);
    wchar_t buf[32]{};
    swprintf_s(buf, L"%04u%02u%02u_%02u%02u%02u",
        st.wYear, st.wMonth, st.wDay, st.wHour, st.wMinute, st.wSecond);
    return buf;
}

bool ResolveLogDirectory(std::wstring& outDir) noexcept {
    // Logs are written by an elevated process. Never follow a user-controlled
    // Downloads/%TEMP% path to an existing log or MSI log target.
    return GlassInstallUtil::CreateSecureTempDirectory(L"GlassSetupLogs",outDir);
}

} // namespace

namespace InstallLog {

void Initialize() noexcept {
    if (gLogFile != INVALID_HANDLE_VALUE) return;
    if (gLogDir.empty() && !ResolveLogDirectory(gLogDir)) return;
    gSessionStamp = FileStamp();
    const std::wstring path = gLogDir + L"\\GlassSetup.log";
    gLogFile = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ, nullptr,
        OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (gLogFile == INVALID_HANDLE_VALUE) return;

    wchar_t exe[MAX_PATH]{};
    GetModuleFileNameW(nullptr, exe, MAX_PATH);
    LineFormat(L"======== Session %s ========", gSessionStamp.c_str());
    LineFormat(L"GlassSetup: %s", exe);
    LineFormat(L"Log directory: %s", gLogDir.c_str());
    BOOL admin = FALSE;
    SID_IDENTIFIER_AUTHORITY ntAuthority = SECURITY_NT_AUTHORITY;
    PSID adminGroup = nullptr;
    if (AllocateAndInitializeSid(&ntAuthority, 2, SECURITY_BUILTIN_DOMAIN_RID,
            DOMAIN_ALIAS_RID_ADMINS, 0, 0, 0, 0, 0, 0, &adminGroup)) {
        CheckTokenMembership(nullptr, adminGroup, &admin);
        FreeSid(adminGroup);
    }
    LineFormat(L"Process elevated (admin): %s", admin ? L"yes" : L"no");
}

void Shutdown() noexcept {
    if (gLogFile != INVALID_HANDLE_VALUE) {
        Line(L"======== Session end ========");
        CloseHandle(gLogFile);
        gLogFile = INVALID_HANDLE_VALUE;
    }
}

void Line(const wchar_t* message) noexcept {
    if (!message) return;
    if (gLogFile == INVALID_HANDLE_VALUE) Initialize();
    std::wstring line = NowStamp();
    line += L" | ";
    line += message;
    WriteRaw(line.c_str());
}

void LineFormat(const wchar_t* format, ...) noexcept {
    if (!format) return;
    wchar_t buffer[2048]{};
    va_list args;
    va_start(args, format);
    vswprintf_s(buffer, format, args);
    va_end(args);
    Line(buffer);
}

std::wstring Directory() noexcept {
    if (gLogDir.empty()) Initialize();
    return gLogDir;
}

std::wstring NextMsiVerboseLogPath(const wchar_t* msiTag) noexcept {
    if (gLogDir.empty()) Initialize();
    if (gLogDir.empty()) return {};
    if (gSessionStamp.empty()) gSessionStamp = FileStamp();
    const unsigned id = ++gMsiLogSerial;
    wchar_t tag[81]{};
    bool hasAsciiName=false;
    if (msiTag) for (size_t i=0; i<80 && msiTag[i]; ++i) {
        const wchar_t c=msiTag[i];
        const bool alphanumeric=(c>=L'A'&&c<=L'Z')||(c>=L'a'&&c<=L'z')||(c>=L'0'&&c<=L'9');
        hasAsciiName=hasAsciiName||alphanumeric;
        tag[i]=alphanumeric||c==L'-'?c:L'_';
    }
    wchar_t name[MAX_PATH]{};
    swprintf_s(name,L"GlassSetup-msi-%s_%u_%s.log",gSessionStamp.c_str(),id,hasAsciiName?tag:L"msi");
    return gLogDir + L"\\" + name;
}

} // namespace InstallLog
