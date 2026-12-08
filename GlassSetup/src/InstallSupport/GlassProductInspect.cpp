#include "GlassOpenGlassFiles.h"
#include "GlassOpenGlassInstall.h"
#include "GlassOpenGlassService.h"
#include "GlassSetupSourceLayout.h"
#include "GlassProductInspect.h"
#include "GlassPackageAcquisition.h"
#include "GlassPackageCatalog.h"
#include "GlassOpenGlassRelease.h"
#include "GlassOpenGlassPackage.h"
#include "GlassReleaseClient.h"
#include "GlassMaintenanceCache.h"
#include <SecureUxThemeInventory.h>

#include "GlassInstallHost.h"
#include "GlassInstallRemoval.h"
#include "GlassInstallMsi.h"
#include "GlassInstallLog.h"
#include "GlassInstallUtil.h"

#include <GlassPlatformTask.h>
#include <RegistrySanity.h>

#include <msi.h>
#include <msiquery.h>
#include <softpub.h>
#include <wintrust.h>

#include <array>
#include <cstring>
#include <cstdlib>
#include <cwctype>
#include <type_traits>
#include <string>
#include <vector>

#pragma comment(lib, "msi.lib")
#pragma comment(lib, "version.lib")
#pragma comment(lib, "wintrust.lib")
#pragma comment(lib, "crypt32.lib")

