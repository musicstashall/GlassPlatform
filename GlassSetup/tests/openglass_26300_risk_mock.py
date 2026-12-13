"""Actual known-release risk policy; future releases/builds are not blanket-banned."""
from pathlib import Path
import subprocess,tempfile
root=Path(__file__).resolve().parents[2]
h=r'''
#include "GlassSetup/src/InstallSupport/GlassOpenGlassRelease.h"
#include <cassert>
int main(){using GlassOpenGlassRelease::KnownPublishedReleaseRisk;
 assert(KnownPublishedReleaseRisk(26300,L"3.0.2.3749"));
 assert(!KnownPublishedReleaseRisk(26300,L"3.0.2.4276"));
 assert(!GlassOpenGlassRelease::ApplyRisk(26300,L"3.0.2.4276"));
 assert(GlassOpenGlassRelease::PayloadUpdateAvailable(L"3.0.2.3749",L"3.0.2.4276"));
 assert(GlassOpenGlassRelease::CanPlanApply(L"3.0.2.3749",L"3.0.2.4276"));
 assert(GlassOpenGlassRelease::OfferedVersion(L"",true,L"3.0.2.4276")==L"3.0.2.4276");
 assert(!GlassOpenGlassRelease::ApplyRisk(26300,GlassOpenGlassRelease::OfferedVersion(L"",true,L"3.0.2.4276")));
 assert(GlassOpenGlassRelease::OfferedVersion(L"3.0.2.4276",true,L"3.0.2.3749")==L"3.0.2.4276");
 assert(!GlassOpenGlassRelease::ApplyRisk(26300,GlassOpenGlassRelease::OfferedVersion(L"3.0.2.4276",true,L"3.0.2.3749")));
 assert(GlassOpenGlassRelease::OfferedVersion(L"",false,L"3.0.2.4276").empty());
 assert(GlassOpenGlassRelease::ApplyRisk(26200,L""));
 assert(GlassOpenGlassRelease::ApplyRisk(26300,L""));
 assert(!GlassOpenGlassRelease::ApplyRisk(26100,L""));
 assert(!GlassOpenGlassRelease::ApplyRisk(26200,L"3.1.0.4266"));
 assert(KnownPublishedReleaseRisk(26200,L"3.0.2.3749"));
 assert(GlassOpenGlassRelease::KnownPublishedReleaseRiskText(true,26200).find(L"25H2")!=std::wstring::npos);
 for(unsigned build:{0u,19045u,22000u,26100u,28000u})assert(!KnownPublishedReleaseRisk(build,L"3.0.2.3749"));
 assert(GlassOpenGlassRelease::OlderThan23H2(19045)&&GlassOpenGlassRelease::OlderThan23H2(22621));
 assert(!GlassOpenGlassRelease::OlderThan23H2(0)&&!GlassOpenGlassRelease::OlderThan23H2(22631)&&!GlassOpenGlassRelease::OlderThan23H2(26100));
 const auto legacyWarning=GlassOpenGlassRelease::OlderThan23H2RiskText(true);
 assert(legacyWarning.find(L"23H2")!=std::wstring::npos);
 assert(legacyWarning.find(L"попытается запустить OpenGlass")!=std::wstring::npos);
 assert(legacyWarning.find(L"не будет запущен")==std::wstring::npos);
 const auto englishLegacyWarning=GlassOpenGlassRelease::OlderThan23H2RiskText(false);
 assert(englishLegacyWarning.find(L"Setup attempts to start OpenGlass")!=std::wstring::npos);
 assert(englishLegacyWarning.find(L"will be installed but not started")==std::wstring::npos);
 for(const auto* version:{L"",L"3.0.1.3747",L"3.0.2.3750",L"3.1.0.4266",L"garbage",L"3.0.2.3749-extra",L"３.0.2.3749"})for(unsigned build:{26200u,26300u})assert(!KnownPublishedReleaseRisk(build,version));
}
'''
s=(root/'GlassSetup/src/main.cpp').read_text()
assert 'openGlass&&(checked||!rep||!rep->installed)&&!removing&&GlassOpenGlassRelease::ApplyRisk(windowsBuild,targetVersion)' in s
assert 'offerWarning=GlassOpenGlassRelease::KnownPublishedReleaseRiskText' in s
assert 'offerWarning=GlassOpenGlassRelease::OlderThan23H2RiskText' in s
assert 'targetVersion=GlassOpenGlassRelease::OfferedVersion(remotePayloadVersion,' in s
component_warnings=s[s.index('    std::wstring ComponentWarnings() const'):s.index('    std::wstring ComponentsJson() const',s.index('    std::wstring ComponentWarnings() const'))]
assert 'OfferedVersion(inspect_.og.remotePayloadVersion' in component_warnings
assert 'if(slot==4)return GlassOpenGlassRelease::OfferedVersion(inspect_.og.remotePayloadVersion,' in s
header=(root/'GlassSetup/src/InstallSupport/GlassOpenGlassRelease.h').read_text()
assert '26300.9818' in header and 'https://github.com/ALTaleX531/OpenGlass/releases/tag/v3.0.2.3749' in header
assert 'targetVersion=rep?rep->targetVersion:L""' in s # remote candidate is not verified-local; preserve discovered metadata
assert 'selectedLocal=!openGlass&&rep&&rep->sourceVerified' in s # media trust remains independent
select=s[s.index('if(message==L"components:select-all")'):s.index('else if (message==L"component:x64:1"')]
assert 'selection_.openGlass=' not in select and 'selection_.openGlassResources=' not in select
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(h);exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror','-I',str(root),str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
print('PASS: 3.0.2.3749 risk is scoped to the offered release; the 3.0.2.3749 → 3.0.2.4276 update and verified-local 3.0.2.4276 stay safe-looking; pre-23H2 warning matches guarded startup')
