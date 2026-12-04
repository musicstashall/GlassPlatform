"""Exercise actual integrity check for a Win10-installed conditional DLL after OS upgrade."""
from pathlib import Path
import subprocess
import tempfile

root=Path(__file__).resolve().parents[2]
s=(root/'GlassSetup/src/InstallSupport/GlassProductInspect.cpp').read_text(encoding='utf-8')
start=s.index('[[nodiscard]] bool ExpectedAbsentWin11Component(')
end=s.index('\n} // namespace',start)
source=s[start:end]
cpp=r'''
#include <atomic>
#include <cassert>
#include <cwchar>
#include <string>
#include <vector>
#include <iostream>
#ifndef _WIN32
#define _wcsicmp wcscasecmp
#define _countof(x) (sizeof(x)/sizeof((x)[0]))
#endif
using DWORD=unsigned;using UINT=unsigned;using MSIHANDLE=unsigned;using BYTE=unsigned char;
constexpr UINT ERROR_SUCCESS=0, MSIDBOPEN_READONLY=0, INSTALLSTATE_ABSENT=2, INSTALLSTATE_LOCAL=3, INSTALLSTATE_UNKNOWN=static_cast<UINT>(-1), INSTALLSTATE_NOTUSED=static_cast<UINT>(-7);
constexpr int MAX_PATH=260,GetFileExInfoStandard=0;
struct WIN32_FILE_ATTRIBUTE_DATA {DWORD nFileSizeHigh=0,nFileSizeLow=10;};
struct FileCheck {std::wstring componentId,fileName,condition;unsigned long long size=10;DWORD hash[4]{};bool hasHash=false;};
enum class Reason { FileMissing, FileSizeMismatch, FileHashMismatch, SignatureMismatch };
struct ProductReport {bool damaged=false;std::wstring installedPayloadVersion;};
std::vector<FileCheck> input; UINT componentState=INSTALLSTATE_ABSENT; std::wstring checkedPath;
namespace GlassInstallUtil {DWORD build=19045;DWORD WindowsBuildNumber(){return build;}}
namespace GlassInstallLog {template<class... T> void LineFormat(const wchar_t*,T...) {}}
UINT MsiOpenDatabaseW(const wchar_t*,UINT,MSIHANDLE* h){*h=1;return 0;}
void MsiCloseHandle(MSIHANDLE){}
std::wstring QueryFileVersion(MSIHANDLE,const wchar_t*){return {};}
bool EnumProductFiles(MSIHANDLE,std::vector<FileCheck>& f){f=input;return true;}
UINT MsiGetComponentPathW(const wchar_t*,const wchar_t*,wchar_t* out,DWORD*){std::wcscpy(out,L"C:\\Glass\\first.dll");return componentState;}
bool IsOpenGlassUserResource(const std::wstring&){return false;}
bool GetFileAttributesExW(const wchar_t* path,int,WIN32_FILE_ATTRIBUTE_DATA*){checkedPath=path;return true;}
bool FileHashMatches(const std::wstring&,const DWORD*){return true;}
bool HasPeExtension(const std::wstring&){return true;}
DWORD GetFileSignerSha1(const std::wstring&,std::wstring& out){out=L"publisher";return 0;}
void AddReason(ProductReport& r,Reason){r.damaged=true;}
''' + source + r'''
int main(){
 input={{L"component",L"ExplorerCompat.dll",L"GLASS_WINDOWS_BUILD >= 22000"}};
  std::atomic_bool cancel{false};
  ProductReport r; assert(CheckProductFiles(L"installed.msi",L"product",L"publisher",r,false,cancel)&&!r.damaged);
 componentState=INSTALLSTATE_NOTUSED;r={};assert(CheckProductFiles(L"installed.msi",L"product",L"publisher",r,false,cancel)&&!r.damaged); // Win10 + -7: condition-disabled, healthy
 GlassInstallUtil::build=22000;r={};assert(CheckProductFiles(L"installed.msi",L"product",L"publisher",r,false,cancel)&&r.damaged);
 componentState=INSTALLSTATE_ABSENT;r={};assert(CheckProductFiles(L"installed.msi",L"product",L"publisher",r,false,cancel)&&r.damaged); // Win11 + absent: damaged
 componentState=INSTALLSTATE_NOTUSED;r={};assert(CheckProductFiles(L"installed.msi",L"product",L"publisher",r,false,cancel)&&r.damaged); // Win11 + -7: still damaged (strictness kept)
 GlassInstallUtil::build=19045;componentState=INSTALLSTATE_LOCAL;r={};assert(CheckProductFiles(L"installed.msi",L"product",L"publisher",r,false,cancel)&&!r.damaged);
 assert(checkedPath==L"C:\\Glass\\ExplorerCompat.dll"); // component keypath may be another file
 std::cout<<"PASS: conditional MSI is healthy on Win10 (ABSENT/NOTUSED), missing/damaged on Win11; component keypath handled\n";
}
'''
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(cpp,encoding='utf-8');exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror',str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