namespace GlassProductInspect {
namespace {

void AddReason(ProductReport& rep, Reason reason) noexcept
{
    for (Reason existing : rep.reasons)
        if (existing == reason)
            return;
    rep.reasons.push_back(reason);
    if (reason != Reason::InspectionUnavailable) rep.damaged = true;
}

[[nodiscard]] std::wstring LongFileName(const wchar_t* raw) noexcept
{
    std::wstring name = raw ? raw : L"";
    const auto bar = name.find(L'|');
    return bar == std::wstring::npos ? name : name.substr(bar + 1);
}

// Версия файла из колонки Version таблицы File построенного MSI.
[[nodiscard]] std::wstring QueryFileVersion(MSIHANDLE database, const wchar_t* longName) noexcept
{
    MSIHANDLE view = 0;
    if (MsiDatabaseOpenViewW(database, L"SELECT `FileName`, `Version` FROM `File`", &view) != ERROR_SUCCESS)
        return {};
    std::wstring version;
    if (MsiViewExecute(view, 0) == ERROR_SUCCESS)
    {
        MSIHANDLE record = 0;
        while (MsiViewFetch(view, &record) == ERROR_SUCCESS)
        {
            wchar_t name[256]{};
            DWORD cch = _countof(name);
            if (MsiRecordGetStringW(record, 1, name, &cch) == ERROR_SUCCESS &&
                _wcsicmp(LongFileName(name).c_str(), longName) == 0)
            {
                wchar_t value[64]{};
                DWORD vcch = _countof(value);
                if (MsiRecordGetStringW(record, 2, value, &vcch) == ERROR_SUCCESS)
                    version = value;
                MsiCloseHandle(record);
                break;
            }
            MsiCloseHandle(record);
        }
    }
    MsiViewClose(view);
    MsiCloseHandle(view);
    return version;
}

// SHA-1 отпечаток подписи файла (тот же приём, что в QuerySelfSignerInfo Setup).
DWORD GetFileSignerSha1(const std::wstring& path, std::wstring& hexOut) noexcept
{
    hexOut.clear();
    WINTRUST_FILE_INFO file{};
    file.cbStruct = sizeof(file);
    file.pcwszFilePath = path.c_str();
    WINTRUST_DATA trust{};
    trust.cbStruct = sizeof(trust);
    trust.dwUIChoice = WTD_UI_NONE;
    trust.fdwRevocationChecks = WTD_REVOKE_NONE;
    trust.dwUnionChoice = WTD_CHOICE_FILE;
    trust.pFile = &file;
    trust.dwStateAction = WTD_STATEACTION_VERIFY;
    trust.dwProvFlags = WTD_CACHE_ONLY_URL_RETRIEVAL | WTD_REVOCATION_CHECK_NONE;
    GUID action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    const LONG status = WinVerifyTrust(nullptr, &action, &trust);
    // Цепочка извлекается независимо от доверия — как в QuerySelfSignerInfo Setup:
    // самоподписанный сертификат автора на машине без установленного доверия
    // тоже распознаётся.
    {
        CRYPT_PROVIDER_DATA* provider = WTHelperProvDataFromStateData(trust.hWVTStateData);
        CRYPT_PROVIDER_SGNR* signer = provider ? WTHelperGetProvSignerFromChain(provider, 0, FALSE, 0) : nullptr;
        PCCERT_CONTEXT leaf = (signer && signer->csCertChain && signer->pasCertChain)
            ? signer->pasCertChain[0].pCert : nullptr;
        if (leaf)
        {
            BYTE hash[20]{};
            DWORD cb = sizeof(hash);
            if (CertGetCertificateContextProperty(leaf, CERT_SHA1_HASH_PROP_ID, hash, &cb))
            {
                static const wchar_t* kHex = L"0123456789ABCDEF";
                hexOut.resize(40);
                for (unsigned i = 0; i < 20; ++i)
                {
                    hexOut[i * 2] = kHex[hash[i] >> 4];
                    hexOut[i * 2 + 1] = kHex[hash[i] & 0xFu];
                }
            }
        }
    }
    trust.dwStateAction = WTD_STATEACTION_CLOSE;
    WinVerifyTrust(nullptr, &action, &trust);
    return static_cast<DWORD>(status);
}

std::wstring SelfSignerSha1() noexcept
{
    wchar_t self[MAX_PATH]{};
    if (!GetModuleFileNameW(nullptr, self, MAX_PATH))
        return {};
    std::wstring hex;
    GetFileSignerSha1(self, hex);
    return hex;
}

std::wstring QueryMsiProperty(MSIHANDLE database, const wchar_t* name) noexcept
{
    std::wstring sql = std::wstring(L"SELECT `Value` FROM `Property` WHERE `Property`='") + name + L"'";
    MSIHANDLE view = 0;
    if (MsiDatabaseOpenViewW(database, sql.c_str(), &view) != ERROR_SUCCESS)
        return {};
    std::wstring value;
    if (MsiViewExecute(view, 0) == ERROR_SUCCESS)
    {
        MSIHANDLE record = 0;
        if (MsiViewFetch(view, &record) == ERROR_SUCCESS)
        {
            wchar_t buf[256]{};
            DWORD cch = _countof(buf);
            if (MsiRecordGetStringW(record, 1, buf, &cch) == ERROR_SUCCESS)
                value = buf;
            MsiCloseHandle(record);
        }
    }
    MsiViewClose(view);
    MsiCloseHandle(view);
    return value;
}

struct FileCheck
{
    std::wstring componentId;
    std::wstring fileId; // File table key, used to associate optional hashes
    std::wstring fileName; // длинное имя из колонки FileName (short|long)
    std::wstring condition; // Component.Condition из установленного MSI
    unsigned long long size = 0;
    DWORD hash[4]{};
    bool hasHash = false;
};

// Пользовательские каталоги OpenGlass (материалы/атласы/отражения) — их пользователь
// вправе удалять, целостность этих файлов не проверяется.
[[nodiscard]] bool IsOpenGlassUserResource(const std::wstring& path) noexcept
{
    std::wstring lower = path;
    for (auto& c : lower)
        c = static_cast<wchar_t>(towlower(c));
    return lower.find(L"\\resources\\") != std::wstring::npos;
}

bool EnumProductFiles(MSIHANDLE database, std::vector<FileCheck>& out) noexcept
{
    out.clear();
    // Versioned PE files normally have no MsiFileHash row. Enumerate ALL files
    // first; an inner join to MsiFileHash silently drops these critical DLLs.
    const wchar_t* sql = L"SELECT `Component`.`ComponentId`, `File`.`FileSize`, `File`.`FileName`, "
        L"`Component`.`Condition`, `File`.`File` FROM `File`, `Component` "
        L"WHERE `Component`.`Component` = `File`.`Component_`";
    MSIHANDLE view = 0;
    if (MsiDatabaseOpenViewW(database, sql, &view) != ERROR_SUCCESS) return false;
    if (MsiViewExecute(view, 0) != ERROR_SUCCESS) { MsiCloseHandle(view); return false; }
    bool ok = true;
    for (;;)
    {
        MSIHANDLE record = 0;
        const UINT status = MsiViewFetch(view, &record);
        if (status == ERROR_NO_MORE_ITEMS) break;
        if (status != ERROR_SUCCESS) { ok = false; break; }
        FileCheck entry;
        wchar_t buf[256]{};
        DWORD cch = _countof(buf);
        if (MsiRecordGetStringW(record, 1, buf, &cch) != ERROR_SUCCESS || !buf[0]) ok = false;
        else entry.componentId = buf;
        entry.size = static_cast<unsigned long long>(static_cast<LONG>(MsiRecordGetInteger(record, 2)));
        cch = _countof(buf);
        if (MsiRecordGetStringW(record, 3, buf, &cch) != ERROR_SUCCESS || !buf[0]) ok = false;
        else {
            entry.fileName = LongFileName(buf);
            if (entry.fileName.empty() || entry.fileName.find_first_of(L"\\/:*?\"<>|") != std::wstring::npos ||
                entry.fileName == L"." || entry.fileName == L"..") ok = false;
        }
        cch = _countof(buf);
        if (MsiRecordGetStringW(record, 4, buf, &cch) == ERROR_SUCCESS) entry.condition = buf;
        cch = _countof(buf);
        if (MsiRecordGetStringW(record, 5, buf, &cch) != ERROR_SUCCESS || !buf[0]) ok = false;
        else entry.fileId = buf;
        MsiCloseHandle(record);
        if (!ok) break;
        out.push_back(std::move(entry));
    }
    MsiViewClose(view);
    MsiCloseHandle(view);
    if (!ok || out.empty()) return false;

    const MSICONDITION hashTable = MsiDatabaseIsTablePersistentW(database, L"MsiFileHash");
    if (hashTable == MSICONDITION_FALSE || hashTable == MSICONDITION_NONE) return true;
    if (hashTable != MSICONDITION_TRUE) return false;
    const wchar_t* hashSql = L"SELECT `File_`, `Hash1`, `Hash2`, `Hash3`, `Hash4` FROM `MsiFileHash`";
    view = 0;
    if (MsiDatabaseOpenViewW(database, hashSql, &view) != ERROR_SUCCESS) return false;
    if (MsiViewExecute(view, 0) != ERROR_SUCCESS) { MsiCloseHandle(view); return false; }
    for (;;)
    {
        MSIHANDLE record = 0;
        const UINT status = MsiViewFetch(view, &record);
        if (status == ERROR_NO_MORE_ITEMS) break;
        if (status != ERROR_SUCCESS) { ok = false; break; }
        wchar_t id[256]{};
        DWORD cch = _countof(id);
        if (MsiRecordGetStringW(record, 1, id, &cch) != ERROR_SUCCESS || !id[0]) ok = false;
        if (ok) for (auto& entry : out)
        {
            if (entry.fileId != id) continue;
            if (entry.hasHash) { ok = false; break; }
            entry.hasHash = true;
            for (int i = 0; i < 4; ++i)
                entry.hash[i] = static_cast<DWORD>(MsiRecordGetInteger(record, 2 + i));
            break;
        }
        MsiCloseHandle(record);
        if (!ok) break;
    }
    MsiViewClose(view);
    MsiCloseHandle(view);
    return ok;
}

[[nodiscard]] bool HasPeExtension(const std::wstring& path) noexcept
{
    const auto dot = path.find_last_of(L'.');
    if (dot == std::wstring::npos)
        return false;
    std::wstring ext = path.substr(dot);
    for (auto& c : ext)
        c = static_cast<wchar_t>(towlower(c));
    return ext == L".exe" || ext == L".dll" || ext == L".sys";
}

// MSIINSTALLHASH и имена его полей в части SDK не объявлены рядом с MsiGetFileHashW.
// Тип структуры берём из сигнатуры самой функции, а значения хеша — последние 16 байт
// (dwHashOptions, dwLength, четыре DWORD — ровно колонки Hash1..Hash4 таблицы MsiFileHash).
template <class R, class A, class B, class C>
C ThirdParameter(R (WINAPI*)(A, B, C));
using MsiFileHashBuffer = std::remove_pointer_t<decltype(ThirdParameter(&MsiGetFileHashW))>;

// Кэш MSI, из которого продукт установлен (MsiGetProductInfo LocalPackage). Сверка
// файлов идёт именно с ним: новый пакет содержит новые сборки и не является
// эталоном целостности уже установленных файлов.
[[nodiscard]] std::wstring CachedMsiPath(const wchar_t* productCode) noexcept
{
    wchar_t path[MAX_PATH * 2]{};
    DWORD cch = _countof(path);
    const UINT status=MsiGetProductInfoW(productCode,INSTALLPROPERTY_LOCALPACKAGE,path,&cch);
    if (status!=ERROR_SUCCESS || !path[0]) {
        GlassInstallLog::LineFormat(L"Installed MSI inspection: product=%s stage=LocalPackage status=%u empty=%d",
            productCode,status,path[0]?0:1);
        return {};
    }
    return path;
}

[[nodiscard]] bool FileHashMatches(const std::wstring& path, const DWORD (&expected)[4]) noexcept
{
    MsiFileHashBuffer hash{};
    if (MsiGetFileHashW(path.c_str(), 0, &hash) != ERROR_SUCCESS)
        return true; // файл недоступен — не считаем повреждением (есть проверки размера/подписи)
    static_assert(sizeof(MsiFileHashBuffer) >= 16, "MSI hash buffer too small");
    const auto* bytes = reinterpret_cast<const BYTE*>(&hash);
    return memcmp(bytes + sizeof(MsiFileHashBuffer) - 16, expected, sizeof(expected)) == 0;
}

// Compare only Native's bytes against a verified OFFER, independently of the
// installed-baseline integrity check. Equal MSI ProductVersion is not equal DLL.
void CompareNativeWithOffer(const std::wstring& offer,const std::wstring& installed,
    bool& compared,bool& differs) {
    compared=false;differs=false;
    MSIHANDLE database=0;
    if(MsiOpenDatabaseW(offer.c_str(),MSIDBOPEN_READONLY,&database)!=ERROR_SUCCESS)return;
    DWORD expected[4]{};
    const auto authored=QueryMsiProperty(database,L"GLASSNATIVEMSIHASH");
    if(!authored.empty()) {
        bool valid=authored.size()==32;
        if(valid)for(size_t i=0;i<32;++i) {
            const wchar_t c=authored[i];
            const int digit=c>=L'0'&&c<=L'9'?c-L'0':c>=L'A'&&c<=L'F'?c-L'A'+10:c>=L'a'&&c<=L'f'?c-L'a'+10:-1;
            if(digit<0){valid=false;break;}
            expected[i/8]=(expected[i/8]<<4)|static_cast<DWORD>(digit);
        }
        MsiCloseHandle(database);
        if(!valid){GlassInstallLog::LineFormat(L"Native offer comparison: malformed authored hash: %s",offer.c_str());return;}
    } else {
        std::vector<FileCheck> files;
        const bool enumerated=EnumProductFiles(database,files);MsiCloseHandle(database);
        if(!enumerated){GlassInstallLog::LineFormat(L"Native offer comparison: no file metadata: %s",offer.c_str());return;}
        const FileCheck* native=nullptr;
        for(const auto& file:files)if(!_wcsicmp(file.fileName.c_str(),L"GlassSettings.Native.dll")) {
            if(native){GlassInstallLog::LineFormat(L"Native offer comparison: ambiguous Native metadata: %s",offer.c_str());return;}
            native=&file;
        }
        if(!native||!native->hasHash) {
            GlassInstallLog::LineFormat(L"Native offer comparison: no Native hash (versioned files may lack MsiFileHash); rebuild offered Settings MSI: %s",offer.c_str());return;
        }
        memcpy(expected,native->hash,sizeof(expected));
    }
    MsiFileHashBuffer hash{};hash.dwFileHashInfoSize=sizeof(hash);
    const UINT status=MsiGetFileHashW(installed.c_str(),0,&hash);
    if(status!=ERROR_SUCCESS) {
        GlassInstallLog::LineFormat(L"Native offer comparison: unreadable (%u): %s",status,installed.c_str());return;
    }
    const auto* actual=reinterpret_cast<const BYTE*>(&hash)+sizeof(hash)-16;
    compared=true;differs=memcmp(actual,expected,16)!=0;
    DWORD words[4]{};memcpy(words,actual,sizeof(words));
    GlassInstallLog::LineFormat(L"Native offer comparison: differs=%d installed=%s MSI=%s MsiHash128=%08lX-%08lX-%08lX-%08lX offered=%08lX-%08lX-%08lX-%08lX",
        differs?1:0,installed.c_str(),offer.c_str(),words[0],words[1],words[2],words[3],expected[0],expected[1],expected[2],expected[3]);
}

// Windows Installer strips cached signatures/cabinets. Trust its protected
// cache and exact registered identity, not the version of a replacement MSI.
bool InstalledBaselineMatches(const std::wstring& path,const wchar_t* code) noexcept {
    wchar_t windows[32768]{};const UINT length=GetWindowsDirectoryW(windows,_countof(windows));
    const auto fail=[&](const wchar_t* stage,DWORD status) {
        GlassInstallLog::LineFormat(L"Installed MSI inspection: product=%s stage=%s status=%lu path=%s",
            code,stage,status,path.c_str());
        return false;
    };
    if(!length || length>=_countof(windows))return fail(L"GetWindowsDirectory",length?ERROR_INSUFFICIENT_BUFFER:GetLastError());
    const auto parent=std::wstring(windows)+L"\\Installer";
    const auto slash=path.find_last_of(L"\\/");
    if(slash==std::wstring::npos || _wcsicmp(path.substr(0,slash).c_str(),parent.c_str()))
        return fail(L"InstallerCachePath",ERROR_INVALID_NAME);
    if(!GlassMaintenanceCache::TrustedDirectory(parent))return fail(L"InstallerCacheDirectoryTrust",GetLastError());
    if(!GlassMaintenanceCache::TrustedPath(path,false))return fail(L"LocalPackageTrust",GetLastError());
    MSIHANDLE db=0,summary=0;
    UINT status=MsiOpenDatabaseW(path.c_str(),MSIDBOPEN_READONLY,&db);
    if(status!=ERROR_SUCCESS)return fail(L"OpenLocalPackage",status);
    const auto verify=[&]() {
        if(_wcsicmp(QueryMsiProperty(db,L"ProductCode").c_str(),code)!=0)
            return fail(L"ProductCodeMismatchOrUnreadable",ERROR_INVALID_DATA);
        wchar_t registered[256]{},package[256]{};DWORD n=_countof(registered),size=_countof(package);
        UINT type=0;INT number=0;FILETIME time{};
        status=MsiGetProductInfoW(code,INSTALLPROPERTY_PACKAGECODE,registered,&n);
        if(status!=ERROR_SUCCESS)return fail(L"RegisteredPackageCode",status);
        status=MsiGetSummaryInformationW(db,nullptr,0,&summary);
        if(status!=ERROR_SUCCESS)return fail(L"OpenMsiSummary",status);
        status=MsiSummaryInfoGetPropertyW(summary,9,&type,&number,&time,package,&size);
        if(status!=ERROR_SUCCESS)return fail(L"ReadMsiPackageCode",status);
        if(!registered[0] || _wcsicmp(registered,package)!=0)
            return fail(L"PackageCodeMismatch",ERROR_INVALID_DATA);
        return true;
    };
    const bool ok=verify();
    if(summary)MsiCloseHandle(summary);MsiCloseHandle(db);return ok;
}

// Only recognize the condition authored by our platform MSI, not merely a
// familiar filename from an older/unconditional package or another product.
[[nodiscard]] bool ExpectedAbsentWin11Component(const FileCheck& file, UINT state,
                                                 DWORD build, bool openGlassProduct) noexcept
{
    return !openGlassProduct && build != 0 && build < 22000 &&
        file.condition == L"GLASS_WINDOWS_BUILD >= 22000" &&
        // On Windows 10 a condition-disabled component reports NOTUSED(-7),
        // not ABSENT: MsiGetComponentPathW finds no key path record for it.
        (state == INSTALLSTATE_ABSENT || state == INSTALLSTATE_UNKNOWN ||
         state == INSTALLSTATE_NOTUSED) &&
        (_wcsicmp(file.fileName.c_str(), L"ExplorerCompat.dll") == 0 ||
         _wcsicmp(file.fileName.c_str(), L"TaskbarCompat.dll") == 0 ||
         _wcsicmp(file.fileName.c_str(), L"UICompat.dll") == 0);
}

// Сверка файлов установленного продукта с таблицами File/MsiFileHash установленного
// MSI и с подписью издателя установщика (повреждение, подмена).
bool CheckProductFiles(
    const std::wstring& msiPath,
    const wchar_t* productCode,
    const std::wstring& signerSha1,
    ProductReport& rep,
    bool openGlassProduct, const std::atomic_bool& cancel) noexcept
{
    if (cancel.load()) return false;
    MSIHANDLE database = 0;
    const UINT openStatus=MsiOpenDatabaseW(msiPath.c_str(),MSIDBOPEN_READONLY,&database);
    if (openStatus!=ERROR_SUCCESS) {
        GlassInstallLog::LineFormat(L"Installed MSI inspection: product=%s stage=OpenFileInventory status=%u path=%s",
            productCode,openStatus,msiPath.c_str());
        return false;
    }
    std::vector<FileCheck> files;
    if(openGlassProduct)rep.installedPayloadVersion=QueryFileVersion(database,L"OpenGlass.dll");
    const bool enumerated=EnumProductFiles(database, files);
    MsiCloseHandle(database);
    if(!enumerated) {
        GlassInstallLog::LineFormat(L"Installed MSI inspection: product=%s stage=EnumerateFileInventory path=%s",productCode,msiPath.c_str());
        return false;
    }

    for (const auto& file : files)
    {
        if (cancel.load()) return false;
        wchar_t path[MAX_PATH * 2]{};
        DWORD cch = _countof(path);
        const UINT state = MsiGetComponentPathW(productCode, file.componentId.c_str(), path, &cch);
        if (state != INSTALLSTATE_LOCAL || !path[0])
        {
            // On Windows 10 these specific components in the new platform MSI
            // are intentionally absent, not damaged. Keep old/unconditional
            // packages and missing components on Windows 11 subject to checks.
            if (ExpectedAbsentWin11Component(file, state, GlassInstallUtil::WindowsBuildNumber(), openGlassProduct))
                continue;
            // Компонент должен быть установлен локально, но файл недоступен.
            // Хост службы OpenGlass вправе отсутствовать: старые версии запускаются
            // задачей без OpenGlassHost.exe.
            if (openGlassProduct && _wcsicmp(file.fileName.c_str(), L"OpenGlassHost.exe") == 0)
                continue;
            // Broken/source-only/empty key paths are not a healthy local file
            // either; do not silently classify those states as intact.
            AddReason(rep, Reason::FileMissing);
            continue;
        }
        // MsiGetComponentPath returns the component *key path*, not necessarily
        // this file. Old packages may put multiple files in one component.
        // All files of a component share its directory; use this File row's name.
        std::wstring filePath(path);
        const auto separator = filePath.find_last_of(L"\\/");
        if (separator == std::wstring::npos) {
            GlassInstallLog::LineFormat(L"Installed MSI inspection: product=%s stage=ComponentKeyPath component=%s path=%s",
                productCode,file.componentId.c_str(),filePath.c_str());
            return false;
        }
        filePath.resize(separator + 1);
        filePath += file.fileName;
        if (openGlassProduct && IsOpenGlassUserResource(filePath))
            continue; // материалы/атласы/отражения пользователь вправе удалять
        WIN32_FILE_ATTRIBUTE_DATA attrs{};
        if (!GetFileAttributesExW(filePath.c_str(), GetFileExInfoStandard, &attrs))
        {
            AddReason(rep, Reason::FileMissing);
            continue;
        }
        const unsigned long long actualSize =
            (static_cast<unsigned long long>(attrs.nFileSizeHigh) << 32) | attrs.nFileSizeLow;
        if (file.size != 0 && actualSize != file.size)
            AddReason(rep, Reason::FileSizeMismatch);
        if (file.hasHash && !FileHashMatches(filePath, file.hash))
            AddReason(rep, Reason::FileHashMismatch);
        if (cancel.load()) return false;
        if (HasPeExtension(filePath))
        {
            std::wstring signer;
            const DWORD trust = GetFileSignerSha1(filePath, signer);
            // Подпись принимается, если файл подписан издателем установщика (ours)
            // или цепочка доверена Windows (trusted) — перераспространяемые
            // библиотеки Microsoft и т. п. Подмена ловится контрольной суммой.
            const bool ours = !signerSha1.empty() && _wcsicmp(signer.c_str(), signerSha1.c_str()) == 0;
            if (!ours && trust != ERROR_SUCCESS)
                AddReason(rep, Reason::SignatureMismatch);
        }
    }
    return true;
}

} // namespace

std::wstring QuerySelfSignerSha1() noexcept
{
    return SelfSignerSha1();
}

bool FileHasSameSignerAsSetup(const std::wstring& path) noexcept
{
    const std::wstring self = SelfSignerSha1();
    if (self.empty() || path.empty())
        return false;
    std::wstring hex;
    GetFileSignerSha1(path, hex);
    return !hex.empty() && _wcsicmp(hex.c_str(), self.c_str()) == 0;
}

// Read an installed payload's fixed FileVersion without loading/executing it.
static std::wstring PayloadFileVersion(const std::wstring& path) {
    DWORD ignored=0;const DWORD bytes=GetFileVersionInfoSizeW(path.c_str(),&ignored);
    if(!bytes||bytes>1024*1024)return {};
    std::vector<BYTE> data(bytes);
    if(!GetFileVersionInfoW(path.c_str(),0,bytes,data.data()))return {};
    VS_FIXEDFILEINFO* info=nullptr;UINT size=0;
    if(!VerQueryValueW(data.data(),L"\\",reinterpret_cast<void**>(&info),&size)||
       size<sizeof(*info)||!info||info->dwSignature!=0xfeef04bd)return {};
    return std::to_wstring(HIWORD(info->dwFileVersionMS))+L"."+std::to_wstring(LOWORD(info->dwFileVersionMS))+L"."+
        std::to_wstring(HIWORD(info->dwFileVersionLS))+L"."+std::to_wstring(LOWORD(info->dwFileVersionLS));
}

static void ReadSettingsPayloadVersion(ProductReport& report,const std::wstring& root) {
    if(report.installed&&!root.empty())
        report.installedPayloadVersion=PayloadFileVersion(root+L"\\GlassSettings\\GlassSettings.exe");
}

Report Run(const Inputs& in)
{
    Report report;
    const std::wstring signerSha1 = in.signerSha1.empty() ? SelfSignerSha1() : in.signerSha1;

    struct ProductInputs
    {
        const wchar_t* modernCode;
        const wchar_t* legacyCode;
        ProductReport* report;
    };
    const ProductInputs products[] = {
        { GlassInstallMsi::kProductPlatformX64, GlassInstallMsi::kLegacyPlatformX64, &report.x64 },
        { GlassInstallMsi::kProductPlatformX86, GlassInstallMsi::kLegacyPlatformX86, &report.x86 },
        { GlassInstallMsi::kProductSettingsX64, nullptr, &report.settings64 },
        { GlassInstallMsi::kProductSettingsX86, nullptr, &report.settings32 },
        { GlassInstallMsi::kProductSecureUxThemeX64, nullptr, &report.secureUxTheme },
        { GlassInstallMsi::kProductSecureUxThemeX86, nullptr, &report.secureUxTheme },
        { GlassInstallMsi::kProductOpenGlass, GlassInstallMsi::kLegacyOpenGlass, &report.og },
        { GlassInstallMsi::kProductOpenGlassResourcesX64, nullptr, &report.openGlassResources },
        { GlassInstallMsi::kProductSymbolsX64, nullptr, &report.symbols64 },
        { GlassInstallMsi::kProductSymbolsX86, nullptr, &report.symbols32 },
    };

    for (const auto& product : products)
    {
        if(!in.os64 && (product.report==&report.openGlassResources||product.report==&report.symbols64))continue;
        const bool modern = GlassInstallMsi::IsProductInstalled(product.modernCode);
        const bool legacy = product.legacyCode && GlassInstallMsi::IsProductInstalled(product.legacyCode);
        if (!modern && !legacy)
            continue;
        ProductReport& rep = *product.report;
        rep.installed = true;
        if (rep.installedVersion.empty())
            rep.installedVersion = GlassInstallMsi::QueryDisplayVersion(
                modern ? product.modernCode : product.legacyCode);
        rep.installedPackageVersion=rep.installedVersion;
    }

    report.settings=report.settings64.installed?report.settings64:report.settings32;
    const bool glassRepackedSut=report.secureUxTheme.installed;
    std::vector<std::wstring> officialSut;
    const UINT sutInventoryStatus=Shared::SecureUxThemeInventory::QueryInstalled(officialSut);
    if (sutInventoryStatus==ERROR_SUCCESS && !officialSut.empty()) {
        report.secureUxTheme.installed=true;
        if(officialSut.size()==1 && !glassRepackedSut)report.officialSecureUxThemeCode=officialSut.front();
        report.secureUxTheme.installedVersion=officialSut.size()==1 && !glassRepackedSut?
            GlassInstallMsi::QueryDisplayVersion(officialSut.front().c_str()):L"";
        report.secureUxTheme.installedPackageVersion=report.secureUxTheme.installedVersion;
    }

    // Evidence is available even on the all-products-absent early return.
    // Never infer installation from System32 payloads or native Inactive state.
    report.secureUxThemePresenceDetail=L"Installed MSI inventory rc="+std::to_wstring(sutInventoryStatus)+
        L"; installed="+(report.secureUxTheme.installed?std::wstring(L"true"):std::wstring(L"false"));
    for(const auto* code:{GlassInstallMsi::kProductSecureUxThemeX64,GlassInstallMsi::kProductSecureUxThemeX86})
        report.secureUxThemePresenceDetail+=L"; "+std::wstring(code)+L" state="+std::to_wstring(static_cast<int>(MsiQueryProductStateW(code)));
    std::vector<std::wstring> sutCandidates;
    const UINT candidatesStatus=Shared::SecureUxThemeInventory::Query(sutCandidates);
    report.secureUxThemePresenceDetail+=L"; family candidates rc="+std::to_wstring(candidatesStatus);
    for(const auto& code:sutCandidates)
        report.secureUxThemePresenceDetail+=L"; "+code+L" state="+std::to_wstring(static_cast<int>(MsiQueryProductStateW(code.c_str())));
    GlassInstallLog::LineFormat(L"SecureUxTheme presence: %s",report.secureUxThemePresenceDetail.c_str());

    // Service/task leftovers are diagnostics, never installation or repair offers.
    if(in.os64) {
        bool exists=false,stopped=false;
        const DWORD serviceError=GlassOpenGlassService::Probe(exists,stopped);
        GlassInstallLog::LineFormat(L"OpenGlass service fact: exists=%d stopped=%d error=%lu (not product presence)",
            exists?1:0,stopped?1:0,serviceError);
    }

    GlassInstallUtil::InstallRoots roots{};
    const bool rootsOk = GlassInstallUtil::ResolveInstallRoots(roots);
    std::atomic_bool neverCancel{false};
    const auto& cancel=in.cancelled?*in.cancelled:neverCancel;
    GlassPackageCatalog::Catalog catalog;
    std::wstring diagnostic;
    GlassReleaseClient::Failure catalogFailure=GlassReleaseClient::Failure::None;
    if(in.inspectSources)GlassPackageAcquisition::FetchCatalog(cancel,catalog,diagnostic,&catalogFailure);
    const bool catalogFetched=!in.inspectSources||diagnostic.empty();
    if(in.inspectSources&&!catalogFetched){
        report.catalogError=diagnostic;
        report.catalogTransport=catalogFailure==GlassReleaseClient::Failure::Transport;
    }
    const struct { GlassPackageCatalog::Product product; ProductReport* rep; const wchar_t* code; const wchar_t* legacy; } jobs[]={
        {GlassPackageCatalog::Product::Platform64,&report.x64,GlassInstallMsi::kProductPlatformX64,GlassInstallMsi::kLegacyPlatformX64},
        {GlassPackageCatalog::Product::Platform32,&report.x86,GlassInstallMsi::kProductPlatformX86,GlassInstallMsi::kLegacyPlatformX86},
        {GlassPackageCatalog::Product::Settings64,&report.settings64,GlassInstallMsi::kProductSettingsX64,nullptr},
        {GlassPackageCatalog::Product::Settings32,&report.settings32,GlassInstallMsi::kProductSettingsX86,nullptr},
        {GlassPackageCatalog::Product::OpenGlass,&report.og,GlassInstallMsi::kProductOpenGlass,GlassInstallMsi::kLegacyOpenGlass},
        {GlassPackageCatalog::Product::OpenGlassResources,&report.openGlassResources,GlassInstallMsi::kProductOpenGlassResourcesX64,nullptr},
        {GlassPackageCatalog::Product::Symbols64,&report.symbols64,GlassInstallMsi::kProductSymbolsX64,nullptr},
        {GlassPackageCatalog::Product::Symbols32,&report.symbols32,GlassInstallMsi::kProductSymbolsX86,nullptr}};
    for(const auto& job:jobs) {
        if(cancel.load())return report;
        if(!in.os64 && (job.product==GlassPackageCatalog::Product::OpenGlassResources||job.product==GlassPackageCatalog::Product::Symbols64))continue;
        if(job.product==GlassPackageCatalog::Product::OpenGlass)continue; // Upstream file product, never adjacent/cached Glass MSI.
        std::wstring offerPath;
        if(in.inspectSources && GlassPackageAcquisition::Describe(job.product,catalog,cancel,
            job.rep->targetVersion,job.rep->sourceVerified,&offerPath,
            &job.rep->attachedPackageVersion,&job.rep->attachedPackagePath)) {
            job.rep->updateAvailable=job.rep->installed &&
                GlassPackageRules::CompareVersionText(job.rep->installedPackageVersion,job.rep->targetVersion).value_or(0)<0;
        }
        if(cancel.load())return report;
        job.rep->selectedPackagePath=offerPath;
        const bool payload=job.product==GlassPackageCatalog::Product::OpenGlass||job.product==GlassPackageCatalog::Product::Settings64||job.product==GlassPackageCatalog::Product::Settings32;
        const wchar_t* payloadFile=job.product==GlassPackageCatalog::Product::OpenGlass?L"OpenGlass.dll":L"GlassSettings.exe";
        if(payload&&!job.rep->attachedPackagePath.empty()) {
            MSIHANDLE db=0;
            if(MsiOpenDatabaseW(job.rep->attachedPackagePath.c_str(),MSIDBOPEN_READONLY,&db)==ERROR_SUCCESS) {
                job.rep->attachedPayloadVersion=QueryFileVersion(db,payloadFile);MsiCloseHandle(db);
            }
        }
        if(cancel.load())return report;
        if(payload&&!offerPath.empty()) {
            MSIHANDLE db=0;
            if(MsiOpenDatabaseW(offerPath.c_str(),MSIDBOPEN_READONLY,&db)==ERROR_SUCCESS) {
                job.rep->targetPayloadVersion=QueryFileVersion(db,payloadFile);MsiCloseHandle(db);
            }
        }
        if(cancel.load())return report;
        if(job.rep->installed&&job.rep->sourceVerified&&!offerPath.empty()&&rootsOk&&
            (job.product==GlassPackageCatalog::Product::Settings64||job.product==GlassPackageCatalog::Product::Settings32)) {
            const auto& root=job.product==GlassPackageCatalog::Product::Settings64?roots.x64:roots.x86;
            if(!root.empty())CompareNativeWithOffer(offerPath,root+L"\\GlassSettings\\GlassSettings.Native.dll",
                job.rep->nativeSourceCompared,job.rep->nativeSourceDiffers);
            GlassInstallLog::LineFormat(L"Native dependency freshness: product=%s compared=%d differs=%d installedMSI=%s offeredMSI=%s",
                job.code,job.rep->nativeSourceCompared?1:0,job.rep->nativeSourceDiffers?1:0,
                job.rep->installedPackageVersion.c_str(),job.rep->targetVersion.c_str());
        }
        if(cancel.load())return report;
        if(!job.rep->installed)continue;
        // Integrity always uses the installed package, never a same-version
        // replacement guessed to have identical bytes/PackageCode.
        const auto* installedCode=GlassInstallMsi::IsProductInstalled(job.code)?job.code:
            job.legacy && GlassInstallMsi::IsProductInstalled(job.legacy)?job.legacy:job.code;
        const auto reference=CachedMsiPath(installedCode);
        std::wstring contextDetail;
        if(!reference.empty() && InstalledBaselineMatches(reference,installedCode)) {
            const auto context=GlassInstallMsi::CheckProductContexts(installedCode,contextDetail);
            if(context==GlassInstallMsi::ProductPathCheck::Safe)
                job.rep->integrityKnown=CheckProductFiles(reference,installedCode,signerSha1,*job.rep,job.product==GlassPackageCatalog::Product::OpenGlass,cancel);
            else GlassInstallLog::LineFormat(L"Installed MSI inspection: product=%s stage=ProductContext status=%u detail=%s",
                installedCode,static_cast<unsigned>(context),contextDetail.c_str());
        }
        if(cancel.load())return report;
        if(!job.rep->integrityKnown)AddReason(*job.rep,Reason::InspectionUnavailable);
    }
    if(cancel.load())return report;
    if(report.og.installed&&rootsOk&&!roots.openGlass.empty())
        report.og.installedPayloadVersion=PayloadFileVersion(roots.openGlass+L"\\OpenGlass.dll");
    // The application FileVersion is a display fact, not MSI version authority.
    if(rootsOk) {
        ReadSettingsPayloadVersion(report.settings64,roots.x64);
        ReadSettingsPayloadVersion(report.settings32,roots.x86);
    }
    // Retired MSI/receipt facts must not masquerade as official OG presence.
    report.openGlassRetiredMsi=report.og.installed;
    report.openGlassRetiredReceipt=rootsOk&&!roots.openGlass.empty()&&GlassOpenGlassFiles::HasReceipt(roots.openGlass);
    GlassInstallLog::LineFormat(L"OpenGlass retired facts: MSI=%d receipt=%d",
        report.openGlassRetiredMsi?1:0,report.openGlassRetiredReceipt?1:0);
    report.og=ProductReport{};
    // Official Inno registration is independent of bundled Glass roots. Read
    // only: do not adopt its service/tasks into managed lifecycle ownership.
    std::wstring officialOpenGlassRoot;
    if(in.os64) {
        GlassOpenGlassInstall::Record official;std::wstring inventoryError;
        if(GlassOpenGlassInstall::Query(official,inventoryError)&&official.installed) {
            officialOpenGlassRoot=official.directory;
            report.og.installed=true;report.og.residual=false;report.og.residualSafe=false;
            report.og.installedVersion.clear();report.og.installedPackageVersion.clear();
            report.og.installedPayloadVersion=PayloadFileVersion(official.directory+L"\\OpenGlass.dll");
            const auto dll=official.directory+L"\\OpenGlass.dll";
            const auto attrs=GetFileAttributesW(dll.c_str());
            report.openGlassResourcesPrerequisite=attrs!=INVALID_FILE_ATTRIBUTES &&
                !(attrs&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT)) &&
                GlassInstallUtil::IsSafeInstallPath(dll);
            report.og.integrityKnown=false; // Registration/FileVersion is not a payload hash check.
            report.og.damaged=!report.openGlassResourcesPrerequisite||report.og.installedPayloadVersion.empty();report.og.reasons.clear();
            if(report.og.damaged)AddReason(report.og,Reason::FileMissing);
        }else if(!inventoryError.empty()) {
            report.og.installed=true;report.og.integrityKnown=false;report.og.damaged=true;
            report.og.residual=false;report.og.residualSafe=false;
            AddReason(report.og,Reason::InspectionUnavailable);
            GlassInstallLog::LineFormat(L"Official OpenGlass inventory: %s",inventoryError.c_str());
        }
    }
    // Package releases may update installer plumbing without changing OpenGlass.
    // Keep MSI version authority for acquisition/execution, not the product badge.
    report.og.updateAvailable=report.og.installed&&report.og.sourceVerified&&GlassOpenGlassRelease::PayloadUpdateAvailable(
        report.og.installedPayloadVersion,report.og.targetPayloadVersion);
    if(in.inspectSources&&!cancel.load()) {
        std::string text,version;std::wstring error;
        if(GlassReleaseClient::Get(L"https://api.github.com/repos/ALTaleX531/OpenGlass/releases/latest",INVALID_HANDLE_VALUE,&text,1024*1024,cancel,error)&&
           GlassOpenGlassRelease::Parse(text,version)) {
            report.og.remotePayloadVersion=GlassReleaseClient::Wide(version);
            // One metadata snapshot for inspection and subsequent Next; this
            // caches no payload and never turns metadata into install authority.
            {std::lock_guard<std::mutex> lock(GlassSetupSourceLayout::openGlassCatalogMutex);
             GlassSetupSourceLayout::openGlassCatalogText=text;}
            GlassInstallLog::LineFormat(L"OpenGlass upstream release: %s; local DLL: %s",report.og.remotePayloadVersion.c_str(),report.og.installedPayloadVersion.c_str());
        }else {
            if(cancel.load())return report;
            report.openGlassDiscoveryError=error;
            if(GlassOpenGlassPackage::DescribeLocal(report.og.targetPayloadVersion,report.og.selectedPackagePath)) {
                report.og.sourceVerified=true;report.og.attachedPayloadVersion=report.og.targetPayloadVersion;
            }
            GlassInstallLog::LineFormat(L"OpenGlass upstream release unavailable: %s",error.c_str());}
    }
    report.settings=report.settings64.installed?report.settings64:report.settings32;
    report.settings.damaged=report.settings64.damaged||report.settings32.damaged;
    report.settings.updateAvailable=report.settings64.updateAvailable||report.settings32.updateAvailable;

