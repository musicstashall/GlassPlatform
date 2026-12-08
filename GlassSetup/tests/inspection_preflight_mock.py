"""Exercise the actual inspector source/integrity loop with fake read-only APIs.
No real network, Windows Installer, signature, file integrity or registry access.
"""
from pathlib import Path
import shutil
import subprocess
import tempfile
root=Path(__file__).resolve().parents[2]
source=(root/'GlassSetup/src/InstallSupport/GlassProductInspect.cpp').read_text(encoding='utf-8')
add_reason=source[source.index('void AddReason('):source.index('[[nodiscard]] std::wstring LongFileName(')]
engine=(root/'GlassSetup/src/InstallEngine.cpp').read_text(encoding='utf-8')
plan=engine[engine.index('bool InstallEngine::BuildExecutionPlan()'):engine.index('bool InstallEngine::PrepareFullRemovalCleanup()')]
apply=plan[plan.index('std::wstring targetCode,targetVersion;'):plan.index('// Represent the vendor row')]
assert apply.index('RecheckSnapshottedProduct(code)') < apply.index('GetFileAttributesW(old.installDir.c_str())') < apply.index('fact.installedBaselineVerified=present')
assert apply.index('if(!baseline)return refuse') < apply.index('fact.installedBaselineVerified=present')
assert 'ERROR_INSTALL_PACKAGE_REJECTED' not in plan and 'stage=EnumerateFileInventory' in source
loop=source[source.index('    std::atomic_bool neverCancel{false};'):source.index('    if(report.og.installed&&rootsOk',source.index('    std::atomic_bool neverCancel{false};'))]
harness=r'''
#include "GlassSetup/src/InstallSupport/GlassPackageRules.h"
#include <atomic>
#include <cassert>
#include <iostream>
#include <set>
#include <string>
#include <vector>
using MSIHANDLE=unsigned;
constexpr unsigned ERROR_SUCCESS=0,MSIDBOPEN_READONLY=0;
int fetches=0,workspaces=0,prepares=0,cleanups=0;
bool baseline=true,context=true;
std::atomic_bool* cancelDuringDescribe=nullptr;
bool rootsOk=true;
struct Roots {std::wstring x64=L"root64",x86=L"root32";} roots;
namespace GlassInstallLog {template<class... T> void LineFormat(const wchar_t*,T...) {}}
void CompareNativeWithOffer(const std::wstring&,const std::wstring&,bool& compared,bool& differs){compared=true;differs=false;}
std::set<std::wstring> installed;
std::vector<std::wstring> checked;
enum class Reason {InspectionUnavailable,FileMissing};
struct ProductReport {bool installed=false,integrityKnown=false,sourceVerified=false,updateAvailable=false,nativeSourceCompared=false,nativeSourceDiffers=false,damaged=false;
 std::wstring attachedPackageVersion,attachedPackagePath,selectedPackagePath,attachedPayloadVersion;std::wstring targetVersion,installedVersion,installedPackageVersion,targetPayloadVersion;std::vector<Reason> reasons;};
struct Report {ProductReport x64,x86,settings64,settings32,og,openGlassResources,symbols64,symbols32;std::wstring catalogError;bool catalogTransport=false;};
struct Inputs {bool inspectSources=true,os64=true;const std::atomic_bool* cancelled=nullptr;};
// ADD_REASON
namespace GlassPackageCatalog {
enum class Product {Platform64,Platform32,Settings64,Settings32,OpenGlass,OpenGlassResources,Symbols64,Symbols32};
struct Catalog {};
const char* kFiles[]={"Glass-x64.msi","Glass-x86.msi","GlassSettings-x64.msi","GlassSettings-x86.msi","OpenGlass-x64.msi"};
}
std::wstring QueryFileVersion(MSIHANDLE,const wchar_t*){return L"1.5.0";}
namespace GlassReleaseClient {enum class Failure : unsigned {None,Transport};}
namespace GlassPackageAcquisition {
bool FetchCatalog(const std::atomic_bool&,GlassPackageCatalog::Catalog&,std::wstring&,GlassReleaseClient::Failure* =nullptr){++fetches;return true;}
bool Describe(GlassPackageCatalog::Product,const GlassPackageCatalog::Catalog&,const std::atomic_bool&,std::wstring& out,bool& local,std::wstring* path,std::wstring* attachedVersion,std::wstring* attachedPath){if(path)*path=L"offer.msi";if(attachedVersion)*attachedVersion=L"2.0.0";if(attachedPath)*attachedPath=L"offer.msi";++prepares;if(cancelDuringDescribe)cancelDuringDescribe->store(true);out=L"2.0.0";local=true;return !cancelDuringDescribe;}
}
namespace GlassInstallMsi {
 constexpr const wchar_t* kProductSymbolsX64=L"symbols64",*kProductSymbolsX86=L"symbols32";

constexpr const wchar_t* kProductPlatformX64=L"p64",*kLegacyPlatformX64=L"old64",*kProductPlatformX86=L"p32",
 *kLegacyPlatformX86=L"old32",*kProductSettingsX64=L"s64",*kProductSettingsX86=L"s32",*kProductOpenGlass=L"og",*kLegacyOpenGlass=L"oldog",*kProductOpenGlassResourcesX64=L"res";
bool IsProductInstalled(const wchar_t* code){return installed.count(code)!=0;}
enum class ProductPathCheck {Safe,Unsafe};
ProductPathCheck CheckProductContexts(const wchar_t*,std::wstring&){return context?ProductPathCheck::Safe:ProductPathCheck::Unsafe;}
}
bool DeleteFileW(const wchar_t*){++cleanups;return true;}
bool RemoveDirectoryW(const wchar_t*){++cleanups;return true;}
unsigned MsiOpenDatabaseW(const wchar_t*,unsigned,MSIHANDLE* out){*out=1;return 0;}
void MsiCloseHandle(MSIHANDLE){}
std::wstring QueryMsiProperty(MSIHANDLE,const wchar_t*){return L"2.0.0";}

std::wstring CachedMsiPath(const wchar_t* code){return installed.count(code)?std::wstring(code)+L".msi":L"";}
bool InstalledBaselineMatches(const std::wstring& path,const wchar_t* code){assert(path==std::wstring(code)+L".msi");return baseline;}
bool CheckProductFiles(const std::wstring& path,const wchar_t* code,const std::wstring&,ProductReport&,bool,const std::atomic_bool& cancel){
 assert(!cancel.load());
 assert(path==std::wstring(code)+L".msi");checked.emplace_back(code);return true;
}
Report Inspect(const Inputs& in,Report& report){const std::wstring signerSha1=L"signer";
 // LOOP
 return report;
}
void Reset(){installed.clear();checked.clear();fetches=workspaces=prepares=cleanups=0;baseline=context=true;}
int main(){
 for(const auto* code:{L"p64",L"old64"}){
  Reset();installed.insert(code);Report r;r.x64.installed=true;Inputs in;in.inspectSources=false;Inspect(in,r);
  assert(r.x64.integrityKnown&&checked==std::vector<std::wstring>{code});
  assert(fetches==0&&workspaces==0&&prepares==0&&cleanups==0);
 }
 for(const auto* code:{L"old32",L"res"}){
  Reset();installed.insert(code);Report r;auto& product=std::wstring(code)==L"old32"?r.x86:r.openGlassResources;
  product.installed=true;Inputs in;in.inspectSources=false;Inspect(in,r);
  assert(product.integrityKnown&&checked==std::vector<std::wstring>{code});
 }
 {Reset();installed={L"p64",L"old64"};Report r;r.x64.installed=true;Inputs in;in.inspectSources=false;Inspect(in,r);
  assert(checked==std::vector<std::wstring>{L"p64"});}
 {Reset();installed={L"s32"};Report r;r.settings32.installed=true;Inputs in;Inspect(in,r);
  assert(fetches==1&&workspaces==0&&prepares==7&&cleanups==0&&r.settings32.integrityKnown&&r.settings32.nativeSourceCompared&&!r.settings32.nativeSourceDiffers);
  assert(r.og.targetPayloadVersion.empty()&&r.og.targetVersion.empty()); // upstream OG is not an MSI source
  assert(r.x64.targetPayloadVersion.empty());}
 for(bool unsafe:{false,true}){
  Reset();installed={L"p64"};baseline=unsafe;context=!unsafe;Report r;r.x64.installed=true;Inputs in;in.inspectSources=false;Inspect(in,r);
   assert(!r.x64.integrityKnown&&!r.x64.damaged&&r.x64.reasons==std::vector<Reason>{Reason::InspectionUnavailable}&&checked.empty());
   AddReason(r.x64,Reason::FileMissing);assert(r.x64.damaged);
  }
  {Reset();Report r;r.x64.installed=true;Inputs in;in.inspectSources=false;Inspect(in,r);
   assert(!r.x64.integrityKnown&&!r.x64.damaged&&r.x64.reasons==std::vector<Reason>{Reason::InspectionUnavailable});}
 {Reset();installed={L"p64"};Report r;r.x64.installed=true;Inputs in;in.inspectSources=false;
  std::atomic_bool cancel{true};in.cancelled=&cancel;Inspect(in,r);assert(checked.empty()&&fetches==0);}
 {Reset();installed={L"p64"};Report r;r.x64.installed=true;Inputs in;
  std::atomic_bool cancel{false};in.cancelled=cancelDuringDescribe=&cancel;Inspect(in,r);cancelDuringDescribe=nullptr;
  assert(cancel&&prepares==1&&checked.empty()&&r.x64.reasons.empty());}
 std::cout<<"PASS: actual inspector loop: offline preflight, modern/legacy installed baselines, default source discovery, missing/untrusted baseline, context and cancellation\n";
}
'''.replace('// LOOP',loop).replace('// ADD_REASON',add_reason)
compiler=shutil.which('clang++') or shutil.which('g++')
if not compiler:raise SystemExit('clang++ or g++ required')
with tempfile.TemporaryDirectory(prefix='GlassInspectionPreflight-') as directory:
    path=Path(directory)/'inspect.cpp';exe=Path(directory)/'inspect'
    path.write_text(harness)
    subprocess.run([compiler,'-std=c++17','-Wall','-Wextra','-Werror','-pedantic','-I',str(root),str(path),'-o',str(exe)],check=True)
    subprocess.run([str(exe)],check=True)
