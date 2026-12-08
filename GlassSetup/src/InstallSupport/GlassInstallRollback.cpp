#include "GlassInstallRollback.h"
#include "GlassInstallMsi.h"
#include "GlassInstallUtil.h"
#include "GlassInstallLog.h"
#include <GlassPlatformTask.h>
#include <GlassShellMenuConstants.h>
#include <msi.h>
#include <shlwapi.h>
#include <cstdint>
#include <vector>

namespace {

bool IsNestedSubPath(const std::wstring& parent, const std::wstring& child) noexcept {
    const std::wstring p = GlassInstallUtil::TrimTrailingSlashes(parent);
    const std::wstring c = GlassInstallUtil::TrimTrailingSlashes(child);
    if (p.empty() || c.empty() || c.size() <= p.size())
        return false;
    if (_wcsnicmp(p.c_str(), c.c_str(), p.size()) != 0)
        return false;
    return c[p.size()] == L'\\' || c[p.size()] == L'/';
}

bool SamePathInsensitive(const std::wstring& a, const std::wstring& b) noexcept {
    const std::wstring na = GlassInstallUtil::TrimTrailingSlashes(a);
    const std::wstring nb = GlassInstallUtil::TrimTrailingSlashes(b);
    return !na.empty() && _wcsicmp(na.c_str(), nb.c_str()) == 0;
}

DWORD CALLBACK CopyProgress(LARGE_INTEGER, LARGE_INTEGER, LARGE_INTEGER, LARGE_INTEGER,
    DWORD, DWORD, HANDLE, HANDLE, LPVOID context) {
    const auto* cancelled=static_cast<const std::atomic_bool*>(context);
    return cancelled && cancelled->load(std::memory_order_acquire) ? PROGRESS_CANCEL : PROGRESS_CONTINUE;
}

bool CopyFileLogged(const std::wstring& from, const std::wstring& to, unsigned& copyError,
    const std::atomic_bool* cancelled) noexcept {
    if (cancelled && cancelled->load(std::memory_order_acquire)) { copyError=ERROR_CANCELLED; return false; }
    const DWORD destination=GetFileAttributesW(to.c_str());
    if (destination==INVALID_FILE_ATTRIBUTES) {
        const DWORD error=GetLastError();
        if (error!=ERROR_FILE_NOT_FOUND && error!=ERROR_PATH_NOT_FOUND) { copyError=error?error:ERROR_GEN_FAILURE;return false; }
    } else if (destination & FILE_ATTRIBUTE_REPARSE_POINT) {
        copyError=ERROR_NOT_SUPPORTED;
        GlassInstallLog::LineFormat(L"Copy refused destination reparse point: %s",to.c_str());
        return false;
    }
    if (!GlassInstallUtil::IsSafeInstallPath(from) || !GlassInstallUtil::IsSafeInstallPath(to)) {
        copyError=ERROR_NOT_SUPPORTED;
        GlassInstallLog::LineFormat(L"Copy refused unsafe ancestor: %s -> %s",from.c_str(),to.c_str());
        return false;
    }
    if (CopyFileExW(from.c_str(), to.c_str(), CopyProgress, const_cast<std::atomic_bool*>(cancelled), nullptr, 0)) return true;
    const DWORD err = GetLastError();
    if (err == ERROR_DISK_FULL || copyError == 0) copyError = err;
    GlassInstallLog::LineFormat(L"CopyFile failed %s -> %s (%lu)", from.c_str(), to.c_str(), err);
    return false;
}

bool CopyTree(
    const std::wstring& from,
    const std::wstring& to,
    const std::wstring& skipSubdir,
    uint64_t& copiedBytes,
    uint64_t totalBytes,
    const GlassInstallRollback::CopyProgressFn& onProgress,
    unsigned& copyError,
    const std::atomic_bool* cancelled = nullptr) noexcept {
    if (cancelled && cancelled->load(std::memory_order_acquire)) { copyError=ERROR_CANCELLED; return false; }
    if (from.empty() || copyError == ERROR_DISK_FULL || copyError == ERROR_CANCELLED) return copyError == 0;
    const DWORD attr = GetFileAttributesW(from.c_str());
    if (attr == INVALID_FILE_ATTRIBUTES) {
        copyError=GetLastError();
        if (!copyError) copyError=ERROR_GEN_FAILURE;
        GlassInstallLog::LineFormat(L"Snapshot source unavailable: %s (%lu)",from.c_str(),copyError);
        return false;
    }
    if (attr & FILE_ATTRIBUTE_REPARSE_POINT) { copyError=ERROR_NOT_SUPPORTED; return false; }
    if ((attr & FILE_ATTRIBUTE_DIRECTORY) == 0)
        return CopyFileLogged(from, to, copyError, cancelled);
    if (!GlassInstallUtil::IsSafeInstallPath(from) || !GlassInstallUtil::IsSafeInstallPath(to)) {
        copyError=ERROR_NOT_SUPPORTED;
        GlassInstallLog::LineFormat(L"Copy refused unsafe directory ancestor: %s -> %s",from.c_str(),to.c_str());
        return false;
    }

    if (!CreateDirectoryW(to.c_str(), nullptr)) {
        const DWORD err = GetLastError();
        if (err != ERROR_ALREADY_EXISTS) {
            if (err == ERROR_DISK_FULL || copyError == 0) copyError = err;
            GlassInstallLog::LineFormat(L"CreateDirectory failed %s (%lu)", to.c_str(), err);
            return false;
        }
    }
    const DWORD destination=GetFileAttributesW(to.c_str());
    if (destination==INVALID_FILE_ATTRIBUTES || !(destination & FILE_ATTRIBUTE_DIRECTORY) ||
        (destination & FILE_ATTRIBUTE_REPARSE_POINT)) {
        copyError=ERROR_NOT_SUPPORTED;
        GlassInstallLog::LineFormat(L"Copy refused unsafe destination directory: %s",to.c_str());
        return false;
    }

    std::wstring prefix = from;
    if (prefix.back() != L'\\') prefix += L'\\';
    WIN32_FIND_DATAW fd{};
    const HANDLE find = FindFirstFileW((prefix + L'*').c_str(), &fd);
    if (find == INVALID_HANDLE_VALUE) {
        const DWORD error=GetLastError();
        if (error==ERROR_FILE_NOT_FOUND) return true; // Empty directory.
        copyError=error?error:ERROR_GEN_FAILURE;
        GlassInstallLog::LineFormat(L"Snapshot enumeration failed: %s (%lu)",from.c_str(),copyError);
        return false;
    }
    bool ok = true;
    do {
        if (fd.cFileName[0] == L'.' && (!fd.cFileName[1] || (fd.cFileName[1] == L'.' && !fd.cFileName[2])))
            continue;
        const std::wstring src = prefix + fd.cFileName;
        if (!skipSubdir.empty() && SamePathInsensitive(src, skipSubdir))
            continue;
        std::wstring dst = to;
        if (dst.empty() || dst.back() != L'\\') dst += L'\\';
        dst += fd.cFileName;
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) {
            copyError=ERROR_NOT_SUPPORTED;
            GlassInstallLog::LineFormat(L"Snapshot refused reparse point: %s",src.c_str());
            ok=false; break;
        }
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            if (!CopyTree(src, dst, skipSubdir, copiedBytes, totalBytes, onProgress, copyError, cancelled)) ok = false;
        } else if (!CopyFileLogged(src, dst, copyError, cancelled)) {
            ok = false;
        } else {
            copiedBytes += (static_cast<uint64_t>(fd.nFileSizeHigh) << 32) | fd.nFileSizeLow;
            if (onProgress && totalBytes > 0) {
                const int units = static_cast<int>((copiedBytes * 10000) / totalBytes);
                onProgress(units > 10000 ? 10000 : units);
            }
        }
        if (cancelled && cancelled->load(std::memory_order_acquire)) {
            copyError=ERROR_CANCELLED;
            ok=false;
            break;
        }
        if (copyError != 0) break;
    } while (FindNextFileW(find, &fd));
    if (ok && copyError==0) {
        const DWORD error=GetLastError();
        if (error!=ERROR_NO_MORE_FILES) {
            copyError=error?error:ERROR_GEN_FAILURE;
            GlassInstallLog::LineFormat(L"Snapshot enumeration interrupted: %s (%lu)",from.c_str(),copyError);
            ok=false;
        }
    }
    FindClose(find);
    return ok;
}

