// Win32-мастер GlassPlatform. Release устанавливает MSI; Debug предлагает симуляцию.
#include <windows.h>
#include <windowsx.h>
#include <objbase.h>
#include <objidl.h>
#include <commctrl.h>
#include <uxtheme.h>
#include <vssym32.h>
#include "GdiPlusCompat.h"
#include <dwmapi.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <exdisp.h>
#include <servprov.h>
#include <shldisp.h>
#include <shellapi.h>
#include <shlwapi.h>
#include <winhttp.h>
#include <winver.h>
#include <wintrust.h>
#include <wincrypt.h>
#include <softpub.h>
#include <wrl.h>
#include <WebView2.h>
#include <detours.h>
#include <Helpers/ThemeHelper.h>
#include <GlassShellMenuConstants.h>
#include "WizardTheme.h"
#include "WizardUi/WebHost.h"
#include "WizardAssets.h"
#include "WizardUi/Window.h"
#include "WizardProgress.h"
#include "GlassProductPlan.h"
#include "GlassProductDownloads.h"
#include "InstallSupport/GlassDownloadCache.h"
#include "GlassProductUiPolicy.h"
#include "InstallSupport/GlassInstallMsi.h"
#include "InstallSupport/GlassInstallUtil.h"
#include "InstallSupport/GlassProductInspect.h"
#include "InstallSupport/GlassMaintenanceLaunch.h"
#include "InstallSupport/GlassSetupSourceLayout.h"
#include "InstallSupport/GlassPackageAcquisition.h"
#include "InstallSupport/GlassMaintenanceCache.h"
#include "InstallSupport/GlassMaintenanceLifetime.h"
#include <GlassInstallerLaunch.h>
#ifdef ShellExecute
#undef ShellExecute // IShellDispatch2::ShellExecute is a COM method, not the Win32 macro.
#endif
#include <algorithm>
#include <array>
#include <cstdint>
#include <atomic>
#include <cmath>
#include <cstdio>
#include <cwchar>
#include <cwctype>
#include <string.h>
#include <memory>
#include <iterator>
#include <mutex>
#include <string>
#include <tlhelp32.h>
#include <thread>
#include <utility>
#include <vector>
#include "resource.h"
#include "InstallEngine.h"
#include <SecureUxThemeInventory.h>
#include "InstallSupport/GlassOpenGlassRelease.h"
#include "InstallSupport/GlassSecureUxRelease.h"
#include "InstallSupport/GlassOpenGlassPackage.h"
#include "InstallSupport/GlassOpenGlassInstall.h"
#include "InstallLog.h"

using Microsoft::WRL::ComPtr;
namespace {
// 1000×600 total client area: 540 px content, 4 px progress strip, 56 px footer.
constexpr int kWidth = 1000, kHtmlHeight = 540, kProgressHeight = 4;
constexpr int kContentHeight = kHtmlHeight + kProgressHeight;
constexpr int kFooterHeight = 56, kHeight = 600;
constexpr UINT_PTR kInstallTimer = 1, kFadeTimer = 2, kHeroTimer = 3, kStartupPollTimer = 5, kComponentNoticeTimer = 6, kProductDownloadTimer = 7, kWebWaitTimer = 8, kLanguageWebTimer = 9, kControllerWebTimer = 10, kLanguageWebRetryTimer = 12;
// kHeroTimer — только пульсация нативной страницы ошибки (fallback без WebView2).
constexpr UINT kInstallTimerMs = 16, kHeroTimerMs = 50;
// Предел ожидания WebView2 перед проверкой версий: зависший WebView2 не держит мастер.
constexpr UINT kWebWaitTimeoutMs = 10000;
// Стабилизация language-страницы: жёсткий отказ WebView2 (callback, не таймаут)
// повторяется в пределах бюджета; таймаут остаётся защитой от зависшего WebView2.
constexpr int kLanguageWebMaxRetries = 2;
constexpr UINT kLanguageWebRetryDelayMs = 1500;
constexpr ULONGLONG kLanguageWebRetryBudgetMs = 20000;
constexpr UINT_PTR kCheckingCloseTimer = 11;
constexpr ULONGLONG kMarqueePeriodMs = 1400;
constexpr double kProgressSmoothTauMs = 120.0;
constexpr ULONGLONG kRollbackFinishMs = 900;
constexpr UINT kVendorMetadataReady = WM_APP + 10;
constexpr UINT kCatalogRetryReady = WM_APP + 11;
constexpr UINT kLanguageConfirm = WM_APP + 12;
constexpr UINT kInitWebView = WM_APP + 1;
constexpr UINT kVersionCheckComplete = WM_APP + 2;
constexpr UINT kSetupDownloadStarted = WM_APP + 8;
constexpr UINT kSetupDownloadProgress = WM_APP + 9;
constexpr UINT kRuntimeStatus = WM_APP + 3, kRuntimeComplete = WM_APP + 4;
constexpr UINT kBeginStartup = WM_APP + 5, kStartupComplete = WM_APP + 6, kInspectReady = WM_APP + 7;
constexpr ULONGLONG kFadeDuration = 280;
#ifdef _DEBUG
constexpr ULONGLONG kDuration = 30000;
constexpr ULONGLONG kSimulatedRollbackDuration = 5000;
#endif

constexpr COLORREF kDark = RGB(16,18,37), kLicensePanel = RGB(27,29,52);
constexpr COLORREF kFooterTop = RGB(26,27,50), kFooterBottom = RGB(17,18,35);
constexpr COLORREF kButtonBase = RGB(24,25,47);
constexpr COLORREF kLicenseText = RGB(215,217,232);
constexpr wchar_t kWebView2BootstrapperUrl[] = L"https://go.microsoft.com/fwlink/p/?LinkId=2124703";
#ifdef _DEBUG
constexpr UINT_PTR kDebugDemoTimer = 4;
constexpr UINT kDebugDemoPageMs = 1800;
#endif
enum class Page { Welcome, Checking, Conflicts, License, Components, Certificate, FullCleanup, Installing, SettingsBusy, ModulesBusy, ProcessesStuck, ConfirmCancel, Cancelling, Cancelled, Launching, Complete, Error };
HINSTANCE gInstance = nullptr;
HBRUSH gWindowClassBrush = nullptr;
bool gWindowClassRegistered = false;
HWND gRootWindow = nullptr;
LANGID gLanguage = MAKELANGID(LANG_ENGLISH, SUBLANG_ENGLISH_US);
bool gSavedSetupLanguage = false;
constexpr wchar_t kSetupLanguageKey[] = L"Software\\StanislavKa\\GlassPlatform\\Installer";
constexpr wchar_t kSetupLanguageValue[] = L"SetupLanguage";

bool ReadSetupLanguage(LANGID& language) noexcept {
    wchar_t value[8]{}; DWORD bytes=sizeof(value);
    if (RegGetValueW(HKEY_CURRENT_USER,kSetupLanguageKey,kSetupLanguageValue,
            RRF_RT_REG_SZ,nullptr,value,&bytes)!=ERROR_SUCCESS) return false;
    if (wcscmp(value,L"ru")==0) language=MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT);
    else if (wcscmp(value,L"en")==0) language=MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);
    else return false;
    return true;
}
bool SaveSetupLanguage(LANGID language) noexcept {
    HKEY key=nullptr;
    if (RegCreateKeyExW(HKEY_CURRENT_USER,kSetupLanguageKey,0,nullptr,REG_OPTION_NON_VOLATILE,
            KEY_SET_VALUE,nullptr,&key,nullptr)!=ERROR_SUCCESS) return false;
    const wchar_t* value=PRIMARYLANGID(language)==LANG_RUSSIAN?L"ru":L"en";
    const LONG result=RegSetValueExW(key,kSetupLanguageValue,0,REG_SZ,
        reinterpret_cast<const BYTE*>(value),static_cast<DWORD>((wcslen(value)+1)*sizeof(wchar_t)));
    RegCloseKey(key);
    return result==ERROR_SUCCESS;
}

std::wstring Text(UINT id) { return WizardUi::LoadText(gInstance,gLanguage,id); }
struct Bytes { const BYTE* data = nullptr; DWORD size = 0; };
Bytes Resource(UINT id, LANGID lang = MAKELANGID(LANG_NEUTRAL, SUBLANG_NEUTRAL)) {
    HRSRC res = FindResourceExW(gInstance, RT_RCDATA, MAKEINTRESOURCEW(id), lang);
    if (!res) return {};
    return {static_cast<const BYTE*>(LockResource(LoadResource(gInstance, res))),
            SizeofResource(gInstance, res)};
}
std::wstring Utf8(Bytes b) {
    if (!b.data || !b.size) return L"";
    int count = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
        reinterpret_cast<const char*>(b.data), static_cast<int>(b.size), nullptr, 0);
    if (!count) return L"";
    std::wstring text(static_cast<size_t>(count), L'\0');
    MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
        reinterpret_cast<const char*>(b.data), static_cast<int>(b.size), text.data(), count);
    if (!text.empty() && text.front() == 0xFEFF) text.erase(0, 1);
    // EDIT controls need CRLF, whereas the supplied text files use LF.
    std::wstring result;
    result.reserve(text.size());
    for (size_t i = 0; i < text.size(); ++i) {
        if (text[i] == L'\n' && (i == 0 || text[i-1] != L'\r')) result += L'\r';
        result += text[i];
    }
    return result;
}

std::wstring ReadVersionStringField(const std::wstring& path, const wchar_t* fieldName, ULONGLONG& key, bool useProductFixed) {
    key = 0;
    DWORD unused = 0;
    const DWORD bytes = GetFileVersionInfoSizeW(path.c_str(), &unused);
    if (!bytes) return L"";
    std::vector<BYTE> block(bytes);
    if (!GetFileVersionInfoW(path.c_str(), 0, bytes, block.data())) return L"";
    VS_FIXEDFILEINFO* fixedInfo = nullptr;
    UINT fixedSize = 0;
    if (!VerQueryValueW(block.data(), L"\\", reinterpret_cast<void**>(&fixedInfo), &fixedSize) || !fixedInfo)
        return L"";
    const uint32_t ms = useProductFixed ? fixedInfo->dwProductVersionMS : fixedInfo->dwFileVersionMS;
    const uint32_t ls = useProductFixed ? fixedInfo->dwProductVersionLS : fixedInfo->dwFileVersionLS;
    key = (static_cast<ULONGLONG>(ms) << 32) | ls;
    wchar_t subBlock[128]{};
    LPWSTR text=nullptr;
    UINT textChars=0;
    // Prefer the project default translation, then try every translation declared
    // in the file's version resource (including non-English localized builds).
    swprintf_s(subBlock,L"\\StringFileInfo\\040904b0\\%s",fieldName);
    if (VerQueryValueW(block.data(),subBlock,reinterpret_cast<void**>(&text),&textChars) && text && *text)
        return text;
    struct Translation { WORD language; WORD codePage; };
    Translation* translations=nullptr;
    UINT translationBytes=0;
    if (VerQueryValueW(block.data(),L"\\VarFileInfo\\Translation",
                       reinterpret_cast<void**>(&translations),&translationBytes) && translations) {
        const size_t count=translationBytes/sizeof(Translation);
        for (size_t i=0;i<count;++i) {
            swprintf_s(subBlock,L"\\StringFileInfo\\%04x%04x\\%s",
                static_cast<unsigned>(translations[i].language),
                static_cast<unsigned>(translations[i].codePage),fieldName);
            text=nullptr; textChars=0;
            if (VerQueryValueW(block.data(),subBlock,reinterpret_cast<void**>(&text),&textChars) && text && *text)
                return text;
        }
    }
    // ProductVersion is a safety gate for installed GlassPlatform and must be
    // explicitly present. Do not fabricate it from the fixed file-version tuple.
    if (useProductFixed) return L"";
    wchar_t fallback[64]{};
    swprintf_s(fallback, L"%u.%u.%u.%u",
        HIWORD(ms), LOWORD(ms), HIWORD(ls), LOWORD(ls));
    return fallback;
}

std::wstring ReadProductVersionString(const std::wstring& path, ULONGLONG& key) {
    return ReadVersionStringField(path, L"ProductVersion", key, true);
}

std::wstring SelfProductVersion() {
    wchar_t exe[MAX_PATH]{};
    if (!GetModuleFileNameW(nullptr, exe, MAX_PATH)) return L"";
    ULONGLONG key = 0;
    return ReadProductVersionString(exe, key);
}

// Self-update is ordered by the Setup module's numeric FileVersion, not by
// bundle ProductVersion or a localized display string. Match controller storage.
std::wstring ReadSetupFileVersion(const std::wstring& path) {
    DWORD ignored=0;const DWORD size=GetFileVersionInfoSizeW(path.c_str(),&ignored);
    if(!size||size>1024*1024)return {};
    std::vector<BYTE> bytes(size);VS_FIXEDFILEINFO* info=nullptr;UINT length=0;
    if(!GetFileVersionInfoW(path.c_str(),0,size,bytes.data())||
       !VerQueryValueW(bytes.data(),L"\\",reinterpret_cast<void**>(&info),&length)||
       !info||length<sizeof(*info)||info->dwSignature!=0xfeef04bd||
       (!info->dwFileVersionMS&&!info->dwFileVersionLS))return {};
    return std::to_wstring(HIWORD(info->dwFileVersionMS))+L"."+
        std::to_wstring(LOWORD(info->dwFileVersionMS))+L"."+
        std::to_wstring(HIWORD(info->dwFileVersionLS))+L"."+
        std::to_wstring(LOWORD(info->dwFileVersionLS));
}
std::wstring SelfFileVersion() {
    wchar_t exe[32768]{};const DWORD count=GetModuleFileNameW(nullptr,exe,32768);
    if(!count||count>=32768)return {};
    return ReadSetupFileVersion(std::wstring(exe,count));
}

// Both translations and the GPL appendix contribute in a fixed order. Changing
// UI language alone must not repeat consent; changed terms must repeat it even
// if a publisher accidentally keeps ProductVersion unchanged. No handoff token
// or legacy machine-wide boolean is allowed to accept these terms.
std::wstring SetupLicenseIdentity() {
    const auto version=SelfFileVersion();
    if (version.empty()) return {};
    HCRYPTPROV provider=0;
    HCRYPTHASH hash=0;
    if (!CryptAcquireContextW(&provider,nullptr,nullptr,PROV_RSA_AES,CRYPT_VERIFYCONTEXT)) return {};
    bool ok=CryptCreateHash(provider,CALG_SHA_256,0,0,&hash)!=FALSE;
    const Bytes texts[]={Resource(IDR_EULA,MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT)),
        Resource(IDR_EULA,MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US)),Resource(IDR_GPL)};
    for (const auto& text:texts) {
        // Hash lengths too, to avoid ambiguous concatenations of distinct terms.
        ok=ok && text.data && text.size &&
            CryptHashData(hash,reinterpret_cast<const BYTE*>(&text.size),sizeof(text.size),0) &&
            CryptHashData(hash,text.data,text.size,0);
    }
    BYTE digest[32]{}; DWORD size=sizeof(digest);
    ok=ok && CryptGetHashParam(hash,HP_HASHVAL,digest,&size,0) && size==sizeof(digest);
    if (hash) CryptDestroyHash(hash);
    CryptReleaseContext(provider,0);
    if (!ok) return {};
    std::wstring identity=version+L":";
    constexpr wchar_t hex[]=L"0123456789abcdef";
    for (BYTE value:digest) { identity+=hex[value>>4]; identity+=hex[value&15]; }
    return identity;
}

bool SetupLanguageConfirmed(const std::wstring& identity) {
    if (!gSavedSetupLanguage || identity.empty()) return false;
    wchar_t saved[128]{};
    DWORD bytes=sizeof(saved);
    return RegGetValueW(HKEY_CURRENT_USER,kSetupLanguageKey,L"SetupLanguageIdentity",RRF_RT_REG_SZ,
        nullptr,saved,&bytes)==ERROR_SUCCESS && identity==saved;
}

bool MarkSetupLanguageConfirmed(const std::wstring& identity) {
    if (identity.empty()) return false;
    HKEY key=nullptr;
    if (RegCreateKeyExW(HKEY_CURRENT_USER,kSetupLanguageKey,0,nullptr,REG_OPTION_NON_VOLATILE,
            KEY_SET_VALUE,nullptr,&key,nullptr)!=ERROR_SUCCESS) return false;
    const DWORD bytes=static_cast<DWORD>((identity.size()+1)*sizeof(wchar_t));
    const LONG result=RegSetValueExW(key,L"SetupLanguageIdentity",0,REG_SZ,
        reinterpret_cast<const BYTE*>(identity.c_str()),bytes);
    RegCloseKey(key);
    return result==ERROR_SUCCESS;
}

struct ParsedVersion {
    std::array<unsigned,4> fields{};
};

bool TryParseVersion(const std::wstring& raw, ParsedVersion& parsed) noexcept {
    parsed = {};
    if (raw.empty()) return false;
    size_t begin = 0, end = raw.size();
    while (begin < end && std::iswspace(raw[begin])) ++begin;
    while (end > begin && std::iswspace(raw[end-1])) --end;
    if (begin < end && (raw[begin] == L'v' || raw[begin] == L'V')) ++begin;
    if (begin >= end) return false;
    unsigned field = 0, value = 0;
    bool haveDigit = false;
    for (size_t i = begin; i < end; ++i) {
        const wchar_t ch = raw[i];
        if (ch == L'.') {
            if (!haveDigit || field >= 3) return false;
            parsed.fields[field++] = value;
            value = 0;
            haveDigit = false;
            continue;
        }
        if (ch < L'0' || ch > L'9') return false;
        const unsigned digit = static_cast<unsigned>(ch-L'0');
        if (value > (65535u-digit)/10u) return false;
        value = value*10u+digit;
        haveDigit = true;
    }
    if (!haveDigit || field < 2) return false; // At least major.minor.patch.
    parsed.fields[field] = value;
    return parsed.fields[0] != 0;
}

int CompareVersions(const ParsedVersion& left, const ParsedVersion& right) noexcept {
    for (size_t i = 0; i < left.fields.size(); ++i) {
        if (left.fields[i] < right.fields[i]) return -1;
        if (left.fields[i] > right.fields[i]) return 1;
    }
    return 0;
}

bool VersionOlder(const std::wstring& installed, const std::wstring& latest) {
    return GlassPackageRules::CompareVersionText(installed,latest).value_or(0)<0;
}

std::string JsonStringField(const std::string& json, const char* name) {
    const std::string key = std::string("\"") + name + "\"";
    const auto pos = json.find(key);
    if (pos == std::string::npos) return {};
    auto colon = json.find(':', pos + key.size());
    if (colon == std::string::npos) return {};
    auto first = json.find('"', colon + 1);
    if (first == std::string::npos) return {};
    auto last = json.find('"', first + 1);
    if (last == std::string::npos) return {};
    return json.substr(first + 1, last - first - 1);
}

std::wstring Utf8ToWide(const std::string& text) {
    if (text.empty()) return L"";
    int count = MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0);
    if (count <= 0) return L"";
    std::wstring wide(static_cast<size_t>(count), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), wide.data(), count);
    return wide;
}

bool IsAllowedReleaseUrl(const std::wstring& url) noexcept {
    URL_COMPONENTS parts{}; parts.dwStructSize=sizeof(parts);
    parts.dwSchemeLength=parts.dwHostNameLength=parts.dwUrlPathLength=static_cast<DWORD>(-1);
    parts.dwUserNameLength=parts.dwPasswordLength=static_cast<DWORD>(-1);
    if (!WinHttpCrackUrl(url.c_str(),0,0,&parts) || parts.nScheme!=INTERNET_SCHEME_HTTPS ||
        parts.nPort!=INTERNET_DEFAULT_HTTPS_PORT || parts.dwUserNameLength || parts.dwPasswordLength)
        return false;
    const std::wstring host(parts.lpszHostName,parts.dwHostNameLength);
    const std::wstring path(parts.lpszUrlPath,parts.dwUrlPathLength);
    constexpr wchar_t prefix[]=L"/musicstashall/GlassPlatform/releases/";
    if (_wcsicmp(host.c_str(),L"github.com")!=0 || path.rfind(prefix,0)!=0) return false;
    // Do not allow encoded separators, backslashes, control characters or path traversal.
    if (path.find(L'%')!=std::wstring::npos || path.find(L'\\')!=std::wstring::npos ||
        path.find(L"..")!=std::wstring::npos) return false;
    for (wchar_t c:url) if (c<0x20 || c==0x7f) return false;
    return true;
}

// ShellExecute through Explorer's desktop shell, not the elevated setup token.
bool OpenReleaseInUserBrowser(const std::wstring& url) noexcept {
    if (!IsAllowedReleaseUrl(url)) return false;
    ComPtr<IShellWindows> windows;
    if (FAILED(CoCreateInstance(CLSID_ShellWindows,nullptr,CLSCTX_LOCAL_SERVER,IID_PPV_ARGS(&windows)))) return false;
    VARIANT location{},root{}; VariantInit(&location); VariantInit(&root);
    location.vt=VT_I4; location.lVal=CSIDL_DESKTOP;
    long shellHwnd=0; ComPtr<IDispatch> desktop;
    if (FAILED(windows->FindWindowSW(&location,&root,SWC_DESKTOP,&shellHwnd,SWFO_NEEDDISPATCH,&desktop)) || !desktop) return false;
    ComPtr<IServiceProvider> provider;
    if (FAILED(desktop.As(&provider))) return false;
    ComPtr<IShellBrowser> browser;
    if (FAILED(provider->QueryService(SID_STopLevelBrowser,IID_PPV_ARGS(&browser)))) return false;
    ComPtr<IShellView> view;
    if (FAILED(browser->QueryActiveShellView(&view)) || !view) return false;
    ComPtr<IDispatch> background;
    if (FAILED(view->GetItemObject(SVGIO_BACKGROUND,IID_PPV_ARGS(&background)))) return false;
    ComPtr<IShellFolderViewDual> folder;
    if (FAILED(background.As(&folder))) return false;
    ComPtr<IDispatch> application;
    if (FAILED(folder->get_Application(&application)) || !application) return false;
    ComPtr<IShellDispatch2> shell;
    if (FAILED(application.As(&shell))) return false;
    BSTR file=SysAllocString(url.c_str());
    if (!file) return false;
    VARIANT empty{},show{}; VariantInit(&empty); VariantInit(&show);
    show.vt=VT_I4; show.lVal=SW_SHOWNORMAL;
    const HRESULT hr=shell->ShellExecute(file,empty,empty,empty,show);
    SysFreeString(file);
    return SUCCEEDED(hr);
}



bool IsWebView2RuntimeInstalled(std::wstring* versionOut=nullptr) {
    LPWSTR version=nullptr;
    const HRESULT hr=GetAvailableCoreWebView2BrowserVersionString(nullptr,&version);
    const bool installed=SUCCEEDED(hr) && version && *version;
    if (versionOut) *versionOut=installed?version:L"";
    CoTaskMemFree(version);
    return installed;
}

std::wstring RuntimeErrorWithCode(UINT id, DWORD code) {
    return Text(id)+std::to_wstring(code)+L")";
}

bool CreateWebView2TempPath(std::wstring& directory, std::wstring& installer,
                            std::wstring& error) {
    if (!GlassInstallUtil::CreateSecureTempDirectory(L"GlassWebView2",directory)) {
        error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_TEMP_FOLDER,GetLastError());
        return false;
    }
    installer=directory+L"\\InstallerWebView2.exe";
    return true;
}

void RemoveWebView2TempFiles(const std::wstring& directory,
                             const std::wstring& installer) noexcept {
    if (!installer.empty()) DeleteFileW(installer.c_str());
    if (!directory.empty()) RemoveDirectoryW(directory.c_str());
}

// Best-effort recursive delete with bounded stack depth, for resetting the
// wizard's own throwaway WebView2 profile before a retry. Reparse points are
// never followed (removed by name, like GlassEmptyDirectories); every failure
// is ignored — the caller then simply reuses the existing directory.
void RemoveProfileDirectoryTree(const std::wstring& path, unsigned depth = 0) noexcept {
    if (path.empty() || depth >= 64) return;
    const DWORD attr=GetFileAttributesW(path.c_str());
    if (attr==INVALID_FILE_ATTRIBUTES) return;
    if ((attr&FILE_ATTRIBUTE_DIRECTORY)==0) {
        SetFileAttributesW(path.c_str(),FILE_ATTRIBUTE_NORMAL);
        DeleteFileW(path.c_str());
        return;
    }
    std::wstring prefix=path;
    if (prefix.back()!=L'\\') prefix+=L'\\';
    WIN32_FIND_DATAW fd{};
    const HANDLE find=FindFirstFileW((prefix+L"*").c_str(),&fd);
    if (find!=INVALID_HANDLE_VALUE) {
        do {
            if (fd.cFileName[0]==L'.'&&(!fd.cFileName[1]||(fd.cFileName[1]==L'.'&&!fd.cFileName[2]))) continue;
            const std::wstring child=prefix+fd.cFileName;
            if ((fd.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY)!=0) {
                if ((fd.dwFileAttributes&FILE_ATTRIBUTE_REPARSE_POINT)!=0) RemoveDirectoryW(child.c_str());
                else RemoveProfileDirectoryTree(child,depth+1);
            } else {
                SetFileAttributesW(child.c_str(),FILE_ATTRIBUTE_NORMAL);
                DeleteFileW(child.c_str());
            }
        } while (FindNextFileW(find,&fd));
        FindClose(find);
    }
    SetFileAttributesW(path.c_str(),FILE_ATTRIBUTE_NORMAL);
    RemoveDirectoryW(path.c_str());
}

bool DownloadWebView2Bootstrapper(const std::wstring& outputPath, std::wstring& error, const std::atomic_bool& cancelled) {
    if (cancelled.load()) { error=L"Cancelled"; return false; }
    URL_COMPONENTS parts{};
    parts.dwStructSize=sizeof(parts);
    parts.dwSchemeLength=static_cast<DWORD>(-1);
    parts.dwHostNameLength=static_cast<DWORD>(-1);
    parts.dwUrlPathLength=static_cast<DWORD>(-1);
    parts.dwExtraInfoLength=static_cast<DWORD>(-1);
    if (!WinHttpCrackUrl(kWebView2BootstrapperUrl,0,0,&parts) ||
        parts.nScheme!=INTERNET_SCHEME_HTTPS) {
        error=Text(IDS_RUNTIME_ERR_URL);
        return false;
    }
    const std::wstring host(parts.lpszHostName,parts.dwHostNameLength);
    std::wstring objectName(parts.lpszUrlPath,parts.dwUrlPathLength);
    if (parts.dwExtraInfoLength) objectName.append(parts.lpszExtraInfo,parts.dwExtraInfoLength);
    HINTERNET session=WinHttpOpen(L"GlassSetup WebView2 prerequisite",
        WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,WINHTTP_NO_PROXY_NAME,WINHTTP_NO_PROXY_BYPASS,0);
    if (!session) {
        error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_HTTP_OPEN,GetLastError());
        return false;
    }
    WinHttpSetTimeouts(session,5000,5000,8000,8000);
    HINTERNET connection=WinHttpConnect(session,host.c_str(),parts.nPort,0);
    if (!connection) {
        error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_HTTP_CONNECT,GetLastError());
        WinHttpCloseHandle(session);
        return false;
    }
    HINTERNET request=WinHttpOpenRequest(connection,L"GET",objectName.c_str(),nullptr,
        WINHTTP_NO_REFERER,WINHTTP_DEFAULT_ACCEPT_TYPES,WINHTTP_FLAG_SECURE);
    if (!request) {
        error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_HTTP_REQUEST,GetLastError());
        WinHttpCloseHandle(connection);
        WinHttpCloseHandle(session);
        return false;
    }
    DWORD redirect=WINHTTP_OPTION_REDIRECT_POLICY_DISALLOW_HTTPS_TO_HTTP;
    WinHttpSetOption(request,WINHTTP_OPTION_REDIRECT_POLICY,&redirect,sizeof(redirect));
    bool ok=WinHttpSendRequest(request,WINHTTP_NO_ADDITIONAL_HEADERS,0,
        WINHTTP_NO_REQUEST_DATA,0,0,0) && WinHttpReceiveResponse(request,nullptr);
    DWORD status=0,statusSize=sizeof(status);
    if (ok) ok=WinHttpQueryHeaders(request,
        WINHTTP_QUERY_STATUS_CODE|WINHTTP_QUERY_FLAG_NUMBER,
        WINHTTP_HEADER_NAME_BY_INDEX,&status,&statusSize,WINHTTP_NO_HEADER_INDEX) &&
        status>=200 && status<300;
    DWORD expected=0,expectedSize=sizeof(expected);
    const bool hasExpected=ok && WinHttpQueryHeaders(request,
        WINHTTP_QUERY_CONTENT_LENGTH|WINHTTP_QUERY_FLAG_NUMBER,
        WINHTTP_HEADER_NAME_BY_INDEX,&expected,&expectedSize,WINHTTP_NO_HEADER_INDEX);
    constexpr ULONGLONG kMaximumBootstrapperBytes=64ULL*1024*1024;
    if (hasExpected && expected>kMaximumBootstrapperBytes) {
        error=Text(IDS_RUNTIME_ERR_TOO_LARGE);
        ok=false;
    }
    HANDLE file=INVALID_HANDLE_VALUE;
    if (ok) {
        file=CreateFileW(outputPath.c_str(),GENERIC_WRITE,0,nullptr,CREATE_NEW,
                         FILE_ATTRIBUTE_TEMPORARY,nullptr);
        if (file==INVALID_HANDLE_VALUE) {
            error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_CREATE_FILE,GetLastError());
            ok=false;
        }
    }
    ULONGLONG total=0;
    std::vector<BYTE> buffer(64*1024);
    while (ok) {
        if (cancelled.load()) { error=L"Cancelled"; ok=false; break; }
        DWORD available=0;
        if (!WinHttpQueryDataAvailable(request,&available)) {
            error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_HTTP_QUERY,GetLastError());
            ok=false;
            break;
        }
        if (!available) break;
        while (ok && available) {
            if (cancelled.load()) { error=L"Cancelled"; ok=false; break; }
            const DWORD toRead=std::min<DWORD>(available,static_cast<DWORD>(buffer.size()));
            DWORD read=0;
            if (!WinHttpReadData(request,buffer.data(),toRead,&read) || !read) {
                error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_HTTP_READ,GetLastError());
                ok=false;
                break;
            }
            total+=read;
            if (total>kMaximumBootstrapperBytes) {
                error=Text(IDS_RUNTIME_ERR_TOO_LARGE);
                ok=false;
                break;
            }
            DWORD offset=0;
            while (ok && offset<read) {
                DWORD written=0;
                if (!WriteFile(file,buffer.data()+offset,read-offset,&written,nullptr) || !written) {
                    error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_WRITE_FILE,GetLastError());
                    ok=false;
                    break;
                }
                offset+=written;
            }
            available-=std::min(available,read);
        }
    }
    if (ok && hasExpected && total!=expected) {
        error=Text(IDS_RUNTIME_ERR_INCOMPLETE);
        ok=false;
    }
    if (file!=INVALID_HANDLE_VALUE) {
        if (ok && !FlushFileBuffers(file)) {
            error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_FLUSH_FILE,GetLastError());
            ok=false;
        }
        CloseHandle(file);
    }
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connection);
    WinHttpCloseHandle(session);
    if (ok && total<100*1024) {
        error=Text(IDS_RUNTIME_ERR_TOO_SMALL);
        ok=false;
    }
    if (!ok) DeleteFileW(outputPath.c_str());
    return ok;
}

bool VerifyMicrosoftSignature(const std::wstring& path, std::wstring& error) {
    WINTRUST_FILE_INFO file{};
    file.cbStruct=sizeof(file);
    file.pcwszFilePath=path.c_str();
    WINTRUST_DATA trust{};
    trust.cbStruct=sizeof(trust);
    trust.dwUIChoice=WTD_UI_NONE;
    trust.fdwRevocationChecks=WTD_REVOKE_NONE;
    trust.dwUnionChoice=WTD_CHOICE_FILE;
    trust.pFile=&file;
    trust.dwStateAction=WTD_STATEACTION_VERIFY;
    GUID action=WINTRUST_ACTION_GENERIC_VERIFY_V2;
    const LONG status=WinVerifyTrust(nullptr,&action,&trust);
    bool microsoftPublisher=false;
    bool microsoftRoot=false;
    if (status==ERROR_SUCCESS) {
        CRYPT_PROVIDER_DATA* provider=WTHelperProvDataFromStateData(trust.hWVTStateData);
        CRYPT_PROVIDER_SGNR* signer=provider?WTHelperGetProvSignerFromChain(provider,0,FALSE,0):nullptr;
        if (signer && signer->csCertChain && signer->pasCertChain && signer->pasCertChain[0].pCert) {
            wchar_t publisher[256]{};
            const DWORD chars=CertGetNameStringW(signer->pasCertChain[0].pCert,
                CERT_NAME_SIMPLE_DISPLAY_TYPE,0,nullptr,publisher,static_cast<DWORD>(std::size(publisher)));
            microsoftPublisher=chars>1 && _wcsicmp(publisher,L"Microsoft Corporation")==0;
            CERT_CHAIN_POLICY_PARA policy{}; policy.cbSize=sizeof(policy);
            CERT_CHAIN_POLICY_STATUS chainStatus{}; chainStatus.cbSize=sizeof(chainStatus);
            microsoftRoot=signer->pChainContext && CertVerifyCertificateChainPolicy(
                CERT_CHAIN_POLICY_MICROSOFT_ROOT,signer->pChainContext,&policy,&chainStatus) && chainStatus.dwError==0;
        }
    }
    trust.dwStateAction=WTD_STATEACTION_CLOSE;
    WinVerifyTrust(nullptr,&action,&trust);
    if (status!=ERROR_SUCCESS) {
        error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_SIGNATURE,static_cast<DWORD>(status));
        return false;
    }
    if (!microsoftPublisher || !microsoftRoot) {
        error=Text(IDS_RUNTIME_ERR_PUBLISHER);
        return false;
    }
    return true;
}

// The author certificate as the certificate page shows it. Setup, the MSI
// payload and GlassShellSparse.msix are signed with the same certificate
// (Shared/GlassSign.targets, verified by Test-GlassSignatures.ps1), so Setup's
// own Authenticode signer tells before any file is installed whether Windows
// already trusts it. Read-only: nothing is written to any store here.
struct SelfSignerInfo {
    bool present=false;      // Setup carries a signature with a readable leaf certificate
    bool trusted=false;      // chain verifies, or the thumbprint is in TrustedPeople (CU or LM)
    std::wstring subject;    // "CN=Stanislav K."
    std::wstring thumbprint; // SHA-1, upper-case hex
    std::wstring validity;   // "YYYY-MM-DD – YYYY-MM-DD"
};

SelfSignerInfo QuerySelfSignerInfo() {
    SelfSignerInfo info;
    wchar_t self[MAX_PATH]{};
    if (!GetModuleFileNameW(nullptr,self,MAX_PATH)) return info;
    WINTRUST_FILE_INFO file{};
    file.cbStruct=sizeof(file);
    file.pcwszFilePath=self;
    WINTRUST_DATA trust{};
    trust.cbStruct=sizeof(trust);
    trust.dwUIChoice=WTD_UI_NONE;
    trust.fdwRevocationChecks=WTD_REVOKE_NONE;
    trust.dwUnionChoice=WTD_CHOICE_FILE;
    trust.pFile=&file;
    trust.dwStateAction=WTD_STATEACTION_VERIFY;
    trust.dwProvFlags=WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE;
    GUID action=WINTRUST_ACTION_GENERIC_VERIFY_V2;
    const LONG status=WinVerifyTrust(nullptr,&action,&trust);
    CRYPT_PROVIDER_DATA* provider=WTHelperProvDataFromStateData(trust.hWVTStateData);
    CRYPT_PROVIDER_SGNR* signer=provider?WTHelperGetProvSignerFromChain(provider,0,FALSE,0):nullptr;
    PCCERT_CONTEXT leaf=(signer && signer->csCertChain && signer->pasCertChain)?signer->pasCertChain[0].pCert:nullptr;
    if (leaf) {
        info.present=true;
        wchar_t subject[256]{};
        DWORD strType=CERT_X500_NAME_STR;
        if (CertGetNameStringW(leaf,CERT_NAME_RDN_TYPE,0,&strType,subject,static_cast<DWORD>(std::size(subject)))>1)
            info.subject=subject;
        BYTE hash[20]{};
        DWORD cbHash=sizeof(hash);
        if (CertGetCertificateContextProperty(leaf,CERT_SHA1_HASH_PROP_ID,hash,&cbHash)) {
            wchar_t hex[48]{};
            for (DWORD i=0;i<cbHash && i<20;++i) swprintf_s(hex+i*2,3,L"%02X",hash[i]);
            info.thumbprint=hex;
            CRYPT_HASH_BLOB blob{cbHash,hash};
            for (const DWORD location : {CERT_SYSTEM_STORE_CURRENT_USER,CERT_SYSTEM_STORE_LOCAL_MACHINE}) {
                if (info.trusted) break;
                HCERTSTORE store=CertOpenStore(CERT_STORE_PROV_SYSTEM_W,0,0,
                    location | CERT_STORE_OPEN_EXISTING_FLAG | CERT_STORE_READONLY_FLAG,L"TrustedPeople");
                if (!store) continue;
                PCCERT_CONTEXT found=CertFindCertificateInStore(store,X509_ASN_ENCODING | PKCS_7_ASN_ENCODING,0,
                    CERT_FIND_SHA1_HASH,&blob,nullptr);
                if (found) { info.trusted=true; CertFreeCertificateContext(found); }
                CertCloseStore(store,0);
            }
        }
        if (status==ERROR_SUCCESS) info.trusted=true;
        SYSTEMTIME from{},to{};
        if (FileTimeToSystemTime(&leaf->pCertInfo->NotBefore,&from) && FileTimeToSystemTime(&leaf->pCertInfo->NotAfter,&to)) {
            wchar_t text[48]{};
            swprintf_s(text,L"%04u-%02u-%02u \u2013 %04u-%02u-%02u",from.wYear,from.wMonth,from.wDay,to.wYear,to.wMonth,to.wDay);
            info.validity=text;
        }
    }
    trust.dwStateAction=WTD_STATEACTION_CLOSE;
    WinVerifyTrust(nullptr,&action,&trust);
    InstallLog::LineFormat(L"Certificate: setup signer present=%d trusted=%d subject=%s thumbprint=%s (WinVerifyTrust 0x%08lX)",
        info.present?1:0,info.trusted?1:0,info.subject.c_str(),info.thumbprint.c_str(),static_cast<unsigned long>(status));
    return info;
}

bool RunWebView2Bootstrapper(const std::wstring& installerPath,
                             const std::wstring& directory,
                             DWORD& exitCode, std::wstring& error, const std::atomic_bool& cancelled) {
    std::wstring command=L"\""+installerPath+L"\" /silent /install";
    STARTUPINFOW startup{};
    startup.cb=sizeof(startup);
    PROCESS_INFORMATION process{};
    if (!CreateProcessW(installerPath.c_str(),command.data(),nullptr,nullptr,FALSE,
                        CREATE_NO_WINDOW,nullptr,directory.c_str(),&startup,&process)) {
        error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_START,GetLastError());
        return false;
    }
    // Bound the wait. Cancellation is honoured while the bootstrapper is running too.
    const ULONGLONG deadline=GetTickCount64()+300000;
    DWORD wait=WAIT_TIMEOUT;
    while (GetTickCount64()<deadline && !cancelled.load()) {
        wait=WaitForSingleObject(process.hProcess,200);
        if (wait!=WAIT_TIMEOUT) break;
    }
    if (wait==WAIT_TIMEOUT) {
        TerminateProcess(process.hProcess,ERROR_CANCELLED);
        WaitForSingleObject(process.hProcess,5000);
    }
    const DWORD waitError=wait==WAIT_FAILED?GetLastError():ERROR_SUCCESS;
    const BOOL gotExit=wait==WAIT_OBJECT_0 && GetExitCodeProcess(process.hProcess,&exitCode);
    const DWORD exitError=!gotExit?GetLastError():ERROR_SUCCESS;
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    if (!gotExit) {
        error=RuntimeErrorWithCode(IDS_RUNTIME_ERR_WAIT,waitError?waitError:exitError);
        return false;
    }
    return true;
}

[[nodiscard]] bool AnyGlassProductInstalled(const InstallEngine::ComponentSelection& installed) noexcept {
    return installed.platform64 || installed.platform32 || installed.glassSettings ||
        installed.openGlass || installed.secureUxTheme || installed.openGlassResources || installed.symbols64 || installed.symbols32;
}

bool HasCommandLineSwitch(const wchar_t* name) {
    int argc=0;
    LPWSTR* argv=CommandLineToArgvW(GetCommandLineW(),&argc);
    if (!argv) return false;
    bool found=false;
    for (int i=1;i<argc;++i) {
        if (_wcsicmp(argv[i],name)==0) { found=true; break; }
    }
    LocalFree(argv);
    return found;
}

std::wstring JsStringLiteral(const std::wstring& value) {
    std::wstring out = L"\"";
    for (wchar_t ch : value) {
        switch (ch) {
        case L'\\': out += L"\\\\"; break;
        case L'\"': out += L"\\\""; break;
        case L'\b': out += L"\\b"; break;
        case L'\f': out += L"\\f"; break;
        case L'\n': out += L"\\n"; break;
        case L'\r': out += L"\\r"; break;
        case L'\t': out += L"\\t"; break;
        default:
            if (ch < 0x20 || ch == 0x2028 || ch == 0x2029 || ch == L'<') {
                wchar_t escaped[8]{};
                swprintf_s(escaped, L"\\u%04X", static_cast<unsigned>(ch));
                out += escaped;
            } else out += ch;
        }
    }
    out += L'\"';
    return out;
}

void AddRoundedRectPath(Gdiplus::GraphicsPath& path, const Gdiplus::RectF& r,
                        Gdiplus::REAL radius) {
    const Gdiplus::REAL d = radius * 2.0f;
    path.AddArc(r.X, r.Y, d, d, 180.0f, 90.0f);
    path.AddArc(r.X + r.Width - d, r.Y, d, d, 270.0f, 90.0f);
    path.AddArc(r.X + r.Width - d, r.Y + r.Height - d, d, d, 0.0f, 90.0f);
    path.AddArc(r.X, r.Y + r.Height - d, d, d, 90.0f, 90.0f);
    path.CloseFigure();
}

// Disambiguate GDI+ overloads that accept either INT or REAL coordinates.
template <typename T>
constexpr INT GdiInt(T value) noexcept { return static_cast<INT>(value); }
template <typename T>
constexpr Gdiplus::REAL GdiReal(T value) noexcept { return static_cast<Gdiplus::REAL>(value); }

std::wstring FormatVersionPairText(UINT resourceId, const std::wstring& first,
                                   const std::wstring& second) {
    const std::wstring pattern=Text(resourceId);
    std::wstring out;
    out.reserve(pattern.size()+first.size()+second.size());
    for (size_t i=0;i<pattern.size();++i) {
        if (pattern[i]==L'{' && i+2<pattern.size() && pattern[i+2]==L'}' &&
            (pattern[i+1]==L'0' || pattern[i+1]==L'1')) {
            out+=pattern[i+1]==L'0'?first:second;
            i+=2;
        } else out+=pattern[i];
    }
    return out;
}

std::wstring FormatUpdateBody(const std::wstring& self, const std::wstring& latest) {
    return FormatVersionPairText(IDS_UPDATE_BODY,self,latest);
}

struct InstallRootCandidate {
    std::wstring path;
};

struct InstalledGlassVersionInfo {
    bool rootsResolved = false;
    bool detected = false;
    bool valid = false;
    bool hasUnreadableInstallation = false;
    std::wstring version;
    std::wstring modulePath;
    std::wstring x64Root, x86Root, openGlassRoot;
    ParsedVersion parsed{};
};

bool ReadRegistryString(HKEY key, const wchar_t* valueName, std::wstring& value,
                        DWORD* typeOut = nullptr) {
    value.clear();
    DWORD type = 0, bytes = 0;
    if (RegQueryValueExW(key,valueName,nullptr,&type,nullptr,&bytes) != ERROR_SUCCESS ||
        (type != REG_SZ && type != REG_EXPAND_SZ) || bytes < sizeof(wchar_t) || bytes > 64*1024)
        return false;
    std::vector<wchar_t> buffer(bytes/sizeof(wchar_t)+1,L'\0');
    if (RegQueryValueExW(key,valueName,nullptr,&type,
            reinterpret_cast<LPBYTE>(buffer.data()),&bytes) != ERROR_SUCCESS)
        return false;
    buffer.back() = L'\0';
    value.assign(buffer.data());
    if (typeOut) *typeOut=type;
    return !value.empty();
}

void AddInstallRoot(std::vector<InstallRootCandidate>& roots, std::wstring path) {
    while (!path.empty() && (path.back()==L'\\' || path.back()==L'/')) path.pop_back();
    if (path.empty()) return;
    for (const auto& root : roots)
        if (_wcsicmp(root.path.c_str(),path.c_str())==0) return;
    roots.push_back({std::move(path)});
}

bool InstalledGlassRoots(std::vector<InstallRootCandidate>& roots,
    std::wstring& x64, std::wstring& x86, std::wstring& openGlass) {
    GlassInstallUtil::InstallRoots resolved;
    if (!GlassInstallUtil::ResolveInstallRoots(resolved)) {
        InstallLog::LineFormat(L"Preflight: installation roots unavailable (error %lu)",GetLastError());
        return false;
    }
    x64=resolved.x64; x86=resolved.x86; openGlass=resolved.openGlass;
    InstallLog::LineFormat(L"Preflight: x64=%s (%s) x86=%s (%s) OpenGlass=%s (%s)",
        x64.c_str(),resolved.sourceX64.c_str(),x86.c_str(),resolved.sourceX86.c_str(),
        openGlass.c_str(),resolved.sourceOpenGlass.c_str());
    // The resolved product paths are authoritative; do not add task paths,
    // sibling directories or a second, guessed installation destination.
    AddInstallRoot(roots,x64);
    AddInstallRoot(roots,x86);
    return true;
}

bool GlassInstallRegistrationExists() {
    return GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductPlatformX64) ||
        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductPlatformX86) ||
        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kLegacyPlatformX64) ||
        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kLegacyPlatformX86);
}

bool InspectInstalledMarker(const std::wstring& path, bool& exists) {
    exists=false;
    const DWORD attributes=GetFileAttributesW(path.c_str());
    if (attributes==INVALID_FILE_ATTRIBUTES) {
        const DWORD error=GetLastError();
        if (error==ERROR_FILE_NOT_FOUND || error==ERROR_PATH_NOT_FOUND) return true;
        InstallLog::LineFormat(L"Preflight: cannot inspect %s (error %lu)",path.c_str(),error);
        return false;
    }
    if ((attributes&FILE_ATTRIBUTE_DIRECTORY) || !GlassInstallUtil::IsSafeInstallPath(path)) {
        InstallLog::LineFormat(L"Preflight: unsafe or non-file marker %s",path.c_str());
        return false;
    }
    exists=true;
    return true;
}

InstalledGlassVersionInfo FindInstalledGlassVersion() {
    InstalledGlassVersionInfo result;
    std::vector<InstallRootCandidate> roots;
    result.rootsResolved=InstalledGlassRoots(roots,result.x64Root,result.x86Root,result.openGlassRoot);
    if (!result.rootsResolved) return result;
    const bool registered=GlassInstallRegistrationExists();
    InstallLog::LineFormat(L"Preflight: platform MSI registered=%d",registered?1:0);
    for (const auto& root : roots) {
        const std::wstring corePath=root.path+L"\\GlassCore.dll";
        bool coreExists=false, compatExists=false, shellExists=false;
        const bool coreChecked=InspectInstalledMarker(corePath,coreExists);
        const bool compatChecked=InspectInstalledMarker(root.path+L"\\GlassCompat.dll",compatExists);
        const bool shellChecked=InspectInstalledMarker(root.path+L"\\"+GlassShared::GlassShellMenu::kShellHostRelativePath,shellExists);
        InstallLog::LineFormat(L"Preflight: root=%s core=%d compat=%d shell=%d checked=%d",
            root.path.c_str(),coreExists?1:0,compatExists?1:0,shellExists?1:0,
            coreChecked && compatChecked && shellChecked ? 1 : 0);
        if (!coreChecked || !compatChecked || !shellChecked) {
            result.detected=true;
            result.hasUnreadableInstallation=true;
            continue;
        }
        if (!coreExists && !compatExists && !shellExists) continue;
        result.detected=true;
        if (!coreExists) {
            result.hasUnreadableInstallation=true;
            continue;
        }
        if (result.modulePath.empty()) result.modulePath=corePath;
        ULONGLONG key=0;
        const std::wstring version=ReadProductVersionString(corePath,key);
        ParsedVersion parsed{};
        if (version.empty() || !TryParseVersion(version,parsed)) {
            InstallLog::LineFormat(L"Preflight: ProductVersion unavailable or invalid: %s",corePath.c_str());
            result.hasUnreadableInstallation=true;
            continue;
        }
        InstallLog::LineFormat(L"Preflight: installed ProductVersion %s from %s",version.c_str(),corePath.c_str());
        if (result.version.empty() || CompareVersions(parsed,result.parsed)>0) {
            result.version=version;
            result.modulePath=corePath;
            result.parsed=parsed;
        }
    }
    if (registered && !result.detected) {
        // A registered MSI with no readable files at the resolved roots has an
        // unknown version; it is not proof of a broken installation.
        result.detected=true;
        result.hasUnreadableInstallation=true;
    }
    result.valid=result.detected && !result.hasUnreadableInstallation && !result.version.empty();
    return result;
}

bool RegistryKeyExists(HKEY hive, const wchar_t* keyPath, REGSAM view) {
    HKEY key=nullptr;
    const LSTATUS status=RegOpenKeyExW(hive,keyPath,0,KEY_READ|view,&key);
    if (key) RegCloseKey(key);
    return status==ERROR_SUCCESS;
}

bool RegistryDefaultIsExplorerBlurMica(HKEY hive, const wchar_t* keyPath, REGSAM view) {
    HKEY key=nullptr;
    if (RegOpenKeyExW(hive,keyPath,0,KEY_READ|view,&key)!=ERROR_SUCCESS) return false;
    std::wstring value;
    const bool read=ReadRegistryString(key,nullptr,value);
    RegCloseKey(key);
    return read && _wcsicmp(PathFindFileNameW(value.c_str()),L"ExplorerBlurMica.dll")==0;
}

bool HasExplorerBlurMicaRegistration() {
    static constexpr wchar_t extensionKey[] =
        L"Software\\Classes\\Drive\\shellex\\FolderExtensions\\{887D3A6A-502E-4AF5-9CE6-D515E12AFE89}";
    static constexpr wchar_t serverKey[] =
        L"Software\\Classes\\CLSID\\{887D3A6A-502E-4AF5-9CE6-D515E12AFE89}\\InprocServer32";
    const HKEY hives[]={HKEY_CURRENT_USER,HKEY_LOCAL_MACHINE};
    const REGSAM views[]={KEY_WOW64_64KEY,KEY_WOW64_32KEY};
    for (HKEY hive : hives) for (REGSAM view : views) {
        if (RegistryKeyExists(hive,extensionKey,view) ||
            RegistryDefaultIsExplorerBlurMica(hive,serverKey,view)) return true;
    }
    return false;
}

bool HasTranslucentFlyoutsAutorunTask() {
    static constexpr const wchar_t* tasks[]={
        L"TranslucentFlyouts.Win32 Autorun Task",
        L"TranslucentFlyouts.Win32 Autorun Task (x86)"
    };
    static constexpr wchar_t taskTree[]=
        L"Software\\Microsoft\\Windows NT\\CurrentVersion\\Schedule\\TaskCache\\Tree\\";
    for (const wchar_t* task : tasks) {
        const std::wstring key=std::wstring(taskTree)+task;
        if (RegistryKeyExists(HKEY_LOCAL_MACHINE,key.c_str(),KEY_WOW64_64KEY) ||
            RegistryKeyExists(HKEY_LOCAL_MACHINE,key.c_str(),KEY_WOW64_32KEY)) return true;
    }
    return false;
}

bool StartsWithInsensitive(const std::wstring& value, const wchar_t* prefix) {
    const size_t length=wcslen(prefix);
    return value.size()>=length && _wcsnicmp(value.c_str(),prefix,length)==0;
}

bool RegistryHasTranslucentTBPackageKeys(HKEY hive, const wchar_t* basePath, REGSAM view) {
    HKEY base=nullptr;
    if (RegOpenKeyExW(hive,basePath,0,KEY_READ|view,&base)!=ERROR_SUCCESS) return false;
    bool found=false;
    for (DWORD index=0; !found; ++index) {
        wchar_t name[512]{};
        DWORD count=static_cast<DWORD>(std::size(name));
        const LSTATUS status=RegEnumKeyExW(base,index,name,&count,nullptr,nullptr,nullptr,nullptr);
        if (status==ERROR_NO_MORE_ITEMS) break;
        if (status==ERROR_MORE_DATA) continue;
        if (status!=ERROR_SUCCESS) break;
        if (StartsWithInsensitive(std::wstring(name,count),L"TranslucentTB_")) found=true;
    }
    RegCloseKey(base);
    return found;
}

bool ContainsInsensitive(const std::wstring& value, const wchar_t* needle) {
    const size_t length=wcslen(needle);
    if (length==0 || value.size()<length) return false;
    for (size_t i=0;i+length<=value.size();++i)
        if (_wcsnicmp(value.c_str()+i,needle,length)==0) return true;
    return false;
}

bool RegistryHasTranslucentTBUninstallEntry(HKEY hive, const wchar_t* basePath, REGSAM view) {
    HKEY base=nullptr;
    if (RegOpenKeyExW(hive,basePath,0,KEY_READ|view,&base)!=ERROR_SUCCESS) return false;
    bool found=false;
    for (DWORD index=0; !found; ++index) {
        wchar_t name[512]{};
        DWORD count=static_cast<DWORD>(std::size(name));
        const LSTATUS status=RegEnumKeyExW(base,index,name,&count,nullptr,nullptr,nullptr,nullptr);
        if (status==ERROR_NO_MORE_ITEMS) break;
        if (status==ERROR_MORE_DATA) continue;
        if (status!=ERROR_SUCCESS) break;
        HKEY app=nullptr;
        if (RegOpenKeyExW(base,name,0,KEY_READ,&app)!=ERROR_SUCCESS) continue;
        std::wstring displayName;
        const bool read=ReadRegistryString(app,L"DisplayName",displayName);
        RegCloseKey(app);
        if (read && ContainsInsensitive(displayName,L"TranslucentTB")) found=true;
    }
    RegCloseKey(base);
    return found;
}

bool IsTranslucentTBProcessRunning() {
    HANDLE snapshot=CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS,0);
    if (snapshot==INVALID_HANDLE_VALUE) return false;
    PROCESSENTRY32W entry{}; entry.dwSize=sizeof(entry);
    bool found=false;
    if (Process32FirstW(snapshot,&entry)) do {
        if (_wcsicmp(entry.szExeFile,L"TranslucentTB.exe")==0) { found=true; break; }
    } while (Process32NextW(snapshot,&entry));
    CloseHandle(snapshot);
    return found;
}

bool StartupShortcutTargetsTranslucentTB(const std::wstring& shortcut) {
    ComPtr<IShellLinkW> link;
    if (FAILED(CoCreateInstance(CLSID_ShellLink,nullptr,CLSCTX_INPROC_SERVER,
                                IID_PPV_ARGS(&link)))) return false;
    ComPtr<IPersistFile> persist;
    if (FAILED(link.As(&persist)) || FAILED(persist->Load(shortcut.c_str(),STGM_READ))) return false;
    wchar_t target[MAX_PATH]{};
    WIN32_FIND_DATAW data{};
    if (FAILED(link->GetPath(target,MAX_PATH,&data,SLGP_RAWPATH))) return false;
    return _wcsicmp(PathFindFileNameW(target),L"TranslucentTB.exe")==0;
}

bool StartupFolderContainsTranslucentTB(REFKNOWNFOLDERID folderId) {
    PWSTR folder=nullptr;
    if (FAILED(SHGetKnownFolderPath(folderId,KF_FLAG_DEFAULT,nullptr,&folder)) || !folder) return false;
    const std::wstring directory(folder);
    const std::wstring pattern=directory+L"\\*.lnk";
    CoTaskMemFree(folder);
    WIN32_FIND_DATAW data{};
    HANDLE find=FindFirstFileW(pattern.c_str(),&data);
    if (find==INVALID_HANDLE_VALUE) return false;
    bool found=false;
    do {
        if (data.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY) continue;
        const std::wstring shortcut=directory+L"\\"+data.cFileName;
        if (StartupShortcutTargetsTranslucentTB(shortcut)) { found=true; break; }
    } while (FindNextFileW(find,&data));
    FindClose(find);
    return found;
}

bool HasTranslucentTBInstallation() {
    static constexpr const wchar_t* packageRoots[]={
        L"Software\\Classes\\Local Settings\\Software\\Microsoft\\Windows\\CurrentVersion\\AppModel\\Repository\\Families",
        L"Software\\Microsoft\\Windows\\CurrentVersion\\Appx\\AppxAllUserStore\\Applications"
    };
    static constexpr const wchar_t* uninstallRoots[]={
        L"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall"
    };
    const HKEY hives[]={HKEY_CURRENT_USER,HKEY_LOCAL_MACHINE};
    const REGSAM views[]={KEY_WOW64_64KEY,KEY_WOW64_32KEY};
    for (HKEY hive:hives) for (REGSAM view:views) {
        for (const wchar_t* root:packageRoots)
            if (RegistryHasTranslucentTBPackageKeys(hive,root,view)) return true;
        for (const wchar_t* root:uninstallRoots)
            if (RegistryHasTranslucentTBUninstallEntry(hive,root,view)) return true;
    }
    return IsTranslucentTBProcessRunning() ||
           StartupFolderContainsTranslucentTB(FOLDERID_Startup) ||
           StartupFolderContainsTranslucentTB(FOLDERID_CommonStartup);
}

std::vector<std::wstring> DetectConflictingApps() {
    std::vector<std::wstring> conflicts;
    if (HasExplorerBlurMicaRegistration()) {
        conflicts.emplace_back(L"explorerblurmica");
        InstallLog::Line(L"Conflict detected: ExplorerBlurMica shell-extension registration");
    }
    if (HasTranslucentFlyoutsAutorunTask()) {
        conflicts.emplace_back(L"translucentflyouts");
        InstallLog::Line(L"Conflict detected: TranslucentFlyouts scheduled logon task");
    }
    if (HasTranslucentTBInstallation()) {
        conflicts.emplace_back(L"translucenttb");
        InstallLog::Line(L"Conflict detected: TranslucentTB package, uninstall entry, process or startup shortcut");
    }
    return conflicts;
}

std::wstring PlatformVersionFromInstalledModules() {
    const InstalledGlassVersionInfo installed=FindInstalledGlassVersion();
    if (installed.detected) return installed.valid ? installed.version : std::wstring();
    wchar_t exe[MAX_PATH]{};
    if (!GetModuleFileNameW(nullptr, exe, MAX_PATH)) return L"";
    PathRemoveFileSpecW(exe);
    const wchar_t* relative[] = {
        L"GlassCore.dll",
        L"..\\..\\x64\\Debug\\GlassCore.dll",
        L"..\\..\\x64\\Release\\GlassCore.dll",
        L"..\\..\\x86\\Debug\\GlassCore.dll",
        L"..\\..\\x86\\Release\\GlassCore.dll",
    };
    std::wstring best;
    ULONGLONG bestKey = 0;
    for (const wchar_t* item : relative) {
        wchar_t combined[MAX_PATH]{};
        if (!PathCombineW(combined, exe, item)) continue;
        wchar_t full[MAX_PATH]{};
        if (!PathCanonicalizeW(full, combined)) continue;
        ULONGLONG key = 0;
        const std::wstring text = ReadProductVersionString(full, key);
        if (text.empty()) continue;
        if (best.empty() || key > bestKey) {
            best = text;
            bestKey = key;
        }
    }
    return best;
}

// A reusable top-down DIB: no allocate/delete churn on every animation frame.
struct Surface {
    HDC dc = nullptr;
    HBITMAP bitmap = nullptr;
    HGDIOBJ previous = nullptr;
    int width = 0, height = 0;
    Surface() = default;
    Surface(const Surface&) = delete;
    Surface& operator=(const Surface&) = delete;
    ~Surface() { Reset(); }
    void Reset() {
        if (dc && previous) SelectObject(dc,previous);
        if (bitmap) DeleteObject(bitmap);
        if (dc) DeleteDC(dc);
        dc=nullptr; bitmap=nullptr; previous=nullptr; width=height=0;
    }
    bool Ensure(HDC reference, int w, int h) {
        if (dc && width==w && height==h) return true;
        Reset();
        if (w<=0 || h<=0) return false;
        dc=CreateCompatibleDC(reference);
        if (!dc) return false;
        BITMAPINFO info{};
        info.bmiHeader.biSize=sizeof(BITMAPINFOHEADER);
        info.bmiHeader.biWidth=w; info.bmiHeader.biHeight=-h;
        info.bmiHeader.biPlanes=1; info.bmiHeader.biBitCount=32;
        info.bmiHeader.biCompression=BI_RGB;
        void* pixels=nullptr;
        bitmap=CreateDIBSection(reference,&info,DIB_RGB_COLORS,&pixels,nullptr,0);
        if (!bitmap) { Reset(); return false; }
        previous=SelectObject(dc,bitmap);
        width=w; height=h;
        return true;
    }
};

namespace {
// 403 is the existing HTTP refusal. Transport failures are "GitHub request failed (12007)"
// and the other WinHTTP request codes — the upstream version was not checked.
bool VendorMetadataUnavailable(const std::wstring& error) noexcept {
    return error.find(L"403")!=std::wstring::npos
        ||error.find(L"GitHub request failed")!=std::wstring::npos
        ||error.find(L"GitHub HTTP error")!=std::wstring::npos;
}
// OpenGlass is an upstream EXE that is always staged again. Catalog MSIs and SecureUxTheme are not.
bool CatalogMsiSlot(std::size_t slot) noexcept { return slot!=4&&slot<9; }
}

class Installer {
public:
    HWND window = nullptr;
    bool retireControllerOnExit=false;
    bool Create(int show) {
        footerSetupVersion_=SelfFileVersion();
        InstallLog::LineFormat(L"Running Setup FileVersion: %s",footerSetupVersion_.empty()?L"unavailable":footerSetupVersion_.c_str());
        WNDCLASSEXW wc{sizeof(wc)};
        wc.style = 0; // Fixed-size window: do not invalidate the entire client on sizing.
        wc.lpfnWndProc = WindowProc;
        wc.hInstance = gInstance;
        wc.hIcon = LoadIconW(gInstance, MAKEINTRESOURCEW(IDI_APP));
        wc.hIconSm = wc.hIcon;
        wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        if (!gWindowClassBrush) gWindowClassBrush=CreateSolidBrush(kDark);
        if (!gWindowClassBrush) return false;
        wc.hbrBackground = gWindowClassBrush;
        wc.lpszClassName = L"GlassSetupWindow";
        if (!RegisterClassExW(&wc)) {
            if (GetLastError()!=ERROR_CLASS_ALREADY_EXISTS) {
                DeleteObject(gWindowClassBrush);
                gWindowClassBrush=nullptr;
                return false;
            }
        }
        gWindowClassRegistered=true;
        dpi_ = GetDpiForSystem();
        constexpr DWORD style = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU |
                                 WS_MINIMIZEBOX | WS_CLIPCHILDREN;
        RECT bounds{0,0,Scale(kWidth),Scale(kHeight)};
        AdjustWindowRectExForDpi(&bounds, style, FALSE, 0, dpi_);
        const int width = bounds.right - bounds.left, height = bounds.bottom - bounds.top;
        POINT cursor{}; GetCursorPos(&cursor);
        MONITORINFO mi{sizeof(mi)};
        GetMonitorInfoW(MonitorFromPoint(cursor, MONITOR_DEFAULTTOPRIMARY), &mi);
        int x = static_cast<int>(mi.rcWork.left + std::max<LONG>(0, (mi.rcWork.right - mi.rcWork.left - width) / 2));
        int y = static_cast<int>(mi.rcWork.top + std::max<LONG>(0, (mi.rcWork.bottom - mi.rcWork.top - height) / 2));
        RECT parentBounds{};
        bool inheritPosition=GetControllerParentWindowRect(parentBounds);
        if(inheritPosition){x=parentBounds.left;y=parentBounds.top;}
        auto title = Text(IDS_TITLE);
        window = CreateWindowExW(WS_EX_CONTROLPARENT, wc.lpszClassName, title.c_str(), style,
                                 x, y, width, height, nullptr, nullptr, gInstance, this);
        if (!window) return false;
        // Initial monitor DPI may differ from GetDpiForSystem(). Normalize the
        // client size before showing the window, so secondary-monitor launches
        // use exactly the same logical layout as later WM_DPICHANGED events.
        dpi_ = GetDpiForWindow(window);
        RECT actual{0,0,Scale(kWidth),Scale(kHeight)};
        AdjustWindowRectExForDpi(&actual,style,FALSE,WS_EX_CONTROLPARENT,dpi_);
        GetMonitorInfoW(MonitorFromWindow(window,MONITOR_DEFAULTTONEAREST),&mi);
        const int finalWidth = actual.right-actual.left, finalHeight = actual.bottom-actual.top;
        int finalX = static_cast<int>(mi.rcWork.left +
            std::max<LONG>(0,(mi.rcWork.right-mi.rcWork.left-finalWidth)/2));
        int finalY = static_cast<int>(mi.rcWork.top +
            std::max<LONG>(0,(mi.rcWork.bottom-mi.rcWork.top-finalHeight)/2));
        // Re-sample just before showing: DPI normalization must not re-center
        // the replacement window, including on a negative-coordinate monitor.
        if(GetControllerParentWindowRect(parentBounds))inheritPosition=true;
        if(inheritPosition){finalX=parentBounds.left;finalY=parentBounds.top;}
        SetWindowPos(window,nullptr,finalX,finalY,finalWidth,finalHeight,SWP_NOZORDER | SWP_NOACTIVATE);
        // A controller child stays behind its parent until its own WebView is
        // ready (or a real fallback is needed); the parent keeps its last page.
        controllerWindowDeferred_=IsControllerChild();
        if (!controllerWindowDeferred_) ShowWindow(window, show);
        // Paint an already visible first window before starting expensive work.
        if (!controllerWindowDeferred_) UpdateWindow(window);
        if (!PostMessageW(window,kBeginStartup,0,0)) {
            DestroyWindow(window);
            return false;
        }
        return true;
    }
    void JoinStartup() {
        {
            std::lock_guard<std::mutex> lock(startupMutex_);
            startupStop_.store(true,std::memory_order_release);
        }
        inspectStop_.store(true,std::memory_order_release);
        // Never wait for a slow MSI/registry query in WM_DESTROY: the window is
        // already gone when this is called from the main loop's shutdown path.
        if (startupThread_.joinable()) startupThread_.join();
        if (inspectThread_.joinable()) inspectThread_.join();
        if(vendorMetadataThread_.joinable())vendorMetadataThread_.join();
        if(catalogRetryThread_.joinable())catalogRetryThread_.join();
        downloads_.Join();
        web_.Close();
        banner_.reset();
        bannerStream_.Reset();
    }
    // Бит 1 — кнопка мыши, бит 2 — перетаскивание окна. Таймер тура стоит, пока захват не отпущен.
    void SetDebugDemoHold(unsigned bit, bool active) noexcept {
#ifdef _DEBUG
        if(!debugDemoActive_){debugDemoHold_=0;return;}
        const unsigned previous=debugDemoHold_;
        if(active)debugDemoHold_|=bit; else debugDemoHold_&=~bit;
        if(!previous && debugDemoHold_)KillTimer(window,kDebugDemoTimer);
        else if(previous && !debugDemoHold_)
            SetTimer(window,kDebugDemoTimer,debugNativeDemo_?4000:kDebugDemoPageMs,nullptr);
#else
        (void)bit;(void)active;
#endif
    }
    // Observe queued pointer messages before child controls/IsDialogMessage
    // consume them. Commands and keyboard activation are NOT pointer clicks.
    void ObserveComponentNoticeClick(const MSG& message) noexcept {
        if(message.hwnd!=window&&!IsChild(window,message.hwnd))return;
        const UINT msg=message.message;
        if(msg==WM_MOUSEWHEEL||msg==WM_MOUSEHWHEEL||msg==WM_VSCROLL||msg==WM_HSCROLL) {
            if(!nativeComponentNotice_.empty())nativeComponentNoticeActivity_=true;
            if(webReady_&&message.hwnd!=webHost_&&!IsChild(webHost_,message.hwnd))
                (void)web_.PostJson(L"{\"type\":\"component-notice-scroll\"}");
            return;
        }
        const bool down=msg==WM_LBUTTONDOWN||msg==WM_RBUTTONDOWN||msg==WM_MBUTTONDOWN||msg==WM_XBUTTONDOWN||
            msg==WM_NCLBUTTONDOWN||msg==WM_NCRBUTTONDOWN||msg==WM_NCMBUTTONDOWN||msg==WM_NCXBUTTONDOWN;
        const bool up=msg==WM_LBUTTONUP||msg==WM_RBUTTONUP||msg==WM_MBUTTONUP||msg==WM_XBUTTONUP||
            msg==WM_NCLBUTTONUP||msg==WM_NCRBUTTONUP||msg==WM_NCMBUTTONUP||msg==WM_NCXBUTTONUP;
        const bool webPointer=webHost_ && (message.hwnd==webHost_ || IsChild(webHost_,message.hwnd));
        if(!webPointer && (down||up)) SetDebugDemoHold(1,down);
        if(down){nativeNoticePress_=message.pt;nativeNoticeButton_=msg;return;}
        if(nativeNoticeButton_&&(up||msg==WM_MOUSEMOVE||msg==WM_NCMOUSEMOVE)) {
            const LONG dx=message.pt.x-nativeNoticePress_.x,dy=message.pt.y-nativeNoticePress_.y;
            const int cx=GetSystemMetrics(SM_CXDRAG),cy=GetSystemMetrics(SM_CYDRAG);
            if(dx>cx||dx<-cx||dy>cy||dy<-cy){nativeNoticeButton_=0;return;}
            if(up){
                if(msg==nativeNoticeButton_+1) {
                    if(!nativeComponentNotice_.empty())nativeComponentNoticeActivity_=true;
                    // Footer/title-bar clicks lie outside the WebView document.
                    if(webReady_&&message.hwnd!=webHost_&&!IsChild(webHost_,message.hwnd))
                        (void)web_.PostJson(L"{\"type\":\"component-notice-click\"}");
                }
                nativeNoticeButton_=0;
            }
        }
    }
private:
    POINT nativeNoticePress_{};
    UINT nativeNoticeButton_=0;
    Page page_ = Page::Welcome;
    UINT dpi_ = 96;
    HWND back_ = nullptr, next_ = nullptr, cancel_ = nullptr;
    HWND cleanupOg_ = nullptr;
    static constexpr int kCleanupOgId=4921;
    HWND eula_ = nullptr, accept_ = nullptr, progress_ = nullptr, webHost_ = nullptr;
    HWND component64_ = nullptr, component32_ = nullptr, componentSettings_ = nullptr, componentSettings32_ = nullptr, componentOpenGlass_ = nullptr, componentSecureUxTheme_ = nullptr, componentResources_ = nullptr, componentSymbols64_ = nullptr, componentSymbols32_ = nullptr;
    bool resourcesPrerequisiteReady_ = false;
    HWND certInstall_ = nullptr, certSkip_ = nullptr; // GDI fallback of the certificate page
    HFONT font_ = nullptr, heading_ = nullptr, small_ = nullptr, title_ = nullptr, footerFont_ = nullptr;
    HBRUSH darkBrush_ = nullptr, licenseBrush_ = nullptr, buttonBrush_ = nullptr;
    HBRUSH progressFill_ = nullptr, progressTrack_ = nullptr;
    ComPtr<IStream> bannerStream_;
    std::unique_ptr<Gdiplus::Bitmap> banner_;
    bool bannerLoaded_ = false;
    WizardUi::WebHost web_;
    WizardUi::ErrorDetails errorDetails_;
    bool accepted_ = false, closing_ = false, webReady_ = false, webBridgeReady_ = false, webDocumentReady_ = false;
    bool webStartupExpected_ = false, bootstrapRuntimeIfWebFails_ = false;
    bool reuseLanguageWeb_ = false, controllerWindowDeferred_ = false, nativeStartupFallback_ = false;
    bool webInitPosted_ = false;          // kInitWebView уже поставлен в очередь
    bool versionCheckAwaitingWeb_ = false; // проверка версий отложена до готовности WebView2
    bool webWaitDone_ = false;             // ожидание WebView2 уже было: повторно не ждать
    WizardUi::WebState webState_;
    InstallEngine::ComponentSelection selection_{};
    InstallEngine::ComponentSelection installedSelection_{};
    std::wstring secureUxRemovalCode_;
    GlassInstallUtil::SecureUxThemeState secureUxThemeState_=GlassInstallUtil::SecureUxThemeState::Unavailable;
    bool settingsAutoSelectedForSut_=false;
    GlassProducts::OpenGlassStartupState openGlassStartup_{};
    std::wstring openGlassStartupDir_;
    const SetupCommandLine launchCmd_{ParseSetupCommandLine()};
    bool maintenanceMode_ = false; // Authorized --modify entry, not product presence.
    bool existingInstallationDetected_ = false;
    bool MaintenanceUi() const noexcept {
        // Presence does not grant --modify authority or imply EULA acceptance.
        return maintenanceMode_ || (existingInstallationDetected_ && accepted_);
    }
    std::wstring maintenanceFocusProduct_;
    ULONGLONG lastWebPush_=0;
    Page beforeCancel_ = Page::Installing;
    // Last stage the user started; the unlock animation is shown only while the
    // engine reports that stage as still running.
    InstallEngine::HoldAction lastUnlockAction_ = InstallEngine::HoldAction::None;
    ULONGLONG launchStarted_ = 0;
    struct StartupResult {
        bool ok = false, os64 = false, runtimeInstalled = false;
        InstallEngine::ComponentSelection installed{};
        GlassInstallUtil::SecureUxThemeState secureUxThemeState=GlassInstallUtil::SecureUxThemeState::Unavailable;
        GlassProducts::OpenGlassStartupState openGlass{};
        std::wstring openGlassDir, platformVersion, eulaText;
    };
    std::thread startupThread_;
    std::mutex startupMutex_;
    std::atomic_bool startupStop_{false};
    StartupResult startupResult_;
    bool startupReady_ = false, startupPending_ = true, startupStarted_ = false;
    bool controllerStartupCancelled_ = false, controllerStartupAccepted_ = false, themeDetoursInstalled_ = false;
    bool controllerLanguagePending_ = false;
    std::wstring setupIdentity_;
    bool controlsReady_ = false;
    // The language gate is in this window, before discovery and localized controls.
    bool languageActive_ = false, languageWebPending_ = false, languageWebReady_ = false, languageConfirmPending_ = false;
    // WebView2 retry ladder of the language page: 0 = first attempt (warm profile),
    // 1 = retry after a best-effort profile reset, 2 = retry on a separate fresh profile.
    int languageWebAttempt_ = 0;
    ULONGLONG languageGateStartedMs_ = 0;
    LANGID languageChoice_ = MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);
    HWND languageHost_ = nullptr, languageLabel_ = nullptr, languageHint_ = nullptr, languageCombo_ = nullptr, languageNext_ = nullptr, languageCancel_ = nullptr;
    static constexpr int kLanguageComboId = 4922, kLanguageNextId = 4923, kLanguageCancelId = 4924;
    std::thread runtimeThread_;
    std::atomic_bool runtimeCancel_{false};
    std::mutex runtimeMutex_;
    std::wstring runtimeStatus_, runtimeError_;
    bool runtimeSuccess_ = false;
    std::wstring cancelledDetail_;
    std::wstring platformVersion_;
    std::wstring eulaText_;
    std::vector<std::wstring> conflicts_;
    GlassProductInspect::Report inspect_;
    std::thread inspectThread_,vendorMetadataThread_;
    bool ogMetadataBlocked_=false,sutMetadataBlocked_=false,ogMetadataLocal_=false,sutMetadataLocal_=false;
    std::wstring vendorMetadataRetry_;
    std::atomic_bool inspectReady_{false};
    bool inspectionApplied_=false;
    bool downloadCacheChecked_=false; // кэш загрузок прошлого запуска уже сверен
    std::atomic_bool inspectStop_{false};
    mutable std::mutex inspectMutex_;
    std::wstring footerSetupVersion_; // Actual running EXE FileVersion; not catalog/bundle.
    std::wstring preflightX64Root_,preflightX86Root_,preflightOpenGlassRoot_;
    enum class VersionCheckStage : unsigned { None, Catalog, Download };
    struct VersionCheckResult {
        bool completed = false;
        bool fetched = false;
        bool newer = false;
        std::wstring latest;
        std::wstring url;
        std::wstring self;
        GlassPackageCatalog::Catalog catalog;
        std::wstring workspace, preparedSetup;
        bool setupDownloadFailed = false; // terminal: not a classified transport failure
        bool recoverable = false;         // explicit WinHTTP transport failure only
        VersionCheckStage stage = VersionCheckStage::None;
        std::wstring diagnostic;
    };
    std::mutex versionCheckMutex_;
    std::thread versionCheckThread_;
    VersionCheckResult versionCheckResult_;
    std::atomic_bool versionCheckCancel_{false};
    GlassPackageCatalog::Catalog releaseCatalog_;
    GlassProductDownloads downloads_;
    bool downloadContinuePending_=false,setupDownloadActive_=false,serverDownloadDeferred_=false;
    bool fullCleanupReviewed_=false;
    bool cleanupPlatformEligible_=false,cleanupOgEligible_=false;
    std::atomic<std::uint64_t> setupDownloadBytes_{0},setupDownloadTotal_{0};
    std::wstring checkingStatus_;
    bool checkingClosePending_ = false;
    bool versionCheckStarted_ = false, versionCheckHandled_ = false, controllerCheckHandled_ = false;
    bool controllerTransitionPending_ = false;
    std::atomic_bool controllerTransitionReady_{false};
    ControllerTransition controllerTransitionResult_ = ControllerTransition::Failed;
    std::wstring controllerTransitionError_;
    bool errorRecoverable_ = false; // Page::Error offers Retry and Continue
    bool suppressFooterButtons_ = false;
    bool selfUpdateSkipped_ = false; // Continue already chose the current Setup this launch
    std::thread catalogRetryThread_;
    std::atomic_bool catalogRetrying_{false};
    HWND catalogRetry_ = nullptr;

    bool failurePending_ = false;
    bool transitioning_ = false;
    ULONGLONG fadeStarted_ = 0;
    Surface frame_, fadeFrame_;
    HRESULT webError_ = S_OK;
    int percent_ = 0, progressValue_ = 0, progressTarget_ = 0, displayProgress_ = 0;
    WizardProgress::VisibleProgress visibleProgress_;
    bool progressReverse_ = false;
    double marqueePhase_ = 0;
    ULONGLONG progressTickMs_ = 0;
    bool progressMarquee_ = false;
    WizardProgress::RollbackTracker rollbackProgress_;
    bool rollbackFinishing_ = false;
    ULONGLONG rollbackFinishStarted_ = 0;
    int rollbackFinishFrom_ = 0;
#ifdef _DEBUG
    ULONGLONG started_ = 0;
    bool simulateInstall_ = false;
    bool simulateRollback_ = false;
    ULONGLONG simulateRollbackStarted_ = 0;
    bool debugDemoPending_ = false, debugDemoStarted_ = false, debugDemoActive_ = false;
    bool debugNativeDemo_ = false;
    unsigned debugDemoHold_ = 0;
    size_t debugDemoStep_ = 0;
#endif
    std::wstring installStatusLine_;

    std::wstring nativeComponentNotice_;
    ULONGLONG nativeComponentNoticeSince_=0;
    bool nativeComponentNoticeActivity_=false,nativeComponentNoticeDanger_=false;
    void SetNativeComponentNotice(const std::wstring& text,bool danger) {
        nativeComponentNotice_=text;nativeComponentNoticeSince_=GetTickCount64();
        nativeComponentNoticeActivity_=false;nativeComponentNoticeDanger_=danger;
        SetTimer(window,kComponentNoticeTimer,50,nullptr);InvalidateContent();
    }
    std::wstring errorReason_;
    [[nodiscard]] bool RecoveryPage() const noexcept { return page_==Page::Error && errorRecoverable_; }
    [[nodiscard]] std::wstring CatalogCheckDetail() const {
        std::lock_guard<std::mutex> lock(inspectMutex_);
        return inspect_.catalogError;
    }
    // Post-commit notes captured when the Complete page is entered.
    std::vector<InstallEngine::FinishWarning> finishWarnings_;
    // Windows 11 certificate page: queried once when leaving Components.
    bool certQueried_ = false;
    SelfSignerInfo certSigner_;
    std::wstring holdReport_;
    InstallEngine installEngine_;
    int Scale(int n) const noexcept { return WizardUi::Scale(dpi_, n); }
    RECT Box(int x, int y, int w, int h) const noexcept { return WizardUi::Box(dpi_, x, y, w, h); }
    HWND Control(const wchar_t* cls, const std::wstring& text, DWORD style, int id, DWORD exStyle=0) {
        return CreateWindowExW(exStyle, cls, text.c_str(), WS_CHILD | style,
            0,0,0,0, window, reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)), gInstance, nullptr);
    }
    void AttachButtonSubclasses() {
        for (HWND button : {back_,next_,cancel_})
            WizardTheme::AttachButtonScope(button);
    }
    void InvalidatePushButtons() {
        for (HWND button:{back_,next_,cancel_})
            if (button && IsWindow(button)) InvalidateRect(button,nullptr,FALSE);
    }
    void Move(HWND control, int x, int y, int w, int h) noexcept {
        WizardUi::Move(window,control,Box(x,y,w,h),false);
    }
    void CreateFonts() {
        for (HFONT* f : {&font_, &heading_, &small_, &title_, &footerFont_}) {
            if (*f) DeleteObject(*f);
            *f = nullptr;
        }
        auto create = [this](double pixels, int weight) {
            return CreateFontW(-static_cast<int>(std::lround(pixels*dpi_/96.0)),0,0,0,weight,FALSE,FALSE,FALSE,DEFAULT_CHARSET,
                              OUT_DEFAULT_PRECIS,CLIP_DEFAULT_PRECIS,CLEARTYPE_QUALITY,
                              DEFAULT_PITCH,L"Segoe UI");
        };
        font_ = create(14,FW_NORMAL); small_ = create(12,FW_NORMAL);
        footerFont_ = create(8.5,FW_NORMAL);
        heading_ = create(28,FW_NORMAL); title_ = create(39,FW_LIGHT);
        for (HWND c : {back_,next_,cancel_,languageCombo_,languageNext_,languageCancel_,eula_,accept_,cleanupOg_,component64_,component32_,componentSettings_,componentSettings32_,componentOpenGlass_,componentSecureUxTheme_,componentResources_,componentSymbols64_,componentSymbols32_,catalogRetry_,certInstall_,certSkip_,errorDetails_.Get()})
            if (c) SendMessageW(c,WM_SETFONT,reinterpret_cast<WPARAM>(font_),FALSE);
    }
    void InitializeLoading() {
        dpi_=GetDpiForWindow(window);
        darkBrush_=CreateSolidBrush(kDark);
        // WM_CREATE precedes ShowWindow/first Paint; never use a stock bitmap font.
        CreateFonts();
        WizardTheme::ApplyDarkWindowChrome(window);
        // Native status is reserved for a missing or failed WebView2.
    }
    void InitializeControls() {
        licenseBrush_ = CreateSolidBrush(kLicensePanel);
        buttonBrush_ = CreateSolidBrush(kButtonBase);
        progressFill_ = CreateSolidBrush(RGB(144,127,230));
        progressTrack_ = CreateSolidBrush(RGB(42,45,67));
        back_ = Control(L"BUTTON",Text(IDS_BACK),BS_PUSHBUTTON | WS_TABSTOP,IDC_BACK);
        next_ = Control(L"BUTTON",Text(IDS_NEXT),BS_PUSHBUTTON | WS_TABSTOP,IDC_NEXT);
        cancel_ = Control(L"BUTTON",Text(IDS_CANCEL),BS_PUSHBUTTON | WS_TABSTOP,IDC_CANCEL);
        eula_ = Control(L"EDIT",L"",WS_BORDER | WS_TABSTOP | ES_MULTILINE | ES_READONLY |
                         ES_AUTOVSCROLL | ES_LEFT | WS_VSCROLL,IDC_EULA);
        accept_ = Control(L"BUTTON",Text(IDS_ACCEPT),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_ACCEPT);
        cleanupOg_ = Control(L"BUTTON",Text(IDS_COMP_OG_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,kCleanupOgId);
        component64_ = Control(L"BUTTON",Text(IDS_COMP_P64_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT64);
        component32_ = Control(L"BUTTON",Text(IDS_COMP_P32_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT32);
        componentSettings32_ = Control(L"BUTTON",Text(IDS_COMP_GS32_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT_SETTINGS32);
        componentSettings_ = Control(L"BUTTON",Text(IDS_COMP_GS64_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT_SETTINGS);
        componentSymbols64_ = Control(L"BUTTON",Text(IDS_COMP_SYMBOLS64_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT_SYMBOLS64);
        componentSymbols32_ = Control(L"BUTTON",Text(IDS_COMP_SYMBOLS32_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT_SYMBOLS32);
        componentResources_ = Control(L"BUTTON",Text(IDS_COMP_OGR_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT_OGR);
        catalogRetry_ = Control(L"BUTTON",Text(IDS_COMP_CATALOG_RETRY),BS_PUSHBUTTON | WS_TABSTOP,IDC_CATALOG_RETRY);
        componentOpenGlass_ = Control(L"BUTTON",Text(IDS_COMP_OG_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT_OG);
        componentSecureUxTheme_ = Control(L"BUTTON",Text(IDS_COMP_SUT_TITLE),BS_AUTOCHECKBOX | WS_TABSTOP,IDC_COMPONENT_SUT);
        certInstall_ = Control(L"BUTTON",Text(IDS_CERT_OPT_INSTALL_TITLE),BS_AUTORADIOBUTTON | WS_GROUP | WS_TABSTOP,IDC_CERT_INSTALL);
        certSkip_ = Control(L"BUTTON",Text(IDS_CERT_OPT_SKIP_TITLE),BS_AUTORADIOBUTTON,IDC_CERT_SKIP);
        // Owner-drawn STATIC avoids the classic PROGRESS control's sunken border,
        // which would consume most/all of a 4 px high strip.
        progress_ = Control(L"STATIC",L"",SS_OWNERDRAW,IDC_PROGRESS);
        // Reuse the language host when available; otherwise create a hidden
        // native parent for the asynchronously initialized WebView.
        webHost_ = reuseLanguageWeb_ ? languageHost_ : Control(L"STATIC",L"",WS_CLIPCHILDREN | WS_CLIPSIBLINGS,IDC_WEBHOST,WS_EX_CONTROLPARENT);
        if (reuseLanguageWeb_) languageHost_=nullptr;
        errorDetails_.Create(window,gInstance,gLanguage);
        SetWindowTheme(eula_,L"",nullptr);
        SendMessageW(window,DM_SETDEFID,IDC_NEXT,0);
        CreateFonts();
        SendMessageW(eula_,EM_SETLIMITTEXT,1024*1024,0);
        SendMessageW(eula_,EM_SETMARGINS,EC_LEFTMARGIN | EC_RIGHTMARGIN,MAKELPARAM(14,14));
#ifdef _DEBUG
        debugNativeDemo_=HasCommandLineSwitch(L"--demo-native");
        debugDemoPending_=debugNativeDemo_ || HasCommandLineSwitch(L"--demo-tour");
#endif
        Layout();
        AttachButtonSubclasses();
        controlsReady_=true;
    }
    void StartupWorker(HWND target, bool themed, bool slowStartup) noexcept {
        StartupResult result;
        GlassInstallUtil::InstallRoots startupRoots;
        DWORD rootsError=ERROR_SUCCESS;
        bool rootsChecked=false;
        const HRESULT com=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
        try {
            // UI availability must be known even for duplicate-launch/early errors.
            result.runtimeInstalled=IsWebView2RuntimeInstalled();
            // Capture running state as soon as the initial window is shown,
            // before version checks, user choices, or any host is stopped.
            if (SUCCEEDED(com) && !startupStop_.load(std::memory_order_acquire)) {
                result.os64=GlassInstallUtil::IsOs64Bit();
                rootsChecked=true;
                const bool rootsKnown=GlassInstallUtil::ResolveInstallRoots(startupRoots);
                if (!rootsKnown) rootsError=GetLastError();
                if (result.os64) {
                    const bool runningKnown=GlassInstallUtil::QueryOpenGlassRunning(result.openGlass.wasRunning);
                    if (rootsKnown) result.openGlassDir=startupRoots.openGlass;
                    const bool filesKnown=rootsKnown && GlassInstallUtil::QueryOpenGlassFiles(
                        result.openGlassDir,startupRoots.x64,result.openGlass.filesPresent);
                    result.openGlass.valid=runningKnown && filesKnown;
                }
            }
            // This is the first logger user on the successful startup path.
            // UI interactions are locked until this worker has been joined.
            InstallLog::Initialize();
            InstallLog::Line(L"Product workspace UI: single-column rows, architecture decisions and version/plan summary (revision 3)");
            InstallLog::Line(themed ? L"Theme Detours installed" : L"Theme Detours unavailable");
            if (rootsChecked) {
                InstallLog::LineFormat(L"Startup installation roots: x64=%s (%s) x86=%s (%s) error=%lu",
                    startupRoots.x64.c_str(),startupRoots.sourceX64.c_str(),
                    startupRoots.x86.c_str(),startupRoots.sourceX86.c_str(),rootsError);
                if (result.os64) InstallLog::LineFormat(L"Startup OpenGlass root: %s (%s)",
                    startupRoots.openGlass.c_str(),startupRoots.sourceOpenGlass.c_str());
            }
            if (result.os64) InstallLog::LineFormat(L"OpenGlass at wizard startup: valid=%d files=%d running=%d dir=%s",
                result.openGlass.valid ? 1 : 0, result.openGlass.filesPresent ? 1 : 0,
                result.openGlass.wasRunning ? 1 : 0, result.openGlassDir.c_str());
#ifdef _DEBUG
            if (slowStartup) {
                for (int i=0;i<80 && !startupStop_.load(std::memory_order_acquire);++i) Sleep(50);
            }
#else
            (void)slowStartup;
#endif
            if (FAILED(com)) {
                InstallLog::LineFormat(L"Startup worker COM init failed: 0x%08X",static_cast<unsigned>(com));
            } else if (!startupStop_.load(std::memory_order_acquire)) {
                result.platformVersion=SelfProductVersion();
                if (result.platformVersion.empty() && !startupStop_.load(std::memory_order_acquire))
                    result.platformVersion=PlatformVersionFromInstalledModules();
                if (!startupStop_.load(std::memory_order_acquire)) result.os64=GlassInstallUtil::IsOs64Bit();
                if (!startupStop_.load(std::memory_order_acquire))
                    result.installed.platform64=GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductPlatformX64) ||
                        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kLegacyPlatformX64);
                if (!startupStop_.load(std::memory_order_acquire))
                    result.installed.platform32=GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductPlatformX86) ||
                        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kLegacyPlatformX86);
                if (!startupStop_.load(std::memory_order_acquire))
                    result.installed.glassSettings=GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSettingsX64) ||
                        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSettingsX86);
                if (!startupStop_.load(std::memory_order_acquire))
                    result.installed.openGlass=GlassOpenGlassInstall::HasProduct();
                if (!startupStop_.load(std::memory_order_acquire))
                    result.installed.openGlassResources=result.os64&&GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductOpenGlassResourcesX64);
                if (!startupStop_.load(std::memory_order_acquire)) {
                    result.installed.symbols64=result.os64&&GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSymbolsX64);
                    result.installed.symbols32=GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSymbolsX86);
                }
                // Discovery is read-only: orphan ARP cleanup must not run before
                // user consent, including during the explicit debug page tour.
                if (!startupStop_.load(std::memory_order_acquire))
                    result.installed.secureUxTheme=Shared::SecureUxThemeInventory::IsInstalled() ||
                        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSecureUxThemeX64) ||
                        GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSecureUxThemeX86);
                if (!startupStop_.load(std::memory_order_acquire) && result.installed.glassSettings) {
                    std::wstring sutError;
                    const bool queried=rootsChecked && GlassInstallUtil::QuerySecureUxThemeState(startupRoots.x64,startupRoots.x86,
                        &result.secureUxThemeState,&sutError);
                    if (!queried) {
                        if (!result.installed.secureUxTheme)
                            result.secureUxThemeState=GlassInstallUtil::SecureUxThemeState::Unavailable;
                        else
                            result.secureUxThemeState=GlassInstallUtil::SecureUxThemeState::Conflict;
                        InstallLog::LineFormat(L"SecureUxTheme state query failed: %s",sutError.c_str());
                    }
                }
                if (!startupStop_.load(std::memory_order_acquire)) {
                    InstallLog::LineFormat(L"Startup MSI registrations: x64=%d x86=%d Settings=%d OpenGlass=%d",
                        result.installed.platform64?1:0,result.installed.platform32?1:0,
                        result.installed.glassSettings?1:0,result.installed.openGlass?1:0);
                    result.eulaText=Utf8(Resource(IDR_EULA,gLanguage));
                    result.eulaText+=L"\r\n\r\n────────────────────────────────\r\n"+
                        Text(IDS_GPL_APPENDIX)+L"\r\n\r\n"+Utf8(Resource(IDR_GPL));
                }
            }
            result.ok=SUCCEEDED(com) && !startupStop_.load(std::memory_order_acquire);
        } catch (...) {
            result.ok=false;
        }
        if (!startupStop_.load(std::memory_order_acquire) && SUCCEEDED(com)) {
            InstallLog::LineFormat(L"Local setup startup complete: pid=%lu success=%d",GetCurrentProcessId(),result.ok?1:0);
            if (result.ok) result.ok=FinalizeControllerStartup(true);
            else if (!IsControllerChild()) (void)FinalizeControllerStartup(false);
        }
        if (SUCCEEDED(com)) CoUninitialize();
        {
            // Synchronize posting with window destruction: never post to an HWND
            // which could already have been destroyed and reused by another app.
            std::lock_guard<std::mutex> lock(startupMutex_);
            if (startupStop_.load(std::memory_order_acquire)) return;
            startupResult_=std::move(result);
            startupReady_=true;
            (void)PostMessageW(target,kStartupComplete,0,0);
        }
    }
    [[nodiscard]] bool LanguagePreview() const {
#ifdef _DEBUG
        return HasCommandLineSwitch(L"--demo-native") || HasCommandLineSwitch(L"--demo-tour");
#else
        return false;
#endif
    }
    [[nodiscard]] bool LanguageNativePreview() const {
#ifdef _DEBUG
        return HasCommandLineSwitch(L"--demo-native");
#else
        return false;
#endif
    }
    void LayoutLanguage() {
        Move(languageLabel_,200,196,600,40);
        Move(languageCombo_,310,255,380,150);
        Move(languageHint_,220,311,560,65);
        Move(languageNext_,750,kContentHeight+12,104,32);
        Move(languageCancel_,864,kContentHeight+12,104,32);
        WizardUi::LayoutWebSurface(window,languageHost_,web_,Box(0,0,kWidth,kHtmlHeight),false);
    }
    void UpdateLanguageLabels() {
        const bool ru=PRIMARYLANGID(languageChoice_)==LANG_RUSSIAN;
        SetWindowTextW(languageLabel_,ru?L"Выберите язык":L"Choose a language");
        std::wstring hint=ru?L"Выбор сохранится для всех последующих запусков установщика, а также при обслуживании установки, до получения новой версии установщика."
            :L"Your choice will be saved for all future setup launches and installation maintenance until a new version of the installer is available.";
        if (LanguagePreview()) hint+=ru?L"\nВ режиме просмотра выбор не сохраняется."
            :L"\nIn preview mode, the choice is not saved.";
        SetWindowTextW(languageHint_,hint.c_str());
        SetWindowTextW(window,WizardUi::LoadText(gInstance,languageChoice_,IDS_TITLE).c_str());
        SetWindowTextW(languageNext_,WizardUi::LoadText(gInstance,languageChoice_,IDS_NEXT).c_str());
        SetWindowTextW(languageCancel_,WizardUi::LoadText(gInstance,languageChoice_,IDS_CANCEL).c_str());
        InvalidateRect(window,nullptr,FALSE);
    }
    void LanguageWebFailure() {
        if (!languageActive_ || closing_) return;
        KillTimer(window,kLanguageWebTimer); KillTimer(window,kLanguageWebRetryTimer);
        languageWebPending_=languageWebReady_=languageConfirmPending_=false;
        web_.Close();
        if (languageHost_) ShowWindow(languageHost_,SW_HIDE);
        SendMessageW(languageCombo_,CB_SETCURSEL,PRIMARYLANGID(languageChoice_)==LANG_RUSSIAN?0:1,0);
        ShowWindow(languageLabel_,SW_SHOW); ShowWindow(languageHint_,SW_SHOW); ShowWindow(languageCombo_,SW_SHOW);
        EnableWindow(languageNext_,TRUE);
        InvalidateRect(window,nullptr,FALSE);
        if (controllerStartupAccepted_) ShowDeferredControllerWindow();
        SetFocus(languageCombo_);
    }
    void LanguageWebReady() {
        if (!languageActive_ || !languageWebPending_ || closing_) return;
        const std::wstring json=std::wstring(L"{\"type\":\"language-init\",\"language\":\"")+
            (PRIMARYLANGID(languageChoice_)==LANG_RUSSIAN?L"ru":L"en")+
            (LanguagePreview()?L"\",\"preview\":true}":L"\",\"preview\":false}");
        if (FAILED(web_.PostJson(json.c_str()))) {
            InstallLog::Line(L"Language WebView2 bridge post failed");
            LanguageWebFailure(); return;
        }
        KillTimer(window,kLanguageWebTimer);
        languageWebPending_=false; languageWebReady_=true;
        InstallLog::Line(L"Language WebView2 ready");
        ShowWindow(languageHost_,SW_SHOWNA); web_.SetVisible(true);
        EnableWindow(languageNext_,TRUE);
        if (controllerStartupAccepted_) ShowDeferredControllerWindow();
        web_.Focus();
    }
    void LanguageWebMessage(const std::wstring& message) {
        if (!languageActive_ || closing_) return;
        const bool selection=message==L"language:ru" || message==L"language:en";
        const bool confirmation=message==L"language-confirm:ru" || message==L"language-confirm:en";
        if (!selection && !(confirmation && languageConfirmPending_)) return;
        languageChoice_=message.compare(message.size()-2,2,L"ru")==0 ? MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT)
            : MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);
        UpdateLanguageLabels();
        if (confirmation && !PostMessageW(window,kLanguageConfirm,0,0)) LanguageWebFailure();
    }
    void CompleteLanguageSelection() {
        if (!languageActive_ || closing_) return;
        KillTimer(window,kLanguageWebTimer);
        languageConfirmPending_=false;
        if (!LanguagePreview()) {
            if (!SaveSetupLanguage(languageChoice_) || !MarkSetupLanguageConfirmed(setupIdentity_)) {
                MessageBoxW(window,PRIMARYLANGID(languageChoice_)==LANG_RUSSIAN
                    ? L"Не удалось сохранить язык установщика. Проверьте доступ к реестру и повторите попытку."
                    : L"The setup language could not be saved. Check registry access and try again.",
                    L"GlassSetup",MB_OK|MB_ICONERROR);
                EnableWindow(languageNext_,TRUE);
                return;
            }
            gSavedSetupLanguage=true;
        }
        gLanguage=languageChoice_;
        SetThreadUILanguage(gLanguage);
        reuseLanguageWeb_=languageWebReady_ && languageHost_;
        languageActive_=false; languageWebPending_=languageWebReady_=false;
        if (!reuseLanguageWeb_) web_.Close();
        WizardTheme::DetachButtonScope(languageNext_); WizardTheme::DetachButtonScope(languageCancel_);
        for (HWND control:{languageLabel_,languageHint_,languageCombo_,languageNext_,languageCancel_})
            if (control) DestroyWindow(control);
        if (!reuseLanguageWeb_ && languageHost_) { DestroyWindow(languageHost_); languageHost_=nullptr; }
        languageLabel_=languageHint_=languageCombo_=languageNext_=languageCancel_=nullptr;
        InvalidateRect(window,nullptr,FALSE);
        if (startupStarted_) {
            startupResult_.eulaText=Utf8(Resource(IDR_EULA,gLanguage));
            startupResult_.eulaText+=L"\r\n\r\n────────────────────────────────\r\n"+
                Text(IDS_GPL_APPENDIX)+L"\r\n\r\n"+Utf8(Resource(IDR_GPL));
            InitializeControls();
            PostWebViewInit();
            CompleteStartupIfReady();
        } else BeginStartup();
    }
    void SubmitLanguage() {
        if (languageWebPending_ || languageConfirmPending_) return;
        if (!languageWebReady_) { CompleteLanguageSelection(); return; }
        // The WebView confirms its current value before native Next proceeds;
        // this avoids racing a just-clicked option against browser IPC.
        languageConfirmPending_=true;
        EnableWindow(languageNext_,FALSE);
        if (!SetTimer(window,kLanguageWebTimer,kWebWaitTimeoutMs,nullptr)) { LanguageWebFailure(); return; }
        if (FAILED(web_.PostJson(L"{\"type\":\"language-submit\"}"))) LanguageWebFailure();
    }
    void BeginInitialFlow() {
        if (closing_ || startupStarted_ || languageActive_) return;
        themeDetoursInstalled_=WizardTheme::InstallDetours();
        setupIdentity_=SetupLicenseIdentity();
        const bool languageConfirmed=SetupLanguageConfirmed(setupIdentity_);
        if (IsControllerChild()) {
            controllerLanguagePending_=!languageConfirmed;
            BeginStartup(); return;
        }
        if (!LanguagePreview() && languageConfirmed && Shared::GlassInstallerLaunch::IsEulaAccepted(setupIdentity_.c_str())) {
            BeginStartup(); return;
        }
        BeginLanguageSelection();
    }
    void BeginLanguageSelection() {
        languageActive_=true; languageChoice_=gLanguage;
        languageHost_=Control(L"STATIC",L"",WS_CLIPCHILDREN|WS_CLIPSIBLINGS,IDC_WEBHOST,WS_EX_CONTROLPARENT);
        // The label precedes the combo in tab order for native accessibility.
        languageLabel_=Control(L"STATIC",L"",SS_CENTER|WS_GROUP,0);
        languageCombo_=Control(L"COMBOBOX",L"",CBS_DROPDOWNLIST|WS_VSCROLL|WS_TABSTOP,kLanguageComboId);
        languageHint_=Control(L"STATIC",L"",SS_CENTER,0);
        languageNext_=Control(L"BUTTON",L"",BS_PUSHBUTTON|WS_TABSTOP,kLanguageNextId);
        languageCancel_=Control(L"BUTTON",L"",BS_PUSHBUTTON|WS_TABSTOP,kLanguageCancelId);
        if (!languageHost_ || !languageLabel_ || !languageHint_ || !languageCombo_ || !languageNext_ || !languageCancel_) {
            DestroyWindow(window); return;
        }
        SendMessageW(languageCombo_,CB_ADDSTRING,0,reinterpret_cast<LPARAM>(L"Русский"));
        SendMessageW(languageCombo_,CB_ADDSTRING,0,reinterpret_cast<LPARAM>(L"English"));
        SendMessageW(languageCombo_,CB_SETCURSEL,PRIMARYLANGID(languageChoice_)==LANG_RUSSIAN?0:1,0);
        for (HWND control:{languageCombo_,languageNext_,languageCancel_})
            SendMessageW(control,WM_SETFONT,reinterpret_cast<WPARAM>(font_),TRUE);
        SendMessageW(languageLabel_,WM_SETFONT,reinterpret_cast<WPARAM>(heading_),TRUE);
        SendMessageW(languageHint_,WM_SETFONT,reinterpret_cast<WPARAM>(small_),TRUE);
        WizardTheme::AttachButtonScope(languageNext_); WizardTheme::AttachButtonScope(languageCancel_);
        SendMessageW(window,DM_SETDEFID,kLanguageNextId,0);
        UpdateLanguageLabels(); LayoutLanguage();
        ShowWindow(languageNext_,SW_SHOW); ShowWindow(languageCancel_,SW_SHOW);
        // Native tour must never create or probe a WebView, even for this page.
        if (LanguageNativePreview()) { LanguageWebFailure(); return; }
        std::wstring runtimeVersion;
        const bool runtimePresent=IsWebView2RuntimeInstalled(&runtimeVersion);
        InstallLog::LineFormat(L"Language WebView2 start: runtime installed=%d version=%s",
            runtimePresent?1:0,runtimePresent?runtimeVersion.c_str():L"");
        languageGateStartedMs_=GetTickCount64();
        languageWebAttempt_=0;
        BeginLanguageWebAttempt();
    }
    // Один запуск language-WebView с 10-секундным сторожевым таймером на попытку.
    // Жёсткий отказ повторяется по лестнице: на медленных VM типовые причины
    // именно браузерной стадии — разовый contention/AV-блокировка или засорённый
    // профиль EBWebView:
    //   попытка 1: тёплый профиль InstallerWebView2 (прежнее поведение);
    //   попытка 2: тот же профиль после best-effort сброса (stale-блокировка, краш VM);
    //   попытка 3: отдельный свежий профиль InstallerWebView2.fresh (основной
    //              каталог может быть занят живым зомби-браузером и не удалиться).
    // Таймаут повтором не обрабатывается: kLanguageWebTimer остаётся защитой
    // от зависшего WebView2, нативная страница показывается сразу.
    void BeginLanguageWebAttempt() {
        const bool retry=languageWebAttempt_>0;
        const wchar_t* profile=languageWebAttempt_>=2?L"InstallerWebView2.fresh":L"InstallerWebView2";
        if (retry) ResetLanguageWebViewProfile(profile);
        languageWebPending_=true;
        EnableWindow(languageNext_,FALSE);
        InstallLog::LineFormat(L"Language WebView2 attempt %d: profile=%s%s",
            languageWebAttempt_+1,profile,retry?L", reset":L"");
        if (!SetTimer(window,kLanguageWebTimer,kWebWaitTimeoutMs,nullptr)) { LanguageWebFailure(); return; }
        web_.Start(window,languageHost_,gInstance,PRIMARYLANGID(languageChoice_)==LANG_RUSSIAN,
            profile,true,{
                this,
                [](void* context) { static_cast<Installer*>(context)->LanguageWebReady(); },
                [](void* context,HRESULT hr) { static_cast<Installer*>(context)->OnLanguageWebFailure(hr); },
                [](void* context,const std::wstring& message) { static_cast<Installer*>(context)->LanguageWebMessage(message); }
            },WizardAssets::kLanguageDocumentUrl);
        if (languageWebPending_) {
            LayoutLanguage(); ShowWindow(languageHost_,SW_SHOWNA); web_.SetVisible(true);
        }
    }
    void OnLanguageWebFailure(HRESULT hr) {
        if (!languageActive_ || closing_) return;
        InstallLog::LineFormat(L"Language WebView2 failure: hr=0x%08lX attempt=%d",
            static_cast<unsigned long>(hr),languageWebAttempt_+1);
        const ULONGLONG elapsed=GetTickCount64()-languageGateStartedMs_;
        if (languageWebAttempt_>=kLanguageWebMaxRetries || elapsed>=kLanguageWebRetryBudgetMs) {
            InstallLog::LineFormat(L"Language WebView2 giving up after attempt %d (elapsed=%llu ms); native language page",
                languageWebAttempt_+1,static_cast<unsigned long long>(elapsed));
            LanguageWebFailure();
            return;
        }
        // Сторож провалившейся попытки больше не нужен: повтор получит свои 10 с.
        KillTimer(window,kLanguageWebTimer);
        ++languageWebAttempt_;
        if (!SetTimer(window,kLanguageWebRetryTimer,kLanguageWebRetryDelayMs,nullptr)) { LanguageWebFailure(); return; }
        InstallLog::LineFormat(L"Language WebView2 retry %d scheduled in %u ms",
            languageWebAttempt_,kLanguageWebRetryDelayMs);
    }
    // Сброс собственного одноразового профиля WebView2 мастера перед повтором.
    // Касается только %LOCALAPPDATA%\GlassPlatform\ с двумя известными именами
    // профиля установщика; при неудаче (каталог занят) прежний каталог сохраняется
    // и поведение деградирует к одиночной попытке с нативным фолбэком.
    void ResetLanguageWebViewProfile(const wchar_t* profile) {
        PWSTR local=nullptr;
        if (FAILED(SHGetKnownFolderPath(FOLDERID_LocalAppData,0,nullptr,&local)) || !local) return;
        const std::wstring target=std::wstring(local)+L"\\GlassPlatform\\"+profile;
        CoTaskMemFree(local);
        InstallLog::LineFormat(L"Language WebView2 profile reset: %s",target.c_str());
        RemoveProfileDirectoryTree(target);
    }
    void BeginStartup() {
        if (!startupPending_ || startupStarted_ || closing_) return;
        startupStarted_=true;
#ifdef _DEBUG
        // Native preview never starts discovery/update/MSI/runtime workers or WebView.
        if (HasCommandLineSwitch(L"--demo-native")) {
            InitializeControls();
            startupPending_=false;
            inspectReady_.store(true,std::memory_order_release); // Synthetic empty inventory for preview only.
            eulaText_=Utf8(Resource(IDR_EULA,gLanguage));
            SendMessageW(eula_,WM_SETTEXT,0,reinterpret_cast<LPARAM>(eulaText_.c_str()));
            MaybeStartDebugDemo();
            return;
        }
#endif
        const bool themed=themeDetoursInstalled_;
        bool slowStartup=false;
#ifdef _DEBUG
        slowStartup=HasCommandLineSwitch(L"--debug-slow-startup");
#endif
        bool workerStarted=false;
        try {
            const HWND target=window;
            startupThread_=std::thread([this,target,themed,slowStartup]() {
                StartupWorker(target,themed,slowStartup);
            });
            workerStarted=true;
        } catch (...) {
            workerStarted=false;
        }
        if (!controllerLanguagePending_) {
            InitializeControls();
            PostWebViewInit();
        }
        if (!workerStarted) {
            startupPending_=false;
            if (IsControllerChild()) { DestroyWindow(window); return; }
            if (!webStartupExpected_) webError_=E_FAIL;
            ShowInstallError(Text(IDS_STARTUP_FAILED));
            return;
        }
        // Fallback if the worker's PostMessage fails because the queue is full.
        SetTimer(window,kStartupPollTimer,100,nullptr);
        CompleteStartupIfReady();
    }
    // Один запрос инициализации WebView2 на жизнь окна (старт или после установки среды).
    void PostWebViewInit() {
        if (webInitPosted_ || NativeDemo() || closing_) return;
        webInitPosted_=true;
        webStartupExpected_=true;
        nativeStartupFallback_=false;
        if (!SetTimer(window,kControllerWebTimer,kWebWaitTimeoutMs,nullptr)) { WebFailure(E_FAIL); return; }
        if (!PostMessageW(window,kInitWebView,0,0)) WebFailure(HRESULT_FROM_WIN32(GetLastError()));
    }
    // Стартовая загрузка: WebView2 показывает «бублик», кнопки мастера скрыты.
    [[nodiscard]] bool StartupLoading() const noexcept {
        return startupPending_ || versionCheckAwaitingWeb_;
    }
    // Проверка версий начинается после готовности WebView2 (или его отказа/таймаута).
    void ResumeVersionCheckAfterWeb() {
        if (!versionCheckAwaitingWeb_) return;
        versionCheckAwaitingWeb_=false; webWaitDone_=true;
        KillTimer(window,kWebWaitTimer);
        if (!closing_) ContinueVersionCheck();
    }
    void CompleteStartupIfReady() {
        if (!startupPending_ || languageActive_ || closing_) return;
        StartupResult result;
        {
            std::lock_guard<std::mutex> lock(startupMutex_);
            if (!startupReady_) return;
            result=std::move(startupResult_);
            startupReady_=false;
        }
        if (startupThread_.joinable()) startupThread_.join();
        KillTimer(window,kStartupPollTimer);
        if (controllerLanguagePending_ && result.ok) {
            controllerLanguagePending_=false;
            controllerStartupAccepted_=true;
            startupResult_=std::move(result);
            startupReady_=true;
            BeginLanguageSelection();
            return;
        }
        startupPending_=false;
        bootstrapRuntimeIfWebFails_=!result.runtimeInstalled;
        if (!result.ok) {
            if (IsControllerChild()) { DestroyWindow(window); return; }
            if (!webStartupExpected_) webError_=E_FAIL;
            ShowInstallError(Text(IDS_STARTUP_FAILED));
            return;
        }
        controllerStartupAccepted_=true;
        platformVersion_=std::move(result.platformVersion);
        eulaText_=std::move(result.eulaText);
        webState_.Reset();
        SetWindowTextW(eula_,eulaText_.c_str());
        installedSelection_=result.installed;
        installedSelection_.independentSettings=true;
        installedSelection_.settings64=GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSettingsX64);
        installedSelection_.settings32=GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSettingsX86);
        installedSelection_.openGlassResources=result.os64&&GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductOpenGlassResourcesX64);
        installedSelection_.symbols64=result.os64&&GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSymbolsX64);
        installedSelection_.symbols32=GlassInstallMsi::IsProductInstalled(GlassInstallMsi::kProductSymbolsX86);
        installedSelection_.SyncSettings(result.os64);
        selection_.independentSettings=true;
        secureUxThemeState_=result.secureUxThemeState;
        openGlassStartup_=result.openGlass;
        openGlassStartupDir_=std::move(result.openGlassDir);
        const bool os64=result.os64;
        // Presence and recommendations never imply consent, even during startup.
        selection_.platform64=false;
        selection_.platform32=false;
        selection_.settings64=false;
        selection_.settings32=false;
        selection_.SyncSettings(os64);
        selection_.openGlass=false;
        selection_.symbols64=false;selection_.symbols32=false;
        selection_.openGlassResources=false;
        selection_.secureUxTheme=false;
        ClampSecureUxThemeSelection();
        if(launchCmd_.modify&&!launchCmd_.productCode.empty()&&MaintenanceProductAbsent(launchCmd_.productCode)) {
            InstallLog::Line(L"Obsolete ARP Modify command refused: product is no longer registered");
            ShowInstallError(Text(IDS_ERR_PRODUCT_ALREADY_REMOVED));
            ShowReadyControllerWindow();
            return;
        }
        if (launchCmd_.modify) {
            maintenanceMode_ = AuthorizeMaintenanceModifyLaunch();
            maintenanceFocusProduct_ = launchCmd_.productCode;
            if (!maintenanceMode_)
                InstallLog::Line(L"--modify was not authorized; continuing with the full setup wizard");
        }
        if (maintenanceMode_) {
            ContinueVersionCheck();
            if (!maintenanceFocusProduct_.empty())
                InstallLog::LineFormat(L"Maintenance focus product: %s",maintenanceFocusProduct_.c_str());
        } else if (bootstrapRuntimeIfWebFails_ && FAILED(webError_)) {
            StartRuntimeInstallation();
        } else {
#ifdef _DEBUG
            if(debugDemoPending_){SetPage(Page::Welcome);MaybeStartDebugDemo();}
            else
#endif
                ContinueVersionCheck();
        }
        SyncWebViewState();
        ShowReadyControllerWindow();
    }
    void Layout() {
        const bool modules=page_==Page::ModulesBusy;
        const bool wideNext=page_==Page::ProcessesStuck || page_==Page::SettingsBusy || page_==Page::Conflicts;
        const bool confirm=page_==Page::ConfirmCancel;
        const bool recovery=RecoveryPage();
        const bool terminal=(page_==Page::Complete || page_==Page::Cancelled || page_==Page::Error) && !recovery;
        WizardUi::LayoutFooter(window,dpi_,kContentHeight,
            {back_,recovery?620:confirm?568:modules?510:644,recovery?160:confirm?190:modules?230:96},
            {next_,recovery?800:confirm?778:wideNext?694:750,recovery?140:confirm?190:wideNext?160:104},cancel_,terminal,false);
        Move(eula_,48,142,904,285);
        Move(accept_,48,page_==Page::FullCleanup?360:447,904,32);
        Move(cleanupOg_,48,405,904,32);
        Move(progress_,0,kHtmlHeight,kWidth,kProgressHeight);
        WizardUi::LayoutWebSurface(window,webHost_,web_,Box(0,0,kWidth,kHtmlHeight),false);
        Move(errorDetails_.Get(),48,362,520,92);
        // Leave room outside each platform checkbox for the separate mandatory lock.
        Move(component64_,60,203,360,32); Move(component32_,510,203,360,32);
        Move(componentSettings_,60,273,400,32); Move(componentSettings32_,510,273,400,32); Move(componentOpenGlass_,60,343,400,32);
        Move(componentSecureUxTheme_,510,343,420,28);
        Move(componentResources_,60,403,870,28);
        Move(componentSymbols64_,60,435,410,28);Move(componentSymbols32_,510,435,410,28);
        Move(catalogRetry_,760,148,180,28);
        Move(certInstall_,60,318,560,28); Move(certSkip_,60,386,560,28);
    }
    void InvalidateContent() {
        RECT content=Box(0,0,kWidth,kContentHeight);
        InvalidateRect(window,&content,FALSE);
    }
    void InvalidateFooter() {
        RECT footer=Box(0,kContentHeight,kWidth,kFooterHeight);
        InvalidateRect(window,&footer,FALSE);
    }
    bool WaitingForWebUi() const noexcept {
        return !NativeDemo() && !webReady_ && SUCCEEDED(webError_) &&
            (webStartupExpected_ || (page_!=Page::Error));
    }
    void ShowContentControls() {
        if(WaitingForWebUi()) {
            errorDetails_.Update(false,{});
            EnableWindow(next_,FALSE);EnableWindow(back_,FALSE);
            for(HWND control:{back_,next_,eula_,accept_,cleanupOg_,component64_,component32_,componentSettings_,
                componentSettings32_,componentOpenGlass_,componentSecureUxTheme_,componentResources_,componentSymbols64_,componentSymbols32_,catalogRetry_,certInstall_,certSkip_,progress_})
                if(control)ShowWindow(control,SW_HIDE);
            // Preserve an already displayed language WebView. For a new host,
            // keep the empty placeholder hidden until it has navigated.
            const bool showPlaceholder=reuseLanguageWeb_ || !StartupLoading();
            if (webHost_) ShowWindow(webHost_,showPlaceholder?SW_SHOWNA:SW_HIDE);
            web_.SetVisible(showPlaceholder);
            return;
        }
        const bool webVisible = SlidesVisible();
        errorDetails_.Update(!webVisible && !transitioning_ && page_==Page::Error,errorReason_);
        const bool nativeLicense = !webVisible && page_==Page::License && !transitioning_;
        ShowWindow(eula_,nativeLicense?SW_SHOWNA:SW_HIDE);
        ShowWindow(accept_,(nativeLicense||(!webVisible&&page_==Page::FullCleanup&&cleanupPlatformEligible_))?SW_SHOWNA:SW_HIDE);
        SetWindowTextW(accept_,Text(page_==Page::FullCleanup?IDS_CLEANUP_PLATFORM_SETTINGS:IDS_ACCEPT).c_str());
        SendMessageW(accept_,BM_SETCHECK,(page_==Page::FullCleanup?selection_.cleanupUserData:accepted_)?BST_CHECKED:BST_UNCHECKED,0);
        EnableWindow(accept_,!DebugDemoLocksControls());
        ShowWindow(cleanupOg_,!webVisible&&page_==Page::FullCleanup&&cleanupOgEligible_?SW_SHOWNA:SW_HIDE);
        SetWindowTextW(cleanupOg_,Text(IDS_CLEANUP_OG_SETTINGS).c_str());
        SendMessageW(cleanupOg_,BM_SETCHECK,selection_.cleanupOpenGlassConfig?BST_CHECKED:BST_UNCHECKED,0);
        const bool showProgress = !transitioning_ && (page_==Page::Installing || page_==Page::Cancelling || page_==Page::Launching ||
            (page_==Page::Components&&downloadContinuePending_) || (page_==Page::Checking&&setupDownloadActive_));
        ShowWindow(progress_, showProgress ? SW_SHOWNA : SW_HIDE);
        web_.SetVisible(webVisible);
        ShowWindow(webHost_,webVisible?SW_SHOWNA:SW_HIDE);
        const bool nativeComponents=!webVisible && page_==Page::Components && !transitioning_;
        const bool os64=GlassInstallUtil::IsOs64Bit();
        ShowWindow(component64_,nativeComponents && os64?SW_SHOWNA:SW_HIDE);
        ShowWindow(component32_,nativeComponents?SW_SHOWNA:SW_HIDE);
        ShowWindow(componentSettings_,nativeComponents && GlassInstallUtil::IsOs64Bit()?SW_SHOWNA:SW_HIDE);
        ShowWindow(componentSettings32_,nativeComponents?SW_SHOWNA:SW_HIDE);
        ShowWindow(componentOpenGlass_,nativeComponents && os64?SW_SHOWNA:SW_HIDE);
        ShowWindow(componentSecureUxTheme_,nativeComponents?SW_SHOWNA:SW_HIDE);
        ShowWindow(componentResources_,nativeComponents && os64?SW_SHOWNA:SW_HIDE);
        ShowWindow(componentSymbols64_,nativeComponents&&os64?SW_SHOWNA:SW_HIDE);
        ShowWindow(componentSymbols32_,nativeComponents?SW_SHOWNA:SW_HIDE);
        if (nativeComponents) {
            SetWindowTextW(componentSymbols64_,Text(IDS_COMP_SYMBOLS64_TITLE).c_str());
            SetWindowTextW(componentSymbols32_,Text(IDS_COMP_SYMBOLS32_TITLE).c_str());
            SendMessageW(componentSymbols64_,BM_SETCHECK,selection_.symbols64?BST_CHECKED:BST_UNCHECKED,0);
            SendMessageW(componentSymbols32_,BM_SETCHECK,selection_.symbols32?BST_CHECKED:BST_UNCHECKED,0);
            EnableWindow(componentSymbols64_,os64);EnableWindow(componentSymbols32_,TRUE);
            UpdateNextText();
            const std::wstring mandatory=L" ("+Text(IDS_COMP_MANDATORY)+L")";
            SetWindowTextW(component64_,(Text(IDS_COMP_P64_TITLE)+(os64?mandatory:L"")).c_str());
            SetWindowTextW(component32_,(Text(IDS_COMP_P32_TITLE)+(!os64?mandatory:L"")).c_str());
            SendMessageW(component64_,BM_SETCHECK,selection_.platform64?BST_CHECKED:BST_UNCHECKED,0);
            SendMessageW(component32_,BM_SETCHECK,selection_.platform32?BST_CHECKED:BST_UNCHECKED,0);
            SendMessageW(componentSettings32_,BM_SETCHECK,selection_.settings32?BST_CHECKED:BST_UNCHECKED,0);
            SendMessageW(componentSettings_,BM_SETCHECK,selection_.settings64?BST_CHECKED:BST_UNCHECKED,0);
            SendMessageW(componentOpenGlass_,BM_SETCHECK,selection_.openGlass?BST_CHECKED:BST_UNCHECKED,0);
            SendMessageW(componentSecureUxTheme_,BM_SETCHECK,(selection_.secureUxTheme||selection_.secureUxThemeRemove)?BST_CHECKED:BST_UNCHECKED,0);
            bool sutCanRemove=false,sutInstalled=false;
            std::wstring sutVersion;
            {std::lock_guard<std::mutex> lock(inspectMutex_);
                sutCanRemove=SecureUxThemeRemovalSupportedLocked();sutInstalled=inspect_.secureUxTheme.installed;
                const auto& offer=inspect_.secureUxOffer;
                if(sutInstalled)sutVersion=inspect_.secureUxTheme.installedPackageVersion;
                // MSI рядом с установщиком. Копия в Current — уже установленный пакет, не локальное предложение.
                else if(!offer.attachedVersion.empty()&&(offer.releaseVersion.empty()||!VersionOlder(offer.attachedVersion,offer.releaseVersion)))
                    sutVersion=Text(IDS_COMP_SUT_VERSION_PREFIX)+offer.attachedVersion;
                else if(!offer.releaseTag.empty())sutVersion=Text(IDS_COMP_SUT_RELEASE_PREFIX)+offer.releaseTag;
                else if(offer.localVerified)sutVersion=Text(IDS_COMP_SUT_VERSION_PREFIX)+offer.localVersion;
            }
            if(sutVersion.empty())sutVersion=L"—";
            const auto sutLabel=Text(IDS_COMP_SUT_TITLE)+L" — "+sutVersion+(sutCanRemove?Text(IDS_COMP_SUT_REMOVE_SUFFIX):L"");
            SetWindowTextW(componentSecureUxTheme_,sutLabel.c_str());
            ClampSecureUxThemeSelection();
            EnableWindow(componentSecureUxTheme_,(!SecureUxThemeSelectionBlocked()||sutCanRemove)&&(!sutInstalled||sutCanRemove||selection_.secureUxThemeRemove));
            const bool resourcesReady=GlassProducts::ResourcesApplyReady(selection_,os64,resourcesPrerequisiteReady_);
            SetWindowTextW(componentResources_,(Text(IDS_COMP_OGR_TITLE)+(resourcesReady?L"":
                Text(IDS_COMP_OGR_NEEDS_OG_SUFFIX))).c_str());
            SendMessageW(componentResources_,BM_SETCHECK,selection_.openGlassResources?BST_CHECKED:BST_UNCHECKED,0);
            EnableWindow(componentResources_,os64);
            EnableWindow(componentSettings_,TRUE); EnableWindow(componentSettings32_,TRUE);
            EnableWindow(component64_,os64); EnableWindow(component32_,TRUE);
            const bool catalogFailed=!CatalogCheckDetail().empty();
            ShowWindow(catalogRetry_,catalogFailed?SW_SHOWNA:SW_HIDE);
            if(catalogFailed){
                SetWindowTextW(catalogRetry_,Text(IDS_COMP_CATALOG_RETRY).c_str());
                EnableWindow(catalogRetry_,!catalogRetrying_.load()&&!DebugDemoLocksControls());
            }
        } else if(catalogRetry_) ShowWindow(catalogRetry_,SW_HIDE);
        if (DebugDemoLocksControls()) {
            for (HWND control:{accept_,component64_,component32_,componentSettings_,componentSettings32_,componentOpenGlass_,componentSecureUxTheme_,componentResources_,componentSymbols64_,componentSymbols32_,catalogRetry_})
                EnableWindow(control,FALSE);
        }
        const bool nativeCertificate=!webVisible && page_==Page::Certificate && !transitioning_;
        ShowWindow(certInstall_,nativeCertificate?SW_SHOWNA:SW_HIDE);
        ShowWindow(certSkip_,nativeCertificate?SW_SHOWNA:SW_HIDE);
        if (nativeCertificate) {
            SendMessageW(certInstall_,BM_SETCHECK,selection_.trustSigner?BST_CHECKED:BST_UNCHECKED,0);
            SendMessageW(certSkip_,BM_SETCHECK,selection_.trustSigner?BST_UNCHECKED:BST_CHECKED,0);
            EnableWindow(certInstall_,!DebugDemoLocksControls());
            EnableWindow(certSkip_,!DebugDemoLocksControls());
        }
    }
    [[nodiscard]] bool SlidesVisible() const noexcept {
        // One WebView2 child stays visible for every HTML page. Page changes are
        // DOM state changes, never child-window hide/show or document navigation.
        return webReady_;
    }
    static constexpr bool SimulationBuild() noexcept {
#ifdef _DEBUG
        return true;
#else
        return false;
#endif
    }
    [[nodiscard]] bool DebugDemoLocksControls() const noexcept {
#ifdef _DEBUG
        return debugDemoActive_ || debugDemoPending_;
#else
        return false;
#endif
    }
    [[nodiscard]] const wchar_t* WebPageName(WizardUnlock::Phase unlock) const noexcept {
        // Пока идёт стартовая загрузка, слайд-шоу не мелькает: держим «бублик».
        if (StartupLoading() && page_==Page::Welcome) return L"loading";
        switch (page_) {
        case Page::Welcome: return L"welcome";
        case Page::Checking: return L"checking";
        case Page::Conflicts: return L"conflicts";
        case Page::License: return L"license";
        case Page::Components: return L"components";
        case Page::Certificate: return L"certificate";
        case Page::FullCleanup: return L"full-cleanup";
        case Page::ConfirmCancel: return L"confirm-cancel";
        case Page::Cancelling: return L"cancelling";
        case Page::Cancelled: return L"cancelled";
        case Page::Launching: return L"launching";
        case Page::Installing: return WizardUnlock::InstallingPage(unlock);
        case Page::SettingsBusy: return L"unlock-processes";
        case Page::ModulesBusy: return L"unlock-modules";
        case Page::ProcessesStuck: return L"unlock-processes";
        case Page::Complete: return L"complete";
        case Page::Error: return L"error";
        }
        return L"welcome";
    }
    std::wstring ConflictsJson() const {
        std::wstring json=L"[";
        bool first=true;
        for (const auto& id:conflicts_) {
            UINT nameId=0, detailId=0;
            if (id==L"explorerblurmica") {
                nameId=IDS_CONFLICT_EXPLORER_NAME;
                detailId=IDS_CONFLICT_EXPLORER_DETAIL;
            } else if (id==L"translucentflyouts") {
                nameId=IDS_CONFLICT_FLYOUTS_NAME;
                detailId=IDS_CONFLICT_FLYOUTS_DETAIL;
            } else if (id==L"translucenttb") {
                nameId=IDS_CONFLICT_TB_NAME;
                detailId=IDS_CONFLICT_TB_DETAIL;
            }
            if (!nameId) continue;
            if (!first) json+=L",";
            first=false;
            json+=L"{\"name\":"+JsStringLiteral(Text(nameId))+
                  L",\"detail\":"+JsStringLiteral(Text(detailId))+L"}";
        }
        json+=L"]";
        return json;
    }
    static GlassProducts::ProductCondition ConditionOf(const GlassProductInspect::ProductReport* rep, bool installed) noexcept {
        if (rep && rep->residual) return GlassProducts::ProductCondition::Damaged;
        if (!installed || !rep || !rep->installed) return GlassProducts::ProductCondition::NotInstalled;
        // Damage stays red even when a newer MSI is also available.
        if (rep->damaged) return GlassProducts::ProductCondition::Damaged;
        if (rep->updateAvailable) return GlassProducts::ProductCondition::UpdateAvailable;
        return GlassProducts::ProductCondition::Healthy;
    }
    static UINT InspectReasonId(GlassProductInspect::Reason reason) noexcept {
        switch (reason) {
        case GlassProductInspect::Reason::InspectionUnavailable: return IDS_INSPECT_UNAVAILABLE;
        case GlassProductInspect::Reason::FileMissing: return IDS_INSPECT_FILE_MISSING;
        case GlassProductInspect::Reason::FileSizeMismatch: return IDS_INSPECT_FILE_SIZE;
        case GlassProductInspect::Reason::FileHashMismatch: return IDS_INSPECT_FILE_HASH;
        case GlassProductInspect::Reason::SignatureMismatch: return IDS_INSPECT_SIGNATURE;
        case GlassProductInspect::Reason::RegistryInvalid: return IDS_INSPECT_REGISTRY;
        case GlassProductInspect::Reason::AutostartMissing: return IDS_INSPECT_AUTOSTART;
        case GlassProductInspect::Reason::VersionOutdated: return IDS_INSPECT_VERSION;
        }
        return 0;
    }
    // Этикетка выводится из состояния продукта (не из галочки): принудительная
    // отметка здорового продукта не меняет зелёную этикетку «Установлено».
    UINT ComponentStateId(bool selected, GlassProducts::ProductCondition condition) const noexcept {
        switch (GlassProducts::ActionForCondition(selected,condition)) {
        case GlassProducts::InstallAction::Install: return IDS_COMP_STATE_INSTALL;
        case GlassProducts::InstallAction::Update: return IDS_COMP_STATE_UPDATE;
        case GlassProducts::InstallAction::Keep: return IDS_COMP_STATE_KEEP;
        case GlassProducts::InstallAction::Repair: return IDS_COMP_STATE_REPAIR;
        default: return IDS_COMP_STATE_ABSENT;
        }
    }
    UINT ComponentBadgeId(GlassProducts::ProductCondition condition) const noexcept {
        switch (condition) {
        case GlassProducts::ProductCondition::NotInstalled: return IDS_COMP_BADGE_INSTALL;
        case GlassProducts::ProductCondition::UpdateAvailable: return IDS_COMP_BADGE_UPDATE;
        case GlassProducts::ProductCondition::Damaged: return IDS_COMP_BADGE_REPAIR;
        default: return IDS_COMP_BADGE_KEEP;
        }
    }
    const wchar_t* ComponentBadgeTone(GlassProducts::ProductCondition condition) const noexcept {
        switch (condition) {
        case GlassProducts::ProductCondition::NotInstalled: return L"install";
        case GlassProducts::ProductCondition::UpdateAvailable: return L"update";
        case GlassProducts::ProductCondition::Damaged: return L"repair";
        default: return L"keep";
        }
    }
    [[nodiscard]] bool SecureUxThemeSelectionBlocked() const noexcept {
        return secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::External
            || secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::Conflict;
    }
    bool NoSettingsInstalledLocked() const noexcept {
        return !installedSelection_.glassSettings&&!inspect_.settings64.installed&&!inspect_.settings32.installed;
    }
    // Action-specific prerequisite; never auto-select Settings or a Platform.
    bool SecureUxRemovalNeedsSettingsUpdateLocked() const noexcept {
        try {
        if(NoSettingsInstalledLocked())return false;
        const bool os64=GlassInstallUtil::IsOs64Bit();
        const auto& rep=os64?inspect_.settings64:inspect_.settings32;
        if(!rep.installed)return true; // the other architecture cannot apply styles
        std::wstring target=rep.sourceVerified?rep.targetVersion:L"";
        const auto& asset=releaseCatalog_.products[os64?2:3];
        if(asset&&asset->downloadable) {
            const auto& v=asset->version.parts;
            const auto remote=std::to_wstring(v[0])+L"."+std::to_wstring(v[1])+L"."+std::to_wstring(v[2])+L"."+std::to_wstring(v[3]);
            if(target.empty()||VersionOlder(target,remote))target=remote;
        }
        return rep.damaged||rep.nativeSourceDiffers||(!target.empty()&&VersionOlder(rep.installedPackageVersion,target));
        }catch(...){return true;} // never silently waive an unverifiable prerequisite
    }
    bool SecureUxRemovalDependencySatisfiedLocked() const {
        const bool os64=GlassInstallUtil::IsOs64Bit();
        const bool nativeSelected=os64?selection_.Settings64(true):selection_.Settings32(false);
        if(NoSettingsInstalledLocked()&&(selection_.Settings64(os64)||selection_.Settings32(os64)))return nativeSelected;
        return !SecureUxRemovalNeedsSettingsUpdateLocked()||nativeSelected;
    }
    // One read-only policy for capability and its user-facing refusal reason.
    // Caller holds inspectMutex_. This never changes style/MSI registration.
    [[nodiscard]] UINT SecureUxThemeRemovalBlockReasonIdLocked() const noexcept {
        if(!inspectReady_.load(std::memory_order_acquire))return IDS_SUT_REMOVE_INSPECTION_PENDING;
        if(!inspect_.secureUxTheme.installed)return IDS_SUT_REMOVE_NOT_INSTALLED;
        if(inspect_.officialSecureUxThemeCode.empty())return IDS_SUT_REMOVE_ID_UNVERIFIED;
        // Missing Settings is an explicit manual-risk path, not a fake runtime
        // query success. A planned update may provide a previously missing query.
        if(secureUxThemeState_!=GlassInstallUtil::SecureUxThemeState::External&&
            (NoSettingsInstalledLocked()||SecureUxRemovalNeedsSettingsUpdateLocked()))return 0;
        using S=GlassInstallUtil::SecureUxThemeState;
        switch(secureUxThemeState_) {
        // Loaded removal is authorized only after profile/session/style preflight
        // at Apply. The card creates an intent, not permission to run MSI.
        case S::Inactive:case S::ActivationPending:case S::Active:case S::DeactivationPending:return 0;
        case S::External:return IDS_SUT_REMOVE_EXTERNAL;
        case S::Conflict:return IDS_SUT_REMOVE_STATE_CONFLICT;
        default:return IDS_SUT_REMOVE_STATE_UNVERIFIED;
        }
    }
    [[nodiscard]] bool SecureUxThemeRemovalSupportedLocked() const noexcept {
        return SecureUxThemeRemovalBlockReasonIdLocked()==0;
    }
    void ClampSecureUxThemeSelection() noexcept {
        if (SecureUxThemeSelectionBlocked())
            selection_.secureUxTheme=false;
    }
    // A product is missing after Setup only when it is neither selected nor
    // already installed: unchecked installed products are kept.
    bool X86WarningApplies() const noexcept {
        return GlassInstallUtil::IsOs64Bit() && !selection_.platform32 && !installedSelection_.platform32;
    }
    bool SettingsWarningApplies() const noexcept {
        return !selection_.glassSettings && !installedSelection_.glassSettings;
    }
    bool SettingsInspectionDamaged() const {
        std::lock_guard<std::mutex> lock(inspectMutex_);
        return inspect_.settings.damaged;
    }
    GlassProductPlan::Plan SelectionPreview() const {
        const bool active=secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::Active ||
            secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::ActivationPending ||
            secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::DeactivationPending;
        return GlassProductUiPolicy::Preview(selection_,installedSelection_,GlassInstallUtil::IsOs64Bit(),false,active);
    }
    // Apply OpenGlass только двумя исполнимыми маршрутами: один продукт
    // либо Glass/Resources/SecureUxTheme без удаления других продуктов и очистки.
    [[nodiscard]] bool OpenGlassApplyPlanSupported() const noexcept {
        const bool os64=GlassInstallUtil::IsOs64Bit();
        if(!selection_.openGlass||selection_.Removes(3))return true;
        return GlassProducts::StandaloneOpenGlassApply(selection_,false,os64)||
            GlassProducts::MixedOpenGlassApply(selection_,false,os64);
    }
    std::wstring ComponentPlanBlockReason() const {
        if(!OpenGlassApplyPlanSupported())return Text(IDS_COMP_OG_APPLY_SEPARATELY);
        return {};
    }
    std::wstring ComponentWarnings() const {
        const bool ru=PRIMARYLANGID(gLanguage)==LANG_RUSSIAN;
        auto text=GlassProductUiPolicy::WarningText(SelectionPreview().warnings,ru,GlassInstallUtil::IsOs64Bit());
        // Разделитель только между непустыми абзацами: без ведущего перевода строки.
        const auto add=[&](const std::wstring& line){if(line.empty())return;if(!text.empty())text+=L"\n";text+=line;};
        if(selection_.openGlass&&!selection_.Removes(3)) {
            std::lock_guard<std::mutex> lock(inspectMutex_);
            const unsigned build=GlassInstallUtil::WindowsBuildNumber();
            const auto offeredVersion=GlassOpenGlassRelease::OfferedVersion(inspect_.og.remotePayloadVersion,
                inspect_.og.sourceVerified,inspect_.og.targetPayloadVersion);
            if(GlassOpenGlassRelease::ApplyRisk(build,offeredVersion))
                add(GlassOpenGlassRelease::KnownPublishedReleaseRiskText(ru,build));
            else if(GlassOpenGlassRelease::OlderThan23H2(build))
                add(GlassOpenGlassRelease::OlderThan23H2RiskText(ru));
        }
        if(selection_.secureUxThemeRemove) {
            // Один абзац о порядке: обновление GlassSettings → удаление SecureUxTheme → удаление остальных.
            const bool os64=GlassInstallUtil::IsOs64Bit();
            const bool settingsFirst=os64?selection_.Settings64(true):selection_.Settings32(false);
            const bool removeAfter=selection_.removeMask!=0;
            if(settingsFirst&&removeAfter)
                add(Text(IDS_COMP_SUT_REMOVE_ORDER_ALL));
            else if(settingsFirst)
                add(Text(IDS_COMP_SUT_REMOVE_ORDER_AFTER_SETTINGS));
            else if(removeAfter)
                add(Text(IDS_COMP_SUT_REMOVE_ORDER_BEFORE_OTHERS));
            if(removeAfter)
                add(Text(IDS_COMP_SUT_REMOVE_NO_AUTO_RESTORE));
            if(selection_.secureUxRemovalWithoutSettings)
                add(Text(IDS_COMP_SUT_REMOVE_MANUAL_THEME));
        }
        if(selection_.removeMask && selection_.secureUxTheme)
            add(Text(IDS_COMP_SUT_APPLY_SEPARATELY));
        if(!GlassProducts::ResourcesPlanReady(selection_,GlassInstallUtil::IsOs64Bit(),resourcesPrerequisiteReady_))
            add(Text((selection_.openGlass||selection_.Removes(3)||resourcesPrerequisiteReady_)?IDS_COMP_OGR_SEPARATE:IDS_COMP_OGR_NEEDS_OG));
        add(ComponentPlanBlockReason());
        return text;
    }
    std::wstring ComponentsJson() const {
        std::lock_guard<std::mutex> lock(inspectMutex_);
        const bool os64=GlassInstallUtil::IsOs64Bit();
        std::wstring json=L"[";
        const auto preview=SelectionPreview();
        const auto windowsBuild=GlassInstallUtil::WindowsBuildNumber();
        auto item=[&](const wchar_t* id, UINT title, UINT desc, bool checked, bool locked, bool hidden, const GlassProductInspect::ProductReport* rep, bool disabled=false) {
            const unsigned row=static_cast<unsigned>(GlassProductUiPolicy::Index(id));
            const bool removing=selection_.Removes(row);
            checked=checked||removing;
            if (json.size()>1) json+=L",";
            auto condition=ConditionOf(rep,rep!=nullptr&&rep->installed);
            const int catalogIndex=wcscmp(id,L"x64")==0?0:wcscmp(id,L"x86")==0?1:wcscmp(id,L"settings64")==0?2:wcscmp(id,L"settings32")==0?3:wcscmp(id,L"openglass")==0?4:wcscmp(id,L"openglassResources")==0?5:wcscmp(id,L"symbols64")==0?6:wcscmp(id,L"symbols32")==0?7:-1;
            const bool catalogProduct=catalogIndex>=0&&wcscmp(id,L"openglass")!=0;
            const bool catalogFailed=catalogProduct&&!inspect_.catalogError.empty();
            std::wstring remoteVersion,targetVersion=rep?rep->targetVersion:L"";
            std::uint64_t packageSize=0;
            if(catalogIndex>=0){const auto& asset=releaseCatalog_.products[catalogIndex];if(asset&&asset->downloadable){
                const auto& v=asset->version.parts;
                remoteVersion=std::to_wstring(v[0])+L"."+std::to_wstring(v[1])+L"."+std::to_wstring(v[2])+L"."+std::to_wstring(v[3]);
                packageSize=asset->size;
                if(targetVersion.empty()||VersionOlder(targetVersion,remoteVersion))targetVersion=remoteVersion;
            }}
            const bool openGlass=wcscmp(id,L"openglass")==0;
            const bool settings=wcscmp(id,L"settings64")==0||wcscmp(id,L"settings32")==0;
            std::wstring remotePayloadVersion=rep?rep->remotePayloadVersion:L"";
            if(settings&&catalogIndex>=0&&releaseCatalog_.products[catalogIndex])
                remotePayloadVersion=GlassReleaseClient::Wide(releaseCatalog_.products[catalogIndex]->payloadVersion);
            if(openGlass) {
                // Upstream file product: use a verified local payload as the offer
                // only when discovery is unavailable; a stale display fallback must
                // never describe a known 3.0.2.4276 offer as 3.0.2.3749.
                targetVersion=GlassOpenGlassRelease::OfferedVersion(remotePayloadVersion,
                    rep&&rep->sourceVerified,rep?rep->targetPayloadVersion:L"");
            }
            // A local MSI's DLL version belongs only to that exact offer, not a
            // newer remote MSI whose payload has not been inspected yet.
            const bool selectedLocal=!openGlass&&rep&&rep->sourceVerified&&targetVersion==rep->targetVersion;
            const std::wstring targetPayloadVersion=selectedLocal?rep->targetPayloadVersion:openGlass?targetVersion:settings?remotePayloadVersion:L"";
            const auto msiOrder=!openGlass&&rep&&rep->installed?
                GlassPackageRules::CompareVersionText(rep->installedPackageVersion,targetVersion):std::nullopt;
            const bool hasUpdate=openGlass?rep&&rep->installed&&
                GlassOpenGlassRelease::PayloadUpdateAvailable(rep->installedPayloadVersion,targetPayloadVersion):msiOrder.value_or(0)<0;
            const bool sameVersionNativeFix=settings&&selectedLocal&&rep->nativeSourceDiffers&&msiOrder==0;
            if (rep&&rep->installed&&!rep->damaged)
                condition=hasUpdate?GlassProducts::ProductCondition::UpdateAvailable:GlassProducts::ProductCondition::Healthy;
            const auto actionCondition=!openGlass&&hasUpdate?GlassProducts::ProductCondition::UpdateAvailable:condition;
            const bool resources=wcscmp(id,L"openglassResources")==0;
            const bool symbols=wcscmp(id,L"symbols64")==0||wcscmp(id,L"symbols32")==0;
            const bool resourcesReady=GlassProducts::ResourcesApplyReady(selection_,os64,resourcesPrerequisiteReady_);
            GlassProducts::Selection pairedSelection{};pairedSelection.openGlass=true;
            // Пара с OpenGlass не ждёт уже известную версию MSI: «Далее» всё равно
            // проверяет пакет. Неизвестная версия установленного MSI — не понижение.
            const bool pairedApply=resources&&(!ogMetadataBlocked_||ogMetadataLocal_)&&GlassProducts::ResourcesApplyReady(pairedSelection,os64,resourcesPrerequisiteReady_)&&
                GlassOpenGlassRelease::CanPlanApply(inspect_.og.installed?inspect_.og.installedPayloadVersion:L"",inspect_.og.remotePayloadVersion);
            const bool packageApplyable=!targetVersion.empty()&&(!rep||!rep->installed||rep->installedPackageVersion.empty()||!VersionOlder(targetVersion,rep->installedPackageVersion));
            const bool applySupported=(!openGlass||!ogMetadataBlocked_||ogMetadataLocal_)&&(openGlass?
                GlassOpenGlassRelease::CanPlanApply(rep&&rep->installed?rep->installedPayloadVersion:L"",targetVersion):
                ((resources&&os64&&targetVersion.empty())||packageApplyable));
            // Missing offers are distinct from a failed catalog request or an installed product.
            // Do not label downgrade/dependency refusals as missing packages.
            const bool packageUnavailable=catalogProduct&&!hidden&&!disabled&&!applySupported&&targetVersion.empty();
            const bool russianUi=PRIMARYLANGID(gLanguage)==LANG_RUSSIAN;
            const bool compatibilityRisk=openGlass&&(checked||!rep||!rep->installed)&&!removing&&GlassOpenGlassRelease::ApplyRisk(windowsBuild,targetVersion);
            const bool legacyWindows=openGlass&&GlassOpenGlassRelease::OlderThan23H2(windowsBuild);
            // Предупреждение продукта не смешивается с зависимостями плана: карточка
            // «Доступные» показывает только текст предложения, зависимости — «Установленные».
            std::wstring offerWarning;
            if(compatibilityRisk) offerWarning=GlassOpenGlassRelease::KnownPublishedReleaseRiskText(russianUi,windowsBuild);
            else if(legacyWindows&&(checked||!rep||!rep->installed)&&!removing)
                offerWarning=GlassOpenGlassRelease::OlderThan23H2RiskText(russianUi);
            std::wstring warning=GlassProductUiPolicy::WarningText(preview.rows[GlassProductUiPolicy::Index(id)].warnings,russianUi,os64);
            const UINT badgeId=ComponentBadgeId(condition);
            // Причины не смешиваются: у обновления своя причина, у повреждений — свои.
            std::wstring reasons=L"[";
            bool firstReason=true;
            if(openGlass&&remotePayloadVersion.empty()) {
                reasons+=JsStringLiteral(Text(IDS_COMP_OG_LATEST_VERSION_UNKNOWN));
                firstReason=false;
            }
            if ((!openGlass&&hasUpdate)||condition==GlassProducts::ProductCondition::UpdateAvailable) {
                if(!firstReason)reasons+=L",";
                reasons+=JsStringLiteral(Text(IDS_INSPECT_VERSION));
                firstReason=false;
            }
            if (condition==GlassProducts::ProductCondition::NotInstalled&&!openGlass&&!resources&&!symbols) {
                if(!firstReason)reasons+=L",";
                // Initial selection is a recommendation, not a mandatory install lock.
                // Returning a pending card to Available must remain an explicit choice.
                reasons+=JsStringLiteral(Text(IDS_COMP_RECOMMENDED));
                firstReason=false;
            } else if (rep && rep->residual) {
                if(!firstReason)reasons+=L",";
                reasons+=JsStringLiteral(Text(IDS_COMP_OG_RESIDUAL));
                if(!rep->residualSafe)reasons+=L","+JsStringLiteral(Text(IDS_COMP_OG_RESIDUAL_UNVERIFIED));
                firstReason=false;
            } else if (rep&&(!openGlass||condition!=GlassProducts::ProductCondition::UpdateAvailable)) for (auto reason : rep->reasons) {
                const UINT reasonId=InspectReasonId(reason);
                if (!reasonId) continue;
                if (!firstReason) reasons+=L",";
                firstReason=false;
                std::wstring reasonText=Text(reasonId);
                if (reason==GlassProductInspect::Reason::RegistryInvalid && !rep->registryValueNames.empty())
                    reasonText+=L": "+rep->registryValueNames;
                reasons+=JsStringLiteral(reasonText);
            }
            if(sameVersionNativeFix) {
                if(!firstReason)reasons+=L",";
                reasons+=JsStringLiteral(Text(IDS_COMP_GS_SAME_VERSION_FIX));
                firstReason=false;
            }
            if(resources&&!resourcesReady) {
                if(!firstReason)reasons+=L",";
                reasons+=JsStringLiteral(Text((selection_.openGlass||selection_.Removes(3)||resourcesPrerequisiteReady_)?IDS_COMP_OGR_SEPARATE:IDS_COMP_OGR_NEEDS_OG));
                firstReason=false;
            }
            if(catalogFailed) {
                if(!firstReason)reasons+=L",";
                reasons+=JsStringLiteral(Text(IDS_COMP_CATALOG_CHECK)+(inspect_.catalogError.empty()?L"":L" "+inspect_.catalogError));
                firstReason=false;
            }
            reasons+=L"]";
            std::wstring description=(desc==IDS_COMP_P64_DESC||desc==IDS_COMP_P32_DESC)?
                GlassProductUiPolicy::PlatformDescription(Text(desc),desc==IDS_COMP_P64_DESC,os64,PRIMARYLANGID(gLanguage)==LANG_RUSSIAN):Text(desc);
            json+=L"{\"id\":"+JsStringLiteral(id)+L",\"title\":"+JsStringLiteral(Text(title))+
                L",\"description\":"+JsStringLiteral(description)+L",\"warning\":"+JsStringLiteral(warning)+L",\"badge\":"+JsStringLiteral(badgeId?Text(badgeId):L"")+
                L",\"installed\":"+((rep&&(rep->installed||rep->residual))?L"true":L"false")+
                L",\"removeSupported\":"+((rep&&(rep->installed||(rep->residual&&rep->residualSafe))&&!disabled&&!hidden)?L"true":L"false")+
                L",\"metadataLocalAvailable\":"+(openGlass&&ogMetadataLocal_?L"true":L"false")+
                L",\"metadataBlocked\":"+(openGlass&&ogMetadataBlocked_?L"true":L"false")+
                L",\"metadataRetrying\":"+(openGlass&&vendorMetadataRetry_==L"openglass"?L"true":L"false")+
                L",\"metadataError\":"+JsStringLiteral(openGlass?inspect_.openGlassDiscoveryError:L"")+
                L",\"catalogBlocked\":"+(catalogFailed?L"true":L"false")+
                L",\"packageUnavailable\":"+(packageUnavailable?L"true":L"false")+
                L",\"catalogError\":"+JsStringLiteral(catalogFailed?inspect_.catalogError:L"")+
                L",\"catalogHint\":"+JsStringLiteral(catalogFailed?Text(IDS_COMP_CATALOG_CHECK):L"")+
                L",\"catalogRetryLabel\":"+JsStringLiteral(catalogFailed?Text(IDS_COMP_CATALOG_RETRY):L"")+
                L",\"catalogRetrying\":"+(catalogRetrying_.load()?L"true":L"false")+
                L",\"compatibilityRisk\":"+(compatibilityRisk?L"true":L"false")+
                L",\"legacyWindows\":"+(legacyWindows?L"true":L"false")+
                L",\"offerWarning\":"+JsStringLiteral(offerWarning)+
                L",\"recommendationEligible\":"+((symbols?!GlassProducts::SymbolsUpdateOffer(rep&&rep->installed,hasUpdate):((openGlass||resources)&&!hasUpdate&&!(resources&&rep&&rep->installed&&rep->damaged)))?L"false":L"true")+
                 L",\"recommended\":"+(sameVersionNativeFix?L"true":L"false")+
                 L",\"nativeSourceCompared\":"+((rep&&rep->nativeSourceCompared)?L"true":L"false")+
                 L",\"nativeSourceDiffers\":"+(sameVersionNativeFix?L"true":L"false")+
                L",\"updateAvailable\":"+(hasUpdate?L"true":L"false")+
                L",\"dependencyMissing\":"+(resources&&!resourcesReady?L"true":L"false")+
                L",\"pairedApplySupported\":"+(pairedApply?L"true":L"false")+
                L",\"applySupported\":"+(applySupported?L"true":L"false")+
                L",\"applyHint\":"+JsStringLiteral(!applySupported&&!openGlass&&(!resources||resourcesReady)?
                    Text(targetVersion.empty()?IDS_COMP_NO_INSTALL_SOURCE:IDS_COMP_SOURCE_VERSION_BLOCKED):resources&&!resourcesReady?
                    Text((selection_.openGlass||selection_.Removes(3)||resourcesPrerequisiteReady_)?IDS_COMP_OGR_SEPARATE:IDS_COMP_OGR_NEEDS_OG):L"")+
                L",\"broken\":"+((rep&&rep->damaged)?L"true":L"false")+
                L",\"installedVersion\":"+JsStringLiteral(rep?rep->installedPackageVersion:L"")+
                L",\"installedPackageVersion\":"+JsStringLiteral(rep?rep->installedPackageVersion:L"")+
                L",\"installedPayloadVersion\":"+JsStringLiteral(rep?rep->installedPayloadVersion:L"")+
                L",\"remotePayloadVersion\":"+JsStringLiteral(remotePayloadVersion)+
                L",\"upstreamUpdateAvailable\":"+((rep&&!rep->installedPayloadVersion.empty()&&!rep->remotePayloadVersion.empty()&&VersionOlder(rep->installedPayloadVersion,rep->remotePayloadVersion))?L"true":L"false")+
                L",\"targetPayloadVersion\":"+JsStringLiteral(targetPayloadVersion)+
                L",\"targetVersion\":"+JsStringLiteral(targetVersion)+
                L",\"remoteVersion\":"+JsStringLiteral(remoteVersion)+
                L",\"attachedPackageVersion\":"+JsStringLiteral(rep?rep->attachedPackageVersion:L"")+
                L",\"attachedPayloadVersion\":"+JsStringLiteral(rep?rep->attachedPayloadVersion:L"")+
                L",\"attachedPackagePath\":"+JsStringLiteral(rep?rep->attachedPackagePath:L"")+
                L",\"selectedPackagePath\":"+JsStringLiteral(rep?rep->selectedPackagePath:L"")+
                L",\"downloadRequired\":"+(DownloadRequiredLocked(catalogIndex>=5?static_cast<std::size_t>(catalogIndex)+1:static_cast<std::size_t>(catalogIndex))?L"true":L"false")+
                L",\"localPackageVersion\":"+JsStringLiteral(rep&&rep->sourceVerified?rep->targetVersion:L"")+
                L",\"packageSize\":"+std::to_wstring(packageSize)+
                 L",\"operation\":"+JsStringLiteral(removing?L"remove":actionCondition==GlassProducts::ProductCondition::NotInstalled?L"install":actionCondition==GlassProducts::ProductCondition::UpdateAvailable?L"update":L"repair")+
                L",\"badgeTone\":"+JsStringLiteral(ComponentBadgeTone(condition))+
                L",\"lockTitle\":"+JsStringLiteral((locked && condition!=GlassProducts::ProductCondition::Healthy)?Text(IDS_COMP_MANDATORY):L"")+
                 L",\"state\":"+JsStringLiteral(Text(removing?IDS_COMP_STATE_REMOVE:ComponentStateId(checked,actionCondition)))+
                L",\"reasons\":"+reasons+
                L",\"checked\":"+(checked?L"true":L"false")+L",\"locked\":"+((locked && condition!=GlassProducts::ProductCondition::Healthy)?L"true":L"false")+
                L",\"disabled\":"+(disabled?L"true":L"false")+
                L",\"hidden\":"+(hidden?L"true":L"false")+L"}";
        };
        const bool sutNeedsSettings=false;
        item(L"x64",IDS_COMP_P64_TITLE,IDS_COMP_P64_DESC,selection_.platform64,false,!os64,&inspect_.x64);
        item(L"x86",IDS_COMP_P32_TITLE,IDS_COMP_P32_DESC,selection_.platform32,false,false,&inspect_.x86);
        item(L"settings64",IDS_COMP_GS64_TITLE,IDS_COMP_GS_DESC,selection_.settings64,false,!os64,&inspect_.settings64);
        item(L"settings32",IDS_COMP_GS32_TITLE,IDS_COMP_GS_DESC,selection_.settings32,false,false,&inspect_.settings32);
        item(L"openglass",IDS_COMP_OG_TITLE,IDS_COMP_OG_DESC,selection_.openGlass,false,!os64,&inspect_.og);
        item(L"openglassResources",IDS_COMP_OGR_TITLE,IDS_COMP_OGR_DESC,selection_.openGlassResources,false,!os64,&inspect_.openGlassResources);
        item(L"symbols64",IDS_COMP_SYMBOLS64_TITLE,IDS_COMP_SYMBOLS_DESC,selection_.symbols64,false,!os64,&inspect_.symbols64);
        item(L"symbols32",IDS_COMP_SYMBOLS32_TITLE,IDS_COMP_SYMBOLS_DESC,selection_.symbols32,false,false,&inspect_.symbols32);
        const auto& sutOffer=inspect_.secureUxOffer;
        const bool sutFile=sutOffer.localVerified&&!sutOffer.localVersion.empty();
        // Current хранит MSI уже установленного SUT. Это не пакет рядом с установщиком.
        // Более новый релиз перекрывает более старый файл, как у остальных продуктов.
        const bool sutReleaseNewer=sutFile&&!sutOffer.releaseVersion.empty()&&VersionOlder(sutOffer.localVersion,sutOffer.releaseVersion);
        const bool sutUseLocal=sutFile&&!sutReleaseNewer;
        const auto& sutTarget=sutUseLocal?sutOffer.localVersion:sutOffer.releaseVersion;
        const auto sutState=secureUxThemeState_;
        const auto sutCondition=ConditionOf(&inspect_.secureUxTheme,installedSelection_.secureUxTheme);
        const bool sutExternal=sutState==GlassInstallUtil::SecureUxThemeState::External;
        const bool sutConflict=sutState==GlassInstallUtil::SecureUxThemeState::Conflict;
        const bool sutUpdate=sutCondition==GlassProducts::ProductCondition::UpdateAvailable;
        const bool sutDamaged=sutCondition==GlassProducts::ProductCondition::Damaged;
        const bool sutDisabled=sutExternal||(sutConflict&&!NoSettingsInstalledLocked()&&!SecureUxRemovalNeedsSettingsUpdateLocked());
        const bool sutChecked=(selection_.secureUxTheme||selection_.secureUxThemeRemove)&&!sutDisabled;
        const UINT sutRemoveReasonId=SecureUxThemeRemovalBlockReasonIdLocked();
        const bool sutRemoveSupported=sutRemoveReasonId==0;
        // SecureUxTheme is a regular selectable product: use the same localized
        // action badge as other products instead of a special "optional add-on" tag.
        // Keep exceptional badges only when an external install/conflict blocks action.
        const UINT sutBadge=sutExternal?IDS_COMP_SUT_BADGE_EXTERNAL:sutConflict?IDS_COMP_SUT_BADGE_CONFLICT:
            ComponentBadgeId(sutCondition);
        const wchar_t* sutTone=sutExternal||sutConflict?L"repair":ComponentBadgeTone(sutCondition);
        const UINT sutStateId=sutExternal?IDS_COMP_SUT_STATE_EXTERNAL:
            sutConflict?IDS_COMP_SUT_STATE_CONFLICT:
            sutUpdate?IDS_INSPECT_VERSION:
            (sutState==GlassInstallUtil::SecureUxThemeState::ActivationPending||sutState==GlassInstallUtil::SecureUxThemeState::DeactivationPending?IDS_COMP_SUT_STATE_PENDING:
            (sutState==GlassInstallUtil::SecureUxThemeState::Active?IDS_COMP_SUT_STATE_ACTIVE:
            (sutChecked?IDS_COMP_SUT_STATE_ENABLE:IDS_COMP_SUT_STATE_OFF)));
        const bool sutRequiresSettings=false;
        // Runtime activity is status, not a product warning. Stock-style reset
        // is automatic removal preparation and must not turn a healthy card yellow.
        std::wstring sutReasons=L"[";
        bool firstSutReason=true;
        if(sutUpdate){sutReasons+=JsStringLiteral(Text(IDS_INSPECT_VERSION));firstSutReason=false;}
        else if(sutDamaged)for(auto reason:inspect_.secureUxTheme.reasons){
            const UINT reasonId=InspectReasonId(reason);if(!reasonId)continue;
            if(!firstSutReason)sutReasons+=L",";firstSutReason=false;
            sutReasons+=JsStringLiteral(Text(reasonId));
        }
        if(sutRequiresSettings){if(!firstSutReason)sutReasons+=L",";sutReasons+=JsStringLiteral(Text(IDS_COMP_SUT_REASON_DEPENDENCY));}
        sutReasons+=L"]";
        json+=L",{\"id\":\"secureUxTheme\",\"title\":"+JsStringLiteral(Text(IDS_COMP_SUT_TITLE))+
            L",\"warning\":"+JsStringLiteral(L"")+
            L",\"description\":"+JsStringLiteral(Text(IDS_COMP_SUT_DESC))+
            L",\"badge\":"+JsStringLiteral(Text(sutBadge))+L",\"badgeTone\":"+JsStringLiteral(sutTone)+
            L",\"installed\":"+(inspect_.secureUxTheme.installed?L"true":L"false")+
            L",\"presenceDetail\":"+JsStringLiteral(inspect_.secureUxThemePresenceDetail)+
            L",\"installedVersion\":"+JsStringLiteral(inspect_.secureUxTheme.installedPackageVersion)+
            L",\"installedPackageVersion\":"+JsStringLiteral(inspect_.secureUxTheme.installedPackageVersion)+
            L",\"targetVersion\":"+JsStringLiteral(sutTarget)+
            L",\"targetVersionKind\":"+JsStringLiteral(sutUseLocal?L"msi":L"release")+
            L",\"attachedPackageVersion\":"+JsStringLiteral(sutOffer.attachedVersion)+
            L",\"attachedPackagePath\":"+JsStringLiteral(sutOffer.attachedPath)+
            L",\"selectedPackagePath\":"+JsStringLiteral(sutUseLocal?sutOffer.localPath:L"")+
            L",\"downloadRequired\":"+(DownloadRequiredLocked(5)?L"true":L"false")+
            L",\"localPackageVersion\":"+JsStringLiteral(sutOffer.attachedVersion)+
            L",\"remoteVersion\":"+JsStringLiteral(sutOffer.releaseVersion)+
            L",\"releaseTag\":"+JsStringLiteral(sutOffer.releaseTag)+
            L",\"packageSize\":"+std::to_wstring(sutUseLocal?sutOffer.localSize:sutOffer.releaseSize)+
            L",\"broken\":"+(inspect_.secureUxTheme.damaged?L"true":L"false")+
            L",\"metadataLocalAvailable\":"+(sutMetadataLocal_?L"true":L"false")+
            L",\"metadataBlocked\":"+(sutMetadataBlocked_?L"true":L"false")+
            L",\"metadataRetrying\":"+(vendorMetadataRetry_==L"secureUxTheme"?L"true":L"false")+
            L",\"catalogRetrying\":"+(catalogRetrying_.load()?L"true":L"false")+
            L",\"metadataError\":"+JsStringLiteral(inspect_.secureUxDiscoveryError)+
            L",\"applySupported\":"+(inspect_.secureUxTheme.installed||(sutMetadataBlocked_&&!sutMetadataLocal_)?L"false":L"true")+
            L",\"removalDependencyId\":"+JsStringLiteral(os64?L"settings64":L"settings32")+
            L",\"removalDependencyRequired\":"+(SecureUxRemovalNeedsSettingsUpdateLocked()?L"true":L"false")+
            L",\"removalWithoutSettings\":"+(NoSettingsInstalledLocked()?L"true":L"false")+
            L",\"removeSupported\":"+(sutRemoveSupported?L"true":L"false")+
            L",\"removeBlockedReason\":"+JsStringLiteral(inspect_.secureUxTheme.installed&&sutRemoveReasonId?Text(sutRemoveReasonId):L"")+
            L",\"operation\":"+JsStringLiteral(selection_.secureUxThemeRemove?L"remove":sutCondition==GlassProducts::ProductCondition::NotInstalled?L"install":sutUpdate?L"update":L"repair")+
            L",\"state\":"+JsStringLiteral(Text(selection_.secureUxThemeRemove?IDS_COMP_SUT_STATE_REMOVE:sutStateId))+L",\"reasons\":"+sutReasons+
            L",\"checked\":"+(sutChecked?L"true":L"false")+
            L",\"locked\":false,\"disabled\":"+(sutDisabled?L"true":L"false")+L",\"hidden\":false}";
        return json+L"]";
    }
    std::wstring LaunchCardsJson() const {
        std::wstring json=L"[";
        auto add=[&](UINT titleId,int threshold) {
            if (json.size()>1) json+=L",";
            const bool ready=progressValue_>=threshold;
            const auto label=Text(ready?IDS_LAUNCH_CARD_READY:IDS_LAUNCH_CARD_STARTING);
            json+=L"{\"title\":"+JsStringLiteral(Text(titleId))+L",\"sub\":"+JsStringLiteral(label)+
                L",\"ready\":"+(ready?L"true":L"false")+L"}";
        };
        if (selection_.platform64) add(IDS_LAUNCH_CARD_GLASS64,9500);
        if (selection_.platform32) add(IDS_LAUNCH_CARD_GLASS32,9750);
        if (selection_.openGlass) add(IDS_LAUNCH_CARD_OG,9900);
        else if (selection_.glassSettings) add(IDS_LAUNCH_CARD_SETTINGS,9900);
        return json+L"]";
    }
    // Windows 11 x64 only, and only while Windows does not yet trust the author
    // certificate: a trusted signer needs no page, Windows 10 has no compact menu,
    // and an unsigned (developer) build has nothing to offer. Queried once.
    bool CertificatePageApplies() {
        if (!selection_.platform64 && !selection_.platform32) return false;
        if (!GlassInstallUtil::IsOs64Bit() || !GlassInstallUtil::IsWindows11OrGreater()) return false;
        if (!certQueried_) {
            certQueried_=true;
            certSigner_=QuerySelfSignerInfo();
            // Recommended choice is preselected; the user can decline on the page.
            if (certSigner_.present && !certSigner_.trusted) selection_.trustSigner=true;
        }
        return certSigner_.present && !certSigner_.trusted;
    }
    std::wstring CertificateJson() {
        const bool applies=CertificatePageApplies();
        return L"{\"applies\":"+std::wstring(applies?L"true":L"false")+
            L",\"install\":"+(selection_.trustSigner?L"true":L"false")+
            L",\"subject\":"+JsStringLiteral(certSigner_.subject)+
            L",\"thumbprint\":"+JsStringLiteral(certSigner_.thumbprint)+
            L",\"validity\":"+JsStringLiteral(certSigner_.validity)+L"}";
    }
    std::wstring FinishWarningsJson() const {
        std::wstring json=L"[";
        for (const auto& warning:finishWarnings_) {
            if (json.size()>1) json+=L",";
            json+=L"{\"title\":"+JsStringLiteral(warning.title)+L",\"detail\":"+JsStringLiteral(warning.detail)+L"}";
        }
        return json+L"]";
    }
    std::array<bool,9> DownloadSelection() const {
        const bool os64=GlassInstallUtil::IsOs64Bit();
        return {{os64&&selection_.platform64&&!selection_.Removes(0),selection_.platform32&&!selection_.Removes(1),
            selection_.Settings64(os64)&&!selection_.Removes(2),selection_.Settings32(os64)&&!selection_.Removes(5),
            os64&&selection_.openGlass&&!selection_.Removes(3),selection_.secureUxTheme&&!selection_.secureUxThemeRemove,os64&&selection_.openGlassResources&&!selection_.Removes(6),os64&&selection_.symbols64&&!selection_.Removes(7),selection_.symbols32&&!selection_.Removes(8)}};
    }
    bool DownloadsReady() const {return SimulationBuild()||downloads_.Ready(DownloadSelection());}
    void ReconcileDownloads() {
        if(SimulationBuild()||DebugDemoLocksControls()||!controlsReady_)return;
        if(page_==Page::Components&&downloadContinuePending_&&inspectReady_.load(std::memory_order_acquire)) {
            downloads_.Reconcile(DownloadSelection(),releaseCatalog_);
            SetTimer(window,kProductDownloadTimer,200,nullptr);
        } else if(page_==Page::License) {
            downloads_.Reconcile({},releaseCatalog_);
            KillTimer(window,kProductDownloadTimer);
        }
    }
    void UpdateDownloadProgress() {
        std::uint64_t total=0,received=0;bool ready=true,unknown=false;
        if(page_==Page::Checking) {
            total=setupDownloadTotal_.load();received=setupDownloadBytes_.load();
            ready=false;unknown=!total;
        }else {
            const auto selected=DownloadSelection();
            for(std::size_t i=0;i<selected.size();++i)if(selected[i]) {
                const auto& job=downloads_.jobs[i];
                if(!job){unknown=true;ready=false;continue;}
                const bool finished=job->done.load(std::memory_order_acquire);
                const bool done=finished&&job->ok;
                const auto size=job->total.load();total+=size;
                received+=done?size:(std::min)(size,job->bytes.load());
                unknown|=!size&&!finished;ready&=done;
            }
        }
        progressMarquee_=unknown;
        marqueePhase_=static_cast<double>(GetTickCount64()%kMarqueePeriodMs)/kMarqueePeriodMs;
        progressValue_=displayProgress_=progressTarget_=ready?10000:total?
            static_cast<int>((std::min<std::uint64_t>)(9900,received*10000/total)):0;
        percent_=WizardProgress::Percent(progressValue_);
        ShowContentControls();InvalidateRect(progress_,nullptr,FALSE);InvalidateFooter();
    }
    // Вызывающий не держит inspectMutex_. Локальный снимок более старого кэша не закрывает серверный MSI.
    [[nodiscard]] bool ServerMsiNeedsTransfer() const {
        if(SimulationBuild()||!inspectReady_.load(std::memory_order_acquire))return false;
        const auto selected=DownloadSelection();
        std::lock_guard<std::mutex> lock(inspectMutex_);
        for(std::size_t i=0;i<selected.size();++i) {
            if(!CatalogMsiSlot(i)||!selected[i]||!DownloadRequiredLocked(i))continue;
            const auto& job=downloads_.jobs[i];
            const bool downloaded=job&&job->done.load(std::memory_order_acquire)&&job->ok&&!job->cancel.load()&&job->network.load(std::memory_order_acquire);
            if(!downloaded)return true;
        }
        return false;
    }
    void DiscardUnsatisfiedServerJobs() {
        const auto selected=DownloadSelection();
        std::lock_guard<std::mutex> lock(inspectMutex_);
        for(std::size_t i=0;i<selected.size();++i) {
            if(!CatalogMsiSlot(i)||!selected[i]||!DownloadRequiredLocked(i))continue;
            const auto& job=downloads_.jobs[i];
            if(job&&!job->network.load(std::memory_order_acquire))downloads_.Discard(i);
        }
    }
    void RequestComponentContinue() {
        // Downloads can finish while consent is still missing. Do not leave Apply
        // as a click that returns before the license page.
        if(!accepted_) {
            InstallLog::Line(L"Apply refused: license has not been accepted");
            SetPage(Page::License);
            return;
        }
        if(!ComponentsReady())return;
        // Apply starts preparation. A transfer waits for another Apply after the
        // files are ready. Packages already on disk continue on this Apply.
        // A finished local snapshot is not enough when the selected MSI is only on the server.
        if(!DownloadsReady()||ServerMsiNeedsTransfer()) {
            DiscardUnsatisfiedServerJobs();
            // Нужна сеть — запомнить выбор: при отмене следующий запуск подхватит скачанное.
            if(!GlassDownloadCache::WriteSelection(DownloadSelection()))
                InstallLog::Line(L"Download cache: cannot save product selection");
            serverDownloadDeferred_=false;
            downloadContinuePending_=true;
            ReconcileDownloads();UpdateDownloadProgress();
            SyncWebViewState();
            EnableWindow(next_,ComponentsReady());
            UpdateNextText();
            return;
        }
        downloadContinuePending_=false;
        serverDownloadDeferred_=false;
        KillTimer(window,kProductDownloadTimer);
        if(CertificatePageApplies())SetPage(Page::Certificate);else StartInstallation();
    }
    void NoteDownloadsPrepared() {
        if(!downloadContinuePending_||page_!=Page::Components||!DownloadsReady())return;
        if(ServerMsiNeedsTransfer()) {
            InstallLog::Line(L"Selected MSI is only on the server; download stays on the product page");
            DiscardUnsatisfiedServerJobs();
            downloadContinuePending_=false;
            serverDownloadDeferred_=true;
            KillTimer(window,kProductDownloadTimer);
            UpdateNextText();
            EnableWindow(next_,!failurePending_&&!DebugDemoLocksControls()&&ComponentsReady());
            UpdateDownloadProgress();
            SyncWebViewState();
            return;
        }
        downloadContinuePending_=false;
        serverDownloadDeferred_=false;
        KillTimer(window,kProductDownloadTimer);
        const auto selected=DownloadSelection();
        bool transferred=false;
        for(std::size_t i=0;i<selected.size();++i)
            transferred|=selected[i]&&downloads_.jobs[i]&&downloads_.jobs[i]->network.load(std::memory_order_acquire);
        if(transferred) {
            // Скачанное теперь локально: кнопка становится «Выполнить» и ждёт нажатия.
            InstallLog::Line(L"Product preparation finished; installation waits for Execute");
            if(!GlassDownloadCache::WriteSelection(selected))InstallLog::Line(L"Download cache: cannot save product selection");
            UpdateNextText();
            EnableWindow(next_,!failurePending_&&!DebugDemoLocksControls()&&ComponentsReady());
            UpdateDownloadProgress();
            return;
        }
        // Всё уже было на диске: «Выполнить» нажата один раз — установка продолжается.
        // Выбор пишется и здесь: прерванная установка должна восстановиться без новой загрузки.
        InstallLog::Line(L"Selected packages are already local; installation continues");
        if(!GlassDownloadCache::WriteSelection(selected))InstallLog::Line(L"Download cache: cannot save product selection");
        if(CertificatePageApplies())SetPage(Page::Certificate);else StartInstallation();
    }
    std::wstring NativeDownloadSummary() const {
        if(SimulationBuild())return {};
        unsigned count=0,ready=0,failed=0;std::uint64_t total=0,received=0;
        for(const auto& job:downloads_.jobs)if(job&&!job->cancel.load()) {
            ++count;const bool done=job->done.load(std::memory_order_acquire);
            if(done){if(job->ok)++ready;else ++failed;}
            const auto size=job->total.load();total+=size;
            received+=(done&&job->ok)?size:(std::min)(size,job->bytes.load());
        }
        if(!count)return {};
        if(failed)return Text(IDS_DOWNLOAD_PREPARE_FAILED);
        if(count==ready)return Text(IDS_DOWNLOAD_PACKAGES_READY);
        const auto percent=total?(std::min<std::uint64_t>)(99,received*100/total):0;
        return Text(IDS_DOWNLOAD_PROGRESS_PREFIX)+std::to_wstring(percent)+L"% ("+std::to_wstring(ready)+L"/"+std::to_wstring(count)+L")";
    }
    std::wstring DownloadsJson() const {
        static constexpr const wchar_t* ids[]={L"x64",L"x86",L"settings64",L"settings32",L"openglass",L"secureUxTheme",L"openglassResources",L"symbols64",L"symbols32"};
        std::wstring result=L"[";
        for(std::size_t i=0;i<downloads_.jobs.size();++i)if(const auto& job=downloads_.jobs[i]) {
            if(job->cancel.load())continue;
            if(result.size()>1)result+=L",";
            const bool done=job->done.load(std::memory_order_acquire);
            const auto total=job->total.load(),bytes=job->bytes.load();
            const wchar_t* phase=done?(job->ok?L"ready":L"error"):(total&&bytes>=total?L"verifying":bytes?L"downloading":L"preparing");
            result+=L"{\"id\":"+JsStringLiteral(ids[i])+L",\"phase\":"+JsStringLiteral(phase)+
                L",\"bytes\":"+std::to_wstring(bytes)+L",\"total\":"+std::to_wstring(total)+
                L",\"network\":"+(job->network.load()?L"true":L"false")+
                L",\"elapsedMs\":"+std::to_wstring(GetTickCount64()-job->started)+
                L",\"error\":"+JsStringLiteral(done?job->error:L"")+L"}";
        }
        return result+L"]";
    }
    void SyncWebViewState() {
        SyncUnlockAnimation();
        ReconcileDownloads();
        // Подпись зависит от сверки загрузок выше; WebView для неё не нужен.
        if (controlsReady_ && (page_==Page::Components || page_==Page::Certificate)) UpdateNextText();
        if (!webReady_ || !webBridgeReady_) return;
        // init несёт текст EULA, известный только после старта; до него страница сама держит 'loading'.
        if (webState_.NeedsInit() && startupPending_) {
            // The full init contains EULA and inventory; send only locale early.
            (void)web_.PostJson((std::wstring(L"{\"type\":\"setup-loading\",\"locale\":\"")+
                (PRIMARYLANGID(gLanguage)==LANG_RUSSIAN?L"ru":L"en")+L"\"}").c_str());
            return;
        }
        if (webState_.NeedsInit()) {
            const UINT doneBodyId=SimulationBuild()?IDS_DONE_BODY_DEMO:IDS_DONE_BODY;
            const UINT doneNoteId=SimulationBuild()?IDS_DONE_NOTE_DEMO:IDS_DONE_NOTE;
            std::wstring labels=L"{\"brand\":"+JsStringLiteral(Text(IDS_BRAND))+
                L",\"licenseTitle\":"+JsStringLiteral(Text(IDS_EULA_TITLE))+
                L",\"licenseIntro\":"+JsStringLiteral(Text(IDS_EULA_BODY))+
                L",\"licenseAccept\":"+JsStringLiteral(Text(IDS_ACCEPT))+
                L",\"updateTag\":"+JsStringLiteral(Text(IDS_UPDATE_TAG))+
                L",\"updateTitle\":"+JsStringLiteral(Text(IDS_UPDATE_TITLE))+
                L",\"updateReady\":"+JsStringLiteral(Text(IDS_UPDATE_READY))+
                L",\"updateCurrentLabel\":"+JsStringLiteral(Text(IDS_UPDATE_CURRENT))+
                L",\"updateLatestLabel\":"+JsStringLiteral(Text(IDS_UPDATE_LATEST))+
                L",\"conflictsTag\":"+JsStringLiteral(Text(IDS_CONFLICTS_TAG))+
                L",\"conflictsTitle\":"+JsStringLiteral(Text(IDS_CONFLICTS_TITLE))+
                L",\"conflictsBody\":"+JsStringLiteral(Text(IDS_CONFLICTS_BODY))+
                L",\"conflictsInstructions\":"+JsStringLiteral(Text(IDS_CONFLICTS_INSTRUCTIONS))+
                L",\"doneTag\":"+JsStringLiteral(Text(IDS_DONE_TAG))+
                L",\"doneTitle\":"+JsStringLiteral(Text(IDS_DONE_TITLE))+
                L",\"doneBody\":"+JsStringLiteral(Text(doneBodyId))+
                L",\"doneNote\":"+JsStringLiteral(Text(doneNoteId))+
                L",\"doneReady\":"+JsStringLiteral(Text(IDS_DONE_READY))+
                L",\"doneWarnTag\":"+JsStringLiteral(Text(IDS_DONE_WARN_TAG))+
                L",\"doneWarnTitle\":"+JsStringLiteral(Text(IDS_DONE_WARN_TITLE))+
                L",\"doneWarnBody\":"+JsStringLiteral(Text(SimulationBuild()?IDS_DONE_BODY_DEMO:IDS_DONE_WARN_BODY))+
                L",\"doneWarnLabel\":"+JsStringLiteral(Text(IDS_DONE_WARN_LABEL))+
                L",\"errorTag\":"+JsStringLiteral(Text(IDS_ERROR_TAG))+
                L",\"errorTitle\":"+JsStringLiteral(Text(IDS_ERROR_TITLE))+
                L",\"errorBody\":"+JsStringLiteral(Text(IDS_ERROR_BODY))+
                L",\"errorDetails\":"+JsStringLiteral(Text(IDS_ERROR_DETAILS))+
                L",\"errorCopy\":"+JsStringLiteral(Text(IDS_COPY))+
                L",\"closeApplicationsTitle\":"+JsStringLiteral(Text(IDS_CLOSE_APPLICATIONS_TITLE))+
                L",\"settingsCloseBody\":"+JsStringLiteral(Text(IDS_HOLD_SETTINGS_BODY))+
                L",\"errorNote\":"+JsStringLiteral(Text(IDS_ERROR_LOG_HINT))+
                L",\"compTag\":"+JsStringLiteral(Text(IDS_COMP_TAG))+
                L",\"compTitle\":"+JsStringLiteral(Text(IDS_COMP_TITLE))+
                L",\"compIntro\":"+JsStringLiteral(Text(IDS_COMP_INTRO))+
                L",\"certTag\":"+JsStringLiteral(Text(IDS_CERT_TAG))+
                L",\"certTitle\":"+JsStringLiteral(Text(IDS_CERT_TITLE))+
                L",\"certIntro\":"+JsStringLiteral(Text(IDS_CERT_INTRO))+
                L",\"certInstallTitle\":"+JsStringLiteral(Text(IDS_CERT_OPT_INSTALL_TITLE))+
                L",\"certInstallDesc\":"+JsStringLiteral(Text(IDS_CERT_OPT_INSTALL_DESC))+
                L",\"certSkipTitle\":"+JsStringLiteral(Text(IDS_CERT_OPT_SKIP_TITLE))+
                L",\"certSkipDesc\":"+JsStringLiteral(Text(IDS_CERT_OPT_SKIP_DESC))+
                L",\"certDetailsLabel\":"+JsStringLiteral(Text(IDS_CERT_DETAILS_LABEL))+
                L",\"certSubjectLabel\":"+JsStringLiteral(Text(IDS_CERT_DETAIL_SUBJECT))+
                L",\"certThumbprintLabel\":"+JsStringLiteral(Text(IDS_CERT_DETAIL_THUMBPRINT))+
                L",\"certValidityLabel\":"+JsStringLiteral(Text(IDS_CERT_DETAIL_VALIDITY))+
                L",\"certStoreLabel\":"+JsStringLiteral(Text(IDS_CERT_DETAIL_STORE))+
                L",\"certStore\":"+JsStringLiteral(L"LocalMachine\\TrustedPeople")+
                L",\"confirmTag\":"+JsStringLiteral(Text(IDS_CONFIRM_CANCEL_TAG))+
                L",\"confirmTitle\":"+JsStringLiteral(Text(IDS_CONFIRM_CANCEL_TITLE))+
                L",\"confirmBody\":"+JsStringLiteral(Text(IDS_CONFIRM_CANCEL_BODY))+
                L",\"confirmNote\":"+JsStringLiteral(Text(IDS_CONFIRM_CANCEL_NOTE))+
                L",\"cancelledTag\":"+JsStringLiteral(Text(IDS_CANCELLED_TAG))+
                L",\"cancelledTitle\":"+JsStringLiteral(Text(IDS_CANCELLED_TITLE))+
                L",\"cancelledBody\":"+JsStringLiteral(Text(IDS_CANCELLED_BODY))+
                L",\"launchTag\":"+JsStringLiteral(Text(IDS_LAUNCH_TAG))+
                L",\"launchTitle\":"+JsStringLiteral(Text(IDS_LAUNCH_TITLE))+
                L",\"launchBody\":"+JsStringLiteral(Text(IDS_LAUNCH_BODY))+
                L",\"launchSubstatus\":"+JsStringLiteral(Text(IDS_LAUNCH_SUBSTATUS))+L"}";
            const std::wstring init=L"{\"type\":\"init\",\"locale\":"+
                JsStringLiteral(PRIMARYLANGID(gLanguage)==LANG_RUSSIAN?L"ru":L"en")+
                L",\"eula\":"+JsStringLiteral(eulaText_)+L",\"ui\":"+labels+L"}";
            if (!webState_.SendInit(web_,init)) return;
        }
        const auto unlock=installEngine_.ActiveUnlock();
        std::wstring json=L"{\"type\":\"state\",\"page\":"+JsStringLiteral(WebPageName(unlock))+
            L",\"downloads\":"+DownloadsJson()+
            L",\"accepted\":"+(accepted_?L"true":L"false")+
            L",\"platformVersion\":"+JsStringLiteral(platformVersion_)+
            L",\"checkingProducts\":"+((controllerCheckHandled_||IsControllerChild())?L"true":L"false")+
            L",\"checkingStatus\":"+JsStringLiteral(checkingStatus_)+
            L",\"conflicts\":"+ConflictsJson()+
            L",\"errorReason\":"+JsStringLiteral(errorReason_)+
            L",\"errorRecovery\":"+(errorRecoverable_?L"true":L"false")+
            L",\"errorTag\":"+JsStringLiteral(errorRecoverable_?Text(IDS_SETUP_NET_TAG):L"")+
            L",\"errorTitle\":"+JsStringLiteral(errorRecoverable_?Text(IDS_SETUP_NET_TITLE):L"")+
            L",\"errorBody\":"+JsStringLiteral(errorRecoverable_?Text(IDS_SETUP_NET_BODY):L"")+
            L",\"finishWarnings\":"+FinishWarningsJson()+
            L",\"cancellationIsRemoval\":"+((selection_.removeMask||selection_.secureUxThemeRemove)?L"true":L"false")+
            L",\"cancelledDetail\":"+JsStringLiteral(cancelledDetail_)+
            L",\"status\":"+JsStringLiteral(installStatusLine_)+
            L",\"percent\":"+std::to_wstring(percent_)+
            L",\"progress\":"+std::to_wstring(WizardProgress::ClampUnits(progressValue_))+
            L",\"marquee\":"+(progressMarquee_?L"true":L"false")+
            L",\"settingsClose\":"+(page_==Page::SettingsBusy?L"true":L"false")+
            L",\"unlockActive\":"+((page_==Page::Installing && unlock!=WizardUnlock::Phase::None &&
                installEngine_.UnlockAnimationVisible())?L"true":L"false")+
            L",\"monitorRisk\":"+(installEngine_.CurrentHold()==InstallEngine::HoldKind::MissingHelper?L"true":L"false")+
            L",\"monitorRiskTitle\":"+JsStringLiteral(Text(IDS_NATIVE_RISK_TITLE))+
            L",\"monitorRiskBody\":"+JsStringLiteral(Text(IDS_NATIVE_RISK_BODY))+
            L",\"holdReport\":"+JsStringLiteral(holdReport_)+
#ifdef _DEBUG
            L",\"demoTour\":"+(debugDemoActive_?L"true":L"false")+
#else
            L",\"demoTour\":false"+
#endif
            L",\"maintenance\":"+(MaintenanceUi()?L"true":L"false")+
            L",\"cleanupBody\":"+JsStringLiteral(FullCleanupText())+
            L",\"cleanupUserData\":"+(selection_.cleanupUserData?L"true":L"false")+
            L",\"cleanupOpenGlassConfig\":"+(selection_.cleanupOpenGlassConfig?L"true":L"false")+
            L",\"cleanupPlatformEligible\":"+(cleanupPlatformEligible_?L"true":L"false")+
            L",\"cleanupOgEligible\":"+(cleanupOgEligible_?L"true":L"false")+
            L",\"componentsLoading\":"+(inspectReady_.load(std::memory_order_acquire)?L"false":L"true")+
            L",\"components\":"+ComponentsJson()+
            L",\"componentsWarning\":"+JsStringLiteral(ComponentWarnings())+
            L",\"certificate\":"+CertificateJson()+
            L",\"launchCards\":"+LaunchCardsJson()+L"}";
        webState_.SendState(web_,std::move(json));
    }
    void FocusPage() {
        if (suppressFooterButtons_) return;
        if (page_==Page::ConfirmCancel) { SetFocus(back_); return; }
        if (webReady_ && (page_==Page::License || page_==Page::Components || page_==Page::Certificate)) { SetFocus(webHost_); return; }
        SetFocus(page_==Page::ModulesBusy || page_==Page::ProcessesStuck || page_==Page::SettingsBusy || page_==Page::Conflicts ? next_ :
                 page_==Page::Checking ? cancel_ :
                 page_==Page::License && !accepted_ ? accept_ :
                 page_==Page::Installing ? cancel_ : next_);
    }
    void PrintControl(HDC dc, HWND control) {
        RECT r{}; GetWindowRect(control,&r);
        MapWindowPoints(nullptr,window,reinterpret_cast<POINT*>(&r),2);
        const int saved=SaveDC(dc);
        SetViewportOrgEx(dc,r.left,r.top,nullptr);
        IntersectClipRect(dc,0,0,r.right-r.left,r.bottom-r.top);
        // No PRF_CHECKVISIBLE: destination controls stay hidden during the fade.
        SendMessageW(control,WM_PRINT,reinterpret_cast<WPARAM>(dc),
                     PRF_CLIENT | PRF_NONCLIENT | PRF_ERASEBKGND | PRF_CHILDREN);
        RestoreDC(dc,saved);
    }
    void BeginTransition() {
        BOOL enabled=TRUE;
        SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION,0,&enabled,0);
        if (!enabled) return;
        HDC dc=GetDC(window);
        const bool allocated=fadeFrame_.Ensure(dc,Scale(kWidth),Scale(kContentHeight));
        ReleaseDC(window,dc);
        if (!allocated) return;
        // Fade in the complete destination page, including a snapshot of native controls.
        // We never try to PrintWindow the GPU-rendered WebView2 surface.
        RenderContent(fadeFrame_.dc);
        if (page_==Page::License) {
            PrintControl(fadeFrame_.dc,eula_);
            PrintControl(fadeFrame_.dc,accept_);
        }
        fadeStarted_=GetTickCount64();
        transitioning_=true;
        if (!SetTimer(window,kFadeTimer,15,nullptr)) transitioning_=false;
    }
    void EndTransition() {
        if (!transitioning_) return;
        KillTimer(window,kFadeTimer);
        transitioning_=false;
        ShowContentControls();
        EnableWindow(back_,!DebugDemoLocksControls());
        EnableWindow(next_,!DebugDemoLocksControls() && !failurePending_ && (page_!=Page::License || accepted_) && ComponentsReady());
        FocusPage();
        InvalidateContent();
    }
    // Признак downloadRequired карточки: проверенного пакета целевой версии нет на диске.
    // Слоты — как у DownloadSelection (5 — SecureUxTheme). Вызывающий держит inspectMutex_.
    [[nodiscard]] bool DownloadRequiredLocked(std::size_t slot) const noexcept {
        try {
            if(slot==4)return true; // OpenGlass: файл апстрима всегда готовится заново
            if(slot==5) {
                const auto& offer=inspect_.secureUxOffer;
                const bool file=offer.localVerified&&!offer.localVersion.empty();
                const bool releaseNewer=file&&!offer.releaseVersion.empty()&&VersionOlder(offer.localVersion,offer.releaseVersion);
                return !(file&&!releaseNewer);
            }
            if(slot>8)return false;
            const GlassProductInspect::ProductReport& rep=slot==0?inspect_.x64:slot==1?inspect_.x86:
                slot==2?inspect_.settings64:slot==3?inspect_.settings32:slot==7?inspect_.symbols64:slot==8?inspect_.symbols32:inspect_.openGlassResources;
            std::wstring target=rep.targetVersion;
            const auto& asset=releaseCatalog_.products[slot>=6?slot-1:slot];
            if(asset&&asset->downloadable) {
                const auto& v=asset->version.parts;
                const auto remote=std::to_wstring(v[0])+L"."+std::to_wstring(v[1])+L"."+std::to_wstring(v[2])+L"."+std::to_wstring(v[3]);
                if(target.empty()||VersionOlder(target,remote))target=remote;
            }
            const bool selectedLocal=rep.sourceVerified&&target==rep.targetVersion;
            return !target.empty()&&!selectedLocal;
        }catch(...){return true;} // неизвестно — считаем, что нужна сеть
    }
    // «Применить» — выбранному продукту ещё нужна загрузка с сервера.
    // «Выполнить» — всё уже на диске: лежало рядом, в кэше загрузок или только что скачано;
    // также для удаления и обслуживания без установки.
    [[nodiscard]] UINT ProductApplyTextId() const noexcept {
        if(SimulationBuild()||!inspectReady_.load(std::memory_order_acquire))return IDS_APPLY;
        const auto selected=DownloadSelection();
        std::lock_guard<std::mutex> lock(inspectMutex_);
        for(std::size_t i=0;i<selected.size();++i) {
            if(!selected[i]||!DownloadRequiredLocked(i))continue;
            const auto& job=downloads_.jobs[i];
            // OpenGlass is staged again even from a local file. A catalog/vendor MSI still needs the server transfer.
            const bool prepared=job&&job->done.load(std::memory_order_acquire)&&job->ok&&!job->cancel.load()&&
                (i==4||job->network.load(std::memory_order_acquire));
            if(!prepared)return IDS_APPLY;
        }
        return IDS_EXECUTE;
    }
    // Единственный источник подписи next_: SetPage, правка плана, готовность загрузок.
    // Не const: CertificatePageApplies лениво опрашивает подпись (certQueried_).
    [[nodiscard]] UINT NextTextId() noexcept {
        if(RecoveryPage())return IDS_SETUP_NET_RETRY;
        const bool terminal=page_==Page::Complete || page_==Page::Cancelled || page_==Page::Error;
        return page_==Page::FullCleanup?IDS_APPLY:
            page_==Page::ConfirmCancel?IDS_CONFIRM_ABORT:
            page_==Page::Conflicts?IDS_RECHECK_CONFLICTS:
            page_==Page::Components?(CertificatePageApplies()?IDS_NEXT:ProductApplyTextId()):
            page_==Page::Certificate?ProductApplyTextId():
            terminal?IDS_FINISH:
            page_==Page::SettingsBusy?IDS_HOLD_RETRY:
            page_==Page::ModulesBusy?(installEngine_.HoldRiskOnly()?IDS_CONTINUE_RISK:IDS_HOLD_RETRY):
            page_==Page::ProcessesStuck?IDS_UNLOCK:IDS_NEXT;
    }
    void UpdateNextText() {
        if(!next_)return;
        const std::wstring text=Text(NextTextId());
        wchar_t current[64]{};
        GetWindowTextW(next_,current,static_cast<int>(std::size(current)));
        if(text!=current)SetWindowTextW(next_,text.c_str()); // без лишней перерисовки
    }
    [[nodiscard]] bool HasSelectedComponent() const noexcept {
        return selection_.removeMask || selection_.platform64 || selection_.platform32 || selection_.glassSettings || selection_.openGlass || selection_.secureUxTheme || selection_.secureUxThemeRemove || selection_.openGlassResources || selection_.symbols64 || selection_.symbols32;
    }
    // «Установить» доступен, когда анализ завершён и есть выбранные продукты.
    [[nodiscard]] bool ComponentsReady() const noexcept {
        return (page_!=Page::Components && page_!=Page::Certificate) || ((!downloadContinuePending_||DownloadsReady()) && inspectReady_.load(std::memory_order_acquire) && HasSelectedComponent() &&
            !(selection_.openGlass&&ogMetadataBlocked_&&!ogMetadataLocal_) && !(selection_.secureUxTheme&&sutMetadataBlocked_&&!sutMetadataLocal_) &&
            OpenGlassApplyPlanSupported() &&
            GlassProducts::ResourcesPlanReady(selection_,GlassInstallUtil::IsOs64Bit(),resourcesPrerequisiteReady_) &&
            !(selection_.removeMask && selection_.secureUxTheme));
    }
    // Кэш загрузок прошлого запуска (ProgramData\Packages\GlassPlatform\Downloads).
    // Один раз за процесс, после публикации каталога и до загрузок этой сессии.
    // Актуальный проверенный файл остаётся локальным источником. Устаревший файл
    // удаляется, но продукт прерванного плана остаётся выбранным и ждёт загрузку.
    // Установленная версия новее скачанной или новее текущего предложения — не выбирать.
    void RestoreDownloadCache() noexcept {
        if(downloadCacheChecked_||SimulationBuild())return;
        downloadCacheChecked_=true;
        try {
            GlassDownloadCache::Manifest manifest;
            if(!GlassDownloadCache::ReadManifest(manifest))return;
            if(manifest.entries.empty()&&!manifest.hasSelection)return;
            std::array<bool,9> current{},catalogKnown{},aheadOfCache{},aheadOfOffer{},saved{};
            if(manifest.hasSelection)saved=manifest.selection;
            {
                std::lock_guard<std::mutex> lock(inspectMutex_);
                const auto reportOf=[&](std::size_t slot)->const GlassProductInspect::ProductReport* {
                    if(slot==0)return &inspect_.x64;
                    if(slot==1)return &inspect_.x86;
                    if(slot==2)return &inspect_.settings64;
                    if(slot==3)return &inspect_.settings32;
                    if(slot==4)return &inspect_.og;
                    if(slot==5)return &inspect_.secureUxTheme;
                    if(slot==6)return &inspect_.openGlassResources;
                    if(slot==7)return &inspect_.symbols64;
                    if(slot==8)return &inspect_.symbols32;
                    return nullptr;
                };
                const auto installedOf=[&](std::size_t slot)->std::wstring {
                    const auto* rep=reportOf(slot);
                    if(!rep)return {};
                    return slot==4?rep->installedPayloadVersion:rep->installedPackageVersion;
                };
                const auto offerOf=[&](std::size_t slot)->std::wstring {
                    if(slot==4)return GlassOpenGlassRelease::OfferedVersion(inspect_.og.remotePayloadVersion,
                        inspect_.og.sourceVerified,inspect_.og.targetPayloadVersion);
                    if(slot==5) {
                        const auto& offer=inspect_.secureUxOffer;
                        if(!offer.releaseVersion.empty()&&(offer.localVersion.empty()||VersionOlder(offer.localVersion,offer.releaseVersion)))
                            return offer.releaseVersion;
                        return offer.localVersion;
                    }
                    const auto* rep=reportOf(slot);
                    std::wstring target=rep?rep->targetVersion:L"";
                    const auto& asset=releaseCatalog_.products[slot>=6?slot-1:slot];
                    if(asset&&asset->downloadable) {
                        const auto& v=asset->version.parts;
                        const auto remote=std::to_wstring(v[0])+L"."+std::to_wstring(v[1])+L"."+std::to_wstring(v[2])+L"."+std::to_wstring(v[3]);
                        if(target.empty()||VersionOlder(target,remote))target=remote;
                    }
                    return target;
                };
                const auto newer=[&](const std::wstring& installed,const std::wstring& other) {
                    return !installed.empty()&&!other.empty()&&VersionOlder(other,installed);
                };
                for(const auto& e:manifest.entries) {
                    if(e.slot>=9)continue;
                    const bool present=!GlassDownloadCache::Path(e.file).empty();
                    const auto installed=installedOf(e.slot);
                    const auto cached=GlassDownloadCache::Detail::WideAscii(e.version);
                    aheadOfCache[e.slot]=newer(installed,cached);
                    if(e.slot==4){catalogKnown[4]=true;continue;}
                    if(e.slot==5) {
                        const auto& offer=inspect_.secureUxOffer;
                        catalogKnown[5]=!offer.releaseVersion.empty()||!offer.releaseTag.empty();
                        const bool releaseNewer=!offer.releaseVersion.empty()&&!offer.localVersion.empty()&&VersionOlder(offer.localVersion,offer.releaseVersion);
                        current[5]=present&&offer.localVerified&&!releaseNewer&&
                            GlassDownloadCache::Detail::Narrow(offer.localVersion)==e.version;
                        continue;
                    }
                    const auto& asset=releaseCatalog_.products[e.slot>=6?e.slot-1:e.slot];
                    catalogKnown[e.slot]=asset&&asset->downloadable;
                    const auto* rep=reportOf(e.slot);
                    GlassPackageRules::Version cachedVersion,target;
                    current[e.slot]=present&&catalogKnown[e.slot]&&rep&&rep->sourceVerified&&
                        GlassPackageRules::ParseVersion(e.version,cachedVersion)&&GlassPackageRules::Compare(cachedVersion,asset->version)==0&&
                        GlassPackageRules::ParseVersion(GlassDownloadCache::Detail::Narrow(rep->targetVersion),target)&&
                        GlassPackageRules::Compare(target,cachedVersion)==0;
                }
                for(std::size_t slot=0;slot<9;++slot) aheadOfOffer[slot]=newer(installedOf(slot),offerOf(slot));
            }
            for(const auto& e:manifest.entries) {
                if(e.slot>=9||!catalogKnown[e.slot]||current[e.slot])continue;
                InstallLog::LineFormat(L"Download cache: stale entry removed slot=%u file=%s",e.slot,e.file.c_str());
                if(!GlassDownloadCache::Remove(e.file))InstallLog::LineFormat(L"Download cache: cannot remove %s",e.file.c_str());
            }
            if(!manifest.hasSelection||selection_.removeMask||selection_.secureUxThemeRemove)return;
            const bool os64=GlassInstallUtil::IsOs64Bit();
            const auto keep=[&](std::size_t slot) {
                return GlassDownloadCache::RestoreInterruptedSelection(saved[slot],aheadOfCache[slot],aheadOfOffer[slot]);
            };
            selection_.platform64=os64&&keep(0);
            selection_.platform32=keep(1);
            selection_.settings64=os64&&keep(2);
            selection_.settings32=keep(3);
            selection_.SyncSettings(os64);
            selection_.openGlass=os64&&keep(4);
            selection_.openGlassResources=os64&&keep(6);
            selection_.symbols64=os64&&keep(7);selection_.symbols32=keep(8);
            {
                std::lock_guard<std::mutex> lock(inspectMutex_);
                selection_.secureUxTheme=keep(5)&&(!sutMetadataBlocked_||sutMetadataLocal_)&&
                    !inspect_.secureUxTheme.installed&&!SecureUxThemeSelectionBlocked();
                ClampSecureUxThemeSelection();
            }
            unsigned skipped=0;
            for(std::size_t slot=0;slot<9;++slot) if(saved[slot]&&(aheadOfCache[slot]||aheadOfOffer[slot])) {
                ++skipped;
                InstallLog::LineFormat(L"Download cache: slot=%u not restored; installed version is newer than the cached or offered package",static_cast<unsigned>(slot));
            }
            InstallLog::LineFormat(L"Download cache: previous selection restored (%u entries, %u newer-than-cache skipped) x64=%d x86=%d s64=%d s32=%d og=%d sut=%d res=%d",
                static_cast<unsigned>(manifest.entries.size()),skipped,selection_.platform64?1:0,selection_.platform32?1:0,
                selection_.settings64?1:0,selection_.settings32?1:0,selection_.openGlass?1:0,selection_.secureUxTheme?1:0,selection_.openGlassResources?1:0);
            UpdateNextText();
            SyncWebViewState();
        }catch(...){InstallLog::Line(L"Download cache: restore skipped (unexpected error)");}
    }
    void OnInspectReady() {
        {
            std::lock_guard<std::mutex> lock(inspectMutex_);
            ogMetadataLocal_=inspect_.og.sourceVerified&&!inspect_.og.targetPayloadVersion.empty();
            sutMetadataLocal_=inspect_.secureUxOffer.localVerified;
            ogMetadataBlocked_=VendorMetadataUnavailable(inspect_.openGlassDiscoveryError);
            sutMetadataBlocked_=VendorMetadataUnavailable(inspect_.secureUxDiscoveryError);
        }
        {
            std::lock_guard<std::mutex> lock(inspectMutex_);
            const bool os64=GlassInstallUtil::IsOs64Bit();
            existingInstallationDetected_=existingInstallationDetected_||inspect_.x64.installed||inspect_.x86.installed||
                inspect_.settings64.installed||inspect_.settings32.installed||inspect_.og.installed||
                inspect_.openGlassResources.installed||inspect_.symbols64.installed||inspect_.symbols32.installed||inspect_.secureUxTheme.installed;
            selection_.platform64=os64 && GlassProducts::DefaultSelectedFor(ConditionOf(&inspect_.x64,installedSelection_.platform64),MaintenanceUi());
            selection_.platform32=GlassProducts::DefaultSelectedFor(ConditionOf(&inspect_.x86,installedSelection_.platform32),MaintenanceUi());
            selection_.settings64=os64 && GlassProducts::DefaultSelectedFor(ConditionOf(&inspect_.settings64,installedSelection_.settings64),MaintenanceUi());
            selection_.settings32=GlassProducts::DefaultSelectedFor(ConditionOf(&inspect_.settings32,installedSelection_.settings32),MaintenanceUi());
            selection_.SyncSettings(os64);
            installedSelection_.openGlass=inspect_.og.installed||inspect_.og.residual;
            installedSelection_.openGlassResources=os64&&inspect_.openGlassResources.installed;
            installedSelection_.symbols64=os64&&inspect_.symbols64.installed;
            installedSelection_.symbols32=inspect_.symbols32.installed;
            resourcesPrerequisiteReady_=os64&&inspect_.openGlassResourcesPrerequisite;
            selection_.openGlass=os64 && GlassProducts::DefaultSelectedFor(ConditionOf(&inspect_.og,installedSelection_.openGlass),MaintenanceUi());
            selection_.openGlassResources=selection_.openGlass; // Recommended OG always carries its graphics package.
            // Original vendor repair/upgrade is not implemented; never select a
            // no-op reinstall automatically. Fresh SUT remains explicit opt-in.
            selection_.secureUxTheme=false;
            if(selection_.secureUxThemeRemove && (!SecureUxThemeRemovalSupportedLocked() ||
                secureUxRemovalCode_!=inspect_.officialSecureUxThemeCode)){
                selection_.secureUxThemeRemove=false;secureUxRemovalCode_.clear();
            }
            ClampSecureUxThemeSelection();
        }
        inspectionApplied_=true;
        EnableWindow(next_,!failurePending_ && ComponentsReady());
        SyncWebViewState();
        InvalidateContent();
        if(page_==Page::Checking)CompleteVersionCheck();
    }
    // Пульсация иллюстрации нативной страницы ошибки (только без WebView2).
    void UpdateErrorPulseTimer() {
        BOOL animationsEnabled=TRUE;
        SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION,0,&animationsEnabled,0);
        if (animationsEnabled && !webReady_ && page_==Page::Error)
            SetTimer(window,kHeroTimer,kHeroTimerMs,nullptr);
        else KillTimer(window,kHeroTimer);
    }
    void SetPage(Page page) {
        // Maintenance has no backwards route into the welcome slideshow.
        // The license page stays until these terms are accepted: Apply cannot
        // start without that consent, so hiding the page leaves the button dead.
        if(MaintenanceUi()&&(page==Page::Welcome||(page==Page::License&&accepted_)))page=Page::Components;
        const Page oldPage=page_;
        if(page==Page::Complete&&installEngine_.Succeeded()&&(selection_.removeMask||selection_.secureUxThemeRemove))
            retireControllerOnExit=true;
        if (transitioning_) EndTransition();
        page_=page;
        if(page_!=Page::Components){downloadContinuePending_=false;serverDownloadDeferred_=false;}
        if(page_!=Page::Checking)setupDownloadActive_=false;
        UpdateErrorPulseTimer();
        WizardTheme::ApplyDarkWindowChrome(window);
        const bool closeBlocked=page_==Page::Cancelling || page_==Page::Launching ||
            (page_==Page::Error && failurePending_);
        WizardTheme::SetSystemCloseEnabled(window,!closeBlocked);
        ShowWindow(eula_,SW_HIDE); ShowWindow(accept_,SW_HIDE);
        Layout();
        ApplyFooterButtons();
        if (!webReady_ && (page_!=Page::Checking||FAILED(webError_)) && ((oldPage==Page::Welcome && (page_==Page::Checking || page_==Page::License)) ||
            (oldPage==Page::Checking && page_==Page::License))) BeginTransition();
        ShowContentControls();
        if (!transitioning_) FocusPage();
        SyncWebViewState();
        InvalidateRect(window,nullptr,FALSE);
    }
    void ShowRuntimeInstallError() noexcept {
        std::wstring reason=Text(IDS_RUNTIME_INSTALL_FAILED);
        if(!runtimeError_.empty() && reason.find(runtimeError_)==std::wstring::npos) {
            reason+=L"\r\n\r\n";
            reason+=runtimeError_;
        }
        ShowInstallError(reason);
    }
    void StartRuntimeInstallation() {
        if (runtimeThread_.joinable()) return;
        runtimeCancel_.store(false);
        runtimeSuccess_=false;
        runtimeError_.clear();
        const HWND target=window;
        try {
            runtimeThread_=std::thread([this,target]() {
                std::wstring directory,installer,error;
                DWORD exitCode=0;
                bool success=false;
                auto status=[target](UINT id) { PostMessageW(target,kRuntimeStatus,id,0); };
                try {
                    if (CreateWebView2TempPath(directory,installer,error) &&
                        DownloadWebView2Bootstrapper(installer,error,runtimeCancel_) &&
                        !runtimeCancel_.load() && VerifyMicrosoftSignature(installer,error)) {
                        status(IDS_RUNTIME_INSTALLING_PACKAGE);
                        if (RunWebView2Bootstrapper(installer,directory,exitCode,error,runtimeCancel_) &&
                            !runtimeCancel_.load()) {
                            status(IDS_RUNTIME_VERIFYING);
                            success=IsWebView2RuntimeInstalled();
                            if (!success) error=Text(IDS_RUNTIME_ERR_NOT_DETECTED_PREFIX)+std::to_wstring(exitCode);
                        }
                    }
                } catch (...) { error=Text(IDS_RUNTIME_ERR_UNEXPECTED); }
                RemoveWebView2TempFiles(directory,installer);
                {
                    std::lock_guard<std::mutex> lock(runtimeMutex_);
                    runtimeError_=std::move(error);
                    runtimeSuccess_=success;
                }
                PostMessageW(target,kRuntimeComplete,0,0);
            });
        } catch (...) {
            runtimeError_=Text(IDS_RUNTIME_ERR_WORKER);
            ShowRuntimeInstallError();
        }
    }
    void CompleteRuntimeInstallation() {
        if (runtimeThread_.joinable()) runtimeThread_.join();
        if (runtimeCancel_.load()) { DestroyWindow(window); return; }
        bool success=false;
        {
            std::lock_guard<std::mutex> lock(runtimeMutex_);
            success=runtimeSuccess_;
        }
        if (!success) {
            InstallLog::LineFormat(L"WebView2 setup failed: %s",runtimeError_.c_str());
            ShowRuntimeInstallError();
            return;
        }
        InstallLog::Line(L"WebView2 Runtime installed");
        bootstrapRuntimeIfWebFails_=false;
        webInitPosted_=false;
        webWaitDone_=false;
        webError_=S_OK;
        PostWebViewInit();
        InvalidateContent();
#ifdef _DEBUG
        if (debugDemoPending_) return;
#endif
        ContinueVersionCheck();
    }
    void SetStatusAnimation(InstallEngine::HoldAction action) {
        lastUnlockAction_ = action;
        installStatusLine_ = Text(action==InstallEngine::HoldAction::Unlock
            ? IDS_STATUS_UNLOCK_PROCESSES : IDS_STATUS_FORCE_UNLOAD);
        installEngine_.SetStatus(installStatusLine_,-1);
        installEngine_.SignalHold(action);
    }

    // The animation belongs to the running stage: as soon as the engine leaves
    // the stage (clean scan, new prompt, failure) the page falls back to the
    // matching still frame instead of animating a finished action.
    void SyncUnlockAnimation() {
        const auto active = installEngine_.ActiveUnlock();
        const bool matches = lastUnlockAction_==InstallEngine::HoldAction::Unlock
            ? active==WizardUnlock::Phase::Processes
            : lastUnlockAction_==InstallEngine::HoldAction::Retry
                ? active==WizardUnlock::Phase::Modules
                : false;
        if (active==WizardUnlock::Phase::None) lastUnlockAction_ = InstallEngine::HoldAction::None;
        installEngine_.SetUnlockAnimationVisible(matches);
    }

    void ApplyFooterButtons() {
        const bool demoControlsLocked=DebugDemoLocksControls();
        const bool recoveryNow=RecoveryPage();
        const bool terminal=(page_==Page::Complete || page_==Page::Cancelled || page_==Page::Error) && !recoveryNow;
        const bool inProgress=page_==Page::Checking || page_==Page::Installing || page_==Page::Cancelling ||
            page_==Page::Launching || (page_==Page::Welcome && StartupLoading());
        UpdateNextText();
        SetWindowTextW(back_,Text(RecoveryPage()?IDS_SETUP_NET_CONTINUE:
            page_==Page::ModulesBusy?IDS_CONTINUE_RISK:
            page_==Page::ConfirmCancel?IDS_CONFIRM_RESUME:IDS_BACK).c_str());
        SetWindowTextW(cancel_,Text(IDS_CANCEL).c_str());
        const bool confirm=page_==Page::ConfirmCancel;
        const bool recovery=recoveryNow;
        const bool handoff=suppressFooterButtons_;
        const bool backVisible=!handoff && (recovery || ((page_==Page::License || page_==Page::Components || page_==Page::Certificate || page_==Page::FullCleanup ||
            (page_==Page::ModulesBusy && !installEngine_.HoldRiskOnly()) || confirm)
            && !(MaintenanceUi() && (page_==Page::Components || (page_==Page::License && !accepted_)))));
        const bool nextVisible=!handoff && !inProgress;
        // Отмена не скрывается ни на каком переходе: может быть только отключена.
        // На терминальных страницах (Complete/Cancelled/Error) её место занимает ГОТОВ
        // — по согласованию, логика LayoutFooter / FINISH не меняется.
        const bool demoLocked=demoControlsLocked && !terminal;
        const bool cancelShown=!terminal;
        const bool cancelEnabled=cancelShown && !recovery && !confirm && page_!=Page::Cancelling && page_!=Page::Launching
            && !controllerTransitionPending_ && !checkingClosePending_
            && !demoLocked && !runtimeCancel_.load();
        ShowWindow(back_,backVisible?SW_SHOWNA:SW_HIDE);
        ShowWindow(next_,nextVisible?SW_SHOWNA:SW_HIDE);
        ShowWindow(cancel_,cancelShown?SW_SHOWNA:SW_HIDE);
        EnableWindow(next_,!failurePending_ && !demoLocked && (page_!=Page::License || accepted_) && ComponentsReady());
        EnableWindow(back_,!demoLocked && !(MaintenanceUi() && (page_==Page::Components || (page_==Page::License && !accepted_))));
        EnableWindow(cancel_,cancelEnabled);
        const int defaultId=confirm?IDC_BACK:IDC_NEXT;
        SendMessageW(window,DM_SETDEFID,defaultId,0);
    }
    void ConcealFooterForHandoff() {
        suppressFooterButtons_=true;
        ApplyFooterButtons();
        if(!window)return;
        InvalidateRect(window,nullptr,FALSE);
        UpdateWindow(window);
    }
    void ShowInstallError(const std::wstring& reason) noexcept {
        suppressFooterButtons_=false;
        errorRecoverable_ = false;
        errorReason_ = reason;
        KillTimer(window, kInstallTimer);
        SetPage(Page::Error);
    }
    std::wstring DescribeFailure() const noexcept {
        const unsigned code = installEngine_.MsiExitCode();
        const std::wstring msi = installEngine_.MsiMessage();
        const std::wstring detail = installEngine_.FailureDetail();
        const std::wstring note = installEngine_.RollbackNote();
        UINT id = 0;
        switch (code) {
        case 112: id = IDS_MSI_DISK_FULL; break;
        case 1602: id = IDS_MSI_USER_CANCEL; break;
        case 1603: id = IDS_MSI_FATAL; break;
        case 1618: id = IDS_MSI_BUSY; break;
        case 1619: id = IDS_MSI_OPEN_FAILED; break;
        case 1620: id = IDS_MSI_INVALID; break;
        case 1625: id = IDS_MSI_POLICY; break;
        case 1632: id = IDS_MSI_TEMP; break;
        case 1638: id = IDS_MSI_VERSION; break;
        case 1639: id = IDS_MSI_CMDLINE; break;
        default: break;
        }
        std::wstring text = id ? Text(id) : L"";
        const auto append = [&](const std::wstring& part) {
            if (part.empty() || part == text || (!text.empty() && text.find(part)!=std::wstring::npos)) return;
            if (!text.empty()) text += L"\r\n\r\n";
            text += part;
        };
        // A later service/task/rollback failure is more relevant than a stale
        // MSI warning left by a successful earlier package.
        append(detail);
        if (code != 0) append(msi);
        if (text.empty()) text = installEngine_.ErrorText();
        if (!note.empty() && text.find(note) == std::wstring::npos) append(note);
        return text;
    }
    void ShowFailurePage(bool finished) noexcept {
        const std::wstring detail = DescribeFailure();
        std::wstring reason = Text(IDS_ERR_INSTALL_FAILED);
        if (!detail.empty()) {
            reason += L"\r\n\r\n";
            reason += detail;
        }
        errorRecoverable_ = false;
        errorReason_ = reason;
        failurePending_ = !finished;
        if (finished) {
            InstallLog::LineFormat(L"Installation failed: %s",
                detail.empty() ? L"(no detail)" : detail.c_str());
            installStatusLine_.clear();
            KillTimer(window, kInstallTimer);
        } else {
            InstallLog::Line(L"Error page shown before rollback");
        }
        if (page_ != Page::Error) SetPage(Page::Error);
        else SyncWebViewState();
        WizardTheme::SetSystemCloseEnabled(window,finished);
        if (next_) EnableWindow(next_, finished ? TRUE : FALSE);
    }
    void BeginRollbackVisual(ULONGLONG now) noexcept {
        // Capture the last painted strip, not a newer, unpainted timer value or
        // an unsmoothed engine target. The confirmation page freezes this value.
        rollbackProgress_.Begin(visibleProgress_.RollbackStart(progressValue_));
        progressReverse_=true;
        progressMarquee_=false;
        progressValue_=progressTarget_=displayProgress_=rollbackProgress_.Start();
        percent_=WizardProgress::Percent(progressValue_);
        progressTickMs_=now;
        rollbackFinishing_=false;
    }
    void ShowCancelling() {
        SetPage(Page::Cancelling);
        // Show the captured width at least once before a fast rollback or a
        // queued timer can advance the animation.
        if (progress_) {
            InvalidateRect(progress_,nullptr,FALSE);
            UpdateWindow(progress_);
        }
    }
    bool ConfirmFullRemovalCleanup() {
        unsigned installed=0;bool vendor=false;
        {std::lock_guard<std::mutex> lock(inspectMutex_);
            const bool present[]={inspect_.x64.installed,inspect_.x86.installed,inspect_.settings64.installed,
                inspect_.og.installed||inspect_.og.residual,false,inspect_.settings32.installed,inspect_.openGlassResources.installed,inspect_.symbols64.installed,inspect_.symbols32.installed};
            for(unsigned i=0;i<std::size(present);++i)if(present[i])installed|=1u<<i;
            vendor=inspect_.secureUxTheme.installed;
        }
        (void)vendor;
        cleanupOgEligible_=selection_.Removes(3);
        cleanupPlatformEligible_=GlassProducts::PlatformCleanupSelected(selection_,installed);
        if(!cleanupOgEligible_)selection_.cleanupOpenGlassConfig=false;
        if(!cleanupPlatformEligible_)selection_.cleanupUserData=false;
        if(!cleanupOgEligible_&&!cleanupPlatformEligible_) {
            fullCleanupReviewed_=false;return true;
        }
        if(fullCleanupReviewed_)return true;
        SetPage(Page::FullCleanup);return false;
    }
    std::wstring FullCleanupText() const {
        return Text(IDS_CLEANUP_BODY);
    }
    void StartInstallation() {
        // Debug retains its original simulation contract; Release uses external MSI.
        if (!accepted_) {
            InstallLog::Line(L"Apply refused: license has not been accepted");
            if (page_!=Page::License) SetPage(Page::License);
            return;
        }
        if (transitioning_ || DebugDemoLocksControls() || !ComponentsReady() || !DownloadsReady()) return;
        if ((page_!=Page::Components && page_!=Page::Certificate) ||
            !inspectReady_.load(std::memory_order_acquire) || !HasSelectedComponent()) return;
        {std::lock_guard<std::mutex> lock(inspectMutex_);
            if(selection_.secureUxThemeRemove) {
                if(!SecureUxThemeRemovalSupportedLocked()||!SecureUxRemovalDependencySatisfiedLocked())return;
                const bool os64=GlassInstallUtil::IsOs64Bit();
                const bool manual=NoSettingsInstalledLocked()&&!(os64?selection_.Settings64(true):selection_.Settings32(false));
                if(manual&&!selection_.secureUxRemovalWithoutSettings)return; // no silent auto -> manual downgrade
                selection_.secureUxRemovalWithoutSettings=manual;
            }
        }
        if (!RunPreflightChecks()) return;
        if(!ConfirmFullRemovalCleanup())return;
        finishWarnings_.clear();
        percent_ = 0;
        progressValue_ = 0;
        progressTarget_ = 0;
        displayProgress_ = 0;
        visibleProgress_.Reset();
        progressReverse_ = false;
        progressMarquee_ = false;
        rollbackFinishing_ = false;
        rollbackFinishStarted_ = 0;
        rollbackFinishFrom_ = 0;
        progressTickMs_ = GetTickCount64();
        installStatusLine_ = Text(IDS_STATUS_EXTRACT);
        InvalidateRect(progress_, nullptr, FALSE);
        SetPage(Page::Installing);
#ifdef _DEBUG
        started_=GetTickCount64();
        simulateInstall_ = true;
        simulateRollback_ = false;
        simulateRollbackStarted_ = 0;
        installStatusLine_ = Text(IDS_SIMULATION_NOTE);
        InstallLog::Line(L"Debug build: simulated installation, platform is not stopped");
        if(!SetTimer(window,kInstallTimer,kInstallTimerMs,nullptr)) {
            simulateInstall_=false;
            ShowInstallError(Text(IDS_ERR_INSTALL_FAILED));
        }
        return;
#else
        GlassInstallUtil::InstallRoots roots;
        if (!GlassInstallUtil::ResolveInstallRoots(roots)) {
            InstallLog::LineFormat(L"Install path resolution failed (error %lu)",GetLastError());
            ShowInstallError(Text(IDS_ERR_INSTALL_PATH));
            return;
        }
        const std::wstring& x64Dir=roots.x64;
        const std::wstring& x86Dir=roots.x86;
        const std::wstring& ogDir=roots.openGlass;
        const bool os64=!x64Dir.empty();
        const bool same64=(x64Dir.empty() && preflightX64Root_.empty()) ||
            GlassInstallUtil::SameInstallPath(x64Dir,preflightX64Root_);
        const bool sameOg=(ogDir.empty() && preflightOpenGlassRoot_.empty()) ||
            GlassInstallUtil::SameInstallPath(ogDir,preflightOpenGlassRoot_);
        if (!same64 || !sameOg || !GlassInstallUtil::SameInstallPath(x86Dir,preflightX86Root_)) {
            InstallLog::Line(L"Installation roots changed after the version check; no changes made");
            ShowInstallError(Text(IDS_ERR_INSTALL_PATH));
            return;
        }
        if (os64 && selection_.openGlass && (!openGlassStartup_.valid ||
            !GlassInstallUtil::SameInstallPath(openGlassStartupDir_,ogDir))) {
            InstallLog::Line(L"OpenGlass startup state or installation path could not be verified; no changes made");
            ShowInstallError(Text(IDS_ERR_OG_STATE));
            return;
        }
        InstallLog::Line(L"User started installation");
        InstallLog::LineFormat(L"Target x64=%s x86=%s OpenGlass=%s", x64Dir.c_str(), x86Dir.c_str(), ogDir.c_str());
        if (!CertificatePageApplies()) selection_.trustSigner=false;
        InstallLog::LineFormat(L"Certificate: page shown=%d, trust author certificate=%d",
            CertificatePageApplies()?1:0, selection_.trustSigner?1:0);
        InstallEngine::PhaseLabels labels;
        labels.stop64 = Text(IDS_STATUS_STOP64);
        labels.stop86 = Text(IDS_STATUS_STOP86);
        labels.stopOg = Text(IDS_STATUS_STOPOG);
        labels.unload = Text(IDS_STATUS_UNLOAD);
        labels.forceUnload = Text(IDS_STATUS_FORCE_UNLOAD);
        labels.unlockProcesses = Text(IDS_STATUS_UNLOCK_PROCESSES);
        labels.start64 = Text(IDS_STATUS_START64);
        labels.start86 = Text(IDS_STATUS_START86);
        labels.startOg = Text(IDS_STATUS_STARTOG);
        labels.extract = Text(IDS_STATUS_EXTRACT);
        labels.platform64 = Text(IDS_STATUS_X64);
        labels.platform32 = Text(IDS_STATUS_X86);
        labels.openGlass = Text(IDS_STATUS_OG);
        labels.finalize = Text(IDS_STATUS_FINAL);
        labels.backup = Text(IDS_STATUS_BACKUP);
        labels.glassSettings64 = Text(IDS_STATUS_GS64);
        labels.glassSettings86 = Text(IDS_STATUS_GS86);
        labels.secureUxTheme = Text(IDS_COMP_SUT_TITLE);
        labels.warnSecureUxTheme = Text(IDS_WARN_SUT_ACTIVATE);
        labels.warnSecureUxThemeHint = Text(IDS_WARN_SUT_ACTIVATE_HINT);
        labels.warnSecureUxThemeRestart = Text(IDS_WARN_SUT_RESTART);
        labels.rollback = Text(IDS_STATUS_ROLLBACK);
        labels.purge = Text(IDS_STATUS_PURGE);
        labels.purgeFailed = Text(IDS_ERR_PURGE_FAILED);
        labels.platformDidNotStart = Text(IDS_ERR_PLATFORM_START);
        labels.shellRegisterFailed = Text(IDS_ERR_SHELL_REGISTER);
        labels.autorunTaskFailed = Text(IDS_ERR_AUTORUN_TASK);
        labels.ogServiceFailed = Text(IDS_ERR_OG_SERVICE);
        labels.warnPlatform64Start = Text(IDS_WARN_PLATFORM64_START);
        labels.warnPlatform32Start = Text(IDS_WARN_PLATFORM32_START);
        labels.warnPlatformStartHint = Text(IDS_WARN_PLATFORM_START_HINT);
        labels.warnPlatform64Task = Text(IDS_WARN_PLATFORM64_TASK);
        labels.warnPlatform32Task = Text(IDS_WARN_PLATFORM32_TASK);
        labels.warnOpenGlassStart = Text(IDS_WARN_OG_START);
        labels.warnOpenGlassHint = Text(IDS_WARN_OG_HINT);
        labels.warnPriorHosts = Text(IDS_WARN_PRIOR_HOSTS);
        labels.warnPriorHostsHint = Text(IDS_WARN_PRIOR_HOSTS_HINT);
        labels.warnShellConflict = Text(IDS_WARN_SHELL_CONFLICT);
        labels.warnShellHint = Text(IDS_WARN_SHELL_HINT);
        labels.warnShellClassicCert = Text(IDS_WARN_SHELL_CLASSIC_CERT);
        labels.warnShellClassicOther = Text(IDS_WARN_SHELL_CLASSIC_OTHER);
        labels.warnShellClassicHint = Text(IDS_WARN_SHELL_CLASSIC_HINT);
        labels.warnCertInstall = Text(IDS_WARN_CERT_INSTALL);
        labels.warnCertInstallHint = Text(IDS_WARN_CERT_INSTALL_HINT);
        labels.warnUserDefaults = Text(IDS_WARN_USER_DEFAULTS);
        labels.rollbackFailed = Text(IDS_ERR_ROLLBACK_FAILED);
        labels.rollbackRestored = Text(IDS_ERR_ROLLBACK_RESTORED);
        labels.rollbackRemoved = Text(IDS_ERR_ROLLBACK_REMOVED);
        labels.nativeScanFailed = Text(IDS_ERR_NATIVE_SCAN);
        labels.snapshotFailed = Text(IDS_ERR_SNAPSHOT);
        labels.diskFull = Text(IDS_MSI_DISK_FULL);
        // Never launch real work without the GUI poll/error/cancellation loop.
        if(!SetTimer(window,kInstallTimer,kInstallTimerMs,nullptr)) {
            InstallLog::LineFormat(L"Could not create GUI polling timer; engine was not started (error %lu)",GetLastError());
            ShowInstallError(Text(IDS_ERR_INSTALL_FAILED));
            return;
        }
        if(!installEngine_.Start(gInstance,x64Dir,x86Dir,ogDir,selection_,openGlassStartup_,false,std::move(labels),nullptr,secureUxRemovalCode_)) {
            ShowFailurePage(true);
            return;
        }
#endif
    }
    bool RunPreflightChecks() {
        conflicts_=DetectConflictingApps();
        if (!conflicts_.empty()) {
            InstallLog::Line(L"Preflight blocked: stop or remove conflicting applications, then recheck");
            SetPage(Page::Conflicts);
            return false;
        }
        // Setup is a controller, not a version baseline for all products.
        // BuildExecutionPlan compares each prepared MSI to its registered MSI.
        GlassInstallUtil::InstallRoots roots{};
        if(!GlassInstallUtil::ResolveInstallRoots(roots)) {
            const DWORD rootsError=GetLastError();
            InstallLog::LineFormat(L"Preflight blocked: installation roots unavailable (error %lu); no changes made",rootsError);
            ShowInstallError(Text(IDS_ERR_INSTALL_PATH));
            return false;
        }
        preflightX64Root_=roots.x64;
        preflightX86Root_=roots.x86;
        preflightOpenGlassRoot_=roots.openGlass;
        return true;
    }
    void ContinueAfterLicenseCheck() {
        accepted_=Shared::GlassInstallerLaunch::IsEulaAccepted(setupIdentity_.c_str());
        SendMessageW(accept_,BM_SETCHECK,accepted_?BST_CHECKED:BST_UNCHECKED,0);
        SetPage(accepted_?Page::Components:Page::License);
    }
    // Join the retry thread first. FetchCatalog then reuses its snapshot and does not open another request.
    void PublishRetriedCatalog() {
        std::atomic_bool cancel{false};
        GlassPackageCatalog::Catalog catalog;
        std::wstring diagnostic;
        GlassReleaseClient::Failure failure=GlassReleaseClient::Failure::None;
        if(!GlassPackageAcquisition::FetchCatalog(cancel,catalog,diagnostic,&failure)) {
            if(!diagnostic.empty())
                InstallLog::LineFormat(L"Product catalog retry was not published: %s",diagnostic.c_str());
            return;
        }
        releaseCatalog_=std::move(catalog);
        InstallLog::Line(L"Product catalog retry published for package preparation");
        if(closing_||page_!=Page::Components||!serverDownloadDeferred_)return;
        serverDownloadDeferred_=false;
        downloadContinuePending_=true;
        DiscardUnsatisfiedServerJobs();
        ReconcileDownloads();
        UpdateNextText();
        EnableWindow(next_,!failurePending_&&!DebugDemoLocksControls()&&ComponentsReady());
        UpdateDownloadProgress();
    }
    void RetryProductCatalog() {
        if(closing_||catalogRetrying_.load()||!inspectReady_.load()||!vendorMetadataRetry_.empty()||DebugDemoLocksControls())return;
        if(inspectThread_.joinable())inspectThread_.join();
        if(catalogRetryThread_.joinable())catalogRetryThread_.join();
        catalogRetrying_.store(true,std::memory_order_release);
        if(catalogRetry_)EnableWindow(catalogRetry_,FALSE);
        SyncWebViewState();InvalidateContent();
        const bool os64=GlassInstallUtil::IsOs64Bit();
        const HWND target=window;
        try {
            catalogRetryThread_=std::thread([this,os64,target]{
                GlassPackageAcquisition::PrepareCatalogRetry();
                GlassProductInspect::Inputs inspectIn;
                inspectIn.signerSha1=GlassProductInspect::QuerySelfSignerSha1();
                inspectIn.os64=os64;
                inspectIn.cancelled=&inspectStop_;
                inspectIn.inspectSources=true;
                auto report=GlassProductInspect::Run(inspectIn);
                {
                    std::lock_guard<std::mutex> lock(inspectMutex_);
                    inspect_=std::move(report);
                    ogMetadataLocal_=inspect_.og.sourceVerified&&!inspect_.og.targetPayloadVersion.empty();
                    sutMetadataLocal_=inspect_.secureUxOffer.localVerified;
                    ogMetadataBlocked_=VendorMetadataUnavailable(inspect_.openGlassDiscoveryError);
                    sutMetadataBlocked_=VendorMetadataUnavailable(inspect_.secureUxDiscoveryError);
                }
                catalogRetrying_.store(false,std::memory_order_release);
                if(target)PostMessageW(target,kCatalogRetryReady,0,0);
            });
        }catch(...){
            catalogRetrying_.store(false,std::memory_order_release);
            SyncWebViewState();
        }
    }
    void RetryVendorMetadata(const std::wstring& id) {
        if(!vendorMetadataRetry_.empty()||catalogRetrying_.load()||!inspectReady_.load()||closing_)return;
        if(id!=L"openglass"&&id!=L"secureUxTheme")return;
        if(id==L"openglass"?!ogMetadataBlocked_:!sutMetadataBlocked_)return;
        if(vendorMetadataThread_.joinable())vendorMetadataThread_.join();
        vendorMetadataRetry_=id;
        try {
            vendorMetadataThread_=std::thread([this,id]() {
                std::wstring error,version,localVersion,localPath;std::uint64_t size=0;
                GlassSecureUxPackage::Offer offer;
                bool ok=false;
                try {
                    if(id==L"openglass"){ok=GlassOpenGlassPackage::Describe(inspectStop_,version,size,error);
                        if(!ok)GlassOpenGlassPackage::DescribeLocal(localVersion,localPath);}
                    else ok=GlassSecureUxPackage::Describe(inspectStop_,offer,error)&&!offer.releaseVersion.empty();
                }catch(...){error=Text(IDS_COMP_ERR_METADATA_RETRY);}
                if(!ok&&error.empty())error=Text(IDS_COMP_ERR_UPSTREAM_VERSION);
                {
                    std::lock_guard<std::mutex> lock(inspectMutex_);
                    if(id==L"openglass") {
                        inspect_.openGlassDiscoveryError=error;
                        if(ok)inspect_.og.remotePayloadVersion=version;
                        if(!localVersion.empty()) {
                            inspect_.og.sourceVerified=true;inspect_.og.targetPayloadVersion=localVersion;
                            inspect_.og.attachedPayloadVersion=localVersion;inspect_.og.selectedPackagePath=localPath;
                        }
                    }else {
                        inspect_.secureUxDiscoveryError=error;
                        inspect_.secureUxOffer=std::move(offer);
                    }
                }
                InstallLog::LineFormat(L"Vendor version retry: product=%s success=%d error=%s",id.c_str(),ok?1:0,error.c_str());
                if(window)PostMessageW(window,kVendorMetadataReady,ok?1:0,id==L"openglass"?0:1);
            });
        }catch(...){vendorMetadataRetry_.clear();}
        SyncWebViewState();
    }
    bool BeginProductInspection() {
        if(inspectThread_.joinable() || inspectReady_.load(std::memory_order_acquire))return true;
        checkingStatus_=Text(IDS_CHECKING_PRODUCTS_STATUS);
        SyncWebViewState();InvalidateContent();
        InstallLog::Line(L"Checking: analyzing installed MSI products before maintenance");
        const bool os64=GlassInstallUtil::IsOs64Bit();
        try {
        inspectThread_=std::thread([this,os64,target=window]() {
            GlassProductInspect::Inputs inspectIn;
            inspectIn.signerSha1=GlassProductInspect::QuerySelfSignerSha1();
            inspectIn.os64=os64;
            inspectIn.cancelled=&inspectStop_;
            auto report=GlassProductInspect::Run(inspectIn);
            if (!inspectStop_.load(std::memory_order_acquire)) {
                std::lock_guard<std::mutex> lock(inspectMutex_);
                inspect_=std::move(report);
                inspectReady_.store(true,std::memory_order_release);
            }
            (void)PostMessageW(target,kInspectReady,0,0);
        });
        } catch(...) {
            errorRecoverable_=false;
            errorReason_=Text(IDS_ERR_PRODUCT_INSPECTION_START);
            SetPage(Page::Error);
            return false;
        }
        return true;
    }
    void ContinueVersionCheck() {
        if (versionCheckStarted_) {
            if (!versionCheckHandled_) SetPage(Page::Checking);
            else if (page_ != Page::Error) ContinueAfterLicenseCheck();
            return;
        }
        // Сначала WebView2 и «бублик», затем проверка версий. Отказ WebView2
        // или таймаут снимают ожидание (ResumeVersionCheckAfterWeb).
        if (!webWaitDone_ && webStartupExpected_ && !webReady_ && SUCCEEDED(webError_) && !NativeDemo()) {
            if (!versionCheckAwaitingWeb_) {
                versionCheckAwaitingWeb_=true;
                SetTimer(window,kWebWaitTimer,kWebWaitTimeoutMs,nullptr);
                InstallLog::Line(L"Version check waits for WebView2");
            }
            return;
        }
        versionCheckStarted_ = true;
        InstallLog::Line(IsControllerChild()?L"Controller already checked; loading inherited product catalog":L"Checking for newer setup on GitHub…");
        SetPage(Page::Checking);
        if(IsControllerChild()&&!BeginProductInspection())return;
        const HWND target = window;
        const bool checkSetup=!IsControllerChild();
        const bool allowSetupDownload=checkSetup&&!selfUpdateSkipped_&&!HasCommandLineSwitch(L"--no-self-update");
        try {
            versionCheckThread_ = std::thread([this, target, checkSetup, allowSetupDownload]() {
                VersionCheckResult result;
                try {
                    std::wstring diagnostic;
                    GlassReleaseClient::Failure failure=GlassReleaseClient::Failure::None;
                    result.fetched = GlassPackageAcquisition::FetchCatalog(versionCheckCancel_,result.catalog,diagnostic,&failure);
                    if(result.fetched&&result.catalog.setupVersion){
                        const auto& v=result.catalog.setupVersion->parts;
                        result.latest=std::to_wstring(v[0])+L"."+std::to_wstring(v[1])+L"."+std::to_wstring(v[2])+L"."+std::to_wstring(v[3]);
                    }
                    if(!diagnostic.empty())InstallLog::Line(diagnostic.c_str());
                    result.diagnostic=diagnostic;
                    // Child, offline servicing and other Get callers never take this branch.
                    if(!result.fetched&&failure==GlassReleaseClient::Failure::Transport&&checkSetup){
                        result.recoverable=true;
                        result.stage=VersionCheckStage::Catalog;
                    }
                    if (result.fetched&&checkSetup) {
                        result.self = SelfFileVersion();
                        result.newer = !result.self.empty() && VersionOlder(result.self, result.latest);
                        if(allowSetupDownload&&result.newer&&result.catalog.setup&&result.catalog.setup->downloadable&&!versionCheckCancel_.load()){
                            setupDownloadBytes_=0;setupDownloadTotal_=result.catalog.setup->size;
                            PostMessageW(target,kSetupDownloadStarted,0,0);
                            ULONGLONG lastProgress=0;
                            GlassReleaseClient::packageProgress=[this,target,&lastProgress](std::uint64_t bytes,std::uint64_t total) {
                                setupDownloadBytes_=bytes;setupDownloadTotal_=total;
                                const auto now=GetTickCount64();
                                if(now-lastProgress>=100||bytes==total){lastProgress=now;PostMessageW(target,kSetupDownloadProgress,0,0);}
                            };
                            GlassReleaseClient::Failure downloadFailure=GlassReleaseClient::Failure::None;
                            const bool workspaceReady=GlassPackageAcquisition::CreateWorkspace(result.workspace);
                            const bool downloaded=workspaceReady&&
                               GlassPackageAcquisition::PrepareSetup(*result.catalog.setup,result.workspace,versionCheckCancel_,result.preparedSetup,diagnostic,&downloadFailure);
                            if(downloaded){
                                ParsedVersion actualVersion{},expectedVersion{};
                                if(!TryParseVersion(ReadSetupFileVersion(result.preparedSetup),actualVersion)||
                                   !TryParseVersion(result.latest,expectedVersion)||actualVersion.fields!=expectedVersion.fields){
                                    DeleteFileW(result.preparedSetup.c_str());result.preparedSetup.clear();
                                    diagnostic=L"Downloaded Setup FileVersion differs from release catalog";
                                    result.setupDownloadFailed=true;
                                    result.recoverable=false;
                                    result.stage=VersionCheckStage::Download;
                                }
                            }else if(!versionCheckCancel_.load(std::memory_order_acquire)){
                                result.stage=VersionCheckStage::Download;
                                if(downloadFailure==GlassReleaseClient::Failure::Transport){
                                    result.recoverable=true;
                                    result.setupDownloadFailed=false;
                                }else{
                                    result.setupDownloadFailed=true;
                                    result.recoverable=false;
                                }
                            }
                            GlassReleaseClient::packageProgress={};
                            if(!diagnostic.empty())InstallLog::Line(diagnostic.c_str());
                            if(!diagnostic.empty())result.diagnostic=diagnostic;
                        }
                    }
                } catch (...) {
                    result.fetched = false;
                    result.newer = false;
                    result.recoverable = false;
                }
                GlassReleaseClient::packageProgress={};
                result.completed = true;
                {
                    std::lock_guard<std::mutex> lock(versionCheckMutex_);
                    versionCheckResult_ = std::move(result);
                }
                PostMessageW(target, kVersionCheckComplete, 0, 0);
            });
        } catch (...) {
            {
                std::lock_guard<std::mutex> lock(versionCheckMutex_);
                versionCheckResult_ = VersionCheckResult{};
                versionCheckResult_.completed = true;
            }
            PostMessageW(target, kVersionCheckComplete, 0, 0);
        }
    }
    void StartVersionCheck() {
        if (page_!=Page::Welcome) return;
        if (!RunPreflightChecks()) return;
        ContinueVersionCheck();
    }
    void RecheckConflicts() {
        if (page_!=Page::Conflicts || transitioning_) return;
        if (!RunPreflightChecks()) return;
        InstallLog::Line(L"Conflict recheck passed; resuming setup version check");
        ContinueVersionCheck();
    }
    void StartControllerTransition(const std::wstring& prepared) {
        controllerTransitionPending_=true;
        ConcealFooterForHandoff();
        controllerTransitionReady_.store(false,std::memory_order_relaxed);
        SetTimer(window,kStartupPollTimer,100,nullptr);
        if (versionCheckThread_.joinable()) versionCheckThread_.join();
        try {
            versionCheckThread_=std::thread([this,target=window,prepared,modify=maintenanceMode_,product=maintenanceFocusProduct_]() {
                const HRESULT com=CoInitializeEx(nullptr,COINIT_MULTITHREADED);
                if (SUCCEEDED(com)) {
                    controllerTransitionResult_=EnsureCurrentController(prepared,modify,product,controllerTransitionError_);
                    CoUninitialize();
                } else {
                    controllerTransitionResult_=ControllerTransition::Failed;
                }
                controllerTransitionReady_.store(true,std::memory_order_release);
                (void)PostMessageW(target,kVersionCheckComplete,0,0);
            });
        } catch (...) {
            controllerTransitionResult_=ControllerTransition::Failed;
            controllerTransitionReady_.store(true,std::memory_order_release);
            (void)PostMessageW(window,kVersionCheckComplete,0,0);
        }
    }
    bool CompleteControllerTransition() {
        if (!controllerTransitionReady_.load(std::memory_order_acquire)) return true;
        if (versionCheckThread_.joinable()) versionCheckThread_.join();
        KillTimer(window,kStartupPollTimer);
        controllerTransitionPending_=false;
        controllerCheckHandled_=true;
        const auto result=controllerTransitionResult_;
        const auto& error=controllerTransitionError_;
        if(result==ControllerTransition::Transferred || result==ControllerTransition::Cancelled) {
            suppressFooterButtons_=false;
            DestroyWindow(window);return true;
        }
        suppressFooterButtons_=false;
        if(result==ControllerTransition::Failed) {
            InstallLog::LineFormat(L"Controller publication/transition failed; no product changes: %s",error.c_str());
            ShowInstallError(Text(IDS_ERR_CONTROLLER_PREPARE_PREFIX)+error);
            return true;
        }
        ApplyFooterButtons();
        return false;
    }
    void ClearVersionCheckWorkspace() {
        std::wstring workspace;
        {
            std::lock_guard<std::mutex> lock(versionCheckMutex_);
            workspace=std::move(versionCheckResult_.workspace);
            versionCheckResult_.workspace.clear();
            versionCheckResult_.preparedSetup.clear();
        }
        if(!workspace.empty())GlassMaintenanceCache::RemoveFlat(workspace);
    }
    void ShowSetupNetworkRecovery() {
        VersionCheckResult result;
        {
            std::lock_guard<std::mutex> lock(versionCheckMutex_);
            result=versionCheckResult_;
        }
        suppressFooterButtons_=false;
        errorRecoverable_=true;
        errorReason_=result.diagnostic.empty()?Text(IDS_SETUP_NET_BODY):result.diagnostic;
        InstallLog::Line(L"Setup update network failure; retry or continue with this Setup");
        SetPage(Page::Error);
    }
    void RetrySetupNetworkFailure() {
        if(!errorRecoverable_||page_!=Page::Error||closing_||DebugDemoLocksControls())return;
        if(versionCheckThread_.joinable())versionCheckThread_.join();
        VersionCheckStage stage=VersionCheckStage::Catalog;
        {
            std::lock_guard<std::mutex> lock(versionCheckMutex_);
            stage=versionCheckResult_.stage;
        }
        ClearVersionCheckWorkspace();
        {
            std::lock_guard<std::mutex> lock(versionCheckMutex_);
            versionCheckResult_=VersionCheckResult{};
        }
        versionCheckCancel_.store(false,std::memory_order_release);
        errorRecoverable_=false;
        errorReason_.clear();
        versionCheckHandled_=false;
        versionCheckStarted_=false;
        if(stage!=VersionCheckStage::Download)GlassPackageAcquisition::PrepareCatalogRetry();
        InstallLog::Line(stage==VersionCheckStage::Download
            ?L"Setup download retry: reusing the validated catalog"
            :L"Setup catalog retry: requesting version.json again");
        ContinueVersionCheck();
    }
    void ContinueAfterSetupNetworkFailure() {
        if(!errorRecoverable_||page_!=Page::Error||closing_||DebugDemoLocksControls())return;
        if(versionCheckThread_.joinable())versionCheckThread_.join();
        VersionCheckResult result;
        {
            std::lock_guard<std::mutex> lock(versionCheckMutex_);
            result=versionCheckResult_;
        }
        if(!result.workspace.empty())GlassMaintenanceCache::RemoveFlat(result.workspace);
        result.workspace.clear();
        result.preparedSetup.clear();
        result.recoverable=false;
        result.setupDownloadFailed=false;
        result.completed=true;
        if(!result.fetched)GlassPackageAcquisition::ReleaseFailedCatalogAttempt();
        {
            std::lock_guard<std::mutex> lock(versionCheckMutex_);
            versionCheckResult_=result;
        }
        errorRecoverable_=false;
        selfUpdateSkipped_=true;
        versionCheckHandled_=false;
        controllerCheckHandled_=false;
        suppressFooterButtons_=true;
        InstallLog::Line(result.fetched
            ?L"Setup update skipped for this launch; product check will reuse the validated catalog"
            :L"Setup update skipped for this launch; product check will request the catalog");
        SetPage(Page::Checking);
        CompleteVersionCheck();
    }
    void CompleteVersionCheck() {
        if (page_ != Page::Checking) {
            if(suppressFooterButtons_){suppressFooterButtons_=false;ApplyFooterButtons();}
            return;
        }
        VersionCheckResult result;
        {
            std::lock_guard<std::mutex> lock(versionCheckMutex_);
            if (!versionCheckResult_.completed) return;
            result = versionCheckResult_;
        }
        if (result.recoverable) {
            versionCheckHandled_ = true;
            ShowSetupNetworkRecovery();
            return;
        }
        if (result.setupDownloadFailed) {
            versionCheckHandled_ = true;
            InstallLog::Line(L"Setup update rejected; not continuing with the unverified file");
            std::wstring reason=Text(IDS_ERR_SETUP_UPDATE_REJECTED);
            if(!result.diagnostic.empty()){
                reason+=L"\r\n\r\n";
                reason+=result.diagnostic;
            }
            ShowInstallError(reason);
            return;
        }
        // Only the final controller inspects product payloads.
        if (!controllerCheckHandled_) {
            if (!IsControllerChild()) {
                if (!controllerTransitionPending_) { StartControllerTransition(result.preparedSetup); return; }
                if (CompleteControllerTransition()) return;
            } else controllerCheckHandled_=true;
            if (!BeginProductInspection()) return;
        }
        if(!inspectionApplied_)return;
        releaseCatalog_=result.catalog;
        // Inspection applies defaults before this catalog exists. Restore the
        // interrupted session only now, so a known release can be compared.
        RestoreDownloadCache();
        for(std::size_t i=0;i<GlassPackageCatalog::kCount;++i) {
            const auto& asset=releaseCatalog_.products[i];
            InstallLog::LineFormat(L"UI catalog source: product=%s fetched=%d entry=%d downloadable=%d",GlassReleaseClient::Wide(GlassPackageCatalog::kIds[i]).c_str(),result.fetched?1:0,asset?1:0,asset&&asset->downloadable?1:0);
        }
        versionCheckHandled_ = true;
        if(!RunPreflightChecks())return;
        if(IsControllerChild()) {
            InstallLog::Line(L"Installed controller product inspection completed; no repeated Setup update check");
            ContinueAfterLicenseCheck();return;
        }
        if (!result.fetched) {
            InstallLog::Line(L"Version check: fetch failed or skipped; continuing with this setup");

            ContinueAfterLicenseCheck();
            return;
        }
        InstallLog::LineFormat(L"Setup FileVersion check: local=%s remote=%s",
            result.self.c_str(), result.latest.c_str());
        if (result.self.empty() || !result.newer) {
            InstallLog::Line(L"Version check: no newer setup; continuing with this setup");

            ContinueAfterLicenseCheck();
            return;
        }
        InstallLog::Line(L"Controller transition completed or current compatible Setup retained");
        ContinueAfterLicenseCheck();
    }
#ifdef _DEBUG
    void MaybeStartDebugDemo() {
        if (!debugDemoPending_ || debugDemoStarted_ || (!debugNativeDemo_ && (!webReady_ || !webBridgeReady_))) return;
        if (StartupLoading()) return; // Тур стартует после проверки, иначе её SetPage перебьёт показ.
        debugDemoStarted_=true;
        debugDemoPending_=false;
        debugDemoActive_=true;
        debugDemoStep_=0;
        accepted_=false;
        SendMessageW(accept_,BM_SETCHECK,BST_UNCHECKED,0);


        webState_.Reset();
        InstallLog::Line(L"Debug page tour started; no update or installation actions will run");
        debugDemoHold_=0;
        SetDebugDemoPage(kDebugDemoSequence[0]);
        SetTimer(window,kDebugDemoTimer,debugNativeDemo_?4000:kDebugDemoPageMs,nullptr);
    }
    void SetDebugDemoPage(Page page) {
        switch (page) {
        case Page::Conflicts:
            conflicts_={L"explorerblurmica",L"translucentflyouts",L"translucenttb"};
            break;
        case Page::License:
            accepted_=false;
            SendMessageW(accept_,BM_SETCHECK,BST_UNCHECKED,0);
            break;
        case Page::Certificate:
            // Preview the Windows 11 certificate page with the author certificate's data.
            certQueried_=true;
            certSigner_.present=true;
            certSigner_.trusted=false;
            certSigner_.subject=L"CN=Stanislav K.";
            certSigner_.thumbprint=L"A801E5F5F430D6D19164C856F79B8EFD23F83EB8";
            certSigner_.validity=L"2026-11-01 \u2013 2031-11-01";
            selection_.trustSigner=true;
            break;
        case Page::Installing:
            progressReverse_=false;
            progressMarquee_=false;
            rollbackFinishing_=false;
            percent_=43;
            progressValue_=4300;
            displayProgress_=4300;
            progressTarget_=4300;
            installStatusLine_=Text(IDS_SIMULATION_NOTE);
            break;
        case Page::SettingsBusy:
            holdReport_=Text(IDS_DEBUG_SETTINGS_BUSY_REPORT);
            break;
        case Page::ModulesBusy:
            holdReport_=L"GlassSettings.exe (PID 4120): GlassCore.dll, WndCompat.dll\r\n"
                        L"explorer.exe (PID 2080): ExplorerCompat.dll, TaskbarCompat.dll";
            break;
        case Page::ProcessesStuck:
            holdReport_=L"explorer.exe (PID 2080): ExplorerCompat.dll, TaskbarCompat.dll\r\n"
                        L"GlassSettings.exe (PID 4120): GlassCore.dll, WndCompat.dll";
            break;
        case Page::Cancelling:
            progressReverse_=true;
            progressMarquee_=false;
            progressValue_=displayProgress_=progressTarget_=4300;
            percent_=WizardProgress::Percent(progressValue_);
            installStatusLine_=Text(IDS_SIMULATION_ROLLBACK);
            break;
        case Page::Launching:
            progressReverse_=false;
            progressMarquee_=false;
            progressValue_=displayProgress_=progressTarget_=9000;
            percent_=90;
            installStatusLine_=Text(IDS_LAUNCH_TITLE);
            break;
        case Page::Complete:
            percent_=100;
            progressValue_=10000;
            displayProgress_=10000;
            progressTarget_=10000;
            progressReverse_=false;
            progressMarquee_=false;
            // Preview the "done with notes" variant of the finish page.
            finishWarnings_={{Text(IDS_WARN_SHELL_CLASSIC_CERT),
                              Text(IDS_WARN_SHELL_CLASSIC_HINT)+Text(IDS_DEBUG_SHELL_CLASSIC_DETAIL_SUFFIX)},
                             {Text(IDS_WARN_PLATFORM32_START),Text(IDS_WARN_PLATFORM_START_HINT)}};
            break;
        case Page::Error:
            errorReason_=Text(IDS_DEBUG_ERROR_REASON);
            break;
        case Page::FullCleanup:
            cleanupPlatformEligible_=true;
            cleanupOgEligible_=true;
            break;
        default:
            break;
        }
        SetPage(page);
    }
    void FinishDebugDemo() {
        debugDemoHold_=0;
        KillTimer(window,kDebugDemoTimer);
        debugDemoActive_=false;
        debugDemoPending_=false;
        certQueried_=false;
        certSigner_={};
        selection_.trustSigner=false;
        finishWarnings_.clear();
        accepted_=false;
        SendMessageW(accept_,BM_SETCHECK,BST_UNCHECKED,0);
        webState_.Reset();
        errorReason_.clear();
        holdReport_.clear();
        conflicts_.clear();
        cleanupPlatformEligible_=false;
        cleanupOgEligible_=false;
        runtimeStatus_.clear();
        runtimeError_.clear();
        progressReverse_=false;
        progressMarquee_=false;
        rollbackFinishing_=false;
        percent_=0;
        progressValue_=0;
        displayProgress_=0;
        progressTarget_=0;
        installStatusLine_.clear();
        InstallLog::Line(L"Debug page tour finished; returned to Welcome");
        SetPage(Page::Welcome);
    }
    static constexpr Page kDebugDemoSequence[]={
        Page::Welcome,Page::Checking,Page::Conflicts,Page::License,
        Page::Components,Page::Certificate,Page::FullCleanup,Page::Installing,
        Page::SettingsBusy,Page::ModulesBusy,Page::ProcessesStuck,Page::ConfirmCancel,Page::Cancelling,
        Page::Cancelled,Page::Launching,Page::Complete,Page::Error};
    void TickDebugDemo() {
        constexpr size_t count=sizeof(kDebugDemoSequence)/sizeof(kDebugDemoSequence[0]);
        if (!debugDemoActive_) { debugDemoHold_=0; KillTimer(window,kDebugDemoTimer); return; }
        if (debugDemoHold_) return;
        if (debugDemoStep_+1>=count) {
            // Keep the isolated native tour isolated: no normal wizard after preview.
            if (debugNativeDemo_) { debugDemoStep_=0; SetDebugDemoPage(kDebugDemoSequence[0]); return; }
            FinishDebugDemo(); return;
        }
        ++debugDemoStep_;
        SetDebugDemoPage(kDebugDemoSequence[debugDemoStep_]);
    }
#endif
#ifdef _DEBUG
    void TickSimulation() {
        const ULONGLONG now=GetTickCount64();
        if (simulateRollback_) {
            const ULONGLONG elapsed=now-simulateRollbackStarted_;
            progressMarquee_=false;
            progressValue_=displayProgress_=progressTarget_=WizardProgress::FadeToZero(
                rollbackProgress_.Start(),elapsed,kSimulatedRollbackDuration);
            percent_=WizardProgress::Percent(progressValue_);
            if (elapsed>=kSimulatedRollbackDuration) {
                simulateInstall_=false;
                simulateRollback_=false;
                cancelledDetail_=Text(IDS_SIMULATION_CANCELLED);
                KillTimer(window,kInstallTimer);
                SetPage(Page::Cancelled);
                return;
            }
            InvalidateRect(progress_,nullptr,FALSE); InvalidateFooter(); SyncWebViewState();
            return;
        }
        // The bar is hidden on the confirmation page: retain exactly the value
        // that was visible when the cancellation command was issued.
        if (page_==Page::ConfirmCancel) return;
        const ULONGLONG elapsed=now-started_;
        if (elapsed>=kDuration-5000 && page_!=Page::Launching) {
            launchStarted_=now;
            installStatusLine_=Text(IDS_LAUNCH_TITLE);
            SetPage(Page::Launching);
        }
        progressMarquee_=false;
        progressValue_=elapsed>=kDuration ? 10000 : static_cast<int>(elapsed*10000/kDuration);
        displayProgress_=progressValue_; percent_=WizardProgress::Percent(progressValue_);
        if (elapsed>=kDuration && launchStarted_ && now-launchStarted_>=5000) {
            simulateInstall_=false; KillTimer(window,kInstallTimer); SetPage(Page::Complete); return;
        }
        InvalidateRect(progress_,nullptr,FALSE); InvalidateFooter(); SyncWebViewState();
    }
#endif
    void Tick() {
#ifdef _DEBUG
        if(simulateInstall_){TickSimulation();return;}
#endif
        if (installEngine_.TakeErrorPageRequest()) {
            ShowFailurePage(false);
            installEngine_.NotifyErrorPageShown();
        }
        if (page_==Page::Error) {
            if (installEngine_.Poll()) { ShowFailurePage(true); return; }
            installStatusLine_=installEngine_.StatusLine();
            SyncWebViewState();
            return;
        }
        if (page_!=Page::Installing && page_!=Page::SettingsBusy && page_!=Page::ModulesBusy && page_!=Page::ProcessesStuck &&
            page_!=Page::ConfirmCancel && page_!=Page::Cancelling && page_!=Page::Launching) return;

        const ULONGLONG now=GetTickCount64();
        const bool finished=installEngine_.Poll();
        if (finished && installEngine_.WasCancelled()) {
            if (!installEngine_.RollbackSucceeded()) { ShowFailurePage(true); return; }
            if (!progressReverse_) BeginRollbackVisual(now);
            if (!rollbackFinishing_) {
                // The engine succeeded, including MSI, registry and host work.
                // Only now may the held remainder finish animating to zero.
                rollbackFinishing_=true;
                rollbackFinishStarted_=now;
                rollbackFinishFrom_=progressValue_;
                rollbackProgress_.Finish();
                progressTarget_=0;
                progressMarquee_=false;
                installStatusLine_=Text(IDS_STATUS_ROLLBACK);
                if (page_!=Page::Cancelling) ShowCancelling();
            }
            progressValue_=displayProgress_=WizardProgress::FadeToZero(
                rollbackFinishFrom_,now-rollbackFinishStarted_,kRollbackFinishMs);
            percent_=WizardProgress::Percent(progressValue_);
            if (now-rollbackFinishStarted_>=kRollbackFinishMs || !rollbackFinishFrom_) {
                KillTimer(window,kInstallTimer);
                cancelledDetail_=installEngine_.RollbackNote();
                SetPage(Page::Cancelled);
                return;
            }
            InvalidateRect(progress_,nullptr,FALSE); InvalidateFooter();
            if (now-lastWebPush_>=100) { lastWebPush_=now; SyncWebViewState(); }
            return;
        }
        if (finished && !installEngine_.Succeeded()) { ShowFailurePage(true); return; }
        if (page_==Page::ConfirmCancel) { progressTickMs_=now; return; }
        if (installEngine_.HasHostLaunchWork() && (installEngine_.IsLaunchingPhase() || (finished && installEngine_.Succeeded()))) {
            if (!launchStarted_) launchStarted_=now;
            if (page_!=Page::Launching) SetPage(Page::Launching);
        } else if (page_!=Page::ConfirmCancel && page_!=Page::Cancelling) {
            const auto hold=installEngine_.CurrentHold();
            if (hold==InstallEngine::HoldKind::Settings && page_!=Page::SettingsBusy) {
                holdReport_=installEngine_.HoldReport(); SetPage(Page::SettingsBusy);
            } else if ((hold==InstallEngine::HoldKind::Modules || hold==InstallEngine::HoldKind::MissingHelper) && page_!=Page::ModulesBusy) {
                holdReport_=installEngine_.HoldReport(); SetPage(Page::ModulesBusy);
            } else if (hold==InstallEngine::HoldKind::Processes && page_!=Page::ProcessesStuck) {
                holdReport_=installEngine_.HoldReport(); SetPage(Page::ProcessesStuck);
            } else if (hold==InstallEngine::HoldKind::None &&
                       (page_==Page::SettingsBusy || page_==Page::ModulesBusy || page_==Page::ProcessesStuck)) SetPage(Page::Installing);
        }

        const ULONGLONG dt=progressTickMs_ ? now-progressTickMs_ : kInstallTimerMs;
        progressTickMs_=now;
        const bool engineReverse=installEngine_.IsProgressReverse();
        if ((page_==Page::Cancelling || engineReverse) && !progressReverse_)
            BeginRollbackVisual(now);
        if (progressReverse_) {
            // Stale installation callbacks and unknown rollback stages must not
            // move the strip; reliable remaining-work reports can only shrink it.
            progressMarquee_=false;
            rollbackProgress_.ReportRemaining(installEngine_.ProgressUnits(),
                engineReverse && !installEngine_.IsMarquee());
            progressTarget_=rollbackProgress_.Target();
        } else {
            progressMarquee_=installEngine_.IsMarquee();
            if (!progressMarquee_) {
                int reported=WizardProgress::ClampUnits(installEngine_.ProgressUnits());
                if (page_==Page::Launching && launchStarted_) {
                    const int cap=8800+static_cast<int>(std::min<ULONGLONG>(5000,now-launchStarted_)*1200/5000);
                    reported=std::min(reported,cap);
                }
                // Several installer phases reset their counters. Do not make an
                // installation bar retract when a phase changes.
                progressTarget_=std::max(progressTarget_,reported);
            }
        }
        const double alpha=std::min(1.0,static_cast<double>(dt)/kProgressSmoothTauMs);
        displayProgress_=WizardProgress::SmoothTowards(displayProgress_,progressTarget_,alpha);
        progressValue_=displayProgress_;
        percent_=WizardProgress::Percent(progressValue_);
        // While MSI is acknowledging cancellation, its callbacks still describe
        // installation, not overall rollback progress.
        installStatusLine_=page_==Page::Cancelling && !engineReverse
            ? Text(IDS_STATUS_ROLLBACK) : installEngine_.StatusLine();
        if (finished && installEngine_.Succeeded() && (!installEngine_.HasHostLaunchWork() || (launchStarted_ && now-launchStarted_>=5000))) {
            KillTimer(window,kInstallTimer); progressValue_=displayProgress_=10000; percent_=100;
            finishWarnings_=installEngine_.FinishWarnings();
            SetPage(Page::Complete); return;
        }
        InvalidateRect(progress_,nullptr,FALSE); InvalidateFooter();
        if (now-lastWebPush_>=100) { lastWebPush_=now; SyncWebViewState(); }
    }
    bool InterruptCheckingWorker(std::thread& worker) {
        if (!worker.joinable()) return false;
        const HANDLE handle=worker.native_handle();
        if (WaitForSingleObject(handle,0)==WAIT_OBJECT_0) return false;
        (void)CancelSynchronousIo(handle);
        return true;
    }
    void CompleteCheckingClose() {
        const bool inspectionPending=InterruptCheckingWorker(inspectThread_);
        const bool versionPending=InterruptCheckingWorker(versionCheckThread_);
        if (!inspectionPending && !versionPending) {
            InstallLog::Line(L"Component check cancellation complete; closing setup");
            DestroyWindow(window);
        }
    }
    void RequestClose() {
        if (controllerTransitionPending_ || checkingClosePending_) return;
#ifdef _DEBUG
        if (debugDemoActive_ || (debugDemoPending_ && page_==Page::Welcome)) {
            debugDemoHold_=0; KillTimer(window,kDebugDemoTimer); debugDemoActive_=false; debugDemoPending_=false;
            DestroyWindow(window); return;
        }
#endif
        if (runtimeThread_.joinable()) {
            runtimeCancel_.store(true); EnableWindow(cancel_,FALSE); return;
        }
        if (page_==Page::Cancelling || page_==Page::Launching || page_==Page::ConfirmCancel ||
            (page_==Page::Error && failurePending_)) return;
        if (page_==Page::Installing || page_==Page::SettingsBusy || page_==Page::ModulesBusy || page_==Page::ProcessesStuck) {
            const int visibleAtRequest=visibleProgress_.PaintedOr(progressValue_);
#ifdef _DEBUG
            if (simulateInstall_) {
                visibleProgress_.Capture(visibleAtRequest);
                beforeCancel_=page_; SetPage(Page::ConfirmCancel); return;
            }
#endif

            if (installEngine_.PauseForCancelDecision()) {
                visibleProgress_.Capture(visibleAtRequest);
                beforeCancel_=page_; SetPage(Page::ConfirmCancel);
            }
            return;
        }
        if (page_==Page::Checking && (inspectThread_.joinable() || versionCheckThread_.joinable())) {
            checkingClosePending_=true;
            inspectStop_.store(true,std::memory_order_release);
            versionCheckCancel_.store(true,std::memory_order_release);
            InstallLog::Line(L"Component check cancellation requested; waiting for worker exit");
            checkingStatus_=PRIMARYLANGID(gLanguage)==LANG_RUSSIAN?L"Отменяем проверку…":L"Cancelling checks…";
            EnableWindow(cancel_,FALSE);
            SyncWebViewState();
            InvalidateContent();
            SetTimer(window,kCheckingCloseTimer,100,nullptr);
            CompleteCheckingClose();
            return;
        }
        if (IsControllerChild() && startupPending_ && !controllerStartupAccepted_) {
            controllerStartupCancelled_=true;
            SignalControllerStartupCancellation();
        }
        DestroyWindow(window);
    }
    void ShowDeferredControllerWindow() {
        if (!controllerWindowDeferred_) return;
        controllerWindowDeferred_=false;
        KillTimer(window,kControllerWebTimer);
        RedrawWindow(window,nullptr,nullptr,RDW_INVALIDATE|RDW_ERASE|RDW_UPDATENOW|RDW_ALLCHILDREN);
        ShowWindow(window,SW_SHOW);
        RedrawWindow(window,nullptr,nullptr,RDW_INVALIDATE|RDW_ERASE|RDW_UPDATENOW|RDW_ALLCHILDREN);
    }
    void ShowReadyControllerWindow() {
        if (controllerStartupAccepted_ && (webReady_ || nativeStartupFallback_)) ShowDeferredControllerWindow();
    }
    void WebFailure(HRESULT hr) {
        KillTimer(window,kControllerWebTimer);
        reuseLanguageWeb_=false;
        nativeStartupFallback_=true;
        webError_ = FAILED(hr) ? hr : E_FAIL;
        InstallLog::LineFormat(L"Setup WebView2 fallback: hr=0x%08lX navigation=%d bridge=%d",webError_,webDocumentReady_?1:0,webBridgeReady_?1:0);
        webReady_ = webDocumentReady_ = webBridgeReady_ = false;
        webState_.Reset();
#ifdef _DEBUG
        if (debugDemoPending_) {
            debugDemoPending_=false;
            EnableWindow(back_,TRUE);
            EnableWindow(next_,page_!=Page::License || accepted_);
        }
#endif
        web_.SetVisible(false);
        ShowWindow(webHost_,SW_HIDE);
        SetPage(page_);
        if (versionCheckAwaitingWeb_ && bootstrapRuntimeIfWebFails_ && !maintenanceMode_) {
            versionCheckAwaitingWeb_=false;
            KillTimer(window,kWebWaitTimer);
            if (!closing_) StartRuntimeInstallation();
        } else ResumeVersionCheckAfterWeb();
        ShowReadyControllerWindow();
        InvalidateContent();
    }
    HRESULT HandleWebMessage(const std::wstring& message) {
        if (closing_) return S_OK;
        if (message==L"cancel") { RequestClose(); return S_OK; }
#ifdef _DEBUG
        if (message==L"demo-hold") { SetDebugDemoHold(1,true); return S_OK; }
        if (message==L"demo-release") { SetDebugDemoHold(1,false); return S_OK; }
#endif
        if (message==L"ready") {
            webBridgeReady_=true;
            CompleteWebViewStartup();
            return S_OK;
        }
        if(page_==Page::FullCleanup&&message.rfind(L"cleanup:",0)==0) {
            if(cleanupPlatformEligible_&&(message==L"cleanup:platform:1"||message==L"cleanup:platform:0"))selection_.cleanupUserData=message.back()==L'1';
            if(cleanupOgEligible_&&(message==L"cleanup:og:1"||message==L"cleanup:og:0"))selection_.cleanupOpenGlassConfig=message.back()==L'1';
            SyncWebViewState();return S_OK;
        }
        if (page_==Page::Components && !DebugDemoLocksControls()) {
            if(message==L"metadata-retry:openglass"||message==L"metadata-retry:secureUxTheme") {
                RetryVendorMetadata(message.substr(15));return S_OK;
            }
            if(message==L"catalog-retry"){RetryProductCatalog();return S_OK;}
            if((ogMetadataBlocked_&&!ogMetadataLocal_&&message==L"component:openglass:1")||
               (sutMetadataBlocked_&&!sutMetadataLocal_&&message==L"component:secureUxTheme:1")){SyncWebViewState();return S_OK;}
            const bool planEdited=message.rfind(L"component:",0)==0||message==L"components:select-all";
            static constexpr const wchar_t* downloadIds[]={L"x64",L"x86",L"settings64",L"settings32",L"openglass",L"secureUxTheme",L"openglassResources",L"symbols64",L"symbols32"};
            for(std::size_t i=0;i<std::size(downloadIds);++i)if(message==L"download-retry:"+std::wstring(downloadIds[i])) {
                downloads_.Retry(i);SyncWebViewState();return S_OK;
            }
            if(message.rfind(L"component:",0)==0) {fullCleanupReviewed_=false;selection_.cleanupUserData=selection_.cleanupOpenGlassConfig=false;}
            const bool os64=GlassInstallUtil::IsOs64Bit();
            // Выбор карточки не тянет за собой основную платформу: принудительная
            // отметка уместна только при установке с нуля/обновлении, где карточка
            // уже отмечена и заблокирована.
            unsigned managedRow=9;
            for(const auto& entry:{std::pair<const wchar_t*,unsigned>{L"x64",0},{L"x86",1},{L"settings64",2},{L"openglass",3},{L"settings32",5},{L"openglassResources",6},{L"symbols64",7},{L"symbols32",8}})
                if(message==L"component:"+std::wstring(entry.first)+L":remove" ||
                   message==L"component:"+std::wstring(entry.first)+L":0" ||
                   message==L"component:"+std::wstring(entry.first)+L":1")managedRow=entry.second;
            if(managedRow<9) {
                if(message==L"component:"+std::wstring(managedRow==0?L"x64":managedRow==1?L"x86":managedRow==2?L"settings64":managedRow==3?L"openglass":managedRow==6?L"openglassResources":managedRow==7?L"symbols64":managedRow==8?L"symbols32":L"settings32")+L":remove") {
                    bool present=false;
                    {std::lock_guard<std::mutex> lock(inspectMutex_);
                        present=managedRow==0?inspect_.x64.installed:managedRow==1?inspect_.x86.installed:managedRow==2?inspect_.settings64.installed:managedRow==3?(inspect_.og.installed||(inspect_.og.residual&&inspect_.og.residualSafe)):managedRow==6?inspect_.openGlassResources.installed:managedRow==7?inspect_.symbols64.installed:managedRow==8?inspect_.symbols32.installed:inspect_.settings32.installed;}
                    if(inspectReady_.load(std::memory_order_acquire)&&present&&(os64||(managedRow!=0&&managedRow!=2&&managedRow!=3&&managedRow!=6&&managedRow!=7))) {
                        selection_.removeMask|=1u<<managedRow;
                        if(managedRow==0)selection_.platform64=false;
                        if(managedRow==1)selection_.platform32=false;
                        if(managedRow==2)selection_.settings64=false;
                        if(managedRow==3)selection_.openGlass=false;
                        if(managedRow==5)selection_.settings32=false;
                        if(managedRow==6)selection_.openGlassResources=false;
                        if(managedRow==7)selection_.symbols64=false;
                        if(managedRow==8)selection_.symbols32=false;
                        selection_.SyncSettings(os64);
                    }
                }else if(message.back()==L'0'||message.back()==L'1')selection_.removeMask&=~(1u<<managedRow);
            }
            if(message==L"components:select-all") {
                selection_.removeMask=0;
                selection_.platform64=os64;selection_.platform32=true;selection_.settings64=os64;selection_.settings32=true;selection_.SyncSettings(os64); // Fresh OG/Resources stay manual; installed updates are page recommendations.
                std::lock_guard<std::mutex> lock(inspectMutex_);
                if(!selection_.secureUxThemeRemove)selection_.secureUxTheme=(!sutMetadataBlocked_||sutMetadataLocal_) && !inspect_.secureUxTheme.installed && !SecureUxThemeSelectionBlocked();
            }
            else if (message==L"component:x64:1" || message==L"component:x64:0") selection_.platform64=os64 && message.back()==L'1';
            else if (message==L"component:x86:1" || message==L"component:x86:0") selection_.platform32=message.back()==L'1';
            else if (message==L"component:settings64:1" || message==L"component:settings64:0") {
                selection_.settings64=os64 && message.back()==L'1';selection_.SyncSettings(os64);
            }
            else if (message==L"component:settings32:1" || message==L"component:settings32:0") {
                selection_.settings32=message.back()==L'1';selection_.SyncSettings(os64);
            }
            else if(message==L"component:symbols64:1"||message==L"component:symbols64:0") selection_.symbols64=os64&&message.back()==L'1';
            else if(message==L"component:symbols32:1"||message==L"component:symbols32:0") selection_.symbols32=message.back()==L'1';
            else if(message==L"component:openglassResources:1"||message==L"component:openglassResources:0") {
                selection_.openGlassResources=message.back()==L'1'&&os64;
            }
            else if (message==L"component:openglass:1" || message==L"component:openglass:0") selection_.openGlass=os64 && message.back()==L'1';
            else if(message==L"component:secureUxTheme:remove") {
                std::lock_guard<std::mutex> lock(inspectMutex_);
                if(SecureUxThemeRemovalSupportedLocked()&&SecureUxRemovalDependencySatisfiedLocked()) {
                    selection_.secureUxRemovalWithoutSettings=NoSettingsInstalledLocked()&&!(os64?selection_.Settings64(true):selection_.Settings32(false));
                    selection_.secureUxTheme=false;selection_.secureUxThemeRemove=true;
                    secureUxRemovalCode_=inspect_.officialSecureUxThemeCode;
                }
            }
            else if (message==L"component:secureUxTheme:1" || message==L"component:secureUxTheme:0") {
                selection_.secureUxThemeRemove=false;selection_.secureUxRemovalWithoutSettings=false;secureUxRemovalCode_.clear();
                const bool checked=message.back()==L'1';
                std::lock_guard<std::mutex> lock(inspectMutex_);
                if (!SecureUxThemeSelectionBlocked())
                    selection_.secureUxTheme=checked && (!sutMetadataBlocked_||sutMetadataLocal_) && !inspect_.secureUxTheme.installed;
                else
                    ClampSecureUxThemeSelection();
            }
            {std::lock_guard<std::mutex> lock(inspectMutex_);
                if(selection_.secureUxThemeRemove&&(!SecureUxRemovalDependencySatisfiedLocked()||
                    (NoSettingsInstalledLocked()&&!selection_.secureUxRemovalWithoutSettings&&!(os64?selection_.Settings64(true):selection_.Settings32(false))))) {
                    selection_.secureUxThemeRemove=false;selection_.secureUxRemovalWithoutSettings=false;secureUxRemovalCode_.clear();
                }
            }
            InstallLog::LineFormat(L"Component plan: removeMask=0x%X applyOG=%d applyResources=%d applySUT=%d inspectReady=%d downloadPending=%d downloadsReady=%d resourcesReady=%d failurePending=%d canApply=%d",
                selection_.removeMask,selection_.openGlass?1:0,selection_.openGlassResources?1:0,selection_.secureUxTheme?1:0,
                inspectReady_.load()?1:0,downloadContinuePending_?1:0,DownloadsReady()?1:0,
                GlassProducts::ResourcesPlanReady(selection_,os64,resourcesPrerequisiteReady_)?1:0,failurePending_?1:0,ComponentsReady()?1:0);
            EnableWindow(next_,!failurePending_ && ComponentsReady());
            UpdateNextText();
            SyncWebViewState();
            // Правка плана во время подготовки — это не «Применить». Снятые
            // продукты уже отменены сверкой выше; остальные не уходят в установку,
            // пока пользователь снова не нажмёт «Применить».
            if(planEdited)serverDownloadDeferred_=false;
            if(planEdited&&downloadContinuePending_){
                downloadContinuePending_=false;
                InstallLog::Line(L"Apply continuation cleared: product plan changed during preparation");
                EnableWindow(next_,!failurePending_ && ComponentsReady());
                UpdateDownloadProgress();
            }
            return S_OK;
        }
        if (page_==Page::Certificate && !DebugDemoLocksControls() &&
            (message==L"certificate:1" || message==L"certificate:0")) {
            selection_.trustSigner=message==L"certificate:1";
            SyncWebViewState();
            return S_OK;
        }
        if (page_==Page::License && !DebugDemoLocksControls() &&
            (message==L"accept:1" || message==L"accept:0")) {
            accepted_=message==L"accept:1";
            SendMessageW(accept_,BM_SETCHECK,accepted_?BST_CHECKED:BST_UNCHECKED,0);
            EnableWindow(next_,accepted_);
            SyncWebViewState();
        }
        return S_OK;
    }
    void InitializeWebView() {
        if (NativeDemo()) return;
        const WizardUi::WebHost::Events events{
            this,
            [](void* context) { static_cast<Installer*>(context)->OnWebReady(); },
            [](void* context,HRESULT hr) { static_cast<Installer*>(context)->WebFailure(hr); },
            [](void* context,const std::wstring& message) { static_cast<Installer*>(context)->HandleWebMessage(message); }
        };
        if (reuseLanguageWeb_) {
            const HRESULT hr=web_.NavigateSetupDocument(PRIMARYLANGID(gLanguage)==LANG_RUSSIAN,events);
            if (FAILED(hr)) { web_.Close(); WebFailure(hr); return; }
        } else web_.Start(window,webHost_,gInstance,PRIMARYLANGID(gLanguage)==LANG_RUSSIAN,L"InstallerWebView2",true,events);
        // The reused language WebView remains visible during navigation.
        if (StartupLoading() && page_==Page::Welcome && controlsReady_) ShowContentControls();
    }
    void OnWebReady() {
        webDocumentReady_=true;
        CompleteWebViewStartup();
    }
    void CompleteWebViewStartup() {
        if (closing_ || webReady_ || !webDocumentReady_ || !webBridgeReady_) return;
        KillTimer(window,kControllerWebTimer);
        InstallLog::Line(L"Setup WebView2 navigation and bridge ready");
        KillTimer(window,kFadeTimer);
        transitioning_=false;
        webReady_=true; webError_=S_OK;
        reuseLanguageWeb_=false;
        UpdateErrorPulseTimer();
        if (StartupLoading() && page_==Page::Welcome) {
            // Make the WebView child visible before revealing its top-level
            // window; otherwise the empty native surface can flash on handoff.
            ShowContentControls();
            SyncWebViewState();
            CompleteStartupIfReady();
            ResumeVersionCheckAfterWeb();
            if (!closing_) ShowReadyControllerWindow();
            InvalidateContent();
            return;
        }
        SetPage(page_);
        SyncWebViewState();
        ShowReadyControllerWindow();
        CompleteStartupIfReady();
#ifdef _DEBUG
        MaybeStartDebugDemo();
#endif
        InvalidateContent();
    }
    void DrawLabel(HDC dc, const std::wstring& s, RECT rect, HFONT font, COLORREF color,
                   UINT format = DT_LEFT | DT_TOP | DT_WORDBREAK | DT_NOPREFIX) {
        HGDIOBJ old = SelectObject(dc,font);
        SetBkMode(dc,TRANSPARENT); SetTextColor(dc,color);
        DrawTextW(dc,s.c_str(),static_cast<int>(s.size()),&rect,format);
        SelectObject(dc,old);
    }
    void DrawComponentActionBadge(HDC dc, GlassProducts::ProductCondition condition, int x, int y) {
        const UINT badgeId=ComponentBadgeId(condition);
        if (!badgeId) return;
        COLORREF fill=RGB(30,52,58), border=RGB(90,150,160), ink=RGB(200,235,240);
        if (condition==GlassProducts::ProductCondition::UpdateAvailable) {
            fill=RGB(62,48,35); border=RGB(194,153,81); ink=RGB(255,223,157);
        } else if (condition==GlassProducts::ProductCondition::Healthy) {
            fill=RGB(28,57,48); border=RGB(86,169,125); ink=RGB(184,244,209);
        } else if (condition==GlassProducts::ProductCondition::Damaged) {
            fill=RGB(66,32,36); border=RGB(196,92,92); ink=RGB(255,196,196);
        }
        constexpr int width=140, height=24;
        {
            Gdiplus::Graphics g(dc);
            g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
            Gdiplus::RectF bounds(GdiReal(Scale(x)),GdiReal(Scale(y)),GdiReal(Scale(width)),GdiReal(Scale(height)));
            Gdiplus::GraphicsPath path;
            AddRoundedRectPath(path,bounds,GdiReal(Scale(12)));
            Gdiplus::SolidBrush brush(Gdiplus::Color(255,GetRValue(fill),GetGValue(fill),GetBValue(fill)));
            Gdiplus::Pen edge(Gdiplus::Color(255,GetRValue(border),GetGValue(border),GetBValue(border)),GdiReal(Scale(1)));
            g.FillPath(&brush,&path); g.DrawPath(&edge,&path);
        }
        DrawLabel(dc,Text(badgeId),Box(x+8,y,width-14,height),small_,ink,
            DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
    }
    void DrawMandatoryLock(HDC dc, int x, int y) {
        // A separate two-colour icon, not tinted by the installation action.
        Gdiplus::Graphics g(dc);
        g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
        Gdiplus::Pen shackle(Gdiplus::Color(255,167,223,255),GdiReal(Scale(3)));
        g.DrawArc(&shackle,GdiInt(Scale(x+7)),GdiInt(Scale(y+2)),GdiInt(Scale(10)),GdiInt(Scale(14)),180.0f,180.0f);
        Gdiplus::GraphicsPath body;
        AddRoundedRectPath(body,Gdiplus::RectF(GdiReal(Scale(x+4)),GdiReal(Scale(y+10)),
            GdiReal(Scale(16)),GdiReal(Scale(13))),GdiReal(Scale(3)));
        Gdiplus::SolidBrush gold(Gdiplus::Color(255,239,185,79));
        Gdiplus::Pen rim(Gdiplus::Color(255,255,226,163),GdiReal(Scale(1)));
        g.FillPath(&gold,&body); g.DrawPath(&rim,&body);
        Gdiplus::SolidBrush keyhole(Gdiplus::Color(255,87,60,56));
        g.FillEllipse(&keyhole,GdiInt(Scale(x+10)),GdiInt(Scale(y+14)),GdiInt(Scale(4)),GdiInt(Scale(4)));
        Gdiplus::Pen stem(Gdiplus::Color(255,87,60,56),GdiReal(Scale(2)));
        g.DrawLine(&stem,GdiInt(Scale(x+12)),GdiInt(Scale(y+17)),GdiInt(Scale(x+12)),GdiInt(Scale(y+20)));
    }
    void DrawBrandMark(HDC dc, int x, int y) {
        Gdiplus::Graphics g(dc);
        g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
        Gdiplus::RectF a(static_cast<Gdiplus::REAL>(Scale(x)),static_cast<Gdiplus::REAL>(Scale(y)),
                         static_cast<Gdiplus::REAL>(Scale(16)),static_cast<Gdiplus::REAL>(Scale(20)));
        Gdiplus::RectF b(static_cast<Gdiplus::REAL>(Scale(x+8)),static_cast<Gdiplus::REAL>(Scale(y+5)),
                         static_cast<Gdiplus::REAL>(Scale(16)),static_cast<Gdiplus::REAL>(Scale(20)));
        Gdiplus::GraphicsPath first,second;
        AddRoundedRectPath(first,a,static_cast<Gdiplus::REAL>(Scale(4)));
        AddRoundedRectPath(second,b,static_cast<Gdiplus::REAL>(Scale(4)));
        Gdiplus::LinearGradientBrush fillA(a,Gdiplus::Color(105,177,232,255),
            Gdiplus::Color(72,141,110,255),Gdiplus::LinearGradientModeForwardDiagonal);
        Gdiplus::LinearGradientBrush fillB(b,Gdiplus::Color(115,232,193,255),
            Gdiplus::Color(64,117,156,255),Gdiplus::LinearGradientModeForwardDiagonal);
        Gdiplus::Pen outline(Gdiplus::Color(150,210,233,255),static_cast<Gdiplus::REAL>(Scale(1)));
        g.FillPath(&fillA,&first); g.DrawPath(&outline,&first);
        g.FillPath(&fillB,&second); g.DrawPath(&outline,&second);
    }
    void DrawSuccessIllustration(HDC dc) {
        Gdiplus::Graphics g(dc);
        g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
        const Gdiplus::REAL cx=static_cast<Gdiplus::REAL>(Scale(790));
        const Gdiplus::REAL cy=static_cast<Gdiplus::REAL>(Scale(260));
        const Gdiplus::REAL outer=static_cast<Gdiplus::REAL>(Scale(165));
        Gdiplus::SolidBrush glow(Gdiplus::Color(24,129,112,213));
        g.FillEllipse(&glow,GdiReal(cx-outer),GdiReal(cy-outer),GdiReal(outer*2),GdiReal(outer*2));
        Gdiplus::Pen orbit(Gdiplus::Color(72,193,180,255),static_cast<Gdiplus::REAL>(Scale(1)));
        orbit.SetDashStyle(Gdiplus::DashStyleDash);
        g.DrawEllipse(&orbit,GdiReal(cx-outer),GdiReal(cy-outer),GdiReal(outer*2),GdiReal(outer*2));
        Gdiplus::Pen innerOrbit(Gdiplus::Color(50,167,221,223),static_cast<Gdiplus::REAL>(Scale(1)));
        g.DrawEllipse(&innerOrbit,GdiReal(cx-outer*0.78f),GdiReal(cy-outer*0.78f),GdiReal(outer*1.56f),GdiReal(outer*1.56f));
        Gdiplus::SolidBrush disc(Gdiplus::Color(220,23,25,47));
        g.FillEllipse(&disc,GdiReal(cx-Scale(82)),GdiReal(cy-Scale(82)),GdiReal(Scale(164)),GdiReal(Scale(164)));
        Gdiplus::Pen ring(Gdiplus::Color(220,200,190,255),static_cast<Gdiplus::REAL>(Scale(2)));
        g.DrawEllipse(&ring,GdiReal(cx-Scale(82)),GdiReal(cy-Scale(82)),GdiReal(Scale(164)),GdiReal(Scale(164)));
        Gdiplus::Pen check(Gdiplus::Color(255,226,255,245),static_cast<Gdiplus::REAL>(Scale(8)));
        check.SetStartCap(Gdiplus::LineCapRound); check.SetEndCap(Gdiplus::LineCapRound);
        check.SetLineJoin(Gdiplus::LineJoinRound);
        Gdiplus::PointF points[3] = {
            {cx-static_cast<Gdiplus::REAL>(Scale(37)),cy+static_cast<Gdiplus::REAL>(Scale(1))},
            {cx-static_cast<Gdiplus::REAL>(Scale(9)),cy+static_cast<Gdiplus::REAL>(Scale(28))},
            {cx+static_cast<Gdiplus::REAL>(Scale(43)),cy-static_cast<Gdiplus::REAL>(Scale(34))}
        };
        g.DrawLines(&check,points,3);
        Gdiplus::SolidBrush spark(Gdiplus::Color(225,167,221,223));
        g.FillEllipse(&spark,GdiReal(cx+Scale(116)),GdiReal(cy-Scale(83)),GdiReal(Scale(7)),GdiReal(Scale(7)));
        g.FillEllipse(&spark,GdiReal(cx-Scale(128)),GdiReal(cy+Scale(85)),GdiReal(Scale(5)),GdiReal(Scale(5)));
    }
    void DrawLeftTextMask(HDC dc, int width) {
        Gdiplus::Graphics g(dc);
        Gdiplus::LinearGradientBrush shade(
            Gdiplus::Point(0,0),Gdiplus::Point(Scale(width),0),
            Gdiplus::Color(255,16,18,37),Gdiplus::Color(0,16,18,37));
        g.FillRectangle(&shade,GdiInt(0),GdiInt(0),GdiInt(Scale(width)),GdiInt(Scale(kHtmlHeight)));
    }
    void DrawHeroPanel(HDC dc, int x, int y, int width, int height, COLORREF accentColor) {
        RECT r=Box(x,y,width,height);
        Gdiplus::Graphics g(dc);
        g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
        Gdiplus::RectF bounds(static_cast<Gdiplus::REAL>(r.left),static_cast<Gdiplus::REAL>(r.top),
            static_cast<Gdiplus::REAL>(r.right-r.left),static_cast<Gdiplus::REAL>(r.bottom-r.top));
        Gdiplus::GraphicsPath path;
        AddRoundedRectPath(path,bounds,static_cast<Gdiplus::REAL>(Scale(18)));
        Gdiplus::LinearGradientBrush fill(bounds,Gdiplus::Color(247,21,23,45),
            Gdiplus::Color(243,15,17,34),Gdiplus::LinearGradientModeVertical);
        g.FillPath(&fill,&path);
        const Gdiplus::Color accent(190,GetRValue(accentColor),GetGValue(accentColor),GetBValue(accentColor));
        Gdiplus::Pen border(Gdiplus::Color(92,GetRValue(accentColor),GetGValue(accentColor),GetBValue(accentColor)),
            static_cast<Gdiplus::REAL>(Scale(1)));
        g.DrawPath(&border,&path);
        Gdiplus::Pen rail(accent,static_cast<Gdiplus::REAL>(Scale(2)));
        rail.SetStartCap(Gdiplus::LineCapRound); rail.SetEndCap(Gdiplus::LineCapRound);
        g.DrawLine(&rail,GdiInt(r.left+Scale(2)),GdiInt(r.top+Scale(26)),GdiInt(r.left+Scale(2)),GdiInt(r.bottom-Scale(26)));
        Gdiplus::Pen highlight(Gdiplus::Color(32,255,255,255),static_cast<Gdiplus::REAL>(Scale(1)));
        g.DrawLine(&highlight,GdiInt(r.left+Scale(20)),GdiInt(r.top+Scale(1)),GdiInt(r.right-Scale(20)),GdiInt(r.top+Scale(1)));
    }
    void DrawVersionCard(HDC dc, int x, int y, int width, int height,
                         const std::wstring& label, const std::wstring& version, COLORREF tint) {
        {
            Gdiplus::Graphics g(dc);
            g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
            Gdiplus::RectF r(static_cast<Gdiplus::REAL>(Scale(x)),static_cast<Gdiplus::REAL>(Scale(y)),
                static_cast<Gdiplus::REAL>(Scale(width)),static_cast<Gdiplus::REAL>(Scale(height)));
            Gdiplus::GraphicsPath path;
            AddRoundedRectPath(path,r,static_cast<Gdiplus::REAL>(Scale(14)));
            Gdiplus::LinearGradientBrush fill(r,Gdiplus::Color(238,31,32,57),
                Gdiplus::Color(226,20,22,43),Gdiplus::LinearGradientModeVertical);
            Gdiplus::Pen border(Gdiplus::Color(138,GetRValue(tint),GetGValue(tint),GetBValue(tint)),
                static_cast<Gdiplus::REAL>(Scale(1)));
            g.FillPath(&fill,&path); g.DrawPath(&border,&path);
        }
        const RECT labelRect=Box(x+13,y+13,width-26,18);
        const RECT versionRect=Box(x+13,y+35,width-26,height-43);
        DrawLabel(dc,label,labelRect,small_,RGB(169,174,199),
            DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
        const std::wstring displayVersion=version.empty()?std::wstring(L"—"):version;
        DrawLabel(dc,displayVersion,versionRect,heading_,RGB(247,245,255),
            DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
    }

    void DrawFailureIllustration(HDC dc, bool warning) {
        const ULONGLONG now=GetTickCount64();
        const double phase=static_cast<double>(now%6100)/6100.0;
        const double wave=0.5+0.5*std::sin(phase*6.283185307179586);
        const Gdiplus::REAL cx=static_cast<Gdiplus::REAL>(Scale(795));
        const Gdiplus::REAL cy=static_cast<Gdiplus::REAL>(Scale(261));
        const Gdiplus::REAL outer=static_cast<Gdiplus::REAL>(Scale(165));
        const BYTE accentR=warning?240:255,accentG=warning?194:127,accentB=warning?122:151;
        const BYTE softR=warning?255:255,softG=warning?217:197,softB=warning?166:207;
        const BYTE glowR=warning?226:229,glowG=warning?186:80,glowB=warning?120:111;
        Gdiplus::Graphics g(dc);
        g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
        Gdiplus::SolidBrush glow(Gdiplus::Color(static_cast<BYTE>(20+14*wave),glowR,glowG,glowB));
        g.FillEllipse(&glow,GdiReal(cx-outer),GdiReal(cy-outer),GdiReal(outer*2),GdiReal(outer*2));
        Gdiplus::Pen orbit(Gdiplus::Color(92,accentR,accentG,accentB),static_cast<Gdiplus::REAL>(Scale(1)));
        orbit.SetDashStyle(Gdiplus::DashStyleDash);
        g.DrawEllipse(&orbit,GdiReal(cx-outer),GdiReal(cy-outer),GdiReal(outer*2),GdiReal(outer*2));
        Gdiplus::Pen innerOrbit(Gdiplus::Color(54,softR,softG,softB),static_cast<Gdiplus::REAL>(Scale(1)));
        g.DrawEllipse(&innerOrbit,GdiReal(cx-outer*0.78f),GdiReal(cy-outer*0.78f),GdiReal(outer*1.56f),GdiReal(outer*1.56f));
        const double angle=phase*6.283185307179586+0.6;
        const Gdiplus::REAL px=cx+static_cast<Gdiplus::REAL>(std::cos(angle))*outer;
        const Gdiplus::REAL py=cy+static_cast<Gdiplus::REAL>(std::sin(angle))*outer*0.72f;
        Gdiplus::SolidBrush orbitGlow(Gdiplus::Color(58,accentR,accentG,accentB));
        Gdiplus::SolidBrush orbitDot(Gdiplus::Color(250,softR,softG,softB));
        g.FillEllipse(&orbitGlow,GdiReal(px-Scale(11)),GdiReal(py-Scale(11)),GdiReal(Scale(22)),GdiReal(Scale(22)));
        g.FillEllipse(&orbitDot,GdiReal(px-Scale(3)),GdiReal(py-Scale(3)),GdiReal(Scale(6)),GdiReal(Scale(6)));
        Gdiplus::SolidBrush disc(Gdiplus::Color(228,warning?42:31,warning?36:23,warning?24:47));
        g.FillEllipse(&disc,GdiReal(cx-Scale(82)),GdiReal(cy-Scale(82)),GdiReal(Scale(164)),GdiReal(Scale(164)));
        Gdiplus::Pen ring(Gdiplus::Color(230,accentR,accentG,accentB),static_cast<Gdiplus::REAL>(Scale(2)));
        g.DrawEllipse(&ring,GdiReal(cx-Scale(82)),GdiReal(cy-Scale(82)),GdiReal(Scale(164)),GdiReal(Scale(164)));
        if(warning){
            const Gdiplus::PointF triangle[]={
                {cx,cy-static_cast<Gdiplus::REAL>(Scale(46))},
                {cx-static_cast<Gdiplus::REAL>(Scale(40)),cy+static_cast<Gdiplus::REAL>(Scale(34))},
                {cx+static_cast<Gdiplus::REAL>(Scale(40)),cy+static_cast<Gdiplus::REAL>(Scale(34))}};
            Gdiplus::SolidBrush tri(Gdiplus::Color(255,240,194,122));
            g.FillPolygon(&tri,triangle,3);
            Gdiplus::Pen edge(Gdiplus::Color(255,224,177,90),static_cast<Gdiplus::REAL>(Scale(2)));
            edge.SetLineJoin(Gdiplus::LineJoinRound);
            g.DrawPolygon(&edge,triangle,3);
            Gdiplus::Pen bang(Gdiplus::Color(255,43,36,23),static_cast<Gdiplus::REAL>(Scale(6)));
            bang.SetStartCap(Gdiplus::LineCapRound); bang.SetEndCap(Gdiplus::LineCapRound);
            g.DrawLine(&bang,cx,cy-static_cast<Gdiplus::REAL>(Scale(16)),cx,cy+static_cast<Gdiplus::REAL>(Scale(8)));
            Gdiplus::SolidBrush dot(Gdiplus::Color(255,43,36,23));
            g.FillEllipse(&dot,GdiReal(cx-Scale(4)),GdiReal(cy+Scale(16)),GdiReal(Scale(8)),GdiReal(Scale(8)));
        }else{
            Gdiplus::Pen cross(Gdiplus::Color(255,255,220,226),static_cast<Gdiplus::REAL>(Scale(8)));
            cross.SetStartCap(Gdiplus::LineCapRound); cross.SetEndCap(Gdiplus::LineCapRound);
            cross.SetLineJoin(Gdiplus::LineJoinRound);
            g.DrawLine(&cross,GdiReal(cx-Scale(30)),GdiReal(cy-Scale(30)),GdiReal(cx+Scale(30)),GdiReal(cy+Scale(30)));
            g.DrawLine(&cross,GdiReal(cx+Scale(30)),GdiReal(cy-Scale(30)),GdiReal(cx-Scale(30)),GdiReal(cy+Scale(30)));
        }
        Gdiplus::SolidBrush spark(Gdiplus::Color(232,accentR,accentG,accentB));
        g.FillEllipse(&spark,GdiReal(cx+Scale(119)),GdiReal(cy-Scale(73)),GdiReal(Scale(7)),GdiReal(Scale(7)));
        g.FillEllipse(&spark,GdiReal(cx-Scale(127)),GdiReal(cy+Scale(81)),GdiReal(Scale(5)),GdiReal(Scale(5)));
    }
    // Без WebView2 (среда ставится) «бублик» нарисовать нечем: только строка состояния, без нативного спиннера.
    void DrawStartupStatus(HDC dc, const std::wstring& status) {
        if (status.empty()) return;
        DrawLabel(dc,status,Box(80,250,840,60),font_,RGB(163,168,191),DT_CENTER | DT_WORDBREAK | DT_NOPREFIX);
    }
    [[nodiscard]] std::wstring RuntimeStatusText() {
        std::lock_guard<std::mutex> lock(runtimeMutex_);
        return runtimeStatus_.empty()?Text(IDS_RUNTIME_INSTALLING_PACKAGE):runtimeStatus_;
    }
    void EnsureBanner() {
        if (bannerLoaded_) return;
        bannerLoaded_=true;
        const auto image=Resource(IDR_WELCOME);
        bannerStream_.Attach(SHCreateMemStream(image.data,image.size));
        if (bannerStream_) {
            banner_.reset(Gdiplus::Bitmap::FromStream(bannerStream_.Get()));
            if (banner_ && banner_->GetLastStatus()!=Gdiplus::Ok) banner_.reset();
        }
    }
    void DrawBanner(HDC dc, bool complete) {
        EnsureBanner();
        if (!banner_) return;
        Gdiplus::Graphics g(dc);
        g.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
        Gdiplus::ImageAttributes attrs;
        Gdiplus::ColorMatrix matrix{};
        matrix.m[0][0]=matrix.m[1][1]=matrix.m[2][2]=matrix.m[4][4]=1.0f;
        matrix.m[3][3]=complete?0.25f:0.95f;
        attrs.SetColorMatrix(&matrix);
        Gdiplus::Rect dest(Scale(240),Scale(100),Scale(800),Scale(440));
        g.DrawImage(banner_.get(),dest,0,0,static_cast<INT>(banner_->GetWidth()),
                    static_cast<INT>(banner_->GetHeight()),Gdiplus::UnitPixel,&attrs);
        Gdiplus::LinearGradientBrush shade(
            Gdiplus::Point(Scale(240),0),Gdiplus::Point(Scale(590),0),
            Gdiplus::Color(255,16,18,37),Gdiplus::Color(0,16,18,37));
        g.FillRectangle(&shade,GdiInt(Scale(240)),GdiInt(Scale(100)),GdiInt(Scale(350)),GdiInt(Scale(440)));
    }
    void DrawBannerFull(HDC dc) {
        EnsureBanner();
        if (!banner_) return;
        Gdiplus::Graphics g(dc);
        g.SetInterpolationMode(Gdiplus::InterpolationModeHighQualityBicubic);
        Gdiplus::Rect dest(0, 0, Scale(kWidth), Scale(kHtmlHeight));
        g.DrawImage(banner_.get(), dest, 0, 0, static_cast<INT>(banner_->GetWidth()),
                    static_cast<INT>(banner_->GetHeight()), Gdiplus::UnitPixel);
    }
    [[nodiscard]] bool NativeDemo() const noexcept {
#ifdef _DEBUG
        return debugNativeDemo_;
#else
        return false;
#endif
    }
    void RenderContent(HDC dc) {
        RECT content=Box(0,0,kWidth,kContentHeight);
        FillRect(dc,&content,darkBrush_);
        const COLORREF white=RGB(245,244,252), muted=RGB(163,168,191), accent=RGB(193,180,255);
        if (languageActive_) {
            if (!languageWebPending_ && !languageWebReady_)
                DrawLabel(dc,L"GlassPlatform",Box(46,32,300,35),font_,white);
            return;
        }
        // Do not flash native Checking before the real WebView Checking page,
        // for either bootstrapper or maintenance startup. Retain the native fallback on WebView error.
        if (WaitingForWebUi()) {
            // Пока WebView2 грузится, тёмный фон совпадает с его фоном; «бублик» рисует сама страница.
            if (!webStartupExpected_ && runtimeThread_.joinable()) DrawStartupStatus(dc,RuntimeStatusText());
            return;
        }
        if (SlidesVisible()) return;
        if (page_==Page::Certificate && !webReady_) {
            DrawBanner(dc,true);
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(IDS_CERT_TITLE),Box(48,90,840,50),heading_,white);
            DrawLabel(dc,Text(IDS_CERT_INTRO),Box(48,142,840,60),font_,muted);
            DrawLabel(dc,Text(IDS_CERT_OPT_INSTALL_DESC),Box(82,348,560,36),small_,muted);
            DrawLabel(dc,Text(IDS_CERT_OPT_SKIP_DESC),Box(82,416,560,36),small_,muted);
            DrawLabel(dc,Text(IDS_CERT_DETAIL_SUBJECT)+L": "+certSigner_.subject+L"\n"+
                Text(IDS_CERT_DETAIL_THUMBPRINT)+L": "+certSigner_.thumbprint+L"\n"+
                Text(IDS_CERT_DETAIL_VALIDITY)+L": "+certSigner_.validity+L"\n"+
                Text(IDS_CERT_DETAIL_STORE)+L": LocalMachine\\TrustedPeople",Box(660,318,290,120),small_,accent);
        } else if (page_==Page::Components && !webReady_) {
            DrawBanner(dc,true);
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(MaintenanceUi()?IDS_MAINTENANCE_TITLE:IDS_INSTALL_TITLE),Box(48,90,700,50),heading_,white);
            if (!inspectReady_.load(std::memory_order_acquire)) {
                DrawLabel(dc,Text(IDS_COMP_ANALYZING),Box(60,238,800,40),font_,muted);
            } else {
            const std::wstring catalogDetail=CatalogCheckDetail();
            const std::wstring componentIntro=!catalogDetail.empty()?Text(IDS_COMP_CATALOG_CHECK)+L" "+catalogDetail:
                nativeComponentNotice_.empty()?Text(IDS_COMP_INTRO):nativeComponentNotice_;
            DrawLabel(dc,componentIntro,Box(48,142,700,58),small_,!catalogDetail.empty()||nativeComponentNoticeDanger_?RGB(245,207,130):muted,DT_LEFT|DT_TOP|DT_WORDBREAK|DT_END_ELLIPSIS|DT_NOPREFIX);
            const bool os64=GlassInstallUtil::IsOs64Bit();
             const auto state=[&](bool selected, GlassProducts::ProductCondition condition, bool hasUpdate, int x, int y) {
                 const auto actionCondition=hasUpdate?GlassProducts::ProductCondition::UpdateAvailable:condition;
                 DrawLabel(dc,Text(ComponentStateId(selected,actionCondition)),Box(x,y,250,38),small_,accent);
                 DrawComponentActionBadge(dc,condition,x+260,y+2);
             };
             {
                 std::lock_guard<std::mutex> lock(inspectMutex_);
                 const auto msiState=[&](bool selected, const GlassProductInspect::ProductReport& report, int x, int y) {
                     state(selected,ConditionOf(&report,report.installed),report.updateAvailable,x,y);
                 };
                 if (os64) msiState(selection_.platform64,inspect_.x64,60,238);
                 msiState(selection_.platform32,inspect_.x86,510,238);
                 if (os64) msiState(selection_.settings64,inspect_.settings64,60,307);
                 msiState(selection_.settings32,inspect_.settings32,510,307);
                 if(os64)msiState(selection_.symbols64,inspect_.symbols64,60,465);
                 msiState(selection_.symbols32,inspect_.symbols32,510,465);
             }
             if (os64) state(selection_.openGlass,installedSelection_.openGlass?GlassProducts::ProductCondition::Healthy:
                 GlassProducts::ProductCondition::NotInstalled,false,60,377);
            const bool sutExternal=secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::External;
            const bool sutConflict=secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::Conflict;
            const bool sutPending=secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::ActivationPending||secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::DeactivationPending;
            const bool sutChecked=selection_.secureUxTheme&&!sutExternal&&!sutConflict;
            const UINT sutStateId=sutExternal?IDS_COMP_SUT_STATE_EXTERNAL:sutConflict?IDS_COMP_SUT_STATE_CONFLICT:sutPending?IDS_COMP_SUT_STATE_PENDING:
                secureUxThemeState_==GlassInstallUtil::SecureUxThemeState::Active?IDS_COMP_SUT_STATE_ACTIVE:
                sutChecked?IDS_COMP_SUT_STATE_ENABLE:IDS_COMP_SUT_STATE_OFF;
            DrawLabel(dc,Text(selection_.secureUxThemeRemove?IDS_COMP_SUT_STATE_REMOVE_SHORT:sutStateId),Box(510,377,380,38),small_,accent);

            const auto warnings=ComponentWarnings();
            if(!warnings.empty())DrawLabel(dc,warnings,Box(48,490,840,36),font_,white);
            }
        } else if(page_==Page::FullCleanup) {
            DrawLabel(dc,Text(IDS_CLEANUP_TITLE),Box(48,70,900,48),title_,RGB(242,239,255));
            DrawLabel(dc,FullCleanupText(),Box(48,140,900,285),font_,RGB(215,211,231));
        } else if (page_==Page::ConfirmCancel || page_==Page::Cancelled || page_==Page::Cancelling || page_==Page::Launching) {
            DrawBanner(dc,true);
            const UINT title=page_==Page::ConfirmCancel?IDS_CONFIRM_CANCEL_TITLE:page_==Page::Cancelled?IDS_CANCELLED_TITLE:
                page_==Page::Launching?IDS_LAUNCH_TITLE:IDS_STATUS_ROLLBACK;
            const UINT body=page_==Page::ConfirmCancel?IDS_CONFIRM_CANCEL_BODY:page_==Page::Cancelled?IDS_CANCELLED_BODY:
                page_==Page::Launching?IDS_LAUNCH_BODY:IDS_CONFIRM_CANCEL_NOTE;
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(title),Box(48,150,540,75),heading_,white);
            DrawLabel(dc,Text(body),Box(48,235,520,140),font_,muted);
            if (page_==Page::Cancelled && !cancelledDetail_.empty()) DrawLabel(dc,cancelledDetail_,Box(48,380,520,80),font_,white);
            DrawSuccessIllustration(dc);
        } else if (page_ == Page::Complete && !finishWarnings_.empty()) {
            // Installed, but some finishing steps failed after the commit point.
            DrawBanner(dc,true);
            DrawHeroPanel(dc,32,120,558,408,RGB(226,186,120));
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(IDS_DONE_WARN_TAG),Box(48,139,400,25),small_,RGB(255,214,160));
            DrawLabel(dc,Text(IDS_DONE_WARN_TITLE),Box(48,177,440,104),title_,white);
            DrawLabel(dc,Text(SimulationBuild()?IDS_DONE_BODY_DEMO:IDS_DONE_WARN_BODY),Box(48,286,440,66),font_,muted);
            DrawLabel(dc,Text(IDS_DONE_WARN_LABEL),Box(48,356,400,18),small_,RGB(255,214,160));
            int y=376;
            size_t shown=0;
            for (const auto& warning:finishWarnings_) {
                if (shown==3 && finishWarnings_.size()>4) {
                    DrawLabel(dc,L"+"+std::to_wstring(finishWarnings_.size()-shown),Box(48,y,440,20),small_,muted);
                    break;
                }
                std::wstring line=L"\u2022 "+warning.title;
                if (!warning.detail.empty()) line+=L" "+warning.detail;
                DrawLabel(dc,line,Box(48,y,470,36),small_,white,DT_LEFT | DT_TOP | DT_WORDBREAK | DT_END_ELLIPSIS | DT_NOPREFIX);
                y+=38; ++shown;
            }
            DrawSuccessIllustration(dc);
        } else if (page_ == Page::Complete) {
            DrawBanner(dc,true);
            DrawHeroPanel(dc,32,120,558,408,RGB(139,201,218));
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(IDS_DONE_TAG),Box(48,139,400,25),small_,RGB(190,226,218));
            DrawLabel(dc,Text(IDS_DONE_TITLE),Box(48,177,440,104),title_,white);
            DrawLabel(dc,Text(SimulationBuild()?IDS_DONE_BODY_DEMO:IDS_DONE_BODY),Box(48,301,390,78),font_,muted);
            DrawLabel(dc,Text(SimulationBuild()?IDS_DONE_NOTE_DEMO:IDS_DONE_NOTE),Box(48,474,450,52),small_,muted);
            DrawBrandMark(dc,48,408);
            DrawLabel(dc,Text(IDS_DONE_READY),Box(80,408,260,26),small_,RGB(205,235,225),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
            DrawSuccessIllustration(dc);
        } else if (page_ == Page::Error) {
            const bool recovery=errorRecoverable_;
            DrawBanner(dc,true);
            DrawHeroPanel(dc,32,120,558,408,recovery?RGB(226,186,120):RGB(255,112,140));
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(recovery?IDS_SETUP_NET_TAG:IDS_ERROR_TAG),Box(48,139,400,25),small_,recovery?RGB(255,217,166):RGB(255,142,163));
            DrawLabel(dc,Text(recovery?IDS_SETUP_NET_TITLE:IDS_ERROR_TITLE),Box(48,177,440,104),title_,white);
            DrawLabel(dc,Text(recovery?IDS_SETUP_NET_BODY:IDS_ERROR_BODY),Box(48,301,390,54),font_,muted);
            if (!errorDetails_.Get()) DrawLabel(dc,errorReason_,Box(48,362,520,92),font_,white,DT_LEFT | DT_TOP | DT_WORDBREAK | DT_NOPREFIX);
            DrawLabel(dc,Text(IDS_ERROR_LOG_HINT),Box(48,476,450,50),small_,muted);
            DrawFailureIllustration(dc,recovery);
        } else if (page_ == Page::Installing && !webReady_) {
            DrawBanner(dc,true);
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,500,44),heading_,white);
            DrawLabel(dc,Text(IDS_MAINTENANCE_TITLE),Box(48,145,560,110),title_,white);
            DrawLabel(dc,installStatusLine_,Box(48,285,520,100),font_,muted);
        } else if (page_ == Page::SettingsBusy || page_ == Page::ModulesBusy || page_ == Page::ProcessesStuck) {
            DrawBanner(dc,true);
            const bool settings=page_==Page::SettingsBusy;
            const bool kill=page_==Page::ProcessesStuck;
            const bool missingHelper=!settings&&installEngine_.CurrentHold()==InstallEngine::HoldKind::MissingHelper;
            const UINT titleId=settings?IDS_CLOSE_APPLICATIONS_TITLE:missingHelper?IDS_NATIVE_RISK_TITLE:kill?IDS_KILL_TITLE:IDS_HOLD_TITLE;
            const UINT bodyId=settings?IDS_HOLD_SETTINGS_BODY:missingHelper?IDS_NATIVE_RISK_BODY:kill?IDS_KILL_BODY:IDS_HOLD_BODY;
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(titleId),Box(48,139,520,70),heading_,white);
            DrawLabel(dc,Text(bodyId),Box(48,220,460,136),font_,muted);
            DrawLabel(dc,holdReport_,Box(48,365,520,165),font_,white,DT_LEFT | DT_TOP | DT_WORDBREAK | DT_NOPREFIX);
        } else if (page_ == Page::Welcome && NativeDemo()) {
            DrawBanner(dc,true);
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,500,44),heading_,white);
            DrawLabel(dc,Text(IDS_TITLE),Box(48,145,560,110),title_,white);
            DrawLabel(dc,Text(IDS_SIMULATION_NOTE),Box(48,285,520,100),font_,muted);
        } else if (page_ == Page::Checking) {
            DrawBanner(dc,true);
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            const bool products=controllerCheckHandled_||IsControllerChild();
            DrawLabel(dc,Text(products?IDS_CHECKING_PRODUCTS_TITLE:IDS_CHECKING_TITLE),Box(48,137,520,72),heading_,white);
            DrawLabel(dc,Text(products?IDS_CHECKING_PRODUCTS_BODY:IDS_CHECKING_BODY),Box(48,226,470,128),font_,muted);
            Gdiplus::Graphics g(dc);
            g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
            Gdiplus::Pen track(Gdiplus::Color(140,92,87,121),static_cast<Gdiplus::REAL>(Scale(2)));
            Gdiplus::Pen active(Gdiplus::Color(255,193,180,255),static_cast<Gdiplus::REAL>(Scale(2)));
            const int x=Scale(49),y=Scale(392),d=Scale(24);
            g.DrawEllipse(&track,GdiInt(x),GdiInt(y),GdiInt(d),GdiInt(d));
            g.DrawArc(&active,GdiInt(x),GdiInt(y),GdiInt(d),GdiInt(d),GdiReal(-90),GdiReal(265));
            DrawLabel(dc,checkingStatus_,Box(84,386,800,42),font_,white);
        } else if (page_ == Page::License) {
            Gdiplus::Graphics g(dc);
            g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);
            Gdiplus::SolidBrush glow(Gdiplus::Color(16,112,91,174));
            g.FillEllipse(&glow,GdiInt(Scale(610)),GdiInt(Scale(-110)),GdiInt(Scale(510)),GdiInt(Scale(410)));
            DrawBrandMark(dc,48,21);
            DrawLabel(dc,Text(IDS_BRAND),Box(82,20,350,26),font_,white,
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
            DrawLabel(dc,Text(IDS_EULA_TITLE),Box(48,63,904,36),heading_,white);
            DrawLabel(dc,Text(IDS_EULA_BODY),Box(48,104,904,26),font_,muted);
            RECT panel=Box(47,141,906,287);
            Gdiplus::GraphicsPath path;
            AddRoundedRectPath(path,Gdiplus::RectF(static_cast<Gdiplus::REAL>(panel.left),
                static_cast<Gdiplus::REAL>(panel.top),static_cast<Gdiplus::REAL>(panel.right-panel.left),
                static_cast<Gdiplus::REAL>(panel.bottom-panel.top)),static_cast<Gdiplus::REAL>(Scale(10)));
            Gdiplus::Pen border(Gdiplus::Color(78,193,180,255),static_cast<Gdiplus::REAL>(Scale(1)));
            g.DrawPath(&border,&path);
        } else if (page_==Page::Conflicts) {
            DrawBanner(dc,true);
            DrawLabel(dc,Text(IDS_BRAND),Box(48,34,300,35),heading_,white);
            DrawLabel(dc,Text(IDS_CONFLICTS_TAG),Box(48,111,560,20),small_,RGB(255,183,197));
            DrawLabel(dc,Text(IDS_CONFLICTS_TITLE),Box(48,139,585,43),heading_,white);
            DrawLabel(dc,Text(IDS_CONFLICTS_BODY),Box(48,188,555,48),font_,muted);
            int rowY=245;
            for (const auto& conflict:conflicts_) {
                UINT nameId=conflict==L"explorerblurmica"?IDS_CONFLICT_EXPLORER_NAME:
                    conflict==L"translucentflyouts"?IDS_CONFLICT_FLYOUTS_NAME:IDS_CONFLICT_TB_NAME;
                UINT detailId=conflict==L"explorerblurmica"?IDS_CONFLICT_EXPLORER_DETAIL:
                    conflict==L"translucentflyouts"?IDS_CONFLICT_FLYOUTS_DETAIL:IDS_CONFLICT_TB_DETAIL;
                DrawLabel(dc,Text(nameId),Box(60,rowY,520,22),font_,white,DT_LEFT|DT_VCENTER|DT_SINGLELINE|DT_NOPREFIX);
                DrawLabel(dc,Text(detailId),Box(60,rowY+22,520,38),small_,muted,DT_LEFT|DT_TOP|DT_WORDBREAK|DT_NOPREFIX);
                rowY+=64;
            }
            DrawLabel(dc,Text(IDS_CONFLICTS_INSTRUCTIONS),Box(48,443,558,78),small_,white,DT_LEFT|DT_TOP|DT_WORDBREAK|DT_NOPREFIX);
        } else if (page_==Page::Checking && !webReady_ && SUCCEEDED(webError_)) {
            DrawStartupStatus(dc,checkingStatus_);
        } else if (!webReady_ && FAILED(webError_)) {
            wchar_t code[16]{};
            swprintf_s(code,L"0x%08lX",static_cast<unsigned long>(webError_));
            const std::wstring status=Text(IDS_WEB_ERROR)+code;
            DrawLabel(dc,status,Box(80,220,840,100),font_,muted,DT_CENTER | DT_WORDBREAK | DT_NOPREFIX);
        }
    }
    void RenderFooterText(HDC dc) {
        if (languageActive_) return;
        // This footer is native even when the page content is WebView2: one
        // caption for both renderers, outside the HTML/progress-strip bounds.
        if(!footerSetupVersion_.empty())
            DrawLabel(dc,Text(IDS_FOOTER_SETUP_VERSION)+L" "+footerSetupVersion_,Box(32,kContentHeight+34,450,16),footerFont_,RGB(156,153,175),
                DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
        if (WaitingForWebUi()) return;
        if (page_!=Page::Installing && page_!=Page::Cancelling && page_!=Page::Launching && !(page_==Page::Components&&downloadContinuePending_) && !(page_==Page::Checking&&setupDownloadActive_)) return;
        const std::wstring line=page_==Page::Components?NativeDownloadSummary():page_==Page::Checking?checkingStatus_:installStatusLine_.empty()?Text(IDS_STATUS_PREPARE):installStatusLine_;
        const std::wstring percentText=progressValue_>0 && percent_==0 ? L"<1%" : std::to_wstring(percent_)+L"%";
        const std::wstring shown=progressMarquee_?line:line+L"  "+percentText;
        RECT dot=Box(32,kContentHeight+14,8,8);
        HBRUSH dotBrush=CreateSolidBrush(RGB(183,168,255));
        HGDIOBJ oldBrush=SelectObject(dc,dotBrush);
        HGDIOBJ oldPen=SelectObject(dc,GetStockObject(NULL_PEN));
        Ellipse(dc,dot.left,dot.top,dot.right,dot.bottom);
        SelectObject(dc,oldPen); SelectObject(dc,oldBrush); DeleteObject(dotBrush);
        DrawLabel(dc,shown,Box(50,kContentHeight+4,450,26),font_,RGB(231,229,246),
            DT_LEFT | DT_VCENTER | DT_SINGLELINE | DT_END_ELLIPSIS | DT_NOPREFIX);
    }
    void PaintFooterBackground(HDC dc) {
        const bool terminalPage=(page_==Page::Complete || page_==Page::Cancelled || page_==Page::Error) && !errorRecoverable_;
        WizardTheme::PaintFooterBar(dc,Scale(kWidth),Scale(terminalPage?kHtmlHeight:kContentHeight),Scale(kHeight),
            kFooterTop,kFooterBottom,RGB(74,71,109));
    }
    void Paint() {
        PAINTSTRUCT ps{};
        HDC screen=BeginPaint(window,&ps);
        RECT client{}; GetClientRect(window,&client);
        const bool buffered=frame_.Ensure(screen,client.right,client.bottom);
        HDC dc=buffered?frame_.dc:screen;
        // Status-only updates must not repaint/decode the welcome image or HTML placeholder.
        if (ps.rcPaint.top<Scale(kContentHeight)) {
            if (transitioning_) {
                RECT content=Box(0,0,kWidth,kContentHeight);
                FillRect(dc,&content,darkBrush_);
                const double t=std::min(1.0,static_cast<double>(GetTickCount64()-fadeStarted_)/kFadeDuration);
                const double eased=t*t*(3.0-2.0*t);
                BLENDFUNCTION blend{AC_SRC_OVER,0,static_cast<BYTE>(std::lround(255.0*eased)),0};
                AlphaBlend(dc,0,0,Scale(kWidth),Scale(kContentHeight),fadeFrame_.dc,
                           0,0,fadeFrame_.width,fadeFrame_.height,blend);
            } else RenderContent(dc);
        }
        // Paint the footer as part of the same back-buffer pass as the page.
        // Do not rely on WM_ERASEBKGND: Windows may give it a clipped update region.
        // Terminal pages have no progress strip, so align the footer's single divider
        // with the bottom edge of the HTML content instead of drawing a second line.
        PaintFooterBackground(dc);
        RenderFooterText(dc);
        if (buffered) BitBlt(screen,ps.rcPaint.left,ps.rcPaint.top,
            ps.rcPaint.right-ps.rcPaint.left,ps.rcPaint.bottom-ps.rcPaint.top,
            dc,ps.rcPaint.left,ps.rcPaint.top,SRCCOPY);
        EndPaint(window,&ps);
    }
    void Cleanup() {
        closing_ = true;
        {
            std::lock_guard<std::mutex> lock(startupMutex_);
            startupStop_.store(true,std::memory_order_release);
        }
        inspectStop_.store(true,std::memory_order_release);
        versionCheckCancel_.store(true,std::memory_order_release);
        (void)InterruptCheckingWorker(inspectThread_);
        (void)InterruptCheckingWorker(versionCheckThread_);
        downloads_.Stop();
        KillTimer(window,kCheckingCloseTimer);
        KillTimer(window,kProductDownloadTimer);
        KillTimer(window,kStartupPollTimer); KillTimer(window,kLanguageWebTimer); KillTimer(window,kLanguageWebRetryTimer); KillTimer(window,kControllerWebTimer);
        for (HWND button : {languageNext_,languageCancel_})
            if (button && IsWindow(button)) WizardTheme::DetachButtonScope(button);
        KillTimer(window,kInstallTimer); KillTimer(window,kFadeTimer); KillTimer(window,kHeroTimer); KillTimer(window,kWebWaitTimer);
#ifdef _DEBUG
        KillTimer(window,kDebugDemoTimer);
#endif
        runtimeCancel_.store(true);
        if (runtimeThread_.joinable()) runtimeThread_.join();
        if (versionCheckThread_.joinable()) versionCheckThread_.join();
        if (catalogRetryThread_.joinable()) catalogRetryThread_.join();
        if(!versionCheckResult_.workspace.empty())GlassMaintenanceCache::RemoveFlat(versionCheckResult_.workspace);
        frame_.Reset(); fadeFrame_.Reset();
        web_.Close();
        for (HWND button : {back_,next_,cancel_})
            if (button && IsWindow(button)) WizardTheme::DetachButtonScope(button);
        WizardTheme::ResetButtonCache();
        for (HFONT f : {font_,heading_,small_,title_,footerFont_}) if (f) DeleteObject(f);
        if (darkBrush_) DeleteObject(darkBrush_);
        if (licenseBrush_) DeleteObject(licenseBrush_);
        if (buttonBrush_) DeleteObject(buttonBrush_);
        if (progressFill_) DeleteObject(progressFill_);
        if (progressTrack_) DeleteObject(progressTrack_);
    }
    LRESULT Handle(UINT msg, WPARAM w, LPARAM l) {
        if(msg==WM_LBUTTONDOWN||msg==WM_RBUTTONDOWN||msg==WM_MBUTTONDOWN||msg==WM_XBUTTONDOWN||
            msg==WM_NCLBUTTONDOWN||msg==WM_NCRBUTTONDOWN||msg==WM_NCMBUTTONDOWN||msg==WM_NCXBUTTONDOWN)
            SetDebugDemoHold(1,true);
        else if(msg==WM_LBUTTONUP||msg==WM_RBUTTONUP||msg==WM_MBUTTONUP||msg==WM_XBUTTONUP||
            msg==WM_NCLBUTTONUP||msg==WM_NCRBUTTONUP||msg==WM_NCMBUTTONUP||msg==WM_NCXBUTTONUP)
            SetDebugDemoHold(1,false);
        else if(msg==WM_ENTERSIZEMOVE) SetDebugDemoHold(2,true);
        else if(msg==WM_EXITSIZEMOVE) SetDebugDemoHold(2,false);
        switch (msg) {
        case WM_CREATE: InitializeLoading(); return 0;
        case kBeginStartup: BeginInitialFlow(); return 0;
        case kLanguageConfirm:
            if (languageActive_ && languageConfirmPending_) CompleteLanguageSelection();
            return 0;
        case kStartupComplete: CompleteStartupIfReady(); return 0;
        case kCatalogRetryReady:
            if(catalogRetryThread_.joinable())catalogRetryThread_.join();
            catalogRetrying_.store(false,std::memory_order_release);
            if(!closing_){
                PublishRetriedCatalog();
                ShowContentControls();
                EnableWindow(next_,!failurePending_&&!DebugDemoLocksControls()&&ComponentsReady());
                SyncWebViewState();
                InvalidateContent();
            }
            return 0;
        case kVendorMetadataReady:
            if(vendorMetadataThread_.joinable())vendorMetadataThread_.join();
            vendorMetadataRetry_.clear();
            {std::lock_guard<std::mutex> lock(inspectMutex_);
             ogMetadataLocal_=inspect_.og.sourceVerified&&!inspect_.og.targetPayloadVersion.empty();
             sutMetadataLocal_=inspect_.secureUxOffer.localVerified;}
            if(l==0)ogMetadataBlocked_=w==0;else sutMetadataBlocked_=w==0;
            if(!closing_){EnableWindow(next_,!failurePending_&&ComponentsReady());SyncWebViewState();}
            return 0;
        case kInspectReady: if (!checkingClosePending_ && !closing_) OnInspectReady(); return 0;
        case WM_ERASEBKGND:
            if (w && darkBrush_) {
                HDC dc=reinterpret_cast<HDC>(w);
                RECT client{}; GetClientRect(window,&client);
                FillRect(dc,&client,darkBrush_);
                PaintFooterBackground(dc);
            }
            return 1;
        case kInitWebView: if (!closing_) InitializeWebView(); return 0;
        case kSetupDownloadStarted:
            if(!closing_&&!checkingClosePending_&&page_==Page::Checking){
                setupDownloadActive_=true;UpdateDownloadProgress();
                checkingStatus_=Text(IDS_CHECKING_SETUP_DOWNLOAD);
                SyncWebViewState();InvalidateRect(window,nullptr,FALSE);
            }
            return 0;
        case kSetupDownloadProgress:
            if(!closing_&&page_==Page::Checking&&setupDownloadActive_)UpdateDownloadProgress();
            return 0;
        case kVersionCheckComplete: if (!checkingClosePending_ && !closing_) CompleteVersionCheck(); return 0;
        case kRuntimeStatus: {
            std::lock_guard<std::mutex> lock(runtimeMutex_); runtimeStatus_=Text(static_cast<UINT>(w));
            InvalidateContent(); InvalidateFooter(); return 0;
        }
        case kRuntimeComplete: CompleteRuntimeInstallation(); return 0;
        case WM_PAINT: Paint(); return 0;
        case WM_SIZE: if (languageActive_) LayoutLanguage(); else Layout(); return 0;
        case WM_MOVE: web_.NotifyParentMoved(); return 0;
        case WM_ACTIVATE:
        case WM_ACTIVATEAPP:
        case WM_SETFOCUS:
            InvalidatePushButtons();
            break;
        case WM_THEMECHANGED:
            EndTransition(); InvalidateRect(window,nullptr,FALSE); return 0;
        case WM_SETTINGCHANGE:
            if (page_==Page::Error && !webReady_) { UpdateErrorPulseTimer(); InvalidateContent(); }
            break;
        case WM_DPICHANGED: {
            EndTransition();
            frame_.Reset(); fadeFrame_.Reset();
            dpi_ = HIWORD(w);
            auto suggested = reinterpret_cast<RECT*>(l);
            RECT size{0,0,Scale(kWidth),Scale(kHeight)};
            AdjustWindowRectExForDpi(&size,static_cast<DWORD>(GetWindowLongPtrW(window,GWL_STYLE)),
                                    FALSE,static_cast<DWORD>(GetWindowLongPtrW(window,GWL_EXSTYLE)),dpi_);
            SetWindowPos(window,nullptr,suggested->left,suggested->top,size.right-size.left,
                         size.bottom-size.top,SWP_NOACTIVATE | SWP_NOZORDER);
            if (controlsReady_) { CreateFonts(); Layout(); WizardTheme::ResetButtonCache(); }
            else if (languageActive_) {
                CreateFonts();
                SendMessageW(languageLabel_,WM_SETFONT,reinterpret_cast<WPARAM>(heading_),TRUE);
                SendMessageW(languageHint_,WM_SETFONT,reinterpret_cast<WPARAM>(small_),TRUE);
                LayoutLanguage(); WizardTheme::ResetButtonCache();
            }
            InvalidateRect(window,nullptr,FALSE);
            RedrawWindow(window,nullptr,nullptr,RDW_INVALIDATE | RDW_ALLCHILDREN); return 0;
        }
        case WM_DRAWITEM: {
            const auto item=reinterpret_cast<const DRAWITEMSTRUCT*>(l);
            if (item && item->CtlID==IDC_PROGRESS) {
                FillRect(item->hDC,&item->rcItem,progressTrack_);
                if (progressMarquee_ && ((page_==Page::Components&&downloadContinuePending_) || (page_==Page::Checking&&setupDownloadActive_))) {
                    const int width = item->rcItem.right - item->rcItem.left;
                    const int span = std::max(width / 3, 48);
                    const int travel = width + span;
                    const int left = item->rcItem.left + static_cast<int>(marqueePhase_ * travel) - span;
                    RECT chip{left, item->rcItem.top, left + span, item->rcItem.bottom};
                    IntersectRect(&chip, &chip, &item->rcItem);
                    if (chip.right > chip.left)
                        FillRect(item->hDC,&chip,progressFill_);
                } else {
                    const auto span=WizardProgress::DeterminateSpan(
                        item->rcItem.left,item->rcItem.right,progressValue_);
                    visibleProgress_.RecordPaint(progressValue_);
                    RECT filled{span.left,item->rcItem.top,span.right,item->rcItem.bottom};
                    if (filled.right > filled.left)
                        FillRect(item->hDC,&filled,progressFill_);
                }
                return TRUE;
            }
            break;
        }
        case WM_CTLCOLORBTN: {
            HDC dc=reinterpret_cast<HDC>(w);
            HWND button=reinterpret_cast<HWND>(l);
            const bool footerButton=button==back_ || button==next_ || button==cancel_ ||
                button==languageNext_ || button==languageCancel_;
            SetBkMode(dc,TRANSPARENT);
            SetBkColor(dc,footerButton?kButtonBase:kDark);
            // Footer captions are drawn by the DrawThemeTextEx detour.
            if (!footerButton) SetTextColor(dc,RGB(239,237,249));
            // The cache is alpha-composited over the exact footer gradient.
            return reinterpret_cast<LRESULT>(footerButton?buttonBrush_:darkBrush_);
        }
        case WM_CTLCOLORSTATIC:
        case WM_CTLCOLOREDIT: {
            HDC dc=reinterpret_cast<HDC>(w);
            const bool license=page_==Page::License && reinterpret_cast<HWND>(l)==eula_;
            SetTextColor(dc,license?kLicenseText:RGB(245,244,252));
            SetBkColor(dc,license?kLicensePanel:kDark);
            return reinterpret_cast<LRESULT>(license?licenseBrush_:darkBrush_);
        }
        case WM_COMMAND:
            if (languageActive_) {
                if (LOWORD(w)==kLanguageCancelId || LOWORD(w)==IDCANCEL) RequestClose();
                else if (LOWORD(w)==kLanguageNextId && HIWORD(w)==BN_CLICKED) SubmitLanguage();
                else if (LOWORD(w)==kLanguageComboId && HIWORD(w)==CBN_SELCHANGE && !languageWebReady_) {
                    languageChoice_=SendMessageW(languageCombo_,CB_GETCURSEL,0,0)==0
                        ? MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT) : MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);
                    UpdateLanguageLabels();
                }
                return 0;
            }
            if (startupPending_) {
                if (LOWORD(w)==IDCANCEL || LOWORD(w)==IDC_CANCEL) RequestClose();
                return 0;
            }
            switch (LOWORD(w)) {
            case kCleanupOgId:
                if(page_==Page::FullCleanup&&HIWORD(w)==BN_CLICKED){selection_.cleanupOpenGlassConfig=cleanupOgEligible_&&SendMessageW(cleanupOg_,BM_GETCHECK,0,0)==BST_CHECKED;return 0;}
                return 0;
            case IDC_ACCEPT:
                if(page_==Page::FullCleanup&&HIWORD(w)==BN_CLICKED){selection_.cleanupUserData=cleanupPlatformEligible_&&SendMessageW(accept_,BM_GETCHECK,0,0)==BST_CHECKED;return 0;}
                if (HIWORD(w)==BN_CLICKED && page_==Page::License && !DebugDemoLocksControls()) {
                    accepted_ = SendMessageW(accept_,BM_GETCHECK,0,0)==BST_CHECKED;
                    EnableWindow(next_,accepted_);
                    InvalidateRect(accept_,nullptr,FALSE);
                    SyncWebViewState();
                }
                return 0;
            case IDC_COMPONENT64: case IDC_COMPONENT32: case IDC_COMPONENT_SETTINGS32: case IDC_COMPONENT_SETTINGS: case IDC_COMPONENT_OG: case IDC_COMPONENT_SUT: case IDC_COMPONENT_OGR: case IDC_COMPONENT_SYMBOLS64: case IDC_COMPONENT_SYMBOLS32:
                if (page_==Page::Components && HIWORD(w)==BN_CLICKED && !webReady_ && !DebugDemoLocksControls()) {
                    const bool os64=GlassInstallUtil::IsOs64Bit();
                    fullCleanupReviewed_=false;selection_.cleanupUserData=selection_.cleanupOpenGlassConfig=false;
                    if(LOWORD(w)==IDC_COMPONENT64)selection_.removeMask&=~1u;
                    if(LOWORD(w)==IDC_COMPONENT32)selection_.removeMask&=~2u;
                    if(LOWORD(w)==IDC_COMPONENT_SETTINGS)selection_.removeMask&=~4u;
                    if(LOWORD(w)==IDC_COMPONENT_OG)selection_.removeMask&=~8u;
                    if(LOWORD(w)==IDC_COMPONENT_SETTINGS32)selection_.removeMask&=~32u;
                    if(LOWORD(w)==IDC_COMPONENT_OGR)selection_.removeMask&=~64u;
                    if(LOWORD(w)==IDC_COMPONENT_SYMBOLS64)selection_.removeMask&=~128u;
                    if(LOWORD(w)==IDC_COMPONENT_SYMBOLS32)selection_.removeMask&=~256u;
                    if(LOWORD(w)==IDC_COMPONENT_SETTINGS || LOWORD(w)==IDC_COMPONENT_SETTINGS32){
                        selection_.settings64=GlassInstallUtil::IsOs64Bit() && SendMessageW(componentSettings_,BM_GETCHECK,0,0)==BST_CHECKED;
                        selection_.settings32=SendMessageW(componentSettings32_,BM_GETCHECK,0,0)==BST_CHECKED;
                        selection_.SyncSettings(GlassInstallUtil::IsOs64Bit());
                    } else if(LOWORD(w)==IDC_COMPONENT_SYMBOLS64){
                        selection_.symbols64=os64&&SendMessageW(componentSymbols64_,BM_GETCHECK,0,0)==BST_CHECKED;
                    } else if(LOWORD(w)==IDC_COMPONENT_SYMBOLS32){
                        selection_.symbols32=SendMessageW(componentSymbols32_,BM_GETCHECK,0,0)==BST_CHECKED;
                    } else if(LOWORD(w)==IDC_COMPONENT_OGR){
                        selection_.openGlassResources=SendMessageW(componentResources_,BM_GETCHECK,0,0)==BST_CHECKED &&
                            os64;
                    } else if(LOWORD(w)==IDC_COMPONENT_SUT){
                        const bool checked=SendMessageW(componentSecureUxTheme_,BM_GETCHECK,0,0)==BST_CHECKED;
                        std::lock_guard<std::mutex> lock(inspectMutex_);
                        selection_.secureUxThemeRemove=false;secureUxRemovalCode_.clear();
                        selection_.secureUxTheme=checked && (!sutMetadataBlocked_||sutMetadataLocal_) && !inspect_.secureUxTheme.installed && !SecureUxThemeSelectionBlocked();
                        if(checked && SecureUxThemeRemovalSupportedLocked()&&SecureUxRemovalDependencySatisfiedLocked()){
                            selection_.secureUxRemovalWithoutSettings=NoSettingsInstalledLocked()&&!(os64?selection_.Settings64(true):selection_.Settings32(false));
                            selection_.secureUxThemeRemove=true;secureUxRemovalCode_=inspect_.officialSecureUxThemeCode;
                            if(selection_.secureUxRemovalWithoutSettings)SetNativeComponentNotice(Text(IDS_COMP_SUT_REMOVE_MANUAL_THEME),true);
                        }else if(checked&&inspect_.secureUxTheme.installed&&!SecureUxRemovalDependencySatisfiedLocked()) {
                            SetNativeComponentNotice(Text(IDS_COMP_SUT_REMOVE_SETTINGS_REQUIRED),false);
                        }

                    } else {
                        selection_.platform64=os64 && SendMessageW(component64_,BM_GETCHECK,0,0)==BST_CHECKED;
                        selection_.platform32=SendMessageW(component32_,BM_GETCHECK,0,0)==BST_CHECKED;
                        selection_.openGlass=(!ogMetadataBlocked_||ogMetadataLocal_) && os64 && SendMessageW(componentOpenGlass_,BM_GETCHECK,0,0)==BST_CHECKED;
                    }
                    {std::lock_guard<std::mutex> lock(inspectMutex_);
                        if(selection_.secureUxThemeRemove&&(!SecureUxRemovalDependencySatisfiedLocked()||
                            (NoSettingsInstalledLocked()&&!selection_.secureUxRemovalWithoutSettings&&!(os64?selection_.Settings64(true):selection_.Settings32(false))))) {
                            selection_.secureUxThemeRemove=false;selection_.secureUxRemovalWithoutSettings=false;secureUxRemovalCode_.clear();
                        }
                    }
                    EnableWindow(next_,!failurePending_ && ComponentsReady());
                    ShowContentControls(); InvalidateContent();
                }
                return 0;
            case IDC_CERT_INSTALL: case IDC_CERT_SKIP:
                if (page_==Page::Certificate && HIWORD(w)==BN_CLICKED && !webReady_ && !DebugDemoLocksControls()) {
                    selection_.trustSigner=SendMessageW(certInstall_,BM_GETCHECK,0,0)==BST_CHECKED;
                    InvalidateContent();
                }
                return 0;
            case IDC_CATALOG_RETRY:
                if(page_==Page::Components && !webReady_ && !DebugDemoLocksControls())RetryProductCatalog();
                return 0;
            case IDC_BACK:
                if(page_==Page::Error && errorRecoverable_){ContinueAfterSetupNetworkFailure();return 0;}
                if(MaintenanceUi()&&page_==Page::Components)return 0;
                if(MaintenanceUi()&&page_==Page::License&&!accepted_)return 0;
                if(page_==Page::FullCleanup){fullCleanupReviewed_=false;selection_.cleanupUserData=selection_.cleanupOpenGlassConfig=false;SetPage(Page::Components);return 0;}
                if(page_==Page::ModulesBusy && !DebugDemoLocksControls()) {
                    installEngine_.SignalHold(InstallEngine::HoldAction::ContinueRisk);
                    SetPage(Page::Installing);return 0;
                }
                if (!DebugDemoLocksControls() && page_==Page::ConfirmCancel) {
                    visibleProgress_.Resume();
#ifdef _DEBUG
                    if(simulateInstall_){SetPage(beforeCancel_);return 0;}
#endif
                    installEngine_.ResumeAfterCancelDecision(); SetPage(beforeCancel_); return 0;
                }
                if (!DebugDemoLocksControls() && page_==Page::Certificate) { SetPage(Page::Components); return 0; }
                if (!DebugDemoLocksControls() && page_==Page::Components) { SetPage(Page::License); return 0; }
                if (!DebugDemoLocksControls() && !transitioning_ && page_==Page::License) {
                    SetPage(Page::Welcome);
                }
                return 0;
            case IDOK:
            case IDC_NEXT:
#ifdef _DEBUG
                if (debugDemoPending_ && page_==Page::Welcome) return 0;
                if (debugDemoActive_) {
                    if (page_==Page::Complete || page_==Page::Error) RequestClose();
                    return 0;
                }
#endif
                if (transitioning_) return 0;
                if(page_==Page::Error && errorRecoverable_){RetrySetupNetworkFailure();return 0;}
                if(page_==Page::FullCleanup){fullCleanupReviewed_=true;SetPage(Page::Components);StartInstallation();return 0;}
                if (page_==Page::ConfirmCancel) {
#ifdef _DEBUG
                    if (simulateInstall_) {
                        simulateRollback_=true;
                        simulateRollbackStarted_=GetTickCount64();
                        BeginRollbackVisual(simulateRollbackStarted_);
                        installStatusLine_=Text(IDS_SIMULATION_ROLLBACK);
                        ShowCancelling();
                        return 0;
                    }
#endif
                    installEngine_.RequestCancel();
                    if (installEngine_.IsCancelRequested()) {
                        BeginRollbackVisual(GetTickCount64());
                        installStatusLine_=Text(IDS_STATUS_ROLLBACK);
                        ShowCancelling();
                    }
                    return 0;
                }
                if (page_==Page::Conflicts) { RecheckConflicts(); return 0; }
                if (page_==Page::SettingsBusy) {
                    installStatusLine_ = Text(IDS_HOLD_RETRY);
                    installEngine_.SetStatus(installStatusLine_,-1);
                    installEngine_.SignalHold(InstallEngine::HoldAction::Retry);
                    SetPage(Page::Installing);
                    return 0;
                }
                if (page_==Page::ModulesBusy) {
                    if (installEngine_.HoldRiskOnly()) {
                        // The force stage could not free the modules and the
                        // process stage is exhausted: the only meaningful answer
                        // here is the explicit restart warning.
                        installEngine_.SignalHold(InstallEngine::HoldAction::ContinueRisk);
                        SetPage(Page::Installing);
                        return 0;
                    }
                    SetStatusAnimation(InstallEngine::HoldAction::Retry);
                    SetPage(Page::Installing);
                    return 0;
                }
                if (page_==Page::ProcessesStuck) {
                    SetStatusAnimation(InstallEngine::HoldAction::Unlock);
                    SetPage(Page::Installing);
                    return 0;
                }
                if (page_==Page::Welcome) StartVersionCheck();
                else if (page_==Page::License && accepted_) {
                    // Persist only the explicit Next action, not a transient
                    // checkbox toggle, ticket handoff or install completion.
                    (void)Shared::GlassInstallerLaunch::MarkEulaAccepted(setupIdentity_.c_str());
                    SetPage(Page::Components);
                }
                else if (page_==Page::Components) {
                    RequestComponentContinue();
                }
                else if (page_==Page::Certificate) StartInstallation();
                else if (page_==Page::Complete || page_==Page::Cancelled || page_==Page::Error) RequestClose();
                return 0;
            case IDCANCEL:
            case IDC_CANCEL: RequestClose(); return 0;
            }
            break;
        case WM_TIMER:
            if (w==kCheckingCloseTimer) { CompleteCheckingClose(); return 0; }
            if(w==kLanguageWebTimer) {
                InstallLog::Line(L"Language WebView2 did not become ready in time; native language page");
                LanguageWebFailure(); return 0;
            }
            if(w==kLanguageWebRetryTimer) {
                KillTimer(window,kLanguageWebRetryTimer);
                BeginLanguageWebAttempt();
                return 0;
            }
            if(w==kControllerWebTimer) {
                KillTimer(window,kControllerWebTimer);
                if(!webReady_ && webStartupExpected_ && SUCCEEDED(webError_)) {
                    web_.Close(); WebFailure(HRESULT_FROM_WIN32(ERROR_TIMEOUT));
                }
                return 0;
            }
            if(w==kProductDownloadTimer) {
                if(page_!=Page::Components){KillTimer(window,kProductDownloadTimer);return 0;}
                ReconcileDownloads();UpdateDownloadProgress();NoteDownloadsPrepared();
                EnableWindow(next_,!failurePending_&&!DebugDemoLocksControls()&&ComponentsReady());
                SyncWebViewState();InvalidateContent();
            }
            else if(w==kComponentNoticeTimer) {
                if(page_!=Page::Components||(nativeComponentNoticeActivity_&&GetTickCount64()-nativeComponentNoticeSince_>=1000)) {
                    nativeComponentNotice_.clear();KillTimer(window,kComponentNoticeTimer);InvalidateContent();
                }
            }
            else if (w==kStartupPollTimer) {
                if (controllerTransitionPending_) CompleteVersionCheck();
                else CompleteStartupIfReady();
            }
            else if (w==kInstallTimer) Tick();
#ifdef _DEBUG
            else if (w==kDebugDemoTimer) TickDebugDemo();
#endif
            else if (w==kFadeTimer && transitioning_) {
                if (GetTickCount64()-fadeStarted_>=kFadeDuration) EndTransition();
                else InvalidateContent();
            } else if (w==kHeroTimer && !webReady_ && page_==Page::Error) {
                InvalidateContent();
            } else if (w==kWebWaitTimer) {
                InstallLog::Line(L"WebView2 did not become ready in time; version check continues with native fallback");
                if (versionCheckAwaitingWeb_ && !webReady_) {
                    web_.Close(); WebFailure(HRESULT_FROM_WIN32(ERROR_TIMEOUT));
                } else ResumeVersionCheckAfterWeb();
            }
            return 0;
        case WM_SYSCOMMAND: if ((w & 0xfff0)==SC_CLOSE) { RequestClose(); return 0; } break;
        case WM_CLOSE: RequestClose(); return 0;
        case WM_DESTROY: Cleanup(); PostQuitMessage(controllerStartupCancelled_ ? ERROR_CANCELLED : 0); return 0;
        }
        return DefWindowProcW(window,msg,w,l);
    }
    static LRESULT CALLBACK WindowProc(HWND hwnd, UINT msg, WPARAM w, LPARAM l) {
        Installer* self = reinterpret_cast<Installer*>(GetWindowLongPtrW(hwnd,GWLP_USERDATA));
        if (msg==WM_NCCREATE) {
            self = static_cast<Installer*>(reinterpret_cast<CREATESTRUCTW*>(l)->lpCreateParams);
            self->window = hwnd;
            gRootWindow=hwnd;
            WizardTheme::SetRootWindow(hwnd,kContentHeight,kHeight,kFooterTop,kFooterBottom);
            SetWindowLongPtrW(hwnd,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(self));
        }
        const LRESULT result=self ? self->Handle(msg,w,l) : DefWindowProcW(hwnd,msg,w,l);
        if (msg==WM_NCDESTROY && gRootWindow==hwnd) { gRootWindow=nullptr; WizardTheme::SetRootWindow(nullptr); }
        return result;
    }
};
// Process-lifetime state also protects pending WebView2 callbacks during window shutdown.
Installer gInstaller;
} // namespace

int WINAPI wWinMain(HINSTANCE instance, HINSTANCE, PWSTR, int show) {
    gInstance = instance;
    gLanguage = PRIMARYLANGID(GetUserDefaultUILanguage())==LANG_RUSSIAN ?
        MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT) : MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);
    gSavedSetupLanguage = ReadSetupLanguage(gLanguage);
    SetThreadUILanguage(gLanguage);
    HRESULT com = CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED);
    if (FAILED(com)) {
        InstallLog::LineFormat(L"COM init failed: 0x%08X", static_cast<unsigned>(com));
        InstallLog::Shutdown();
        return 4;
    }
    GlassMaintenanceLifetime::Lease maintenanceLease;
    if(!maintenanceLease.Acquire()) {
        InstallLog::Line(L"Cannot acquire protected maintenance lifetime lease");
        CoUninitialize();InstallLog::Shutdown();return 4;
    }
    std::wstring handoffError;
    if(!BeginControllerChild(handoffError)) {
        InstallLog::Line(handoffError.c_str());CoUninitialize();InstallLog::Shutdown();return 4;
    }
    HANDLE instanceMutex=CreateMutexW(nullptr,FALSE,L"Local\\GlassSetup.Instance.Mutex");
    if (!instanceMutex) { InstallLog::Line(L"CreateMutex failed"); CoUninitialize(); InstallLog::Shutdown(); return 4; }
    if(GetLastError()==ERROR_ALREADY_EXISTS&&!IsControllerChild()) {
        // No second wizard/error page. A validated controller handoff is exempt.
        for(unsigned attempt=0;attempt<40;++attempt) {
            HWND existing=nullptr;
            while ((existing=FindWindowExW(nullptr,existing,L"GlassSetupWindow",nullptr))!=nullptr)
                if (IsWindowVisible(existing)) break;
            if(existing) {
                DWORD pid=0;GetWindowThreadProcessId(existing,&pid);
                if(pid)AllowSetForegroundWindow(pid);
                ShowWindowAsync(existing,IsIconic(existing)?SW_RESTORE:SW_SHOW);
                SetForegroundWindow(existing);break;
            }
            Sleep(50); // The owner may have acquired its mutex before CreateWindow.
        }
        CloseHandle(instanceMutex);CoUninitialize();InstallLog::Shutdown();return 0;
    }
    INITCOMMONCONTROLSEX controls{sizeof(controls),ICC_STANDARD_CLASSES | ICC_PROGRESS_CLASS};
    InitCommonControlsEx(&controls);
    ULONG_PTR gdiplusToken = 0;
    Gdiplus::GdiplusStartupInput graphicsInput;
    if (Gdiplus::GdiplusStartup(&gdiplusToken,&graphicsInput,nullptr)!=Gdiplus::Ok) {
        CloseHandle(instanceMutex);
        if (SUCCEEDED(com)) CoUninitialize();
        InstallLog::Shutdown();
        return 3;
    }
    int exitCode = 0;
    if (!gInstaller.Create(show)) {
        InstallLog::Line(L"Could not create setup window");
        exitCode = 4;
    } else if(!CompleteControllerChild(true)) {
        InstallLog::Line(L"Controller commit handshake failed; no product messages dispatched");
        DestroyWindow(gInstaller.window);exitCode=4;
    } else {
        MSG message{};
        BOOL result = 0;
        while ((result=GetMessageW(&message,nullptr,0,0))>0) {
            gInstaller.ObserveComponentNoticeClick(message);
            if (!IsDialogMessageW(gInstaller.window,&message)) {
                TranslateMessage(&message); DispatchMessageW(&message);
            }
        }
        exitCode = result==-1 ? 5 : static_cast<int>(message.wParam);
    }
    gInstaller.JoinStartup();
    if (gWindowClassRegistered) {
        UnregisterClassW(L"GlassSetupWindow",gInstance);
        gWindowClassRegistered=false;
    }
    if (gWindowClassBrush) {
        DeleteObject(gWindowClassBrush);
        gWindowClassBrush=nullptr;
    }
    WizardTheme::UninstallDetours();
    Gdiplus::GdiplusShutdown(gdiplusToken);
    CloseHandle(instanceMutex);
    if(gInstaller.retireControllerOnExit) {
        std::vector<std::wstring> vendor;
        if(Shared::SecureUxThemeInventory::Query(vendor)==ERROR_SUCCESS&&vendor.empty()&&!GlassMaintenanceLifetime::HasProducts()) {
            CloseHandle(maintenanceLease.handle);maintenanceLease.handle=INVALID_HANDLE_VALUE;
            if(!GlassMaintenanceLifetime::RetireUnused())InstallLog::Line(L"Controller retirement deferred: active lease, reboot pin or locked files; CleanupPending retained");
        }
    }
    InstallLog::Shutdown();
    if (SUCCEEDED(com)) CoUninitialize();
    return exitCode;
}
