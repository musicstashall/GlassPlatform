"""Actual ComponentsJson metadata projection: remote offer is not verified-local media."""
from pathlib import Path
import subprocess,tempfile
root=Path(__file__).resolve().parents[2]
s=(root/'GlassSetup/src/main.cpp').read_text(encoding='utf-8')
a=s.index('            std::wstring remoteVersion,targetVersion=')
b=s.index('            const bool resources=',a)
projection=s[a:b]
h=r'''
#include "GlassSetup/src/InstallSupport/GlassOpenGlassRelease.h"
#include <cassert>
#include <cwchar>
#include <string>
namespace GlassProducts {enum class ProductCondition {Healthy,UpdateAvailable,Damaged};}
using Condition=GlassProducts::ProductCondition;
namespace GlassReleaseClient {std::wstring Wide(const std::string& v){return {v.begin(),v.end()};}}
struct Report {bool sourceVerified=false,installed=false,damaged=false,nativeSourceDiffers=false;
 std::wstring targetVersion,installedPackageVersion,installedPayloadVersion,remotePayloadVersion,targetPayloadVersion;};
struct Asset {bool downloadable=true;struct {std::array<unsigned,4> parts{2,0,0,117};}version;std::uint64_t size=1000;std::string payloadVersion;};
struct {std::array<std::optional<Asset>,6> products;}releaseCatalog_;
struct Offer {std::wstring target;Condition badge,action;bool sameVersionFix;};
bool VersionOlder(const std::wstring& a,const std::wstring& b){return GlassPackageRules::CompareVersionText(a,b).value_or(0)<0;}
Offer Project(const Report* rep,const wchar_t* id=L"x64"){int catalogIndex=0;
 auto condition=rep&&rep->damaged?Condition::Damaged:Condition::Healthy;
// ACTUAL
 (void)packageSize;return {targetVersion,condition,actionCondition,sameVersionNativeFix};
}
int main(){
 Report r;r.targetVersion=L"2.0.0.115";
  assert(!r.sourceVerified&&Project(&r).target==r.targetVersion);
  r.sourceVerified=true;assert(Project(&r).target==r.targetVersion);
  releaseCatalog_.products[0]=Asset{};assert(Project(&r).target==L"2.0.0.117");
  releaseCatalog_.products[0]->downloadable=false;assert(Project(&r).target==r.targetVersion);
  r.targetVersion.clear();assert(Project(&r).target.empty());
  releaseCatalog_.products[0]->downloadable=true;assert(Project(nullptr).target==L"2.0.0.117");
  releaseCatalog_.products[0].reset();assert(Project(nullptr).target.empty());
  r.installed=true;r.nativeSourceDiffers=true;r.targetVersion=L"2.0.0.128";r.installedPackageVersion=L"2.0.0.127";
  for(auto id:{L"x64",L"x86",L"settings64",L"settings32",L"openglassResources"}) {
   r.damaged=false;auto healthy=Project(&r,id);
   assert(healthy.action==Condition::UpdateAvailable&&healthy.badge==Condition::UpdateAvailable&&!healthy.sameVersionFix);
   r.damaged=true;auto damaged=Project(&r,id);
   assert(damaged.action==Condition::UpdateAvailable&&damaged.badge==Condition::Damaged&&!damaged.sameVersionFix);
  }
  r.installedPackageVersion=L"2.0.0.0128";assert(Project(&r,L"settings64").sameVersionFix);
  assert(!Project(&r,L"x64").sameVersionFix);
  releaseCatalog_.products[0]=Asset{};releaseCatalog_.products[0]->version.parts[3]=129;
  assert(Project(&r,L"settings64").action==Condition::UpdateAvailable&&!Project(&r,L"settings64").sameVersionFix);
  r.installedPackageVersion=L"unknown";assert(!Project(&r,L"settings64").sameVersionFix);
 Report og;og.installed=true;og.sourceVerified=true;og.installedPayloadVersion=L"3.0.2.3749";
 og.targetPayloadVersion=L"3.0.2.4276";
 auto localUpdate=Project(&og,L"openglass");
 assert(localUpdate.target==L"3.0.2.4276"&&localUpdate.action==Condition::UpdateAvailable);
 assert(!GlassOpenGlassRelease::ApplyRisk(26300,localUpdate.target));
 og.remotePayloadVersion=L"3.0.2.4276";og.targetPayloadVersion=L"3.0.2.3749";
 auto remoteUpdate=Project(&og,L"openglass");
 assert(remoteUpdate.target==L"3.0.2.4276"&&remoteUpdate.action==Condition::UpdateAvailable);
 assert(!GlassOpenGlassRelease::ApplyRisk(26300,remoteUpdate.target));
 og.remotePayloadVersion.clear();og.sourceVerified=false;
 assert(Project(&og,L"openglass").target.empty());
}
'''.replace('// ACTUAL',projection)
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(h);exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror','-I'+str(root),str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
assert 'selectedLocal=!openGlass&&rep&&rep->sourceVerified' in s
print('PASS: actual UI offer projection preserves discovered metadata; OpenGlass 3.0.2.3749 → 3.0.2.4276 is an update and risk follows the offered payload, including a verified local fallback')