uint64_t DirBytes(const std::wstring& root, const std::wstring& skipSubdir = {},
    const std::atomic_bool* cancelled = nullptr) noexcept {
    if (cancelled && cancelled->load(std::memory_order_acquire)) return 0;
    uint64_t total = 0;
    if (root.empty()) return 0;
    std::wstring pattern = root;
    if (pattern.back() != L'\\') pattern += L'\\';
    pattern += L'*';
    WIN32_FIND_DATAW fd{};
    const HANDLE find = FindFirstFileW(pattern.c_str(), &fd);
    if (find == INVALID_HANDLE_VALUE) return 0;
    do {
        if (cancelled && cancelled->load(std::memory_order_acquire)) break;
        if (fd.cFileName[0] == L'.' && (!fd.cFileName[1] || (fd.cFileName[1] == L'.' && !fd.cFileName[2])))
            continue;
        const std::wstring child = GlassInstallUtil::TrimTrailingSlashes(root) + L"\\" + fd.cFileName;
        if (!skipSubdir.empty() && SamePathInsensitive(child, skipSubdir))
            continue;
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) continue;
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)
            total += DirBytes(child, skipSubdir, cancelled);
        else
            total += (static_cast<uint64_t>(fd.nFileSizeHigh) << 32) | fd.nFileSizeLow;
    } while (FindNextFileW(find, &fd));
    FindClose(find);
    return total;
}

void DeleteDirectoryRecursive(const std::wstring& root) noexcept {
    if (root.empty()) return;
    const DWORD attr = GetFileAttributesW(root.c_str());
    if (attr == INVALID_FILE_ATTRIBUTES) return;
    if ((attr & FILE_ATTRIBUTE_DIRECTORY) == 0) {
        SetFileAttributesW(root.c_str(), FILE_ATTRIBUTE_NORMAL);
        DeleteFileW(root.c_str());
        return;
    }
    std::wstring prefix = root;
    if (prefix.back() != L'\\') prefix += L'\\';
    WIN32_FIND_DATAW fd{};
    const HANDLE find = FindFirstFileW((prefix + L'*').c_str(), &fd);
    if (find != INVALID_HANDLE_VALUE) {
        do {
            if (fd.cFileName[0] == L'.' && (!fd.cFileName[1] || (fd.cFileName[1] == L'.' && !fd.cFileName[2])))
                continue;
            const std::wstring child = prefix + fd.cFileName;
            if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) && !(fd.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT)) {
                DeleteDirectoryRecursive(child);
            } else if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
                RemoveDirectoryW(child.c_str());
            } else {
                SetFileAttributesW(child.c_str(), FILE_ATTRIBUTE_NORMAL);
                DeleteFileW(child.c_str());
            }
        } while (FindNextFileW(find, &fd));
        FindClose(find);
    }
    SetFileAttributesW(root.c_str(), FILE_ATTRIBUTE_NORMAL);
    RemoveDirectoryW(root.c_str());
}

