"""Exercise Setup's actual marker writes and verify Settings notification wiring.
No WinUI, registry, Windows Installer or Windows OS upgrade is executed here.
"""
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as ET

root=Path(__file__).resolve().parents[2]
engine=(root/'GlassSetup/src/InstallEngine.cpp').read_text(encoding='utf-8')
start=engine.index('bool SavePlatformWindowsBuild(')
end=engine.index('\nbool ProductWasSnapshotted',start)
functions=engine[start:end]
cpp=r'''
#include <cassert>
#include <string>
#include <map>
using DWORD=unsigned;using BYTE=unsigned char;using HKEY=int*;
constexpr int HKEY_LOCAL_MACHINE=1, REG_OPTION_NON_VOLATILE=0, KEY_SET_VALUE=2, KEY_WOW64_64KEY=4, ERROR_SUCCESS=0, REG_DWORD=4;
namespace GlassInstallUtil {DWORD build=19045;DWORD WindowsBuildNumber(){return build;}}
std::map<std::wstring,DWORD> values; bool fail=false;int creates=0;int handle;
int RegCreateKeyExW(int,const wchar_t*,int,void*,int,int,void*,HKEY* out,void*){++creates;*out=&handle;return fail?5:0;}
int RegOpenKeyExW(int,const wchar_t*,int,int,HKEY* out){*out=&handle;return 0;}
int RegSetValueExW(HKEY,const wchar_t* name,int,int,const BYTE* value,unsigned size){assert(size==sizeof(DWORD));if(fail)return 5;values[name]=*reinterpret_cast<const DWORD*>(value);return 0;}
int RegDeleteValueW(HKEY,const wchar_t* name){values.erase(name);return 0;}
int RegCloseKey(HKEY){return 0;}
''' + functions + r'''
int main(){
 assert(SavePlatformWindowsBuild(false,false)&&creates==0);
 assert(SavePlatformWindowsBuild(true,true));assert(values[L"PlatformWindowsBuildX64"]==19045&&values[L"PlatformWindowsBuildX86"]==19045);
 GlassInstallUtil::build=22631;assert(SavePlatformWindowsBuild(false,true));
 assert(values[L"PlatformWindowsBuildX64"]==19045&&values[L"PlatformWindowsBuildX86"]==22631);
 ClearPlatformWindowsBuild(true,false);assert(!values.count(L"PlatformWindowsBuildX64")&&values.count(L"PlatformWindowsBuildX86"));
 GlassInstallUtil::build=0;assert(!SavePlatformWindowsBuild(true,false)&&!values.count(L"PlatformWindowsBuildX64"));
 GlassInstallUtil::build=19045;fail=true;assert(!SavePlatformWindowsBuild(true,false));
}
'''
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(cpp,encoding='utf-8');exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror',str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
assert 'if (self->succeeded_ && (self->selection_.platform64 || self->selection_.platform32))' in engine
assert 'ClearPlatformWindowsBuild(self->selection_.Removes(0), self->selection_.Removes(1))' in engine
service=(root/'GlassSettings/Services/WindowsUpgradeNoticeService.cs').read_text(encoding='utf-8')
for text in ['WindowsBuild() < 22000','MsiQueryProductStateW(product) == 5','build > 0 && build < 22000',
             'PlatformWindowsBuildX64','PlatformWindowsBuildX86','GlassMaintenanceSetupLaunchService.TryLaunch()',
             'WindowsUpgrade_CacheUnavailable','Home_InstallationMaintenanceLaunchFailed','HasBlockedShellHosts']:
 assert text in service, text
assert 'SetValue(' not in service and 'DeleteValue(' not in service
coord=(root/'GlassSettings/Services/ProductUpdateCoordinator.cs').read_text(encoding='utf-8')
assert 'return WindowsUpgradeNoticeService.OpenSetupAsync()' in coord and 'WindowsUpgradeNoticeService.Dismiss()' in coord
home=(root/'GlassSettings/Pages/HomePage.xaml.cs').read_text(encoding='utf-8')
system=(root/'GlassSettings/Pages/SystemPage.xaml.cs').read_text(encoding='utf-8')
assert 'WindowsUpgradeNoticeService.ShouldShow' in home and 'WindowsUpgradeNoticeService.ShouldShow' in system
assert 'RefreshWindowsShellListReview()' in system and 'NavigateToProcessesBlockList' in system
for language in ('ru-RU','en-US'):
 tree=ET.parse(root/'GlassSettings/Strings'/language/'Resources.resw')
 names={node.get('name') for node in tree.findall('data')}
 assert {'WindowsUpgrade_Notice','WindowsUpgrade_Action','WindowsUpgrade_ListsReview','WindowsUpgrade_ListsReviewAction','WindowsUpgrade_CacheUnavailable'}<=names
print('PASS: per-architecture committed OS markers, notification and cached Setup wiring (Windows runtime not tested)')
