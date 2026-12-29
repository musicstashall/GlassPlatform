#ifndef NOMINMAX
#define NOMINMAX // иначе windef.h определяет макросы min/max и ломает std::max
#endif

#include "NativeHost.h"

#include <winhttp.h>
#include <msi.h>
#include <winver.h>

#include <algorithm>
#include <cctype>
#include <cstdlib>
#include <iterator>
#include <cstring>
#include <cwchar>
#include <cwctype>
#include <memory>
#include <string>
#include <utility>
#include <vector>

#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "msi.lib")
#pragma comment(lib, "version.lib")

// Единый механизм проверки обновлений продуктов (GlassPlatform/Settings,
// OpenGlass, SecureUxTheme). Вызывается хостом платформы через rundll32
// (GlassSettings_CheckUpdatesSilentRundll) и напрямую из GlassSettings
// (P/Invoke GlassSettings_RunUpdateCheck) — как краш-отчёты у Native:
// хост НЕ запускает GlassSettings.exe ради проверки.
//
// Расписание (UpdateCheckInterval + метки в структуре UpdateCheckState) и
// выбор продуктов решает эта реализация. Владение продуктами:
// - x64-хост: platform64, platform32 (если установлен), settings64;
// - x86-хост всегда только своя битность: settings32, а platform32 —
//   только на x86-only установке (нет platform64). Версию x64 x86-хост
//   никогда не читает и не сравнивает; наличие x64-установки проверяется
//   лишь по самому ключу ARP, чтобы знать про очерёдность ниже;
// - на 64-системе с двойной установкой x86-проверка выполняется только
//   после x64 и только если x64 не нашла новый комплект: если новый
//   комплект уже в pending или x64 в этом интервале ещё не проверяла —
//   x86-заход откладывается/пропускается;
// - OpenGlass и SecureUxTheme — независимые пакеты (не входят в комплект
//   Glass): проверяются в штатном режиме только главным хостом, чья
//   битность равна битности системы; принудительный вызов (ручная кнопка)
//   главного хоста не требует.
// При запрете проверок (Never) все флаги и pending сбрасываются (метки
// сохраняются). Флаги найденных версий всех продуктов — биты одной
// структуры UpdateCheckState, пересчитываются из pending после каждого захода.
// Неудачная сетевая проверка не обновляет LastCheckUtc и не стирает уже
// найденное предложение — повтор в следующем запуске.

namespace
{
    constexpr wchar_t kSettingsSubKey[] = L"Software\\StanislavKa\\GlassPlatform\\GlassSettings";
    constexpr wchar_t kInstallSubKey[] = L"Software\\GlassPlatform";
    constexpr wchar_t kLegacyInstallSubKey[] = L"Software\\StanislavKa\\GlassPlatform";
    constexpr wchar_t kUninstallSubKey[] = L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\";
    constexpr wchar_t kUpdateCheckMutexName[] = L"Local\\GlassPlatform.UpdateCheck";

    constexpr bool kIs64BitBuild = sizeof(void*) == 8;

    // Продукты каталога Glass: индекс = id в бинарном блобе предложений
    // и порядок отображения (platform64, platform32, settings64, settings32).
    constexpr uint32_t kProductPlatform64 = 0;
    constexpr uint32_t kProductPlatform32 = 1;
    constexpr uint32_t kProductSettings64 = 2;
    constexpr uint32_t kProductSettings32 = 3;
    constexpr const wchar_t* kProductIds[] = { L"platform64", L"platform32", L"settings64", L"settings32" };