bool CaptureRegistryValue(GlassInstallRollback::SessionState& state, HKEY hive, REGSAM view,
    const wchar_t* path, const wchar_t* name) noexcept {
    GlassInstallRollback::RegistryValueSnapshot item;
    item.hive=hive; item.view=view; item.key=path; item.name=name;
    HKEY key=nullptr;
    const LSTATUS open=RegOpenKeyExW(hive,path,0,KEY_QUERY_VALUE|view,&key);
    if (open==ERROR_FILE_NOT_FOUND || open==ERROR_PATH_NOT_FOUND) {
        state.registryValues.push_back(std::move(item)); return true;
    }
    if (open!=ERROR_SUCCESS) { state.copyError=open; return false; }
    DWORD size=0;
    LSTATUS status=RegQueryValueExW(key,name,nullptr,&item.type,nullptr,&size);
    if (status==ERROR_SUCCESS) {
        if (size>1024*1024) { RegCloseKey(key); state.copyError=ERROR_MORE_DATA; return false; }
        item.data.resize(size);
        status=RegQueryValueExW(key,name,nullptr,&item.type,item.data.empty()?nullptr:item.data.data(),&size);
        // A concurrently changed value can report a much larger required size.
        if (status==ERROR_SUCCESS) {
            item.data.resize(size);
            item.existed=true;
        }
    }
    RegCloseKey(key);
    if (status!=ERROR_SUCCESS && status!=ERROR_FILE_NOT_FOUND) { state.copyError=status; return false; }
    state.registryValues.push_back(std::move(item)); return true;
}

bool CaptureRegistryValues(GlassInstallRollback::SessionState& state) noexcept {
    state.registryValues.clear();
    const wchar_t* platform=L"Software\\GlassPlatform";
    for(bool x64:{false,true}) {
        if(!(state.productMask & (x64?1u:2u)))continue;
        const REGSAM view=x64?KEY_WOW64_64KEY:KEY_WOW64_32KEY;
        for(const wchar_t* value:{L"InstallPath",x64?L"InstallPathX64":L"InstallPathX86"})
            if(!CaptureRegistryValue(state,HKEY_LOCAL_MACHINE,view,platform,value))return false;
    }
    if(state.productMask & 8u)for (const wchar_t* value:{L"InstallPath",L"OpenGlassInstallPath"}) {
        if (GlassInstallUtil::IsOs64Bit() && !CaptureRegistryValue(state,HKEY_LOCAL_MACHINE,KEY_WOW64_64KEY,L"Software\\StanislavKa\\GlassPlatform",value)) return false;
    }
    // Sparse-shell registration temporarily changes these Explorer block-list values.
    constexpr wchar_t blocked[]=L"Software\\Microsoft\\Windows\\CurrentVersion\\Shell Extensions\\Blocked";
    if(state.productMask & 3u)for (const wchar_t* clsid:{GlassShared::GlassShellMenu::kToggleExplorerClsidBraced,
                               GlassShared::GlassShellMenu::kOpenConfigExplorerClsidBraced})
        if (!CaptureRegistryValue(state,HKEY_CURRENT_USER,0,blocked,clsid)) return false;
    return true;
}

unsigned SnapshotProductMask(const wchar_t* code) noexcept {
    using namespace GlassInstallMsi;
    const struct {const wchar_t* code;unsigned mask;} rows[]={
        {kProductPlatformX64,1},{kLegacyPlatformX64,1},{kProductPlatformX86,2},{kLegacyPlatformX86,2},
        {kProductSymbolsX64,128},{kProductSymbolsX86,256},{kProductOpenGlassResourcesX64,64},{kProductSettingsX64,4},{kProductSettingsX86,32},{kProductOpenGlass,8},{kLegacyOpenGlass,8},
        {kProductSecureUxThemeX64,16},{kProductSecureUxThemeX86,16}};
    for(const auto& row:rows)if(code && _wcsicmp(code,row.code)==0)return row.mask;
    return 0x1FFu; // Generic callers still require the old strict checks.
}

bool VerifyProductRegistrations(GlassInstallRollback::SessionState& state,
    const std::atomic_bool* cancelled) noexcept {
    // MajorUpgrade can remove any related product, not only the codes we
    // explicitly uninstall. Unknown/advertised products are not snapshotted.
    struct Family { const wchar_t* upgrade; const wchar_t* primary; const wchar_t* legacy; };
    const Family families[]={
        {L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5010}",GlassInstallMsi::kProductPlatformX64,GlassInstallMsi::kLegacyPlatformX64},
        {L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5020}",GlassInstallMsi::kProductPlatformX86,GlassInstallMsi::kLegacyPlatformX86},
        {L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5030}",GlassInstallMsi::kProductOpenGlass,GlassInstallMsi::kLegacyOpenGlass},
        {L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5040}",GlassInstallMsi::kProductSettingsX64,nullptr},
        {L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5050}",GlassInstallMsi::kProductSettingsX86,nullptr},
        {L"{A5571574-00E7-43AD-81DF-B65D1AE07699}",GlassInstallMsi::kProductOpenGlassResourcesX64,nullptr},
        {L"{9B25EDB6-09AE-48C1-AB39-ED8EB9CCB0A1}",GlassInstallMsi::kProductSymbolsX64,nullptr},
        {L"{A9267E94-E60C-4537-B658-5A13E37DA8BE}",GlassInstallMsi::kProductSymbolsX86,nullptr},
        {L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5080}",GlassInstallMsi::kProductSecureUxThemeX64,nullptr},
        {L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5090}",GlassInstallMsi::kProductSecureUxThemeX86,nullptr},
    };
    const auto isCancelled=[&]() { return cancelled && cancelled->load(std::memory_order_acquire); };
    const auto refuse=[&](const wchar_t* code,const std::wstring& detail) {
        state.productPathUnverified=true;state.productPathCode=code;state.productPathDetail=detail;
        state.copyError=ERROR_INVALID_DATA;
        GlassInstallLog::LineFormat(L"Snapshot refused MSI registration: %s (%s)",code,detail.c_str());
        return false;
    };
    for (const auto& family:families) {
        if(!(state.productMask & SnapshotProductMask(family.primary)))continue;
        for (const wchar_t* product:{family.primary,family.legacy}) {
            if (!product) continue;
            std::wstring detail;
            const auto checked=GlassInstallMsi::CheckProductContexts(product,detail,cancelled);
            if (checked==GlassInstallMsi::ProductPathCheck::Cancelled) { state.copyError=ERROR_CANCELLED;return false; }
            if (checked!=GlassInstallMsi::ProductPathCheck::Safe) return refuse(product,detail);
        }
        for (DWORD i=0;;++i) {
            if (isCancelled()) { state.copyError=ERROR_CANCELLED;return false; }
            wchar_t product[39]{};
            const UINT rc=MsiEnumRelatedProductsW(family.upgrade,0,i,product);
            if (rc==ERROR_NO_MORE_ITEMS) break;
            if (rc!=ERROR_SUCCESS) return refuse(family.upgrade,L"Could not enumerate related MSI products");
            if ((_wcsicmp(product,family.primary)!=0 &&
                (!family.legacy || _wcsicmp(product,family.legacy)!=0)) ||
                MsiQueryProductStateW(product)!=INSTALLSTATE_DEFAULT)
                return refuse(product,L"Unknown or advertised related MSI product");
        }
    }
    return true;
}