    if (in.cancelled && in.cancelled->load(std::memory_order_acquire))
        return report;
    // Параметры реестра установки: корень каждого продукта должен разрешаться.
    const auto rootInvalid = [](const std::wstring& root) noexcept {
        if (root.empty())
            return true;
        const DWORD attrs = GetFileAttributesW(root.c_str());
        return attrs == INVALID_FILE_ATTRIBUTES || (attrs & FILE_ATTRIBUTE_DIRECTORY) == 0;
    };
    if (report.x64.installed && (!rootsOk || rootInvalid(roots.x64)))
        AddReason(report.x64, Reason::RegistryInvalid);
    if (report.x86.installed && (!rootsOk || rootInvalid(roots.x86)))
        AddReason(report.x86, Reason::RegistryInvalid);
    if (report.settings.installed && (!rootsOk || rootInvalid(in.os64 ? roots.x64 : roots.x86)))
        AddReason(report.settings, Reason::RegistryInvalid);
    if (glassRepackedSut && (!rootsOk || rootInvalid(in.os64 ? roots.x64 : roots.x86)))
        AddReason(report.secureUxTheme, Reason::RegistryInvalid);
    if (report.og.installed && (officialOpenGlassRoot.empty()?
        (!rootsOk || rootInvalid(roots.openGlass)):rootInvalid(officialOpenGlassRoot)))
        AddReason(report.og, Reason::RegistryInvalid);

