#include "SharedPch.h"

#include "DefaultProcessListsSeed.h"

#include <DefaultProcessLists.h>
#include <InjectionMode.h>

#include <cstdio>
#include <cwchar>
#include <string>

namespace GlassShared::DefaultProcessLists {
namespace {

static_assert(kModeForbidden == static_cast<unsigned>(Shared::InjectionMode::Forbidden));
static_assert(kModePopupOnly == static_cast<unsigned>(Shared::InjectionMode::PopupOnly));
static_assert(kModeFull == static_cast<unsigned>(Shared::InjectionMode::Full));

struct ListProbe
{
    bool hasEntries = false; // хотя бы одно именованное значение; значение по умолчанию не считается
    LSTATUS error = ERROR_SUCCESS;
};

ListProbe ProbeList(const wchar_t* subkey) noexcept
{
    ListProbe probe;
    HKEY key = nullptr;
    const LSTATUS open = RegOpenKeyExW(HKEY_CURRENT_USER, subkey, 0, KEY_QUERY_VALUE, &key);
    if (open == ERROR_FILE_NOT_FOUND)
        return probe;
    if (open != ERROR_SUCCESS)
    {
        probe.error = open;
        return probe;
    }
    wchar_t name[260];
    for (DWORD index = 0;; ++index)
    {
        DWORD cch = static_cast<DWORD>(sizeof(name) / sizeof(name[0]));
        const LSTATUS status = RegEnumValueW(key, index, name, &cch, nullptr, nullptr, nullptr, nullptr);
        if (status == ERROR_NO_MORE_ITEMS)
            break;
        if (status == ERROR_MORE_DATA || (status == ERROR_SUCCESS && cch > 0))
        {
            probe.hasEntries = true;
            break;
        }
        if (status != ERROR_SUCCESS)
        {
            probe.error = status;
            break;
        }
    }
    RegCloseKey(key);
    return probe;
}

void Describe(SeedResult& result, const wchar_t* list, const wchar_t* api, const wchar_t* name, LSTATUS status) noexcept
{
    result.error = status;
    wchar_t text[512];
    _snwprintf_s(text, _TRUNCATE, L"%s: %s(%s) failed with error %ld", list, api, name ? name : L"", static_cast<long>(status));
    try { result.detail = text; } catch (...) {}
}

LSTATUS WriteDword(HKEY key, const wchar_t* name, DWORD value) noexcept
{
    return RegSetValueExW(key, name, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&value), sizeof(value));
}

bool IsWindows11OrNewer() noexcept
{
    // RtlGetVersion is not subject to the manifest-based GetVersionEx lie.
    using RtlGetVersionFn = LONG (WINAPI*)(PRTL_OSVERSIONINFOW);
    const HMODULE ntdll = GetModuleHandleW(L"ntdll.dll");
    const auto fn = ntdll ? reinterpret_cast<RtlGetVersionFn>(GetProcAddress(ntdll, "RtlGetVersion")) : nullptr;
    if (!fn) return false;
    RTL_OSVERSIONINFOW version{};
    version.dwOSVersionInfoSize = sizeof(version);
    if (fn(&version) != 0) return false;
    return version.dwMajorVersion > 10
        || (version.dwMajorVersion == 10 && version.dwBuildNumber >= 22000);
}

bool FileExists(const std::wstring& path) noexcept
{
    const DWORD attributes = GetFileAttributesW(path.c_str());
    return attributes != INVALID_FILE_ATTRIBUTES && !(attributes & FILE_ATTRIBUTE_DIRECTORY);
}

bool SystemExecutableExists(const std::wstring& windowsRoot, const wchar_t* exe) noexcept
{
    if (FileExists(windowsRoot + L"\\System32\\" + exe)
        || FileExists(windowsRoot + L"\\SysWOW64\\" + exe)
        || FileExists(windowsRoot + L"\\Sysnative\\" + exe))
        return true;

    // Shell components are packaged under SystemApps\<package>\, not System32.
    const std::wstring pattern = windowsRoot + L"\\SystemApps\\*";
    WIN32_FIND_DATAW entry{};
    const HANDLE find = FindFirstFileW(pattern.c_str(), &entry);
    if (find == INVALID_HANDLE_VALUE) return false;
    bool found = false;
    do
    {
        if (!(entry.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) continue;
        if (wcscmp(entry.cFileName, L".") == 0 || wcscmp(entry.cFileName, L"..") == 0) continue;
        if (FileExists(windowsRoot + L"\\SystemApps\\" + entry.cFileName + L"\\" + exe))
        {
            found = true;
            break;
        }
    } while (FindNextFileW(find, &entry));
    FindClose(find);
    return found;
}

bool SystemExecutableExists(const wchar_t* exe) noexcept
{
    wchar_t windows[MAX_PATH]{};
    const UINT length = GetSystemWindowsDirectoryW(windows, MAX_PATH);
    if (length == 0 || length >= MAX_PATH) return false;
    std::wstring root(windows, length);
    while (!root.empty() && (root.back() == L'\\' || root.back() == L'/')) root.pop_back();
    return SystemExecutableExists(root, exe);
}

} // namespace

bool SeedMissing(SeedResult& result) noexcept
{
    result = SeedResult{};
    const bool win11 = IsWindows11OrNewer();

    {
        const ListProbe probe = ProbeList(kAttachListSubkey);
        if (probe.error != ERROR_SUCCESS)
        {
            Describe(result, L"AttachList", L"RegOpenKeyEx", nullptr, probe.error);
            return false;
        }
        if (!probe.hasEntries)
        {
            HKEY key = nullptr;
            const LSTATUS created = RegCreateKeyExW(HKEY_CURRENT_USER, kAttachListSubkey, 0, nullptr,
                REG_OPTION_NON_VOLATILE, KEY_SET_VALUE, nullptr, &key, nullptr);
            if (created != ERROR_SUCCESS)
            {
                Describe(result, L"AttachList", L"RegCreateKeyEx", nullptr, created);
                return false;
            }
            result.attachCreated = true;
            const auto writeAttach = [&](const AttachEntry& entry) {
                const LSTATUS status = WriteDword(key, entry.exe, static_cast<DWORD>(entry.mode));
                if (status != ERROR_SUCCESS)
                {
                    RegCloseKey(key);
                    Describe(result, L"AttachList", L"RegSetValueEx", entry.exe, status);
                    return false;
                }
                ++result.attachWritten;
                return true;
            };
            for (const auto& entry : kAttachList)
            {
                if (!writeAttach(entry)) return false;
            }
            // Windows 10: shell UI hosts are excluded from AttachList. They are
            // added to BlockList below when the executable exists in the OS.
            if (win11)
            {
                for (const auto& entry : kWin11ShellAttachList)
                {
                    if (!writeAttach(entry)) return false;
                }
            }
            RegCloseKey(key);
        }
    }

    {
        const ListProbe probe = ProbeList(kBlockListSubkey);
        if (probe.error != ERROR_SUCCESS)
        {
            Describe(result, L"BlockList", L"RegOpenKeyEx", nullptr, probe.error);
            return false;
        }
        if (!probe.hasEntries)
        {
            HKEY key = nullptr;
            const LSTATUS created = RegCreateKeyExW(HKEY_CURRENT_USER, kBlockListSubkey, 0, nullptr,
                REG_OPTION_NON_VOLATILE, KEY_SET_VALUE, nullptr, &key, nullptr);
            if (created != ERROR_SUCCESS)
            {
                Describe(result, L"BlockList", L"RegCreateKeyEx", nullptr, created);
                return false;
            }
            result.blockCreated = true;
            const DWORD descriptionBytes =
                static_cast<DWORD>((wcslen(kBlockListDescription) + 1) * sizeof(wchar_t));
            // Пояснение косметическое: сбой его записи не отменяет список.
            (void)RegSetValueExW(key, nullptr, 0, REG_SZ,
                reinterpret_cast<const BYTE*>(kBlockListDescription), descriptionBytes);
            const auto writeBlock = [&](const wchar_t* exe) {
                const LSTATUS status = WriteDword(key, exe, 1);
                if (status != ERROR_SUCCESS)
                {
                    RegCloseKey(key);
                    Describe(result, L"BlockList", L"RegSetValueEx", exe, status);
                    return false;
                }
                ++result.blockWritten;
                return true;
            };
            for (const wchar_t* exe : kBlockList)
            {
                if (!writeBlock(exe)) return false;
            }
            // Windows 10: exclude the Windows 11 shell hosts that are present
            // in this OS (ShellExperienceHost/StartMenuExperienceHost live in
            // SystemApps packages; SearchHost/ShellHost may be absent).
            if (!win11)
            {
                for (const auto& entry : kWin11ShellAttachList)
                {
                    if (SystemExecutableExists(entry.exe) && !writeBlock(entry.exe)) return false;
                }
            }
            RegCloseKey(key);
        }
    }
    return true;
}

void UndoSeed(const SeedResult& result) noexcept
{
    if (result.attachCreated)
        (void)RegDeleteTreeW(HKEY_CURRENT_USER, kAttachListSubkey);
    if (result.blockCreated)
        (void)RegDeleteTreeW(HKEY_CURRENT_USER, kBlockListSubkey);
}

} // namespace GlassShared::DefaultProcessLists