bool TrySnapshotProduct(GlassInstallRollback::SessionState& state,
    const wchar_t* productCode,
    const std::wstring& installDir,
    const std::atomic_bool* cancelled) noexcept {
    if (cancelled && cancelled->load(std::memory_order_acquire)) { state.copyError=ERROR_CANCELLED; return false; }
    if (!productCode || !(state.productMask & SnapshotProductMask(productCode))) return true;
    const INSTALLSTATE st = MsiQueryProductStateW(productCode);
    if (st != INSTALLSTATE_DEFAULT) return true;
    if (installDir.empty()) { state.copyError=ERROR_PATH_NOT_FOUND; return false; }
    GlassInstallRollback::ProductSnapshot snap;
    snap.productCode = productCode;
    snap.installDir = installDir;
    snap.displayVersion = GlassInstallMsi::QueryDisplayVersion(productCode);
    if (!state.workspaceDir.empty()) {
        const std::wstring name = productCode;
        const std::wstring dest = state.workspaceDir + L"\\cached-" + name.substr(1, name.size() > 2 ? name.size() - 2 : name.size()) + L".msi";
        if (GlassInstallMsi::CopyLocalPackage(productCode, dest, cancelled))
            snap.cachedMsiPath = dest;
    }
    if (snap.cachedMsiPath.empty()) {
        state.copyError=GetLastError();
        if (!state.copyError) state.copyError=ERROR_FILE_NOT_FOUND;
        GlassInstallLog::LineFormat(L"Snapshot failed: cached MSI unavailable for %s",productCode);
        return false;
    }
    // Uninstalling a previously registered MSI uses its own recorded paths,
    // not the new INSTALLDIR. Never guess that those files were under the resolved
    // destination: verify the registered file components before MSI is touched.
    std::wstring detail;
    const auto checked=GlassInstallMsi::CheckProductFileRoots(productCode,snap.cachedMsiPath,installDir,detail,cancelled);
    if (checked!=GlassInstallMsi::ProductPathCheck::Safe) {
        if (checked==GlassInstallMsi::ProductPathCheck::Cancelled) { state.copyError=ERROR_CANCELLED; return false; }
        state.productPathUnverified=true;
        state.productPathCode=productCode;
        state.productPathDetail=detail;
        state.copyError=ERROR_INVALID_DATA;
        GlassInstallLog::LineFormat(L"Snapshot refused unverified MSI paths: product=%s root=%s detail=%s status=%d",
            productCode,installDir.c_str(),detail.empty()?L"<unknown>":detail.c_str(),static_cast<int>(checked));
        return false;
    }
    state.oldProducts.push_back(std::move(snap));
    state.hadPriorInstall = true;
    return true;
}

} // namespace