    // Служба/задачи автозапуска.
    if (report.x64.installed &&
        !GlassShared::GlassPlatformTask::GlassAutorunTaskExists(GlassShared::GlassPlatformTask::PlatformArch::X64))
        AddReason(report.x64, Reason::AutostartMissing);
    if (report.x86.installed &&
        !GlassShared::GlassPlatformTask::GlassAutorunTaskExists(GlassShared::GlassPlatformTask::PlatformArch::X86))
        AddReason(report.x86, Reason::AutostartMissing);
    // Upstream owns service/task policy. Their absence or pending deletion
    // does not invalidate the registered DLL payload.

    // Известные параметры реестра платформы (GlassPlatform и DWM-значения OpenGlass):
    // некорректные значения — признак повреждения; чинит удаление при установке.
    const auto sanity = Shared::RegistrySanity::Validate(false);
    if (sanity.glassIssues)
    {
        AddReason(report.settings, Reason::RegistryInvalid);
        report.settings.registryValueNames = sanity.glassValueNames;
        for(auto* settings:{&report.settings64,&report.settings32})if(settings->installed) {
            AddReason(*settings,Reason::RegistryInvalid);
            settings->registryValueNames=sanity.glassValueNames;
        }
    }
    if (sanity.openGlassIssues && report.og.installed)
    {
        AddReason(report.og, Reason::RegistryInvalid);
        report.og.registryValueNames = sanity.openGlassValueNames;
    }

    if(in.inspectSources&&!cancel.load()) {
        std::wstring sutDiagnostic;
        GlassSecureUxPackage::Describe(cancel,report.secureUxOffer,sutDiagnostic);
        report.secureUxDiscoveryError=sutDiagnostic;
        if(!sutDiagnostic.empty())GlassInstallLog::LineFormat(L"SecureUxTheme offer discovery: %s",sutDiagnostic.c_str());
    }
    report.ran = true;
    return report;
}

} // namespace GlassProductInspect
