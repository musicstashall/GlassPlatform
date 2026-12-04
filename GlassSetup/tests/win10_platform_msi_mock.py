"""Portable source contracts and actual integrity-policy function; no WiX/MSI runtime."""
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as ET

root = Path(__file__).resolve().parents[2]
msi = root / 'GlassSetup/msi'
targets = (msi / 'GlassSetupPayload.targets').read_text(encoding='utf-8')
harvest = (msi / 'scripts/Generate-HarvestWxs.ps1').read_text(encoding='utf-8')
template = ET.parse(msi / 'PlatformPackage.template.wxs')
ns = {'w': 'http://wixtoolset.org/schemas/v4/wxs'}
prop = template.find('.//w:Property[@Id="GLASS_WINDOWS_BUILD"]', ns)
assert prop is not None and prop.get('Secure') == 'yes'
assert prop.get('Value') is None  # failure to find build must not include Win11 DLLs
search = prop.find('w:RegistrySearch', ns)
assert search is not None and search.get('Root') == 'HKLM'
assert search.get('Name') == 'CurrentBuildNumber' and search.get('Type') == 'raw'
for arch in ('x64', 'x86'):
    project = ET.parse(msi / f'Glass-{arch}.wixproj')
    assert any(i.get('Project') == 'GlassSetupPayload.targets' for i in project.findall('.//Import'))
assert "'$(GlassPayloadArch)' == 'x64' or '$(GlassPayloadArch)' == 'x86'" in targets
assert 'ExplorerCompat.dll;TaskbarCompat.dll;UICompat.dll</GlassWin11OnlyFiles>' in targets
assert '-Win11OnlyFiles &quot;$(GlassWin11OnlyFiles)&quot;' in targets
assert "$win11Only -contains $file.Name" in harvest
assert "$condition = ' Condition=\"GLASS_WINDOWS_BUILD &gt;= 22000\"'" in harvest
assert 'Guid=`"*`"$condition>' in harvest and '<Condition>' not in harvest

source = (root / 'GlassSetup/src/InstallSupport/GlassProductInspect.cpp').read_text(encoding='utf-8')
assert '`Component`.`Condition`' in source
start = source.index('[[nodiscard]] bool ExpectedAbsentWin11Component(')
end = source.index('// Сверка файлов', start)
function = source[start:end]
cpp = r'''
#include <cassert>
#include <cwchar>
#include <string>
using UINT=unsigned; using DWORD=unsigned;
#define _wcsicmp wcscasecmp
constexpr UINT INSTALLSTATE_ABSENT=2, INSTALLSTATE_UNKNOWN=static_cast<UINT>(-1), INSTALLSTATE_LOCAL=3, INSTALLSTATE_NOTUSED=static_cast<UINT>(-7);
struct FileCheck { std::wstring fileName, condition; };
''' + function + r'''
int main() {
 for (const wchar_t* name : {L"ExplorerCompat.dll", L"TaskbarCompat.dll", L"UICompat.dll"}) {
  FileCheck f{name,L"GLASS_WINDOWS_BUILD >= 22000"};
  assert(ExpectedAbsentWin11Component(f,INSTALLSTATE_ABSENT,19045,false));
  assert(ExpectedAbsentWin11Component(f,INSTALLSTATE_UNKNOWN,19045,false));
  assert(ExpectedAbsentWin11Component(f,INSTALLSTATE_NOTUSED,19045,false));
  assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_LOCAL,19045,false));
  assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_NOTUSED,22000,false));
  assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_NOTUSED,19045,true));
  assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_ABSENT,22000,false));
  assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_ABSENT,0,false));
  assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_ABSENT,19045,true));
  f.condition=L""; assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_ABSENT,19045,false));
 }
 FileCheck f{L"GlassCore.dll",L"GLASS_WINDOWS_BUILD >= 22000"};
 assert(!ExpectedAbsentWin11Component(f,INSTALLSTATE_ABSENT,19045,false));
}
'''
with tempfile.TemporaryDirectory(prefix='glass-win10-msi-') as directory:
    directory = Path(directory)
    (directory / 'test.cpp').write_text(cpp, encoding='utf-8')
    subprocess.run(['g++', '-std=c++17', '-Wall', '-Wextra', '-Werror', str(directory / 'test.cpp'), '-o', str(directory / 'test')], check=True)
    subprocess.run([str(directory / 'test')], check=True)
print('PASS: both platform MSI source contracts and absent-component integrity policy (Windows MSI build/runtime not tested)')