namespace GlassInstallRollback {

bool CreateSnapshot(
    SessionState& state,
    const std::wstring& x64Dir,
    const std::wstring& x86Dir,
    const std::wstring& openGlassDir,
    bool includeOpenGlass,
    CopyProgressFn onProgress,
    const std::atomic_bool* cancelled, unsigned productMask) noexcept {
    CleanupSnapshot(state);
    state.productMask=productMask;
    state.oldProducts.clear();
    state.installedThisSession.clear();
    state.modifiedProducts.clear();
    state.hadPriorInstall = false;
    state.x64Dir = x64Dir;
    state.x86Dir = x86Dir;
    state.openGlassDir = openGlassDir;
    state.backupX64.clear();
    state.backupX86.clear();
    state.backupOpenGlass.clear();
    state.resourcesDir.clear();state.backupResources.clear();
    state.backupSymbols64.clear();state.backupSymbols32.clear();
    if((productMask&64u) && !GlassInstallUtil::ResolveOpenGlassResourcesRoot(state.resourcesDir)) {
        state.copyError=GetLastError();return false;
    }
    state.copyError = 0;
    state.productPathUnverified = false;
    state.productPathCode.clear();
    state.productPathDetail.clear();
    const struct {const std::wstring* root;unsigned rows;} roots[]={{&x64Dir,133u},{&x86Dir,290u},{&openGlassDir,8u}};
    for (const auto& entry:roots) {
        const auto* root=entry.root;
        if (!(state.productMask & entry.rows) || root->empty()) continue; // x64/OpenGlass do not exist on 32-bit Windows
        if (cancelled && cancelled->load(std::memory_order_acquire)) { state.copyError=ERROR_CANCELLED;return false; }
        if (!GlassInstallUtil::IsSafeInstallPath(*root)) {
            state.copyError=ERROR_INVALID_DATA;
            state.productPathUnverified=true;
            state.productPathCode=L"<installation directory>";
            state.productPathDetail=*root;
            GlassInstallLog::LineFormat(L"Snapshot refused unsafe target or ancestor: %s",root->c_str());
            return false;
        }
    }
    if (!VerifyProductRegistrations(state,cancelled)) return false;
    if (!CaptureRegistryValues(state)) return false;

    if (!GlassInstallUtil::CreateSecureTempDirectory(L"GlassRollback",state.workspaceDir)) {
        state.copyError=GetLastError();
        if (!state.copyError) state.copyError=ERROR_ACCESS_DENIED;
        GlassInstallLog::LineFormat(L"Rollback workspace creation failed (%lu)",state.copyError);
        return false;
    }
    const std::wstring folder=state.workspaceDir;

    if (!TrySnapshotProduct(state, GlassInstallMsi::kProductSymbolsX64, x64Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductSymbolsX86, x86Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductOpenGlassResourcesX64, state.resourcesDir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductSettingsX64, x64Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductSettingsX86, x86Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductSecureUxThemeX64, x64Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductSecureUxThemeX86, x86Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductPlatformX64, x64Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductPlatformX86, x86Dir, cancelled) ||
        !TrySnapshotProduct(state, GlassInstallMsi::kProductOpenGlass, openGlassDir, cancelled) ||
        !TrySnapshotProduct(state, L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5061}", x64Dir, cancelled) ||
        !TrySnapshotProduct(state, L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5062}", x86Dir, cancelled) ||
        !TrySnapshotProduct(state, L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5063}", openGlassDir, cancelled))
        return false;
    if (cancelled && cancelled->load(std::memory_order_acquire)) { state.copyError=ERROR_CANCELLED; return false; }

    const bool skipNestedOg = IsNestedSubPath(x64Dir, openGlassDir);
    const std::wstring skipInX64 = skipNestedOg ? openGlassDir : std::wstring{};
    // The OpenGlass subdirectory can contain user data even when no MSI is
    // registered. Access errors are not evidence that it is absent.
    bool ogDirectoryExists = false;
    if ((state.productMask&8u) && !openGlassDir.empty()) {
        const DWORD attributes = GetFileAttributesW(openGlassDir.c_str());
        if (attributes != INVALID_FILE_ATTRIBUTES) ogDirectoryExists = true;
        else {
            const DWORD error = GetLastError();
            if (error != ERROR_FILE_NOT_FOUND && error != ERROR_PATH_NOT_FOUND) {
                state.copyError = error ? error : ERROR_GEN_FAILURE;
                GlassInstallLog::LineFormat(L"Snapshot OpenGlass path unavailable: %s (%lu)",openGlassDir.c_str(),state.copyError);
                return false;
            }
        }
    }
    const bool backupOg = (state.productMask&8u) && (includeOpenGlass || ogDirectoryExists);

    const auto source64=(state.productMask&1u)?x64Dir:(state.productMask&4u)?x64Dir+L"\\GlassSettings":std::wstring{};
    const auto source32=(state.productMask&2u)?x86Dir:(state.productMask&32u)?x86Dir+L"\\GlassSettings":std::wstring{};
    uint64_t total = DirBytes(source64, skipInX64, cancelled) + DirBytes(source32, {}, cancelled)
        + (backupOg ? DirBytes(openGlassDir, {}, cancelled) : 0)
        + DirBytes(state.resourcesDir, {}, cancelled);
    if (cancelled && cancelled->load(std::memory_order_acquire)) { state.copyError=ERROR_CANCELLED; return false; }
    uint64_t copied = 0;
    bool copiedOk = true;
    const auto bump = [&](const std::wstring& src, const std::wstring& sub, const std::wstring& skipSub, std::wstring& outBackup) {
        if (!copiedOk || src.empty()) return;
        const DWORD attr = GetFileAttributesW(src.c_str());
        if (attr == INVALID_FILE_ATTRIBUTES) {
            const DWORD error=GetLastError();
            if (error!=ERROR_FILE_NOT_FOUND && error!=ERROR_PATH_NOT_FOUND) {
                state.copyError=error?error:ERROR_GEN_FAILURE;
                GlassInstallLog::LineFormat(L"Snapshot path unavailable: %s (%lu)",src.c_str(),state.copyError);
                copiedOk=false;
            }
            return;
        }
        wchar_t dest[MAX_PATH]{};
        if (!PathCombineW(dest, folder.c_str(), sub.c_str())) {
            copiedOk = false;
            return;
        }
        CreateDirectoryW(dest, nullptr);
        outBackup = dest;
        state.hadPriorInstall = true; // Existing files must survive even if MSI registration is broken.
        if (!CopyTree(src, dest, skipSub, copied, total, onProgress, state.copyError, cancelled)) {
            copiedOk = false;
            if (state.copyError==ERROR_NOT_SUPPORTED) {
                state.productPathUnverified=true;
                state.productPathCode=L"<installation directory>";
                state.productPathDetail=src;
            }
        }
    };
    const auto architectureBackup=[&](bool is64,const std::wstring& source,unsigned platformBit,std::wstring& backup) {
        if(source.empty())return;
        const std::wstring folderName=is64?L"x64":L"x86";
        if(state.productMask&platformBit)bump(source,folderName,is64?skipInX64:std::wstring{},backup);
        else {
            const auto parent=folder+L"\\"+folderName;
            if(!CreateDirectoryW(parent.c_str(),nullptr) && GetLastError()!=ERROR_ALREADY_EXISTS) {
                state.copyError=GetLastError();copiedOk=false;return;
            }
            std::wstring leaf;
            bump(source,folderName+L"\\GlassSettings",{},leaf);
            if(!leaf.empty())backup=parent; // Existing restore paths retain their root/GlassSettings layout.
        }
    };
    architectureBackup(true,source64,1u,state.backupX64);
    architectureBackup(false,source32,2u,state.backupX86);
    if (backupOg)
        bump(openGlassDir, L"OpenGlass", {}, state.backupOpenGlass);
    if(state.productMask&64u)bump(state.resourcesDir,L"OpenGlassResources",{},state.backupResources);

    const auto symbolsBackup=[&](bool is64,unsigned bit,const std::wstring& root,std::wstring& backup) {
        if(!(state.productMask&bit))return true;
        backup=folder+(is64?L"\\symbols64":L"\\symbols32");
        if(!CreateDirectoryW(backup.c_str(),nullptr)&&GetLastError()!=ERROR_ALREADY_EXISTS)return false;
        const auto sub=backup+L"\\GlassShellSparse";
        if(!CreateDirectoryW(sub.c_str(),nullptr)&&GetLastError()!=ERROR_ALREADY_EXISTS)return false;
        for(const auto* name:{L"GlassCompat.pdb",L"GlassCore.pdb",L"WndCompat.pdb",L"ExplorerCompat.pdb",L"TaskbarCompat.pdb",L"UICompat.pdb",L"GlassShellSparse\\GlassShellExt.pdb",L"GlassShellSparse\\GlassShellHost.pdb"}) {
            if(cancelled&&cancelled->load())return false;
            const auto from=root+L"\\"+name,to=backup+L"\\"+name;
            const DWORD attrs=GetFileAttributesW(from.c_str());
            if(attrs==INVALID_FILE_ATTRIBUTES) {
                const auto error=GetLastError();
                if(error==ERROR_FILE_NOT_FOUND||error==ERROR_PATH_NOT_FOUND)continue;
                return false;
            }
            if((attrs&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT))||!GlassInstallUtil::IsSafeInstallPath(from)||!CopyFileW(from.c_str(),to.c_str(),FALSE))return false;
        }
        return true;
    };
    if(!symbolsBackup(true,128u,x64Dir,state.backupSymbols64)||!symbolsBackup(false,256u,x86Dir,state.backupSymbols32)) {
        state.copyError=GetLastError();if(!state.copyError)state.copyError=ERROR_GEN_FAILURE;return false;
    }

    GlassInstallLog::LineFormat(L"Rollback snapshot at %s (hadPrior=%d, bytes=%llu)",
        folder.c_str(), state.hadPriorInstall ? 1 : 0, static_cast<unsigned long long>(total));
    return copiedOk;
}

void NoteModified(SessionState& state, const wchar_t* productCode) noexcept {
    if (!productCode || !productCode[0]) return;
    for (const auto& code:state.modifiedProducts)
        if (_wcsicmp(code.c_str(),productCode)==0) return;
    state.modifiedProducts.emplace_back(productCode);
}

void NoteInstalled(SessionState& state, const wchar_t* productCode) noexcept {
    if (!productCode || !productCode[0]) return;
    for (const auto& code : state.installedThisSession) {
        if (_wcsicmp(code.c_str(), productCode) == 0) return;
    }
    state.installedThisSession.push_back(productCode);
}

bool UninstallSessionProductSafely(SessionState& state,const wchar_t* productCode) noexcept {
    if (!productCode || !*productCode) return false;
    std::wstring detail;
    if (GlassInstallMsi::CheckProductContexts(productCode,detail)!=GlassInstallMsi::ProductPathCheck::Safe) {
        GlassInstallLog::LineFormat(L"Rollback refused ambiguous product %s: %s",productCode,detail.c_str());return false;
    }
    if (!GlassInstallMsi::IsProductInstalled(productCode)) return true;
    const std::wstring* root=nullptr;
    if (_wcsicmp(productCode,GlassInstallMsi::kProductSymbolsX64)==0 ||
        _wcsicmp(productCode,GlassInstallMsi::kProductPlatformX64)==0 ||
        _wcsicmp(productCode,GlassInstallMsi::kProductSettingsX64)==0 ||
        _wcsicmp(productCode,GlassInstallMsi::kProductSecureUxThemeX64)==0) root=&state.x64Dir;
    else if (_wcsicmp(productCode,GlassInstallMsi::kProductSymbolsX86)==0 ||
             _wcsicmp(productCode,GlassInstallMsi::kProductPlatformX86)==0 ||
             _wcsicmp(productCode,GlassInstallMsi::kProductSettingsX86)==0 ||
             _wcsicmp(productCode,GlassInstallMsi::kProductSecureUxThemeX86)==0) root=&state.x86Dir;
    else if (_wcsicmp(productCode,GlassInstallMsi::kProductOpenGlass)==0) root=&state.openGlassDir;
    if (_wcsicmp(productCode,GlassInstallMsi::kProductOpenGlassResourcesX64)==0)root=&state.resourcesDir;
    if (!root || root->empty() || state.workspaceDir.empty()) return false;
    const std::wstring cached=state.workspaceDir+L"\\rollback-check-"+productCode+L".msi";
    if (!GlassInstallMsi::CopyLocalPackage(productCode,cached)) return false;
    const auto result=GlassInstallMsi::CheckProductFileRoots(productCode,cached,*root,detail);
    DeleteFileW(cached.c_str());
    if (result!=GlassInstallMsi::ProductPathCheck::Safe) {
        GlassInstallLog::LineFormat(L"Rollback refused MSI paths for %s: %s",productCode,detail.c_str());return false;
    }
    return GlassInstallMsi::UninstallProduct(productCode);
}

bool ExecuteRollback(SessionState& state, CopyProgressFn onProgress, RestoreScope scope) noexcept {
    if(scope==RestoreScope::AllProducts && state.restoreOpenGlassFiles && !state.restoreOpenGlassFiles()) {
        state.copyError=ERROR_INVALID_DATA;return false;
    }
    bool uninstallOk=true;
    for (auto it = state.installedThisSession.rbegin(); it != state.installedThisSession.rend(); ++it) {
        if (!UninstallSessionProductSafely(state,it->c_str())) { uninstallOk=false;break; }
    }
    if (!uninstallOk) {
        state.copyError=ERROR_INVALID_DATA;
        GlassInstallLog::Line(L"Rollback stopped: a current MSI could not be safely removed; backup retained");
        return false;
    }

    if (!state.hadPriorInstall
        && state.backupX64.empty() && state.backupX86.empty() && state.backupOpenGlass.empty() && state.backupResources.empty() && state.backupSymbols64.empty() && state.backupSymbols32.empty()) {
        if (onProgress) onProgress(10000);
        return uninstallOk;
    }

    // Restoring an MSI can itself trigger MajorUpgrade. Refuse newly appeared
    // or relocated products instead of letting that operation remove them.
    if (!VerifyProductRegistrations(state,nullptr)) return false;
    const wchar_t* known[]={GlassInstallMsi::kProductSymbolsX64,GlassInstallMsi::kProductSymbolsX86,GlassInstallMsi::kProductOpenGlassResourcesX64,GlassInstallMsi::kProductPlatformX64,GlassInstallMsi::kProductPlatformX86,
        GlassInstallMsi::kProductSettingsX64,GlassInstallMsi::kProductSettingsX86,
        GlassInstallMsi::kProductSecureUxThemeX64,GlassInstallMsi::kProductSecureUxThemeX86,
        GlassInstallMsi::kProductOpenGlass,GlassInstallMsi::kLegacyPlatformX64,
        GlassInstallMsi::kLegacyPlatformX86,GlassInstallMsi::kLegacyOpenGlass};
    for (const auto* product:known) {
        if (!(state.productMask & SnapshotProductMask(product))) continue;
        if (!GlassInstallMsi::IsProductInstalled(product)) continue;
        const ProductSnapshot* snapshot=nullptr;
        for (const auto& item:state.oldProducts)
            if (_wcsicmp(item.productCode.c_str(),product)==0) { snapshot=&item;break; }
        std::wstring detail;
        bool verified=false;
        if (snapshot && !state.workspaceDir.empty()) {
            const std::wstring current=state.workspaceDir+L"\\rollback-prior-"+product+L".msi";
            if (GlassInstallMsi::CopyLocalPackage(product,current))
                verified=GlassInstallMsi::CheckProductFileRoots(product,current,snapshot->installDir,detail)
                    ==GlassInstallMsi::ProductPathCheck::Safe;
            else detail=L"Current cached MSI is unavailable";
            DeleteFileW(current.c_str());
        }
        if (!verified) {
            state.copyError=ERROR_INVALID_DATA;
            GlassInstallLog::LineFormat(L"Rollback refused changed pre-existing MSI %s: %s",product,detail.c_str());
            return false;
        }
    }

    uint64_t copied = 0;
    bool ok = uninstallOk;
    unsigned copyError = 0;
    if (scope != RestoreScope::AllProducts) {
        // Cancellation during the module-monitor pages occurs before any
        // platform MSI is touched. Those old DLLs can still be loaded by
        // Explorer: do not overwrite the entire platform snapshot. Restore
        // only the Settings directory affected by the early MSI. The chosen
        // architecture is captured before any changes; do not re-detect it
        // during rollback, where a query error could select the wrong folder.
        for(bool is64:{true,false}) {
        if(scope!=RestoreScope::SettingsBoth && is64!=(scope==RestoreScope::SettingsX64))continue;
        const std::wstring& backup = is64 ? state.backupX64 : state.backupX86;
        const std::wstring& target = is64 ? state.x64Dir : state.x86Dir;
        if (!backup.empty() && !target.empty()) {
            const std::wstring from = GlassInstallUtil::TrimTrailingSlashes(backup) + L"\\GlassSettings";
            const std::wstring to = GlassInstallUtil::TrimTrailingSlashes(target) + L"\\GlassSettings";
            const DWORD attr = GetFileAttributesW(from.c_str());
            if (attr == INVALID_FILE_ATTRIBUTES) {
                const DWORD err = GetLastError();
                if (err != ERROR_FILE_NOT_FOUND && err != ERROR_PATH_NOT_FOUND) {
                    copyError = err ? err : ERROR_GEN_FAILURE;
                    ok = false;
                }
            } else if ((attr & FILE_ATTRIBUTE_DIRECTORY) == 0 || (attr & FILE_ATTRIBUTE_REPARSE_POINT)) {
                copyError = ERROR_NOT_SUPPORTED;
                ok = false;
            } else {
                uint64_t total = DirBytes(from);
                if (!total) total = 1;
                if (!CopyTree(from, to, {}, copied, total, onProgress, copyError)) ok = false;
            }
        }
        }
    } else {
        uint64_t total = DirBytes(state.backupX64) + DirBytes(state.backupX86) + DirBytes(state.backupOpenGlass) + DirBytes(state.backupResources);
        if (total == 0) total = 1;
        if (!state.backupX64.empty() && !state.x64Dir.empty()) {
            if (!CopyTree(state.backupX64, state.x64Dir, {}, copied, total, onProgress, copyError)) ok = false;
        }
        if (ok && !state.backupX86.empty() && !state.x86Dir.empty()) {
            if (!CopyTree(state.backupX86, state.x86Dir, {}, copied, total, onProgress, copyError)) ok = false;
        }
        if(ok && !state.backupResources.empty() && !state.resourcesDir.empty()) {
            if(!CopyTree(state.backupResources,state.resourcesDir,{},copied,total,onProgress,copyError))ok=false;
        }
        if(ok&&!state.backupSymbols64.empty()) {
            if(!CopyTree(state.backupSymbols64,state.x64Dir,{},copied,total,onProgress,copyError))ok=false;
        }
        if(ok&&!state.backupSymbols32.empty()) {
            if(!CopyTree(state.backupSymbols32,state.x86Dir,{},copied,total,onProgress,copyError))ok=false;
        }
        // File-managed OpenGlass was restored by its checked journal above.
        // Do not overwrite it (or unrelated user files) a second time from a
        // whole-directory snapshot after the postimage safety check.
        if (ok && !state.restoreOpenGlassFiles && !state.backupOpenGlass.empty() && !state.openGlassDir.empty()) {
            if (!CopyTree(state.backupOpenGlass, state.openGlassDir, {}, copied, total, onProgress, copyError)) ok = false;
        }
    }
    if (!ok) {
        state.copyError=copyError ? copyError : ERROR_GEN_FAILURE;
        GlassInstallLog::Line(L"Rollback stopped after an unsafe or incomplete file restore; backup retained");
        return false;
    }

    // Восстановить продуктовый реестр MSI в порядке: платформы -> настройки -> OpenGlass.
    auto restoreOne = [&](const ProductSnapshot& snap) {
        if (!ok) return;
        bool modified=false;
        for (const auto& code:state.modifiedProducts)
            if (_wcsicmp(code.c_str(),snap.productCode.c_str())==0) { modified=true; break; }
        if (!modified) return;
        if (GlassInstallMsi::IsProductInstalled(snap.productCode.c_str()) &&
            !snap.displayVersion.empty() && GlassInstallMsi::QueryDisplayVersion(snap.productCode.c_str())==snap.displayVersion)
            return;
        if (snap.cachedMsiPath.empty() || snap.installDir.empty() ||
            !GlassInstallUtil::IsSafeInstallPath(snap.installDir) ||
            !VerifyProductRegistrations(state,nullptr)) { ok=false; return; }
        const std::wstring patched=state.workspaceDir+L"\\restore-"+snap.productCode+L".msi";
        if (!GlassInstallMsi::PrepareRestoreMsiCopy(snap.cachedMsiPath, patched)) {
            ok = false;
            return;
        }
        const std::wstring props = GlassInstallMsi::BuildInstallPropertyString(snap.installDir, true);
        const UINT code = GlassInstallMsi::InstallProduct(patched, props, nullptr);
        DeleteFileW(patched.c_str());
        if (!GlassInstallMsi::MsiSuccess(code)) {
            GlassInstallLog::LineFormat(L"Rollback reinstall failed %s exit %u", snap.productCode.c_str(), code);
            ok = false;
            return;
        }
        GlassInstallMsi::PatchArpUninstallString(snap.productCode, snap.installDir);
        const std::wstring now = GlassInstallMsi::QueryDisplayVersion(snap.productCode.c_str());
        if (!snap.displayVersion.empty() && _wcsicmp(now.c_str(), snap.displayVersion.c_str()) != 0)
            GlassInstallLog::Line(L"Rollback: DisplayVersion mismatch after restore");
    };

    const wchar_t* order[] = {
        GlassInstallMsi::kProductPlatformX64,
        GlassInstallMsi::kProductPlatformX86,
        GlassInstallMsi::kProductSettingsX64,
        GlassInstallMsi::kProductSettingsX86,
        GlassInstallMsi::kProductSecureUxThemeX64,
        GlassInstallMsi::kProductSecureUxThemeX86,
        GlassInstallMsi::kProductOpenGlass,
        GlassInstallMsi::kProductOpenGlassResourcesX64,
        GlassInstallMsi::kProductSymbolsX64,GlassInstallMsi::kProductSymbolsX86,
        L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5061}",
        L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5062}",
        L"{B5E8F3A1-4C2D-4E5F-9A0B-1C2D3E4F5063}",
    };
    for (const wchar_t* wanted : order) {
        for (const auto& snap : state.oldProducts) {
            if (_wcsicmp(snap.productCode.c_str(), wanted) == 0)
                restoreOne(snap);
        }
    }
    if (ok && !RestoreRegistryValues(state)) ok=false;
    if (ok && onProgress) onProgress(10000);
    return ok;
}