    constexpr wchar_t kPlatform64ProductCode[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5071}";
    constexpr wchar_t kPlatform32ProductCode[] = L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5072}";

    constexpr uint32_t kOffersBlobVersion = 1;
    constexpr size_t kOfferRecordBytes = 56; // u32 productId, u32 arch, wchar_t version[24]

    constexpr size_t kMaxHttpBodyBytes = 8 * 1024 * 1024;

    constexpr const wchar_t* kOpenGlassReleasesPageUrl = L"https://github.com/ALTaleX531/OpenGlass/releases";
    constexpr const wchar_t* kSecureUxThemeReleasesPageUrl = L"https://github.com/namazso/SecureUxTheme/releases/latest";
    constexpr const wchar_t* kGlassReleasesPageUrl = L"https://github.com/musicstashall/GlassPlatform/releases/latest";

    void TraceUpdateCheck(const wchar_t* message) noexcept
    {
        std::wstring line = L"[UpdateCheck] ";
        line += message;
        line += L"\n";
        OutputDebugStringW(line.c_str());
    }

    std::wstring TrimCopy(const std::wstring& value)
    {
        size_t begin = 0;
        while (begin < value.size() && iswspace(value[begin]))
            ++begin;
        size_t end = value.size();
        while (end > begin && iswspace(value[end - 1]))
            --end;
        return value.substr(begin, end - begin);
    }

    std::string TrimCopy(const std::string& value)
    {
        size_t begin = 0;
        while (begin < value.size() && std::isspace(static_cast<unsigned char>(value[begin])))
            ++begin;
        size_t end = value.size();
        while (end > begin && std::isspace(static_cast<unsigned char>(value[end - 1])))
            --end;
        return value.substr(begin, end - begin);
    }

    bool IsBlank(const std::wstring& value) noexcept
    {
        return TrimCopy(value).empty();
    }

    bool EqualsIgnoreCase(const std::wstring& a, const std::wstring& b) noexcept
    {
        return _wcsicmp(a.c_str(), b.c_str()) == 0;
    }

    bool EndsWithIgnoreCase(const std::wstring& value, const wchar_t* suffix) noexcept
    {
        const size_t suffixLen = wcslen(suffix);
        if (value.size() < suffixLen)
            return false;
        return _wcsicmp(value.c_str() + (value.size() - suffixLen), suffix) == 0;
    }

    bool EndsWithIgnoreCase(const std::string& value, const char* suffix) noexcept
    {
        const size_t suffixLen = std::strlen(suffix);
        if (value.size() < suffixLen)
            return false;
        const char* tail = value.c_str() + (value.size() - suffixLen);
        for (size_t i = 0; i < suffixLen; ++i)
        {
            if (std::tolower(static_cast<unsigned char>(tail[i])) != std::tolower(static_cast<unsigned char>(suffix[i])))
                return false;
        }
        return true;
    }

    std::wstring Utf8ToWide(const std::string& text)
    {
        if (text.empty())
            return {};
        const int needed = MultiByteToWideChar(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), nullptr, 0);
        if (needed <= 0)
            return {};
        std::wstring out(static_cast<size_t>(needed), L'\0');
        const int written = MultiByteToWideChar(CP_UTF8, 0, text.c_str(), static_cast<int>(text.size()), out.data(), needed);
        if (written <= 0)
            return {};
        out.resize(static_cast<size_t>(written));
        return out;
    }

    // ---------- Реестр ----------

    struct RegKeyGuard
    {
        HKEY handle = nullptr;
        ~RegKeyGuard()
        {
            if (handle)
                RegCloseKey(handle);
        }
        explicit operator bool() const noexcept { return handle != nullptr; }
        HKEY get() const noexcept { return handle; }
    };

    RegKeyGuard OpenKey(HKEY root, const wchar_t* subKey, REGSAM flags) noexcept
    {
        RegKeyGuard guard;
        HKEY h = nullptr;
        if (RegOpenKeyExW(root, subKey, 0, flags, &h) == ERROR_SUCCESS)
            guard.handle = h;
        else if (h)
            RegCloseKey(h);
        return guard;
    }

    bool QueryStringValue(HKEY key, const wchar_t* name, std::wstring& out)
    {
        out.clear();
        DWORD type = 0;
        DWORD cb = 0;
        if (RegQueryValueExW(key, name, nullptr, &type, nullptr, &cb) != ERROR_SUCCESS)
            return false;
        if (cb == 0 || (type != REG_SZ && type != REG_EXPAND_SZ))
            return false;
        std::vector<wchar_t> buffer(cb / sizeof(wchar_t) + 2, L'\0');
        DWORD cb2 = static_cast<DWORD>(buffer.size() * sizeof(wchar_t));
        if (RegQueryValueExW(key, name, nullptr, &type, reinterpret_cast<BYTE*>(buffer.data()), &cb2) != ERROR_SUCCESS)
            return false;
        out.assign(buffer.data());
        return true;
    }

    bool QueryDwordValue(HKEY key, const wchar_t* name, DWORD& out) noexcept
    {
        out = 0;
        DWORD type = 0;
        DWORD cb = sizeof(out);
        if (RegQueryValueExW(key, name, nullptr, &type, reinterpret_cast<BYTE*>(&out), &cb) != ERROR_SUCCESS)
            return false;
        return type == REG_DWORD && cb == sizeof(out);
    }

    bool QueryBytesValue(HKEY key, const wchar_t* name, DWORD& outType, std::vector<BYTE>& out)
    {
        out.clear();
        outType = 0;
        DWORD cb = 0;
        if (RegQueryValueExW(key, name, nullptr, &outType, nullptr, &cb) != ERROR_SUCCESS)
            return false;
        if (cb == 0)
            return false;
        out.resize(cb);
        DWORD cb2 = cb;
        if (RegQueryValueExW(key, name, nullptr, &outType, out.data(), &cb2) != ERROR_SUCCESS)
        {
            out.clear();
            return false;
        }
        out.resize(cb2);
        return true;
    }

    bool RegQueryStringAt(HKEY root, const wchar_t* subKey, const wchar_t* name, REGSAM addFlags, std::wstring& out)
    {
        auto key = OpenKey(root, subKey, KEY_READ | addFlags);
        if (!key)
            return false;
        return QueryStringValue(key.get(), name, out);
    }

    std::wstring ReadSettingString(const wchar_t* name)
    {
        std::wstring out;
        auto key = OpenKey(HKEY_CURRENT_USER, kSettingsSubKey, KEY_READ);
        if (key)
            (void)QueryStringValue(key.get(), name, out);
        return out;
    }

    bool ReadSettingDword(const wchar_t* name, DWORD& out) noexcept
    {
        out = 0;
        auto key = OpenKey(HKEY_CURRENT_USER, kSettingsSubKey, KEY_READ);
        return key && QueryDwordValue(key.get(), name, out);
    }

    bool ReadSettingBytes(const wchar_t* name, DWORD& outType, std::vector<BYTE>& out)
    {
        auto key = OpenKey(HKEY_CURRENT_USER, kSettingsSubKey, KEY_READ);
        if (!key)
            return false;
        return QueryBytesValue(key.get(), name, outType, out);
    }

    bool WriteSettingValue(const wchar_t* name, const void* data, DWORD dataBytes, DWORD type) noexcept
    {
        HKEY h = nullptr;
        if (RegCreateKeyExW(HKEY_CURRENT_USER, kSettingsSubKey, 0, nullptr, 0, KEY_SET_VALUE, nullptr, &h, nullptr) != ERROR_SUCCESS)
            return false;
        const LSTATUS st = RegSetValueExW(h, name, 0, type, reinterpret_cast<const BYTE*>(data), dataBytes);
        RegCloseKey(h);
        return st == ERROR_SUCCESS;
    }

    void WriteSettingString(const wchar_t* name, const std::wstring& value)
    {
        (void)WriteSettingValue(name, value.c_str(), static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t)), REG_SZ);
    }

    void WriteSettingDword(const wchar_t* name, DWORD value) noexcept
    {
        (void)WriteSettingValue(name, &value, sizeof(value), REG_DWORD);
    }

    void WriteSettingBinary(const wchar_t* name, const std::vector<BYTE>& data)
    {
        if (!data.empty())
            (void)WriteSettingValue(name, data.data(), static_cast<DWORD>(data.size()), REG_BINARY);
    }

    void DeleteSettingValue(const wchar_t* name) noexcept
    {
        auto key = OpenKey(HKEY_CURRENT_USER, kSettingsSubKey, KEY_SET_VALUE);
        if (key)
            (void)RegDeleteValueW(key.get(), name);
    }

    void ClearLegacyUpdateKeys() noexcept
    {
        DeleteSettingValue(L"GlassUpdateLastCheckOk");
        DeleteSettingValue(L"OpenGlassUpdateLastCheckOk");
        DeleteSettingValue(L"SecureUxThemeUpdateLastCheckOk");
        DeleteSettingValue(L"UpdateCheckOfflineNoticeDismissed");
        // Notified-маркеры упразднены (тост — при каждой проверке до реакции).
        // ISO-метки не трогаем здесь: их мигрирует в структуру первая запись метки.
        DeleteSettingValue(L"GlassUpdateNotifiedVersion");
        DeleteSettingValue(L"OpenGlassUpdateNotifiedVersion");
        DeleteSettingValue(L"SecureUxThemeUpdateNotifiedVersion");
    }

    // ---------- Время / расписание ----------

    [[nodiscard]] ULONGLONG FileTimeToU64(const FILETIME& ft) noexcept
    {
        return (static_cast<ULONGLONG>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
    }

    [[nodiscard]] ULONGLONG NowFileTimeU64() noexcept
    {
        FILETIME ft{};
        GetSystemTimeAsFileTime(&ft);
        return FileTimeToU64(ft);
    }

    bool TryParseIsoUtcToFileTime(const std::wstring& iso, ULONGLONG& outFt) noexcept
    {
        outFt = 0;
        if (iso.size() < 19)
            return false;
        unsigned year = 0, month = 0, day = 0, hour = 0, minute = 0, second = 0;
        if (swscanf_s(iso.c_str(), L"%u-%u-%uT%u:%u:%u", &year, &month, &day, &hour, &minute, &second) != 6)
            return false;
        SYSTEMTIME st{};
        st.wYear = static_cast<WORD>(year);
        st.wMonth = static_cast<WORD>(month);
        st.wDay = static_cast<WORD>(day);
        st.wHour = static_cast<WORD>(hour);
        st.wMinute = static_cast<WORD>(minute);
        st.wSecond = static_cast<WORD>(second);
        FILETIME ft{};
        if (!SystemTimeToFileTime(&st, &ft))
            return false;
        outFt = FileTimeToU64(ft);
        return true;
    }

    [[nodiscard]] ULONGLONG IntervalTo100ns(DWORD interval) noexcept
    {
        // 0=Daily, 1=Weekly, 2=Monthly (3=Never обрабатывается вызывающим кодом).
        ULONGLONG hours = 24;
        if (interval == 1)
            hours = 24 * 7;
        else if (interval == 2)
            hours = 24 * 30;
        return hours * 3600ULL * 10'000'000ULL;
    }

    [[nodiscard]] DWORD ReadUpdateCheckInterval() noexcept
    {
        DWORD interval = 0;
        if (!ReadSettingDword(L"UpdateCheckInterval", interval) || interval > 3)
            interval = 0;
        return interval;
    }

    // ---------- Консолидированное состояние проверок (UpdateCheckState) ----------
    // REG_BINARY, 32 байта little-endian: u32 версия=1, u32 флаги продуктов,
    // i64 метки последней успешной проверки (FILETIME): Glass/OpenGlass/SecureUxTheme.
    // Биты флагов: 0 комплект, 1 platform64, 2 platform32, 3 settings64,
    // 4 settings32, 5 OpenGlass, 6 SecureUxTheme.
    // Зеркало в managed: GlassSettingsRegistry.UpdateCheckState.
    struct UpdateCheckStateNative
    {
        uint32_t version = 0;
        uint32_t flags = 0;
        int64_t stamps[3] = { 0, 0, 0 }; // 0 Glass, 1 OpenGlass, 2 SecureUxTheme
    };

    constexpr uint32_t kUpdateFlagBundle = 1u << 0;
    constexpr uint32_t kUpdateFlagPlatform64 = 1u << 1;
    constexpr uint32_t kUpdateFlagPlatform32 = 1u << 2;
    constexpr uint32_t kUpdateFlagSettings64 = 1u << 3;
    constexpr uint32_t kUpdateFlagSettings32 = 1u << 4;
    constexpr uint32_t kUpdateFlagOpenGlass = 1u << 5;
    constexpr uint32_t kUpdateFlagSecureUxTheme = 1u << 6;

    constexpr int kStampGlass = 0;
    constexpr int kStampOpenGlass = 1;
    constexpr int kStampSecureUxTheme = 2;

    const wchar_t* LegacyStampKey(int slot) noexcept
    {
        switch (slot)
        {
            case kStampOpenGlass: return L"OpenGlassUpdateLastCheckUtc";
            case kStampSecureUxTheme: return L"SecureUxThemeUpdateLastCheckUtc";
            default: return L"GlassUpdateLastCheckUtc";
        }
    }

    bool ReadUpdateCheckStateNative(UpdateCheckStateNative& out)
    {
        DWORD type = 0;
        std::vector<BYTE> bytes;
        if (!ReadSettingBytes(L"UpdateCheckState", type, bytes) || type != REG_BINARY || bytes.size() < 32)
            return false;
        uint32_t version = 0;
        std::memcpy(&version, bytes.data(), sizeof(version));
        if (version != 1)
            return false;
        out.version = version;
        std::memcpy(&out.flags, bytes.data() + sizeof(uint32_t), sizeof(uint32_t));
        for (int i = 0; i < 3; ++i)
            std::memcpy(&out.stamps[i], bytes.data() + 8 + i * sizeof(int64_t), sizeof(int64_t));
        return true;
    }

    void WriteUpdateCheckStateNative(const UpdateCheckStateNative& state)
    {
        std::vector<BYTE> bytes(32, 0);
        std::memcpy(bytes.data(), &state.version, sizeof(uint32_t));
        std::memcpy(bytes.data() + sizeof(uint32_t), &state.flags, sizeof(uint32_t));
        for (int i = 0; i < 3; ++i)
            std::memcpy(bytes.data() + 8 + i * sizeof(int64_t), &state.stamps[i], sizeof(int64_t));
        WriteSettingBinary(L"UpdateCheckState", bytes);
    }

    // Состояние из структуры; при её отсутствии метки подхватываются из прежних
    // ISO-ключей (миграция в структуру — при первой записи метки, см. WriteUpdateStamp).
    UpdateCheckStateNative LoadUpdateCheckState()
    {
        UpdateCheckStateNative state;
        if (ReadUpdateCheckStateNative(state))
            return state;
        state.version = 1;
        for (int slot = 0; slot < 3; ++slot)
        {
            ULONGLONG ft = 0;
            (void)TryParseIsoUtcToFileTime(ReadSettingString(LegacyStampKey(slot)), ft);
            state.stamps[slot] = static_cast<int64_t>(ft);
        }
        return state;
    }

    [[nodiscard]] ULONGLONG ReadUpdateStamp(int slot)
    {
        return static_cast<ULONGLONG>(LoadUpdateCheckState().stamps[slot]);
    }

    void WriteUpdateStamp(int slot)
    {
        UpdateCheckStateNative state = LoadUpdateCheckState();
        state.stamps[slot] = static_cast<int64_t>(NowFileTimeU64());
        WriteUpdateCheckStateNative(state);
        for (int legacySlot = 0; legacySlot < 3; ++legacySlot)
            DeleteSettingValue(LegacyStampKey(legacySlot));
    }

    bool IsUpdateDue(int stampSlot, ULONGLONG interval100ns)
    {
        const ULONGLONG lastFt = ReadUpdateStamp(stampSlot);
        if (lastFt == 0)
            return true;
        const ULONGLONG nowFt = NowFileTimeU64();
        if (nowFt <= lastFt)
            return false;
        return (nowFt - lastFt) >= interval100ns;
    }

    // ---------- Версии ----------

    std::vector<long> ParseVersionParts(const std::wstring& raw)
    {
        std::wstring cleaned = TrimCopy(raw);
        if (!cleaned.empty() && (cleaned[0] == L'v' || cleaned[0] == L'V'))
            cleaned.erase(cleaned.begin());
        const size_t cut = cleaned.find_first_of(L"- ");
        if (cut != std::wstring::npos)
            cleaned.resize(cut);

        std::vector<long> parts;
        size_t pos = 0;
        while (pos <= cleaned.size())
        {
            const size_t dot = cleaned.find(L'.', pos);
            const std::wstring part = cleaned.substr(pos, dot == std::wstring::npos ? std::wstring::npos : dot - pos);
            if (!part.empty())
                parts.push_back(_wtol(part.c_str()));
            if (dot == std::wstring::npos)
                break;
            pos = dot + 1;
        }
        return parts;
    }

    bool IsVersionOlder(const std::wstring& installed, const std::wstring& latest)
    {
        if (TrimCopy(installed).empty() || TrimCopy(latest).empty())
            return false;
        const auto a = ParseVersionParts(installed);
        const auto b = ParseVersionParts(latest);
        const size_t count = (std::max)(a.size(), b.size());
        for (size_t i = 0; i < count; ++i)
        {
            const long av = i < a.size() ? a[i] : 0;
            const long bv = i < b.size() ? b[i] : 0;
            if (av < bv)
                return true;
            if (av > bv)
                return false;
        }
        return false;
    }

    // ---------- Файлы / версии модулей ----------

    bool IsExistingFile(const std::wstring& path) noexcept
    {
        const DWORD attrs = GetFileAttributesW(path.c_str());
        return attrs != INVALID_FILE_ATTRIBUTES && !(attrs & FILE_ATTRIBUTE_DIRECTORY);
    }

    WORD ReadPeMachine(const wchar_t* path) noexcept
    {
        HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h == INVALID_HANDLE_VALUE)
            return 0;
        WORD machine = 0;
        IMAGE_DOS_HEADER dos{};
        DWORD readBytes = 0;
        if (ReadFile(h, &dos, sizeof(dos), &readBytes, nullptr) && readBytes == sizeof(dos)
            && dos.e_magic == IMAGE_DOS_SIGNATURE
            && SetFilePointer(h, dos.e_lfanew, nullptr, FILE_BEGIN) != INVALID_SET_FILE_POINTER)
        {
            struct NtHeaderPrefix
            {
                DWORD signature = 0;
                IMAGE_FILE_HEADER fileHeader{};
            } hdr{};
            if (ReadFile(h, &hdr, sizeof(hdr), &readBytes, nullptr) && readBytes == sizeof(hdr)
                && hdr.signature == IMAGE_NT_SIGNATURE)
            {
                machine = hdr.fileHeader.Machine;
            }
        }
        CloseHandle(h);
        return machine;
    }

    bool TryGetVersionStringValue(const wchar_t* path, const wchar_t* valueName, std::wstring& out)
    {
        out.clear();
        DWORD handle = 0;
        const DWORD size = GetFileVersionInfoSizeW(path, &handle);
        if (size == 0)
            return false;
        std::vector<BYTE> buffer(size);
        if (!GetFileVersionInfoW(path, 0, size, buffer.data()))
            return false;

        struct LangCodePage
        {
            WORD language = 0;
            WORD codePage = 0;
        };
        LangCodePage* translation = nullptr;
        UINT translationLen = 0;
        if (!VerQueryValueW(buffer.data(), L"\\VarFileInfo\\Translation",
                reinterpret_cast<LPVOID*>(&translation), &translationLen)
            || translationLen < sizeof(LangCodePage) || !translation)
        {
            return false;
        }

        wchar_t subBlock[96]{};
        swprintf_s(subBlock, L"\\StringFileInfo\\%04x%04x\\%s", translation[0].language, translation[0].codePage, valueName);
        wchar_t* value = nullptr;
        UINT valueLen = 0;
        if (!VerQueryValueW(buffer.data(), subBlock, reinterpret_cast<LPVOID*>(&value), &valueLen) || !value || valueLen == 0)
            return false;
        out.assign(value, valueLen);
        out = TrimCopy(out);
        return !out.empty();
    }

    std::wstring ReadFileVersionString(const wchar_t* path)
    {
        std::wstring value;
        if (TryGetVersionStringValue(path, L"FileVersion", value))
            return value;

        DWORD handle = 0;
        const DWORD size = GetFileVersionInfoSizeW(path, &handle);
        if (size == 0)
            return {};
        std::vector<BYTE> buffer(size);
        if (!GetFileVersionInfoW(path, 0, size, buffer.data()))
            return {};
        VS_FIXEDFILEINFO fixed{};
        UINT fixedLen = 0;
        if (!VerQueryValueW(buffer.data(), L"\\", reinterpret_cast<LPVOID*>(&fixed), &fixedLen) || fixedLen < sizeof(fixed))
            return {};
        wchar_t text[64]{};
        swprintf_s(text, L"%u.%u.%u.%u",
            HIWORD(fixed.dwFileVersionMS), LOWORD(fixed.dwFileVersionMS),
            HIWORD(fixed.dwFileVersionLS), LOWORD(fixed.dwFileVersionLS));
        return text;
    }

    std::wstring SelfDllPath()
    {
        HMODULE self = nullptr;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&SelfDllPath), &self) || !self)
        {
            return {};
        }
        wchar_t path[MAX_PATH * 4]{};
        const DWORD len = GetModuleFileNameW(self, path, static_cast<DWORD>(std::size(path)));
        return len > 0 && len < std::size(path) ? std::wstring(path, len) : std::wstring{};
    }

    std::wstring ParentDirectoryOf(const std::wstring& path)
    {
        const size_t slash = path.find_last_of(L"\\/");
        return slash == std::wstring::npos ? std::wstring{} : path.substr(0, slash);
    }

    std::wstring TrimTrailingSlashes(std::wstring path)
    {
        while (path.size() > 3 && (path.back() == L'\\' || path.back() == L'/'))
            path.pop_back();
        return path;
    }

    void AddUniqueRoot(std::vector<std::wstring>& roots, std::wstring root)
    {
        root = TrimTrailingSlashes(std::move(root));
        if (root.empty())
            return;
        for (const auto& existing : roots)
        {
            if (EqualsIgnoreCase(existing, root))
                return;
        }
        roots.push_back(std::move(root));
    }

    std::wstring ReadProgramFilesDir(bool x86) noexcept
    {
        std::wstring value;
        (void)RegQueryStringAt(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion",
            x86 ? L"ProgramFilesDir (x86)" : L"ProgramFilesDir", KEY_WOW64_64KEY, value);
        return TrimTrailingSlashes(value);
    }

    // Корни установки Glass: каталог этой DLL и родитель (раскладки Build\ и
    // Program Files), Program Files, реестр InstallPath* в обеих битностях.
    std::vector<std::wstring> CollectInstallRoots()
    {
        std::vector<std::wstring> roots;
        const std::wstring dllPath = SelfDllPath();
        const std::wstring dllDir = ParentDirectoryOf(dllPath);
        AddUniqueRoot(roots, dllDir);
        AddUniqueRoot(roots, ParentDirectoryOf(dllDir));

        const std::wstring pf64 = ReadProgramFilesDir(false);
        if (!pf64.empty())
            AddUniqueRoot(roots, pf64 + L"\\GlassPlatform");
        const std::wstring pf86 = ReadProgramFilesDir(true);
        if (!pf86.empty())
            AddUniqueRoot(roots, pf86 + L"\\GlassPlatform");

        struct RootCandidate
        {
            HKEY root;
            REGSAM flags;
            const wchar_t* value;
        };
        const RootCandidate candidates[] = {
            { HKEY_LOCAL_MACHINE, KEY_WOW64_64KEY, L"InstallPathX64" },
            { HKEY_LOCAL_MACHINE, KEY_WOW64_64KEY, L"InstallPath" },
            { HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY, L"InstallPathX86" },
            { HKEY_LOCAL_MACHINE, KEY_WOW64_32KEY, L"InstallPath" },
            { HKEY_CURRENT_USER, KEY_WOW64_64KEY, L"InstallPathX64" },
            { HKEY_CURRENT_USER, KEY_WOW64_64KEY, L"InstallPath" },
            { HKEY_CURRENT_USER, KEY_WOW64_32KEY, L"InstallPathX86" },
            { HKEY_CURRENT_USER, KEY_WOW64_32KEY, L"InstallPath" },
        };
        for (const auto& c : candidates)
        {
            std::wstring value;
            if (RegQueryStringAt(c.root, kInstallSubKey, c.value, c.flags, value))
                AddUniqueRoot(roots, value);
        }
        return roots;
    }

    bool ReadArpDisplayVersion(const wchar_t* productCode, bool view64, std::wstring& out)
    {
        const std::wstring subKey = std::wstring(kUninstallSubKey) + productCode;
        if (!RegQueryStringAt(HKEY_LOCAL_MACHINE, subKey.c_str(), L"DisplayVersion",
                view64 ? KEY_WOW64_64KEY : KEY_WOW64_32KEY, out))
        {
            return false;
        }
        out = TrimCopy(out);
        return !out.empty();
    }

    bool TryReadSettingsExeVersion(bool want64, std::wstring& out)
    {
        const WORD wantMachine = want64 ? IMAGE_FILE_MACHINE_AMD64 : IMAGE_FILE_MACHINE_I386;
        for (const auto& root : CollectInstallRoots())
        {
            const wchar_t* relatives[] = {
                L"\\GlassSettings\\GlassSettings.exe",
                L"\\GlassSettings.exe",
            };
            for (const wchar_t* rel : relatives)
            {
                const std::wstring candidate = root + rel;
                if (IsExistingFile(candidate) && ReadPeMachine(candidate.c_str()) == wantMachine)
                {
                    out = ReadFileVersionString(candidate.c_str());
                    return !out.empty();
                }
            }
        }
        return false;
    }

    bool TryReadGlassInstalledVersion(uint32_t productId, std::wstring& out)
    {
        out.clear();
        switch (productId)
        {
            case kProductPlatform64:
                return ReadArpDisplayVersion(kPlatform64ProductCode, true, out);
            case kProductPlatform32:
                return ReadArpDisplayVersion(kPlatform32ProductCode, false, out);
            case kProductSettings64:
                return TryReadSettingsExeVersion(true, out);
            case kProductSettings32:
                return TryReadSettingsExeVersion(false, out);
            default:
                return false;
        }
    }

    bool HasPlatformInstalledVersion(uint32_t productId)
    {
        std::wstring ignored;
        return TryReadGlassInstalledVersion(productId, ignored);
    }

    bool Is64BitOs() noexcept
    {
        SYSTEM_INFO si{};
        GetNativeSystemInfo(&si);
        return si.wProcessorArchitecture == PROCESSOR_ARCHITECTURE_AMD64
            || si.wProcessorArchitecture == PROCESSOR_ARCHITECTURE_ARM64;
    }

    // Только сам факт наличия x64-установки (ключ ARP в 64-виде): версию x64
    // x86-хост не читает и не сравнивает с каталогом никогда.
    bool IsPlatform64Installed() noexcept
    {
        const std::wstring subKey = std::wstring(kUninstallSubKey) + kPlatform64ProductCode;
        auto key = OpenKey(HKEY_LOCAL_MACHINE, subKey.c_str(), KEY_READ | KEY_WOW64_64KEY);
        return static_cast<bool>(key);
    }

    // ---------- SecureUxTheme MSI ----------

    bool TryReadSecureUxInstalledVersion(std::wstring& out)
    {
        out.clear();
        const wchar_t* upgradeCodes[] = {
            L"{965B5B74-4040-4E89-947F-AF8D99A76706}",
            L"{3FF010A5-2E94-4621-A260-3A7ABCDDB37C}",
            L"{E0E6C0EA-103B-4E8A-B1A9-1703853A49F4}",
        };
        bool found = false;
        for (const wchar_t* upgrade : upgradeCodes)
        {
            for (DWORD index = 0;; ++index)
            {
                wchar_t product[40]{};
                const UINT rc = MsiEnumRelatedProductsW(upgrade, 0, index, product);
                if (rc == ERROR_NO_MORE_ITEMS)
                    break;
                if (rc != ERROR_SUCCESS)
                    return false;
                if (MsiQueryProductStateW(product) != INSTALLSTATE_DEFAULT)
                    continue;
                wchar_t version[256]{};
                DWORD size = static_cast<DWORD>(std::size(version));
                if (MsiGetProductInfoW(product, L"VersionString", version, &size) != ERROR_SUCCESS)
                    continue;
                std::wstring candidate = TrimCopy(version);
                if (candidate.empty())
                    continue;
                if (!found || IsVersionOlder(out, candidate))
                {
                    out = std::move(candidate);
                    found = true;
                }
            }
        }
        return found;
    }

    // ---------- OpenGlass: поиск DLL и канал ----------

    void AddOpenGlassCandidate(std::vector<std::wstring>& candidates, std::wstring path)
    {
        path = TrimTrailingSlashes(std::move(path));
        if (!path.empty())
            candidates.push_back(std::move(path));
    }

    std::vector<std::wstring> EnumerateOpenGlassDllCandidates()
    {
        std::vector<std::wstring> candidates;

        // Upstream Inno-установка (HKLM, 64-битный вид): при двух разных
        // identity managed-резолвер возвращает null (конфликт) — повторяем.
        std::wstring upstreamA;
        std::wstring upstreamB;
        (void)RegQueryStringAt(HKEY_LOCAL_MACHINE,
            L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{D3D1BC7D-5E24-4B33-9383-7934271A3B05}_is1",
            L"InstallLocation", KEY_WOW64_64KEY, upstreamA);
        (void)RegQueryStringAt(HKEY_LOCAL_MACHINE,
            L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\{D3D1BC7D-5E24-4B33-9383-7934271A3B05}}_is1",
            L"InstallLocation", KEY_WOW64_64KEY, upstreamB);
        const bool hasA = !TrimCopy(upstreamA).empty();
        const bool hasB = !TrimCopy(upstreamB).empty();
        if (hasA != hasB)
        {
            const std::wstring& upstream = hasA ? upstreamA : upstreamB;
            AddOpenGlassCandidate(candidates, TrimTrailingSlashes(upstream) + L"\\OpenGlass.dll");
        }

        // Legacy-корень BlackWindowManager (HKCU StanislavKa\GlassPlatform\InstallPath).
        for (REGSAM flags : { static_cast<REGSAM>(KEY_WOW64_64KEY), static_cast<REGSAM>(KEY_WOW64_32KEY) })
        {
            std::wstring legacyRoot;
            if (RegQueryStringAt(HKEY_CURRENT_USER, kLegacyInstallSubKey, L"InstallPath", flags, legacyRoot))
            {
                const std::wstring root = TrimTrailingSlashes(legacyRoot);
                AddOpenGlassCandidate(candidates, root + L"\\OpenGlass\\OpenGlass.dll");
                AddOpenGlassCandidate(candidates, root + L"\\OpenGlass.dll");
            }
        }

        // Bundled рядом с этой DLL (GlassSettings.exe лежит там же) и уровнем выше.
        const std::wstring dllDir = ParentDirectoryOf(SelfDllPath());
        const std::wstring parentDir = ParentDirectoryOf(dllDir);
        for (const std::wstring& dir : { dllDir, parentDir })
        {
            if (dir.empty())
                continue;
            AddOpenGlassCandidate(candidates, dir + L"\\OpenGlass.dll");
            AddOpenGlassCandidate(candidates, dir + L"\\OpenGlass\\OpenGlass.dll");
        }

        // Корни установки GlassPlatform.
        for (const auto& root : CollectInstallRoots())
            AddOpenGlassCandidate(candidates, root + L"\\OpenGlass\\OpenGlass.dll");

        return candidates;
    }

    // Хост проверяет только свою битность: DLL чужой битности смотрит второй хост.
    std::wstring ResolveOpenGlassDllForArch(bool want64)
    {
        const WORD wantMachine = want64 ? IMAGE_FILE_MACHINE_AMD64 : IMAGE_FILE_MACHINE_I386;
        for (const auto& candidate : EnumerateOpenGlassDllCandidates())
        {
            if (IsExistingFile(candidate) && ReadPeMachine(candidate.c_str()) == wantMachine)
                return candidate;
        }
        return {};
    }

    // 0 = Current (MILComp), 1 = Legacy, -1 = канал не определён.
    int ChannelOfDll(const wchar_t* dllPath) noexcept
    {
        std::wstring description;
        if (!TryGetVersionStringValue(dllPath, L"FileDescription", description))
            return -1;
        if (EndsWithIgnoreCase(description, L"(MILComp)"))
            return 0;
        if (EndsWithIgnoreCase(description, L"(Legacy)"))
            return 1;
        return -1;
    }

    int ReadWindowsBuild() noexcept
    {
        for (REGSAM flags : { static_cast<REGSAM>(KEY_WOW64_64KEY), static_cast<REGSAM>(0) })
        {
            std::wstring text;
            if (RegQueryStringAt(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion",
                    L"CurrentBuild", flags, text)
                || RegQueryStringAt(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion",
                    L"CurrentBuildNumber", flags, text))
            {
                const long build = _wtol(TrimCopy(text).c_str());
                if (build > 0)
                    return static_cast<int>(build);
            }
        }
        return 0;
    }

    // ---------- HTTP ----------

    bool HttpGet(const wchar_t* host, const wchar_t* path, std::string& outBody)
    {
        outBody.clear();
        HINTERNET session = WinHttpOpen(L"GlassSettings", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
            WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
        if (!session)
            return false;
        WinHttpSetTimeouts(session, 5000, 5000, 5000, 10000);

        HINTERNET connect = WinHttpConnect(session, host, INTERNET_DEFAULT_HTTPS_PORT, 0);
        HINTERNET request = nullptr;
        bool ok = false;
        if (connect)
        {
            request = WinHttpOpenRequest(connect, L"GET", path, nullptr, WINHTTP_NO_REFERER,
                WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
        }
        if (request
            && WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                   WINHTTP_NO_REQUEST_DATA, 0, 0, 0)
            && WinHttpReceiveResponse(request, nullptr))
        {
            DWORD status = 0;
            DWORD statusSize = sizeof(status);
            if (WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                    WINHTTP_HEADER_NAME_BY_INDEX, &status, &statusSize, WINHTTP_NO_HEADER_INDEX)
                && status == 200)
            {
                ok = true;
                for (;;)
                {
                    DWORD available = 0;
                    if (!WinHttpQueryDataAvailable(request, &available))
                    {
                        ok = false;
                        break;
                    }
                    if (available == 0)
                        break;
                    if (outBody.size() + available > kMaxHttpBodyBytes)
                    {
                        ok = false;
                        break;
                    }
                    std::string chunk(available, '\0');
                    DWORD readBytes = 0;
                    if (!WinHttpReadData(request, chunk.data(), available, &readBytes))
                    {
                        ok = false;
                        break;
                    }
                    chunk.resize(readBytes);
                    outBody += chunk;
                    if (readBytes == 0)
                        break;
                }
            }
        }
        if (request)
            WinHttpCloseHandle(request);
        if (connect)
            WinHttpCloseHandle(connect);
        WinHttpCloseHandle(session);
        return ok;
    }

    // ---------- Минимальный JSON-парсер под три известные схемы ----------

    struct JsonValue
    {
        enum class Type
        {
            Null,
            Bool,
            Number,
            String,
            Array,
            Object,
        };

        Type type = Type::Null;
        bool boolean = false;
        std::string str;
        std::vector<JsonValue> items;
        std::vector<std::pair<std::string, JsonValue>> members;

        [[nodiscard]] const JsonValue* Find(const char* key) const noexcept
        {
            if (type != Type::Object)
                return nullptr;
            for (const auto& member : members)
            {
                if (member.first == key)
                    return &member.second;
            }
            return nullptr;
        }

        [[nodiscard]] std::string GetString(const char* key) const
        {
            const JsonValue* value = Find(key);
            return value && value->type == Type::String ? value->str : std::string{};
        }

        [[nodiscard]] bool GetBool(const char* key, bool defaultValue) const noexcept
        {
            const JsonValue* value = Find(key);
            return value && value->type == Type::Bool ? value->boolean : defaultValue;
        }
    };

    struct JsonParser
    {
        const char* p = nullptr;
        const char* e = nullptr;
        bool ok = true;

        explicit JsonParser(const std::string& text) noexcept
            : p(text.data()), e(text.data() + text.size())
        {
        }

        void SkipWs() noexcept
        {
            while (p < e && (*p == ' ' || *p == '\t' || *p == '\n' || *p == '\r'))
                ++p;
        }

        bool Consume(char c) noexcept
        {
            SkipWs();
            if (p < e && *p == c)
            {
                ++p;
                return true;
            }
            return false;
        }

        static void AppendUtf8(std::string& out, unsigned cp)
        {
            if (cp < 0x80)
            {
                out += static_cast<char>(cp);
            }
            else if (cp < 0x800)
            {
                out += static_cast<char>(0xC0 | (cp >> 6));
                out += static_cast<char>(0x80 | (cp & 0x3F));
            }
            else if (cp < 0x10000)
            {
                out += static_cast<char>(0xE0 | (cp >> 12));
                out += static_cast<char>(0x80 | ((cp >> 6) & 0x3F));
                out += static_cast<char>(0x80 | (cp & 0x3F));
            }
            else
            {
                out += static_cast<char>(0xF0 | (cp >> 18));
                out += static_cast<char>(0x80 | ((cp >> 12) & 0x3F));
                out += static_cast<char>(0x80 | ((cp >> 6) & 0x3F));
                out += static_cast<char>(0x80 | (cp & 0x3F));
            }
        }

        bool ParseHex4(unsigned& cp) noexcept
        {
            if (e - p < 4)
                return false;
            cp = 0;
            for (int i = 0; i < 4; ++i)
            {
                const char c = *p++;
                unsigned v = 0;
                if (c >= '0' && c <= '9')
                    v = static_cast<unsigned>(c - '0');
                else if (c >= 'a' && c <= 'f')
                    v = static_cast<unsigned>(c - 'a' + 10);
                else if (c >= 'A' && c <= 'F')
                    v = static_cast<unsigned>(c - 'A' + 10);
                else
                    return false;
                cp = (cp << 4) | v;
            }
            return true;
        }

        bool ParseString(std::string& out)
        {
            out.clear();
            ++p; // открывающая кавычка
            while (p < e)
            {
                const char c = *p++;
                if (c == '"')
                    return true;
                if (c != '\\')
                {
                    out += c;
                    continue;
                }
                if (p >= e)
                    break;
                const char esc = *p++;
                switch (esc)
                {
                    case '"': out += '"'; break;
                    case '\\': out += '\\'; break;
                    case '/': out += '/'; break;
                    case 'b': out += '\b'; break;
                    case 'f': out += '\f'; break;
                    case 'n': out += '\n'; break;
                    case 'r': out += '\r'; break;
                    case 't': out += '\t'; break;
                    case 'u':
                    {
                        unsigned cp = 0;
                        if (!ParseHex4(cp))
                            return false;
                        if (cp >= 0xD800 && cp <= 0xDBFF && p + 1 < e && p[0] == '\\' && p[1] == 'u')
                        {
                            const char* saved = p;
                            p += 2;
                            unsigned lo = 0;
                            if (ParseHex4(lo) && lo >= 0xDC00 && lo <= 0xDFFF)
                                cp = 0x10000 + ((cp - 0xD800) << 10) + (lo - 0xDC00);
                            else
                                p = saved;
                        }
                        AppendUtf8(out, cp);
                        break;
                    }
                    default:
                        ok = false;
                        return false;
                }
            }
            ok = false;
            return false;
        }

        bool ParseLiteral(const char* literal, JsonValue& out) noexcept
        {
            const size_t len = std::strlen(literal);
            if (static_cast<size_t>(e - p) < len || std::memcmp(p, literal, len) != 0)
            {
                ok = false;
                return false;
            }
            p += len;
            if (literal[0] == 'n')
            {
                out.type = JsonValue::Type::Null;
            }
            else
            {
                out.type = JsonValue::Type::Bool;
                out.boolean = literal[0] == 't';
            }
            return true;
        }

        bool ParseObject(JsonValue& out, int depth)
        {
            out.type = JsonValue::Type::Object;
            ++p;
            if (Consume('}'))
                return true;
            for (;;)
            {
                SkipWs();
                if (p >= e || *p != '"')
                {
                    ok = false;
                    return false;
                }
                std::string key;
                if (!ParseString(key))
                    return false;
                SkipWs();
                if (p >= e || *p != ':')
                {
                    ok = false;
                    return false;
                }
                ++p;
                JsonValue value;
                if (!ParseValue(value, depth + 1))
                    return false;
                out.members.emplace_back(std::move(key), std::move(value));
                if (Consume(','))
                    continue;
                if (Consume('}'))
                    return true;
                ok = false;
                return false;
            }
        }

        bool ParseArray(JsonValue& out, int depth)
        {
            out.type = JsonValue::Type::Array;
            ++p;
            if (Consume(']'))
                return true;
            for (;;)
            {
                JsonValue value;
                if (!ParseValue(value, depth + 1))
                    return false;
                out.items.push_back(std::move(value));
                if (Consume(','))
                    continue;
                if (Consume(']'))
                    return true;
                ok = false;
                return false;
            }
        }

        bool ParseValue(JsonValue& out, int depth)
        {
            if (depth > 64)
            {
                ok = false;
                return false;
            }
            SkipWs();
            if (p >= e)
            {
                ok = false;
                return false;
            }
            switch (*p)
            {
                case '{': return ParseObject(out, depth);
                case '[': return ParseArray(out, depth);
                case '"':
                    out.type = JsonValue::Type::String;
                    return ParseString(out.str);
                case 't': return ParseLiteral("true", out);
                case 'f': return ParseLiteral("false", out);
                case 'n': return ParseLiteral("null", out);
                default:
                {
                    const char* begin = p;
                    while (p < e && ((*p >= '0' && *p <= '9') || *p == '-' || *p == '+' || *p == '.' || *p == 'e' || *p == 'E'))
                        ++p;
                    if (p == begin)
                    {
                        ok = false;
                        return false;
                    }
                    out.type = JsonValue::Type::Number;
                    out.str.assign(begin, p);
                    return true;
                }
            }
        }
    };

    bool ParseJson(const std::string& text, JsonValue& out)
    {
        JsonParser parser(text);
        if (!parser.ParseValue(out, 0))
            return false;
        parser.SkipWs();
        return parser.p == parser.e;
    }

    // ---------- Предложения Glass: бинарный блоб ----------

    struct GlassOffer
    {
        uint32_t productId = 0;
        uint32_t arch = 0; // 0=x64, 1=x86
        std::wstring version;
    };

    [[nodiscard]] uint32_t ArchOfProduct(uint32_t productId) noexcept
    {
        return (productId == kProductPlatform32 || productId == kProductSettings32) ? 1 : 0;
    }

    int32_t ProductIdFromName(const std::wstring& name) noexcept
    {
        for (uint32_t i = 0; i < 4; ++i)
        {
            if (EqualsIgnoreCase(name, kProductIds[i]))
                return static_cast<int32_t>(i);
        }
        return -1;
    }

    std::wstring OfferToken(const GlassOffer& offer)
    {
        return std::wstring(kProductIds[offer.productId]) + L"|" + (offer.arch == 1 ? L"x86" : L"x64") + L"|" + offer.version;
    }

    bool ParseOffersBlob(const std::vector<BYTE>& data, std::vector<GlassOffer>& out)
    {
        out.clear();
        if (data.size() < 8)
            return false;
        uint32_t version = 0;
        uint32_t count = 0;
        std::memcpy(&version, data.data(), sizeof(version));
        std::memcpy(&count, data.data() + sizeof(uint32_t), sizeof(count));
        if (version != kOffersBlobVersion || count == 0 || count > 64)
            return false;
        if (data.size() < 8 + static_cast<size_t>(count) * kOfferRecordBytes)
            return false;
        for (uint32_t i = 0; i < count; ++i)
        {
            const size_t offset = 8 + static_cast<size_t>(i) * kOfferRecordBytes;
            GlassOffer offer;
            std::memcpy(&offer.productId, data.data() + offset, sizeof(uint32_t));
            std::memcpy(&offer.arch, data.data() + offset + sizeof(uint32_t), sizeof(uint32_t));
            if (offer.productId > kProductSettings32)
                return false;
            wchar_t versionBuffer[25]{};
            std::memcpy(versionBuffer, data.data() + offset + 2 * sizeof(uint32_t), 48);
            offer.version = TrimCopy(versionBuffer);
            if (offer.version.empty())
                return false;
            out.push_back(std::move(offer));
        }
        return true;
    }

    std::vector<BYTE> SerializeOffersBlob(const std::vector<GlassOffer>& offers)
    {
        std::vector<BYTE> data(8 + offers.size() * kOfferRecordBytes, 0);
        std::memcpy(data.data(), &kOffersBlobVersion, sizeof(uint32_t));
        const uint32_t count = static_cast<uint32_t>(offers.size());
        std::memcpy(data.data() + sizeof(uint32_t), &count, sizeof(uint32_t));
        for (size_t i = 0; i < offers.size(); ++i)
        {
            const size_t offset = 8 + i * kOfferRecordBytes;
            std::memcpy(data.data() + offset, &offers[i].productId, sizeof(uint32_t));
            std::memcpy(data.data() + offset + sizeof(uint32_t), &offers[i].arch, sizeof(uint32_t));
            std::wstring version = offers[i].version;
            if (version.size() > 23)
                version.resize(23);
            if (!version.empty())
                std::memcpy(data.data() + offset + 2 * sizeof(uint32_t), version.data(), version.size() * sizeof(wchar_t));
        }
        return data;
    }

    std::vector<GlassOffer> ParseLegacyOffersString(const std::wstring& text)
    {
        std::vector<GlassOffer> offers;
        size_t pos = 0;
        while (pos <= text.size())
        {
            const size_t semi = text.find(L';', pos);
            const std::wstring token = TrimCopy(text.substr(pos, semi == std::wstring::npos ? std::wstring::npos : semi - pos));
            if (!token.empty())
            {
                std::vector<std::wstring> parts;
                size_t p = 0;
                while (p <= token.size())
                {
                    const size_t bar = token.find(L'|', p);
                    parts.push_back(TrimCopy(token.substr(p, bar == std::wstring::npos ? std::wstring::npos : bar - p)));
                    if (bar == std::wstring::npos)
                        break;
                    p = bar + 1;
                }
                if (parts.size() == 3 && !parts[2].empty())
                {
                    const int32_t id = ProductIdFromName(parts[0]);
                    if (id >= 0)
                    {
                        GlassOffer offer;
                        offer.productId = static_cast<uint32_t>(id);
                        offer.arch = EqualsIgnoreCase(parts[1], L"x86") ? 1 : 0;
                        offer.version = parts[2];
                        offers.push_back(std::move(offer));
                    }
                }
            }
            if (semi == std::wstring::npos)
                break;
            pos = semi + 1;
        }
        return offers;
    }

    std::vector<GlassOffer> ReadPendingGlassOffers()
    {
        DWORD type = 0;
        std::vector<BYTE> bytes;
        if (ReadSettingBytes(L"GlassUpdatePendingOffers", type, bytes) && type == REG_BINARY)
        {
            std::vector<GlassOffer> offers;
            if (ParseOffersBlob(bytes, offers))
                return offers;
        }
        // Legacy REG_SZ («id|arch|version;...»): перепишется бинарным блобом
        // при следующей записи отсюда или из GlassSettings.
        return ParseLegacyOffersString(ReadSettingString(L"GlassUpdatePendingOffers"));
    }

    bool HasGlassPending()
    {
        return !IsBlank(ReadSettingString(L"GlassUpdatePendingVersion"))
            && !IsBlank(ReadSettingString(L"GlassUpdatePendingUrl"));
    }

    // Есть ли в pending предложение общего билда (platform64/platform32) —
    // признак «новый комплект уже найден», по нему работает очерёдность
    // x86-проверки после x64 и короткое замыкание остальных проверок.
    bool HasBundlePendingOffer()
    {
        for (const auto& offer : ReadPendingGlassOffers())
        {
            if (offer.productId <= kProductPlatform32)
                return true;
        }
        return false;
    }

    // Флаги «есть новая версия» в UpdateCheckState — зеркало фактических pending:
    // бит комплекта + биты продуктов Glass + биты сторонних продуктов.
    // Обновление продукта снимает его биты само собой: pending очищается reconcile.
    void RefreshUpdateFlags()
    {
        uint32_t flags = 0;
        const std::vector<GlassOffer> offers = ReadPendingGlassOffers();
        for (const auto& offer : offers)
        {
            switch (offer.productId)
            {
                case kProductPlatform64: flags |= kUpdateFlagPlatform64; break;
                case kProductPlatform32: flags |= kUpdateFlagPlatform32; break;
                case kProductSettings64: flags |= kUpdateFlagSettings64; break;
                case kProductSettings32: flags |= kUpdateFlagSettings32; break;
                default: break;
            }
        }
        if ((flags & (kUpdateFlagPlatform64 | kUpdateFlagPlatform32)) != 0
            || (offers.empty() && HasGlassPending()))
            flags |= kUpdateFlagBundle;
        if (HasOpenGlassPending())
            flags |= kUpdateFlagOpenGlass;
        if (HasSecureUxPending())
            flags |= kUpdateFlagSecureUxTheme;

        UpdateCheckStateNative state = LoadUpdateCheckState();
        if (state.flags != flags)
        {
            state.flags = flags;
            WriteUpdateCheckStateNative(state);
        }
    }

    std::wstring DisplayVersionOf(const std::vector<GlassOffer>& offers)
    {
        bool anyBundle = false;
        for (const auto& offer : offers)
        {
            if (offer.productId <= kProductPlatform32)
                anyBundle = true;
        }
        std::wstring best;
        bool haveBest = false;
        for (const auto& offer : offers)
        {
            const bool isBundle = offer.productId <= kProductPlatform32;
            if (anyBundle != isBundle)
                continue;
            if (!haveBest || IsVersionOlder(best, offer.version))
            {
                best = offer.version;
                haveBest = true;
            }
        }
        // Одна видимая запись: managed DisplayVersion возвращает её версию как есть —
        // максимум по той же записи даёт то же значение.
        return best;
    }

    void ClearGlassPending()
    {
        DeleteSettingValue(L"GlassUpdatePendingVersion");
        DeleteSettingValue(L"GlassUpdatePendingUrl");
        DeleteSettingValue(L"GlassUpdatePendingOffers");
        DeleteSettingValue(L"GlassUpdateDismissedOffers");
        DeleteSettingValue(L"GlassUpdateNoticeDismissedVersion");
    }

    void WriteGlassPending(const std::wstring& version, const std::wstring& url, const std::vector<GlassOffer>& offers)
    {
        WriteSettingString(L"GlassUpdatePendingVersion", version);
        WriteSettingString(L"GlassUpdatePendingUrl", url);
        if (offers.empty())
            DeleteSettingValue(L"GlassUpdatePendingOffers");
        else
            WriteSettingBinary(L"GlassUpdatePendingOffers", SerializeOffersBlob(offers));
    }

    bool IsOfferStillOlder(const GlassOffer& offer)
    {
        std::wstring installed;
        return TryReadGlassInstalledVersion(offer.productId, installed) && IsVersionOlder(installed, offer.version);
    }

    void ReconcileGlassPending()
    {
        if (!HasGlassPending())
            return;
        const std::vector<GlassOffer> offers = ReadPendingGlassOffers();
        if (offers.empty())
        {
            // Legacy pending без списка продуктов: сравнение с минимальной
            // DisplayVersion платформ; ProductVersion DLL сюда не подставляется.
            std::wstring lowest;
            bool any = false;
            for (uint32_t id : { kProductPlatform64, kProductPlatform32 })
            {
                std::wstring installed;
                if (TryReadGlassInstalledVersion(id, installed)
                    && (!any || IsVersionOlder(installed, lowest)))
                {
                    lowest = std::move(installed);
                    any = true;
                }
            }
            if (!any)
                return;
            const std::wstring pendingVersion = ReadSettingString(L"GlassUpdatePendingVersion");
            if (!IsBlank(pendingVersion) && !IsVersionOlder(lowest, pendingVersion))
                ClearGlassPending();
            return;
        }

        std::vector<GlassOffer> still;
        for (const auto& offer : offers)
        {
            if (IsOfferStillOlder(offer))
                still.push_back(offer);
        }
        if (still.empty())
        {
            ClearGlassPending();
            return;
        }
        if (still.size() == offers.size())
            return;
        const std::wstring url = ReadSettingString(L"GlassUpdatePendingUrl");
        if (IsBlank(url))
            return;
        WriteGlassPending(DisplayVersionOf(still), url, still);
    }

    // Продукты каталога Glass этого хоста. x64-хост владеет общим билдом
    // (platform64 и platform32, если установлен) и settings64. x86-хост —
    // всегда только своя битность: settings32, а platform32 — только на
    // x86-only установке (platform64 отсутствует вовсе; проверяется лишь
    // наличие его ключа ARP, версия x64 не читается).
    std::vector<uint32_t> HostGlassProductIds()
    {
        std::vector<uint32_t> ids;
        if (kIs64BitBuild)
        {
            ids.push_back(kProductPlatform64);
            ids.push_back(kProductSettings64);
            if (HasPlatformInstalledVersion(kProductPlatform32))
                ids.push_back(kProductPlatform32);
        }
        else
        {
            ids.push_back(kProductSettings32);
            if (!IsPlatform64Installed())
                ids.push_back(kProductPlatform32);
        }
        return ids;
    }

    void CheckGlass(bool force, ULONGLONG interval100ns)
    {
        ReconcileGlassPending();

        std::vector<uint32_t> scopeIds = HostGlassProductIds();
        bool fetchNow = force;
        bool stampLastCheck = true;

        if (!kIs64BitBuild && !force && Is64BitOs() && IsPlatform64Installed())
        {
            // Двойная установка на 64-системе: x86-проверка — только после x64
            // и только если x64 не нашла новый комплект целиком.
            if (HasBundlePendingOffer())
                return;
            if (IsUpdateDue(kStampGlass, interval100ns))
                return; // x64 в этом интервале ещё не проверяла

            // x64 уже проверила пакет в этом интервале и нового комплекта нет.
            // Её объёма нет settings32 — его проверяем сейчас сами, не трогая
            // общую отметку LastCheckUtc (она принадлежит x64-заходу).
            scopeIds = { kProductSettings32 };
            fetchNow = true;
            stampLastCheck = false;
        }

        if (!fetchNow && !IsUpdateDue(kStampGlass, interval100ns))
            return;

        std::string body;
        if (!HttpGet(L"github.com", L"/musicstashall/GlassPlatform/releases/latest/download/version.json", body))
        {
            TraceUpdateCheck(L"Glass catalog unreachable");
            return;
        }
        JsonValue root;
        if (!ParseJson(body, root) || root.type != JsonValue::Type::Object)
        {
            TraceUpdateCheck(L"Glass catalog unreadable");
            return;
        }

        std::wstring url = Utf8ToWide(root.GetString("url"));
        if (IsBlank(url))
            url = kGlassReleasesPageUrl;

        const std::vector<uint32_t>& myIds = scopeIds;
        auto isMine = [&myIds](uint32_t id)
        {
            return std::find(myIds.begin(), myIds.end(), id) != myIds.end();
        };

        std::vector<uint32_t> mentioned;
        std::vector<GlassOffer> fresh;

        const JsonValue* products = root.Find("products");
        if (products)
        {
            if (products->type != JsonValue::Type::Array || products->items.empty())
            {
                TraceUpdateCheck(L"Glass catalog products schema unsupported");
                return;
            }
            for (const auto& product : products->items)
            {
                if (product.type != JsonValue::Type::Object)
                    continue;
                const int32_t id = ProductIdFromName(Utf8ToWide(product.GetString("id")));
                if (id < 0 || !isMine(static_cast<uint32_t>(id)))
                    continue;
                const uint32_t uid = static_cast<uint32_t>(id);
                if (std::find(mentioned.begin(), mentioned.end(), uid) != mentioned.end())
                    continue;
                mentioned.push_back(uid);

                // Settings сравнивается по payloadVersion (FileVersion exe):
                // ProductVersion MSI и FileVersion расходятся.
                const std::wstring comparable = Utf8ToWide(
                    product.GetString(uid >= kProductSettings64 ? "payloadVersion" : "version"));
                if (IsBlank(comparable))
                    continue;
                std::wstring installed;
                if (!TryReadGlassInstalledVersion(uid, installed))
                    continue;
                if (IsVersionOlder(installed, comparable))
                {
                    GlassOffer offer;
                    offer.productId = uid;
                    offer.arch = ArchOfProduct(uid);
                    offer.version = TrimCopy(comparable);
                    fresh.push_back(std::move(offer));
                }
            }
            if (mentioned.empty())
            {
                // Каталог не упомянул ни одного продукта этого хоста — это не
                // «обновлений нет»: прежний pending и LastCheckUtc не трогаем.
                return;
            }
        }
        else
        {
            // Fallback «glass»: один номер билда только для платформы.
            const std::string glassText = TrimCopy(root.GetString("glass"));
            if (glassText.empty())
            {
                TraceUpdateCheck(L"Glass catalog has no products/glass");
                return;
            }
            const std::wstring glassVersion = Utf8ToWide(glassText);
            for (uint32_t id : { kProductPlatform64, kProductPlatform32 })
            {
                if (!isMine(id))
                    continue;
                mentioned.push_back(id);
                std::wstring installed;
                if (!TryReadGlassInstalledVersion(id, installed))
                    continue;
                if (IsVersionOlder(installed, glassVersion))
                {
                    GlassOffer offer;
                    offer.productId = id;
                    offer.arch = ArchOfProduct(id);
                    offer.version = glassVersion;
                    fresh.push_back(std::move(offer));
                }
            }
            if (mentioned.empty())
                return;
        }

        if (stampLastCheck)
            WriteUpdateStamp(kStampGlass);

        std::vector<GlassOffer> merged;
        for (const auto& previous : ReadPendingGlassOffers())
        {
            if (std::find(mentioned.begin(), mentioned.end(), previous.productId) != mentioned.end())
                continue;
            if (IsOfferStillOlder(previous))
                merged.push_back(previous);
        }
        for (const auto& offer : fresh)
        {
            const bool exists = std::any_of(merged.begin(), merged.end(),
                [&offer](const GlassOffer& item) { return item.productId == offer.productId; });
            if (!exists)
                merged.push_back(offer);
        }
        std::sort(merged.begin(), merged.end(),
            [](const GlassOffer& a, const GlassOffer& b) { return a.productId < b.productId; });

        if (merged.empty())
            ClearGlassPending();
        else if (!IsBlank(url))
            WriteGlassPending(DisplayVersionOf(merged), url, merged);
    }

    // ---------- OpenGlass ----------

    std::wstring ReadOpenGlassPendingVersion()
    {
        std::wstring version = ReadSettingString(L"OpenGlassUpdatePendingVersion");
        if (!IsBlank(version))
            return version;
        return ReadSettingString(L"OpenGlassUpdateCachedTag");
    }

    std::wstring ReadOpenGlassPendingUrl()
    {
        std::wstring url = ReadSettingString(L"OpenGlassUpdatePendingUrl");
        if (!IsBlank(url))
            return url;
        return ReadSettingString(L"OpenGlassUpdateCachedUrl");
    }

    bool HasOpenGlassPending()
    {
        return !IsBlank(ReadOpenGlassPendingUrl()) && !IsBlank(ReadOpenGlassPendingVersion());
    }

    std::wstring ReadOpenGlassChannelId()
    {
        const std::wstring channel = ReadSettingString(L"OpenGlassUpdatePendingChannel");
        if (EqualsIgnoreCase(channel, L"current"))
            return L"current";
        if (EqualsIgnoreCase(channel, L"legacy"))
            return L"legacy";
        return {};
    }

    bool IsOpenGlassRepairPending()
    {
        DWORD value = 0;
        return ReadSettingDword(L"OpenGlassUpdatePendingRepair", value) && value == 1;
    }

    std::wstring ReadOpenGlassPendingIdentity()
    {
        const std::wstring version = ReadOpenGlassPendingVersion();
        if (IsBlank(version))
            return {};
        std::wstring channel = ReadOpenGlassChannelId();
        if (channel.empty())
            channel = L"legacy";
        if (IsOpenGlassRepairPending())
        {
            DWORD build = 0;
            (void)ReadSettingDword(L"OpenGlassUpdatePendingWindowsBuild", build);
            return L"repair|" + channel + L"|" + version + L"|" + std::to_wstring(build);
        }
        return channel + L"|" + version;
    }

    void ClearOpenGlassPending()
    {
        DeleteSettingValue(L"OpenGlassUpdatePendingVersion");
        DeleteSettingValue(L"OpenGlassUpdatePendingUrl");
        DeleteSettingValue(L"OpenGlassUpdateCachedTag");
        DeleteSettingValue(L"OpenGlassUpdateCachedUrl");
        DeleteSettingValue(L"OpenGlassUpdateDismissedTag");
        DeleteSettingValue(L"OpenGlassUpdatePendingChannel");
        DeleteSettingValue(L"OpenGlassUpdatePendingRepair");
        DeleteSettingValue(L"OpenGlassUpdatePendingWindowsBuild");
        DeleteSettingValue(L"OpenGlassUpdateNoticeDismissedVersion");
    }

    void WriteOpenGlassPendingOnly(const std::wstring& version, const std::wstring& url)
    {
        const std::wstring previous = ReadOpenGlassPendingVersion();
        WriteSettingString(L"OpenGlassUpdatePendingVersion", version);
        WriteSettingString(L"OpenGlassUpdatePendingUrl", url);
        DeleteSettingValue(L"OpenGlassUpdateCachedTag");
        DeleteSettingValue(L"OpenGlassUpdateCachedUrl");
        DeleteSettingValue(L"OpenGlassUpdateDismissedTag");
        if (!EqualsIgnoreCase(previous, version))
            DeleteSettingValue(L"OpenGlassUpdateNoticeDismissedVersion");
    }

    void WriteOpenGlassOffer(const std::wstring& version, const std::wstring& url,
        const wchar_t* channelId, bool repair, int windowsBuild)
    {
        const std::wstring previousIdentity = ReadOpenGlassPendingIdentity();
        WriteOpenGlassPendingOnly(version, url);
        WriteSettingString(L"OpenGlassUpdatePendingChannel", channelId);
        WriteSettingDword(L"OpenGlassUpdatePendingRepair", repair ? 1 : 0);
        WriteSettingDword(L"OpenGlassUpdatePendingWindowsBuild", static_cast<DWORD>(windowsBuild));
        if (!EqualsIgnoreCase(previousIdentity, ReadOpenGlassPendingIdentity()))
            DeleteSettingValue(L"OpenGlassUpdateNoticeDismissedVersion");
    }

    bool ParseOpenGlassReleaseTag(const std::string& tagIn, std::string& versionOut, int& channelOut)
    {
        const std::string tag = TrimCopy(tagIn);
        if (tag.size() < 2 || (tag[0] != 'v' && tag[0] != 'V'))
            return false;
        std::string body = tag.substr(1);
        channelOut = 0;
        constexpr const char* legacySuffix = "-legacy";
        if (EndsWithIgnoreCase(body, legacySuffix))
        {
            channelOut = 1;
            body.resize(body.size() - std::strlen(legacySuffix));
        }
        else if (body.find('-') != std::string::npos)
        {
            return false;
        }
        std::vector<std::string> parts;
        size_t pos = 0;
        while (pos <= body.size())
        {
            const size_t dot = body.find('.', pos);
            parts.push_back(body.substr(pos, dot == std::string::npos ? std::string::npos : dot - pos));
            if (dot == std::string::npos)
                break;
            pos = dot + 1;
        }
        if (parts.size() < 3 || parts.size() > 4)
            return false;
        for (const auto& part : parts)
        {
            if (part.empty())
                return false;
            for (const char c : part)
            {
                if (c < '0' || c > '9')
                    return false;
            }
        }
        versionOut = body;
        return true;
    }

    void CheckOpenGlass(bool force, ULONGLONG interval100ns)
    {
        const std::wstring dllPath = ResolveOpenGlassDllForArch(kIs64BitBuild);
        if (dllPath.empty())
            return;

        const std::wstring installed = ReadFileVersionString(dllPath.c_str());
        const int installedChannel = ChannelOfDll(dllPath.c_str());
        const int build = ReadWindowsBuild();
        const int buildChannel = build > 0 ? (build >= 28000 ? 0 : 1) : -1;

        // Сверка с установленной версией до сети (как стартовый reconcile в managed).
        if (HasOpenGlassPending())
        {
            if (IsOpenGlassRepairPending())
            {
                if (installedChannel >= 0 && buildChannel >= 0 && installedChannel == buildChannel)
                    ClearOpenGlassPending();
            }
            else
            {
                const std::wstring pendingVersion = ReadOpenGlassPendingVersion();
                if (!IsBlank(pendingVersion) && !IsVersionOlder(installed, pendingVersion))
                    ClearOpenGlassPending();
            }
        }

        const bool repair = installedChannel >= 0 && buildChannel >= 0 && installedChannel != buildChannel;
        if (!force && !repair && !IsUpdateDue(kStampOpenGlass, interval100ns))
            return;

        std::string body;
        if (!HttpGet(L"api.github.com", L"/repos/ALTaleX531/OpenGlass/releases?per_page=100", body))
        {
            TraceUpdateCheck(L"OpenGlass releases unreachable");
            return;
        }
        JsonValue root;
        if (!ParseJson(body, root) || root.type != JsonValue::Type::Array)
        {
            TraceUpdateCheck(L"OpenGlass releases schema: expected array");
            return;
        }
        // Успешный ответ обновляет расписание даже без подходящих релизов —
        // как MarkReached в managed-реализации.
        WriteUpdateStamp(kStampOpenGlass);

        struct ReleaseSlot
        {
            bool has = false;
            std::wstring version;
            std::wstring url;
        };
        ReleaseSlot current;
        ReleaseSlot legacy;
        for (const auto& release : root.items)
        {
            if (release.type != JsonValue::Type::Object)
                continue;
            if (release.GetBool("prerelease", false) || release.GetBool("draft", false))
                continue;
            std::string versionNarrow;
            int channel = 0;
            if (!ParseOpenGlassReleaseTag(release.GetString("tag_name"), versionNarrow, channel))
                continue;
            std::wstring url = Utf8ToWide(release.GetString("html_url"));
            if (IsBlank(url))
                url = kOpenGlassReleasesPageUrl;
            ReleaseSlot& slot = channel == 1 ? legacy : current;
            std::wstring version = Utf8ToWide(versionNarrow);
            if (!slot.has || IsVersionOlder(slot.version, version))
            {
                slot.has = true;
                slot.version = std::move(version);
                slot.url = std::move(url);
            }
        }

        bool hasOffer = false;
        bool offerRepair = false;
        int offerChannel = 0;
        std::wstring offerVersion;
        std::wstring offerUrl;
        if (repair && buildChannel >= 0)
        {
            // Чужой более новый тег канал не заменяет. Если у нужного канала
            // ещё нет релиза, ремонт всё равно сообщается.
            const ReleaseSlot& slot = buildChannel == 1 ? legacy : current;
            if (slot.has)
            {
                offerVersion = slot.version;
                offerUrl = slot.url;
            }
            else
            {
                offerVersion = IsBlank(installed) ? L"0" : installed;
                offerUrl = kOpenGlassReleasesPageUrl;
            }
            offerChannel = buildChannel;
            offerRepair = true;
            hasOffer = true;
        }
        else
        {
            const int channel = installedChannel >= 0 ? installedChannel : (buildChannel >= 0 ? buildChannel : 1);
            const ReleaseSlot& slot = channel == 1 ? legacy : current;
            if (slot.has && IsVersionOlder(installed, slot.version))
            {
                offerVersion = slot.version;
                offerUrl = slot.url;
                offerChannel = channel;
                hasOffer = true;
            }
        }

        if (!hasOffer)
            ClearOpenGlassPending();
        else
            WriteOpenGlassOffer(offerVersion, offerUrl, offerChannel == 1 ? L"legacy" : L"current", offerRepair, build);
    }

    // ---------- SecureUxTheme ----------

    bool HasSecureUxPending()
    {
        return !IsBlank(ReadSettingString(L"SecureUxThemeUpdatePendingUrl"))
            && !IsBlank(ReadSettingString(L"SecureUxThemeUpdatePendingVersion"));
    }

    void ClearSecureUxPending()
    {
        DeleteSettingValue(L"SecureUxThemeUpdatePendingVersion");
        DeleteSettingValue(L"SecureUxThemeUpdatePendingUrl");
        DeleteSettingValue(L"SecureUxThemeUpdateNoticeDismissedVersion");
    }

    bool ParseSecureUxTag(const std::string& tagIn, std::string& versionOut)
    {
        std::string body = TrimCopy(tagIn);
        if (!body.empty() && (body[0] == 'v' || body[0] == 'V'))
            body.erase(body.begin());
        if (body.empty())
            return false;
        for (const char c : body)
        {
            if ((c < '0' || c > '9') && c != '.')
                return false;
        }
        std::vector<std::string> parts;
        size_t pos = 0;
        while (pos <= body.size())
        {
            const size_t dot = body.find('.', pos);
            parts.push_back(body.substr(pos, dot == std::string::npos ? std::string::npos : dot - pos));
            if (dot == std::string::npos)
                break;
            pos = dot + 1;
        }
        if (parts.size() < 2 || parts.size() > 4)
            return false;
        for (const auto& part : parts)
        {
            if (part.empty())
                return false;
        }
        versionOut = body;
        return true;
    }

    void CheckSecureUxTheme(bool force, ULONGLONG interval100ns)
    {
        std::wstring installed;
        if (!TryReadSecureUxInstalledVersion(installed))
            return;

        if (HasSecureUxPending())
        {
            const std::wstring pendingVersion = ReadSettingString(L"SecureUxThemeUpdatePendingVersion");
            if (!IsBlank(pendingVersion) && !IsVersionOlder(installed, pendingVersion))
                ClearSecureUxPending();
        }

        if (!force && !IsUpdateDue(kStampSecureUxTheme, interval100ns))
            return;

        std::string body;
        if (!HttpGet(L"api.github.com", L"/repos/namazso/SecureUxTheme/releases/latest", body))
        {
            TraceUpdateCheck(L"SecureUxTheme releases unreachable");
            return;
        }
        JsonValue root;
        if (!ParseJson(body, root) || root.type != JsonValue::Type::Object)
        {
            TraceUpdateCheck(L"SecureUxTheme releases schema: expected object");
            return;
        }
        if (root.GetBool("prerelease", false) || root.GetBool("draft", false))
            return;

        std::string versionNarrow;
        if (!ParseSecureUxTag(root.GetString("tag_name"), versionNarrow))
        {
            TraceUpdateCheck(L"SecureUxTheme releases unsupported tag");
            return;
        }

        WriteUpdateStamp(kStampSecureUxTheme);

        std::wstring url = Utf8ToWide(root.GetString("html_url"));
        if (IsBlank(url))
            url = kSecureUxThemeReleasesPageUrl;
        const std::wstring version = Utf8ToWide(versionNarrow);

        if (IsVersionOlder(installed, version))
        {
            const std::wstring previous = ReadSettingString(L"SecureUxThemeUpdatePendingVersion");
            WriteSettingString(L"SecureUxThemeUpdatePendingVersion", version);
            WriteSettingString(L"SecureUxThemeUpdatePendingUrl", url);
            if (!EqualsIgnoreCase(previous, version))
                DeleteSettingValue(L"SecureUxThemeUpdateNoticeDismissedVersion");
        }
        else
        {
            ClearSecureUxPending();
        }
    }

    // ---------- Предварительная проверка «нужен ли тост» ----------
    // Финальное решение остаётся за managed WindowsNotificationService
    // (GlassSettings.exe --notify-updates); здесь — дешёвый предфильтр,
    // чтобы не спавнить exe-процесс ради уже показанных/закрытых обновлений.

    std::vector<std::wstring> SplitTokens(const std::wstring& text)
    {
        std::vector<std::wstring> tokens;
        size_t pos = 0;
        while (pos <= text.size())
        {
            const size_t semi = text.find(L';', pos);
            std::wstring token = TrimCopy(text.substr(pos, semi == std::wstring::npos ? std::wstring::npos : semi - pos));
            if (!token.empty())
                tokens.push_back(std::move(token));
            if (semi == std::wstring::npos)
                break;
            pos = semi + 1;
        }
        return tokens;
    }

    bool ContainsTokenIgnoreCase(const std::vector<std::wstring>& tokens, const std::wstring& token)
    {
        for (const auto& item : tokens)
        {
            if (EqualsIgnoreCase(item, token))
                return true;
        }
        return false;
    }

    bool IsGlassDismissedForVisible()
    {
        const std::vector<GlassOffer> offers = ReadPendingGlassOffers();
        const std::wstring legacy = ReadSettingString(L"GlassUpdateNoticeDismissedVersion");
        if (offers.empty())
        {
            const std::wstring version = ReadSettingString(L"GlassUpdatePendingVersion");
            return !IsBlank(version) && EqualsIgnoreCase(version, legacy);
        }

        bool anyBundle = false;
        for (const auto& offer : offers)
        {
            if (offer.productId <= kProductPlatform32)
                anyBundle = true;
        }
        const std::vector<std::wstring> dismissed = SplitTokens(ReadSettingString(L"GlassUpdateDismissedOffers"));
        size_t visibleCount = 0;
        for (const auto& offer : offers)
        {
            const bool isBundle = offer.productId <= kProductPlatform32;
            if (anyBundle != isBundle)
                continue;
            ++visibleCount;
        }
        for (const auto& offer : offers)
        {
            const bool isBundle = offer.productId <= kProductPlatform32;
            if (anyBundle != isBundle)
                continue;
            const std::wstring token = OfferToken(offer);
            if (ContainsTokenIgnoreCase(dismissed, token))
                continue;
            if (visibleCount == 1 && !IsBlank(legacy) && EndsWithIgnoreCase(token, (L"|" + legacy).c_str()))
                continue;
            return false;
        }
        return true;
    }

    bool WouldNotifyGlass()
    {
        // Тост повторяется при каждой проверке, пока пользователь не отреагирует
        // (dismissed-маркеры: закрытие в GlassSettings или кнопка «Пропустить» тоста).
        return HasGlassPending() && !IsGlassDismissedForVisible();
    }

    bool WouldNotifyOpenGlass()
    {
        if (!HasOpenGlassPending())
            return false;

        const std::wstring dismissed = ReadSettingString(L"OpenGlassUpdateNoticeDismissedVersion");
        if (!dismissed.empty())
        {
            const std::wstring identity = ReadOpenGlassPendingIdentity();
            const bool dismissedForPending =
                (!identity.empty() && EqualsIgnoreCase(identity, dismissed))
                || (!IsOpenGlassRepairPending() && EqualsIgnoreCase(ReadOpenGlassPendingVersion(), dismissed));
            if (dismissedForPending)
                return false;
        }

        return !IsBlank(ReadOpenGlassPendingIdentity());
    }

    bool WouldNotifySecureUxTheme()
    {
        if (!HasSecureUxPending())
            return false;
        const std::wstring pendingVersion = ReadSettingString(L"SecureUxThemeUpdatePendingVersion");
        if (EqualsIgnoreCase(pendingVersion, ReadSettingString(L"SecureUxThemeUpdateNoticeDismissedVersion")))
            return false;
        return true;
    }

    bool LaunchSettingsNotifyExe()
    {
        const WORD wantMachine = kIs64BitBuild ? IMAGE_FILE_MACHINE_AMD64 : IMAGE_FILE_MACHINE_I386;
        std::wstring chosen;
        std::wstring fallback;
        auto consider = [&](const std::wstring& candidate)
        {
            if (candidate.empty() || !IsExistingFile(candidate))
                return;
            if (fallback.empty())
                fallback = candidate;
            if (chosen.empty() && ReadPeMachine(candidate.c_str()) == wantMachine)
                chosen = candidate;
        };

        const std::wstring dllDir = ParentDirectoryOf(SelfDllPath());
        consider(dllDir + L"\\GlassSettings.exe");
        consider(ParentDirectoryOf(dllDir) + L"\\GlassSettings.exe");
        for (const auto& root : CollectInstallRoots())
        {
            consider(root + L"\\GlassSettings\\GlassSettings.exe");
            consider(root + L"\\GlassSettings.exe");
        }
        if (chosen.empty())
            chosen = std::move(fallback);
        if (chosen.empty())
            return false;

        std::wstring cmdLine = L"\"" + chosen + L"\" --notify-updates";
        std::vector<wchar_t> mutableCmd(cmdLine.begin(), cmdLine.end());
        mutableCmd.push_back(L'\0');

        STARTUPINFOW si{};
        si.cb = sizeof(si);
        si.dwFlags = STARTF_USESHOWWINDOW;
        si.wShowWindow = SW_HIDE;

        PROCESS_INFORMATION pi{};
        const std::wstring workDir = ParentDirectoryOf(chosen);
        const BOOL ok = CreateProcessW(chosen.c_str(), mutableCmd.data(), nullptr, nullptr, FALSE,
            CREATE_NO_WINDOW | DETACHED_PROCESS, nullptr,
            workDir.empty() ? nullptr : workDir.c_str(), &si, &pi);
        if (!ok)
            return false;
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return true;
    }

    struct MutexGuard
    {
        HANDLE handle = nullptr;
        bool acquired = false;
        ~MutexGuard()
        {
            if (handle)
            {
                if (acquired)
                    ReleaseMutex(handle);
                CloseHandle(handle);
            }
        }
        MutexGuard(const MutexGuard&) = delete;
        MutexGuard& operator=(const MutexGuard&) = delete;
        MutexGuard() = default;
    };

    BOOL RunUpdateCheckInternal(bool force, DWORD productMask, bool allowNotifyLaunch)
    {
        MutexGuard mutex;
        mutex.handle = CreateMutexW(nullptr, FALSE, kUpdateCheckMutexName);
        if (!mutex.handle)
            return FALSE;
        const DWORD wait = WaitForSingleObject(mutex.handle, INFINITE);
        if (wait != WAIT_OBJECT_0 && wait != WAIT_ABANDONED)
            return FALSE;
        mutex.acquired = true;

        DWORD interval = ReadUpdateCheckInterval();
        if (!force && interval == 3)
        {
            // Проверки запрещены: удаляем все флаги и pending (метки сохраняем).
            ClearGlassPending();
            ClearOpenGlassPending();
            ClearSecureUxPending();
            RefreshUpdateFlags();
            return FALSE;
        }

        ClearLegacyUpdateKeys();

        const ULONGLONG interval100ns = IntervalTo100ns(interval);

        if (productMask & GlassSettings_UpdateProductGlass)
            CheckGlass(force, interval100ns);

        // OpenGlass и SecureUxTheme — независимые пакеты (не входят в комплект Glass):
        // проверяются в штатном режиме, но только главным хостом — тем, чья битность
        // равна битности системы. Полный цикл Glass на главный статус не влияет.
        const bool isMainHost = kIs64BitBuild == Is64BitOs();
        if (productMask & GlassSettings_UpdateProductOpenGlass && (force || isMainHost))
            CheckOpenGlass(force, interval100ns);
        if (productMask & GlassSettings_UpdateProductSecureUxTheme && (force || isMainHost))
            CheckSecureUxTheme(force, interval100ns);

        RefreshUpdateFlags();

        const bool shouldNotify = allowNotifyLaunch
            && [&]()
               {
                   DWORD enabled = 0;
                   if (!ReadSettingDword(L"WindowsNotificationsEnabled", enabled) || enabled == 0)
                       return false;
                   return WouldNotifyOpenGlass() || WouldNotifySecureUxTheme() || WouldNotifyGlass();
               }();

        // Мьютекс отпускается guard'ом при выходе; exe запускаем после проверок,
        // но guard ещё держит блокировку до конца функции — тосту это не мешает:
        // второй процесс только читает реестр и показывает уведомления.
        if (shouldNotify)
            (void)LaunchSettingsNotifyExe();
        return TRUE;
    }
} // namespace

extern "C"
{
    __declspec(dllexport) BOOL WINAPI GlassSettings_RunUpdateCheck(
        BOOL force, BOOL allowNotifyLaunch, DWORD productMask) noexcept
    {
        try
        {
            return RunUpdateCheckInternal(force != FALSE, productMask, allowNotifyLaunch != FALSE);
        }
        catch (...)
        {
            return FALSE;
        }
    }

    __declspec(dllexport) void WINAPI GlassSettings_CheckUpdatesSilentRundll(
        HWND, HINSTANCE, LPSTR, int) noexcept
    {
        wchar_t forceBuffer[8]{};
        const DWORD len = GetEnvironmentVariableW(L"GLASS_UPDATECHECK_FORCE", forceBuffer, static_cast<DWORD>(std::size(forceBuffer)));
        const bool force = len > 0 && forceBuffer[0] == L'1';
        (void)GlassSettings_RunUpdateCheck(force ? TRUE : FALSE, TRUE, GlassSettings_UpdateProductAll);
    }
} // extern "C"
