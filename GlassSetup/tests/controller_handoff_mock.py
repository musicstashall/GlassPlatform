"""Execute production transition orchestration with fake Win32 process/FS seams.
Does not claim Windows process/UAC/AuthentiCode acceptance.
"""
from pathlib import Path
import subprocess,tempfile
root=Path(__file__).resolve().parents[2]
s=(root/'GlassSetup/src/InstallSupport/GlassMaintenanceLaunch.cpp').read_text(encoding='utf-8-sig')
def fn(token):
 a=s.index(token);b=s.index('{',a);depth=0
 for i in range(b,len(s)):
  depth+=(s[i]=='{')-(s[i]=='}')
  if depth==0:return s[a:i+1]
 raise ValueError(token)
h=r'''
#include <cassert>
#include <string>
#include <vector>
#include <map>
#include <cstdint>
#include <iostream>
using HANDLE=int*;using DWORD=unsigned;using BYTE=unsigned char;using SIZE_T=size_t;using ULONGLONG=unsigned long long;
using LPPROC_THREAD_ATTRIBUTE_LIST=void*;
constexpr int FALSE=0,TRUE=1,EXTENDED_STARTUPINFO_PRESENT=1,PROC_THREAD_ATTRIBUTE_HANDLE_LIST=2,SYNCHRONIZE=4,PROCESS_QUERY_LIMITED_INFORMATION=8,WAIT_OBJECT_0=0,WAIT_TIMEOUT=258,ERROR_CANCELLED=1223;
constexpr DWORD childPid=42;
struct RECT {long left,top,right,bottom;};
constexpr DWORD INVALID_FILE_ATTRIBUTES=~0u;
HANDLE INVALID_HANDLE_VALUE=reinterpret_cast<HANDLE>(-1);
struct SECURITY_ATTRIBUTES {size_t size;void* sd;int inherit;};
struct STARTUPINFOEXW {struct {size_t cb;} StartupInfo;LPPROC_THREAD_ATTRIBUTE_LIST lpAttributeList;};
struct PROCESS_INFORMATION {HANDLE hProcess=nullptr,hThread=nullptr;DWORD dwProcessId=0;};
enum class ControllerTransition { Continue,Transferred,Cancelled,Failed };
bool child=false,lockOk=true,stageOk=true,launchOk=true,readyOk=true,writeOk=true,attrOk=true,ack=false,launched=false;
bool finalOk=true,cancelled=false,cancelSignal=false,rollbackFail=false,deleteFail=false,crashed=false,exitBeforeShow=false,lockHeld=false;
int waitsCount=0,handles=0,launches=0,eventsCreated=0,commitSignals=0,abortSignals=0,failCommitAt=0,windowChecks=0,showAfter=1,readyResets=0;
ULONGLONG tick=0;
HANDLE readyEvent=nullptr,commitEvent=nullptr,abortEvent=nullptr,parentHandle=nullptr,childHandle=nullptr;
std::vector<std::wstring> recordsWritten;std::wstring chosen,command;
std::wstring self=L"external\\GlassSetup.exe";
std::map<std::wstring,ULONGLONG> versions;
std::map<std::wstring,bool> trust;std::wstring unsupported;
std::map<std::wstring,std::string> records;
HANDLE handle(){++handles;return new int(1);}bool CloseHandle(HANDLE h){assert(h&&h!=INVALID_HANDLE_VALUE);--handles;delete h;return true;}
// HANDLE
struct ControllerLock {
 bool acquired=lockOk;
 ControllerLock(){assert(!lockHeld);lockHeld=acquired;}
 void Release(){assert(lockHeld==acquired);lockHeld=acquired=false;}
 ~ControllerLock(){Release();}
};
bool IsControllerChild(){return child;}
std::wstring ModulePath(){return self;}
ULONGLONG ControllerVersion(const std::wstring& p){return versions[p];}
bool ControllerTrusted(const std::wstring& p){return trust[p];}
bool ControllerSupportsStartupAck(const std::wstring& path){return path!=unsupported;}
bool PathsEqualCanonical(const std::wstring& a,const std::wstring& b){return a==b;}
std::string selectedRecord;
namespace GlassSetupSourceLayout {std::wstring directory;}
namespace GlassInstallLog {void Line(const wchar_t*){} template<class... Args> void LineFormat(const wchar_t*,Args...) {}}
namespace GlassMaintenanceCache {
std::string ControllerDigest(const std::wstring&){return std::string(64,'a');}
std::wstring Root(){return L"store";}
std::string ReadControllerRecord(const wchar_t* name=L"Active"){const auto it=records.find(name);return it==records.end()?std::string{}:it->second;}
std::wstring ControllerFileForRecord(const std::string& r,const wchar_t*){return r.empty()?L"":L"store\\"+std::wstring(1,wchar_t(r[0]))+L"\\GlassSetup.exe";}
std::wstring ControllerFile(const wchar_t* name){return ControllerFileForRecord(ReadControllerRecord(),name);}
}
bool StageController(const std::wstring& p,std::string& record){chosen=p;record=selectedRecord;versions[GlassMaintenanceCache::ControllerFileForRecord(record,L"GlassSetup.exe")]=versions[p];return stageOk;}
bool WriteControllerRecord(const wchar_t* name,const std::string& r){
 if(std::wstring(name)==L"Active")assert(!launched||ack);
 recordsWritten.emplace_back(name);if(!writeOk||(rollbackFail&&std::wstring(name)==L"Active"&&launched&&r!=selectedRecord))return false;records[name]=r;return true;
}
HANDLE GetCurrentProcess(){return reinterpret_cast<HANDLE>(99);}
HANDLE CreateEventW(SECURITY_ATTRIBUTES* sa,int manual,int signaled,void*){
 assert(sa->inherit&&manual==TRUE&&signaled==FALSE&&eventsCreated<3);
 HANDLE* events[]={&readyEvent,&commitEvent,&abortEvent};return *events[eventsCreated++]=handle();
}
bool DuplicateHandle(HANDLE,HANDLE,HANDLE,HANDLE* out,int,int inherit,int){assert(inherit);*out=parentHandle=handle();return true;}
bool InitializeProcThreadAttributeList(void*,int,int,SIZE_T* size){*size=8;return attrOk;}
void DeleteProcThreadAttributeList(void*){}
bool UpdateProcThreadAttribute(void*,int,int,HANDLE* list,SIZE_T size,void*,void*){
 assert(size==4*sizeof(HANDLE)&&list[0]==parentHandle&&list[1]==readyEvent&&list[2]==commitEvent&&list[3]==abortEvent);return attrOk;
}
std::wstring RecordName(const std::wstring& path){return path.substr(path.find_last_of(L'\\')+1);}
DWORD GetFileAttributesW(const wchar_t* path){return records.count(RecordName(path))?0:INVALID_FILE_ATTRIBUTES;}
bool CreateProcessW(const wchar_t* path,wchar_t* cmd,void*,void*,int inherit,int flags,void*,const wchar_t*,void*,PROCESS_INFORMATION* pi){
 ++launches;command=cmd;assert(inherit&&flags==EXTENDED_STARTUPINFO_PRESENT&&std::wstring(path).find(L"store\\")==0);
 assert(command.find(L"--controller-child")!=std::wstring::npos&&command.find(L"--source-layout")!=std::wstring::npos);
 assert(command.find(L" --controller-abort "+std::to_wstring(reinterpret_cast<uintptr_t>(abortEvent))+L" ")!=std::wstring::npos);
 assert(command.find(L" --controller-startup-ack --controller-cancel-ack ")!=std::wstring::npos);
 if(!launchOk)return false;
 launched=true;pi->hProcess=childHandle=handle();pi->hThread=handle();pi->dwProcessId=childPid;return true;
}
DWORD WaitForMultipleObjects(int count,HANDLE* waits,int waitAll,int timeout){
 assert(lockHeld&&count==2&&waits[0]==readyEvent&&waits[1]==childHandle&&waitAll==FALSE&&timeout==30000);
 if(++waitsCount==1){assert(commitSignals==0);ack=readyOk;return ack?WAIT_OBJECT_0:WAIT_TIMEOUT;}
 assert(waitsCount==2&&commitSignals==1&&readyResets==1);
 if(cancelled||crashed)return WAIT_OBJECT_0+1;
 return finalOk?WAIT_OBJECT_0:WAIT_TIMEOUT;
}
DWORD WaitForSingleObject(HANDLE h,int timeout){
 if(h==commitEvent){assert(lockHeld&&timeout==0&&waitsCount==2);return cancelSignal?WAIT_OBJECT_0:WAIT_TIMEOUT;}
 assert(h==childHandle&&timeout==50&&!lockHeld&&commitSignals==2&&!abortSignals);
 tick+=static_cast<ULONGLONG>(timeout);return exitBeforeShow?WAIT_OBJECT_0:WAIT_TIMEOUT;
}
bool GetExitCodeProcess(HANDLE h,DWORD* code){assert(h==childHandle);*code=cancelled?ERROR_CANCELLED:4;return true;}
bool SetEvent(HANDLE h){
 assert(launched&&lockHeld);
 if(h==abortEvent){assert(!windowChecks);++abortSignals;return true;}
 assert(h==commitEvent&&ack&&records[L"Active"]==selectedRecord);
 ++commitSignals;assert(commitSignals==waitsCount&&readyResets==1);
 if(commitSignals==2)assert(records[L"Confirmed"]==selectedRecord);
 return commitSignals!=failCommitAt;
}
bool DeleteFileW(const wchar_t* path){if(deleteFail)return false;return records.erase(RecordName(path))!=0;}
struct ControllerCatalogSnapshot {std::wstring path=L"store\\Installer\\Catalog-test";bool Write(){return true;}};
bool RecoverControllerTransition(){return true;}
bool ResetEvent(HANDLE h){assert(lockHeld&&h==readyEvent&&waitsCount==1);++readyResets;return true;}
DWORD GetCurrentProcessId(){return 10;}
ULONGLONG GetTickCount64(){return tick;}
bool FindControllerWindow(DWORD pid,RECT&,bool visibleOnly){
 assert(pid==childPid&&visibleOnly&&!lockHeld&&commitSignals==2&&!abortSignals);
 assert(records[L"Active"]==selectedRecord&&records[L"Confirmed"]==selectedRecord);
 assert(records.count(L"Pending")==static_cast<size_t>(deleteFail));
 ++windowChecks;return showAfter>0&&windowChecks>=showAfter;
}
// QUOTE
// TRANSITION
void reset(){assert(handles==0&&!lockHeld);child=false;lockOk=stageOk=launchOk=readyOk=writeOk=attrOk=finalOk=true;ack=launched=false;
 unsupported.clear();cancelled=cancelSignal=rollbackFail=deleteFail=crashed=exitBeforeShow=false;
 waitsCount=launches=eventsCreated=commitSignals=abortSignals=failCommitAt=windowChecks=readyResets=0;showAfter=1;tick=0;
 readyEvent=commitEvent=abortEvent=parentHandle=childHandle=nullptr;
 self=L"external\\GlassSetup.exe";versions.clear();trust.clear();versions[self]=10;trust[self]=true;
 chosen.clear();records.clear();recordsWritten.clear();selectedRecord=std::string(128,'a');GlassSetupSourceLayout::directory.clear();}
int main(){std::wstring error;
 reset();showAfter=3;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Transferred);
 assert(chosen==self&&ack&&commitSignals==2&&!abortSignals&&windowChecks==3&&tick==100&&handles==0);
 reset();showAfter=0;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Transferred);
 assert(tick==15000&&windowChecks>1&&!abortSignals&&!records.count(L"Rejected")&&records[L"Confirmed"]==selectedRecord);
 reset();showAfter=0;exitBeforeShow=true;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Transferred);
 assert(windowChecks==1&&tick==50&&!abortSignals&&records[L"Confirmed"]==selectedRecord);
 reset();deleteFail=true;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Transferred);
 assert(windowChecks==1&&!abortSignals&&records[L"Pending"]==selectedRecord);
 reset();versions[L"download.exe"]=20;trust[L"download.exe"]=true;assert(EnsureCurrentController(L"download.exe",true,L"product",error)==ControllerTransition::Transferred);
 assert(chosen==L"download.exe"&&command.find(L"--modify --product")!=std::wstring::npos);
 reset();records[L"Active"]=std::string(128,'b');auto newer=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[newer]=30;trust[newer]=true;selectedRecord=records[L"Active"];
 versions[L"download.exe"]=20;trust[L"download.exe"]=true;assert(EnsureCurrentController(L"download.exe",false,L"",error)==ControllerTransition::Transferred);assert(launches==1); // Reuse installed controller, never downgrade to the download.
 reset();records[L"Active"]=std::string(128,'b');auto equal=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[equal]=10;trust[equal]=true;selectedRecord=records[L"Active"];
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Transferred);assert(records[L"Active"]==std::string(128,'b')); // Equal version keeps installed controller.
 reset();records[L"Active"]=std::string(128,'b');unsupported=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[unsupported]=10;trust[unsupported]=true;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Transferred&&chosen==self); // Equal-version v1 migrated, not launched with a v2-only expectation.
 reset();records[L"Active"]=std::string(128,'b');unsupported=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[unsupported]=30;trust[unsupported]=true;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed&&launches==0); // No downgrade for protocol migration.
 reset();versions[L"evil.exe"]=99;trust[L"evil.exe"]=false;assert(EnsureCurrentController(L"evil.exe",false,L"",error)==ControllerTransition::Failed);assert(launches==0&&recordsWritten.empty());
 for(int failure=0;failure<6;++failure){reset();if(failure==0)lockOk=false;if(failure==1)stageOk=false;if(failure==2)writeOk=false;if(failure==3)attrOk=false;if(failure==4)launchOk=false;if(failure==5)readyOk=false;
  assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed);
  assert(!error.empty()&&!records.count(L"Active")&&handles==0&&abortSignals==(failure==5?1:0));}
 for(int phase:{1,2}){reset();failCommitAt=phase;records[L"Active"]=records[L"Confirmed"]=std::string(128,'b');
  const auto previousPath=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[previousPath]=9;trust[previousPath]=true;
  assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed);
  assert(records[L"Active"]==std::string(128,'b')&&records[L"Confirmed"]==std::string(128,'b'));
  assert(commitSignals==phase&&abortSignals==1&&!windowChecks&&!records.count(L"Rejected"));}
 reset();failCommitAt=2;assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed);
 assert(abortSignals==1&&!records.count(L"Active")&&!records.count(L"Confirmed")&&records[L"Pending"]==selectedRecord);
 reset();finalOk=false;assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed);
 assert(abortSignals==1&&commitSignals==1&&!records.count(L"Active")&&!records.count(L"Confirmed")&&records[L"Rejected"]==selectedRecord);
 reset();records[L"Active"]=records[L"Confirmed"]=selectedRecord;
 const auto cached=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[cached]=10;trust[cached]=true;finalOk=false;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed);
 assert(abortSignals==1&&commitSignals==1&&!records.count(L"Rejected")&&records[L"Active"]==selectedRecord&&records[L"Confirmed"]==selectedRecord);
 reset();records[L"Active"]=std::string(128,'b');auto old=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[old]=9;trust[old]=true;cancelled=true;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Cancelled);assert(records[L"Active"]==std::string(128,'b')&&!records.count(L"Confirmed")&&!records.count(L"Rejected")&&!records.count(L"Pending")&&abortSignals==1&&handles==0);
 reset();records[L"Active"]=std::string(128,'b');old=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[old]=9;trust[old]=true;cancelSignal=true;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Cancelled);assert(records[L"Active"]==std::string(128,'b')&&!records.count(L"Confirmed")&&!records.count(L"Rejected")&&!records.count(L"Pending")&&abortSignals==1);
 reset();crashed=true;assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed);assert(records[L"Rejected"]==selectedRecord&&abortSignals==1);
 reset();records[L"Active"]=std::string(128,'b');old=GlassMaintenanceCache::ControllerFile(L"GlassSetup.exe");versions[old]=9;trust[old]=true;cancelSignal=rollbackFail=true;
 assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed&&!error.empty());assert(records[L"Confirmed"].empty());
 reset();cancelSignal=deleteFail=true;assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Failed&&!error.empty());
 reset();child=true;assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Continue&&launches==0&&recordsWritten.empty());
 reset();self=L"store\\a\\GlassSetup.exe";versions[self]=10;trust[self]=true;assert(EnsureCurrentController(L"",false,L"",error)==ControllerTransition::Continue&&launches==0);
 assert(ControllerQuote(L"C:\\")==L"\"C:\\\\\""&&ControllerQuote(L"bad\"arg").empty());
 std::cout<<"PASS: controller selection, READY/COMMIT/abort, rollback and confirmed cache, bounded post-acceptance visibility wait without lock, handle cleanup\n";
}
'''.replace('// HANDLE',fn('struct ControllerHandle ')+";").replace('// QUOTE',fn('std::wstring ControllerQuote(')).replace('// TRANSITION',fn('ControllerTransition EnsureCurrentController('))
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(h);exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror','-Wno-misleading-indentation','-fsanitize=address,undefined','-fno-pie','-no-pie',str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