bool PreservePlatformUserPath(const SessionState& state, bool x64) noexcept {
    const wchar_t* name=x64?L"InstallPathX64":L"InstallPathX86";
    for (const auto& item:state.registryValues) {
        if (item.hive!=HKEY_LOCAL_MACHINE || item.view!=(x64?KEY_WOW64_64KEY:KEY_WOW64_32KEY) ||
            _wcsicmp(item.key.c_str(),L"Software\\GlassPlatform")!=0 ||
            _wcsicmp(item.name.c_str(),name)!=0) continue;
        if (!item.existed) return true; // MSI may register the new value.
        HKEY key=nullptr;
        LSTATUS status=RegCreateKeyExW(item.hive,item.key.c_str(),0,nullptr,0,
            KEY_SET_VALUE|item.view,nullptr,&key,nullptr);
        if (status==ERROR_SUCCESS) {
            status=RegSetValueExW(key,item.name.c_str(),0,item.type,
                item.data.empty()?nullptr:item.data.data(),static_cast<DWORD>(item.data.size()));
            RegCloseKey(key);
        }
        if (status!=ERROR_SUCCESS) { SetLastError(status); return false; }
        return true;
    }
    SetLastError(ERROR_INVALID_DATA); // No snapshot means we cannot preserve the value.
    return false;
}

bool RestoreRegistryValues(const SessionState& state) noexcept {
    bool ok=true;
    for (const auto& item:state.registryValues) {
        HKEY key=nullptr;
        if (item.existed) {
            if (RegCreateKeyExW(item.hive,item.key.c_str(),0,nullptr,0,KEY_SET_VALUE|item.view,nullptr,&key,nullptr)!=ERROR_SUCCESS) { ok=false; continue; }
            const LSTATUS result=RegSetValueExW(key,item.name.c_str(),0,item.type,
                item.data.empty()?nullptr:item.data.data(),static_cast<DWORD>(item.data.size()));
            if (result!=ERROR_SUCCESS) ok=false;
            RegCloseKey(key);
        } else {
            const LSTATUS result=RegOpenKeyExW(item.hive,item.key.c_str(),0,KEY_SET_VALUE|item.view,&key);
            if (result==ERROR_SUCCESS) {
                const LSTATUS deleted=RegDeleteValueW(key,item.name.c_str());
                if (deleted!=ERROR_SUCCESS && deleted!=ERROR_FILE_NOT_FOUND) ok=false;
                RegCloseKey(key);
            } else if (result!=ERROR_FILE_NOT_FOUND && result!=ERROR_PATH_NOT_FOUND) ok=false;
        }
    }
    return ok;
}

void CleanupSnapshot(SessionState& state) noexcept {
    if (!state.workspaceDir.empty()) {
        DeleteDirectoryRecursive(state.workspaceDir);
        state.workspaceDir.clear();
    }
    state.backupX64.clear();
    state.backupX86.clear();
    state.backupOpenGlass.clear();
    state.backupResources.clear();
}

} // namespace GlassInstallRollback
