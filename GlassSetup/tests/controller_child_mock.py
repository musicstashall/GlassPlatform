"""Actual child-side validation and commit barrier with mocked Win32 handles."""
from pathlib import Path
import subprocess,tempfile
root=Path(__file__).resolve().parents[2]
s=(root/'GlassSetup/src/InstallSupport/GlassMaintenanceLaunch.cpp').read_text(encoding='utf-8-sig')
def fn(token):
 a=s.index(token);b=s.index('{',a);d=0
 for i in range(b,len(s)):
  d+=(s[i]=='{')-(s[i]=='}')
  if not d:return s[a:i+1]
 raise ValueError(token)
h=r'''
#include <cassert>
#include <string>
#include <vector>
#include <cwchar>
#include <cstdint>
#include <cstdlib>
#include <iostream>
using HANDLE=void*;using DWORD=unsigned;using ULONGLONG=unsigned long long;using LPWSTR=wchar_t*;
constexpr int FALSE=0,WAIT_TIMEOUT=258,WAIT_OBJECT_0=0,HANDLE_FLAG_INHERIT=1;
HANDLE INVALID_HANDLE_VALUE=reinterpret_cast<HANDLE>(-1);
const auto parentHandle=reinterpret_cast<HANDLE>(11),readyEvent=reinterpret_cast<HANDLE>(12),commitEvent=reinterpret_cast<HANDLE>(13),abortEvent=reinterpret_cast<HANDLE>(14);
bool parentAlive=true,signedParent=true,correctImage=true,readyOk=true,activeMatches=true,confirmedMatches=true,validHandles=true;
bool abortInheritable=true,clearAbortOk=true,expectAbort=false;
DWORD parentPid=10,initialWait=WAIT_OBJECT_0,acceptanceWait=WAIT_OBJECT_0;
int readySignals=0,commitSignals=0,commitResets=0,waitCalls=0;
std::vector<HANDLE> inheritClears;
std::vector<std::wstring> args;
LPWSTR* CommandLineToArgvW(const wchar_t*,int* count){static std::vector<LPWSTR> p;p.clear();for(auto& a:args)p.push_back(a.data());*count=static_cast<int>(p.size());return p.data();}
const wchar_t* GetCommandLineW(){return L"";}void LocalFree(void*){}
bool GetHandleInformation(HANDLE h,DWORD* flags){
 *flags=h==abortEvent&&!abortInheritable?0:HANDLE_FLAG_INHERIT;
 return validHandles&&(h==parentHandle||h==readyEvent||h==commitEvent||h==abortEvent);
}
#ifndef _WIN32
ULONGLONG _wcstoui64(const wchar_t* text,wchar_t** end,int base){return std::wcstoull(text,end,base);}
#endif
bool CloseHandle(HANDLE){return true;}
DWORD GetCurrentProcessId(){return 20;}DWORD ParentProcessId(DWORD){return 10;}
DWORD GetProcessId(HANDLE){return parentPid;}
DWORD WaitForSingleObject(HANDLE h,int timeout){assert(h==parentHandle&&timeout==0);return parentAlive?WAIT_TIMEOUT:WAIT_OBJECT_0;}
bool QueryFullProcessImageNameW(HANDLE,int,wchar_t* out,DWORD*){std::wcscpy(out,L"parent.exe");return true;}
bool ControllerTrusted(const std::wstring&){return signedParent;}
bool ReadControllerCatalog(const std::wstring&){return true;}
bool SetHandleInformation(HANDLE h,int mask,int flags){
 assert(mask==HANDLE_FLAG_INHERIT&&flags==0);inheritClears.push_back(h);return h!=abortEvent||clearAbortOk;
}
namespace GlassInstallLog {void Line(const wchar_t*){} template<class... Args> void LineFormat(const wchar_t*,Args...) {}}
std::wstring ModulePath(){return correctImage?L"canonical.exe":L"temp.exe";}
bool PathsEqualCanonical(const std::wstring& a,const std::wstring& b){return a==b;}
namespace GlassSetupSourceLayout {std::wstring directory;}
namespace GlassMaintenanceCache {
std::wstring ControllerFileForRecord(const std::string& record,const wchar_t*){return record==std::string(128,'a')?L"canonical.exe":L"";}
std::string ReadControllerRecord(const wchar_t* name=L"Active"){
 if(std::wstring(name)==L"Confirmed")return confirmedMatches?std::string(128,'a'):std::string(128,'b');
 assert(std::wstring(name)==L"Active");return activeMatches?std::string(128,'a'):std::string(128,'b');
}
}
bool ResetEvent(HANDLE h){assert(h==commitEvent);++commitResets;return true;}
bool IsControllerChild() noexcept;
bool SetEvent(HANDLE h){if(h==commitEvent){++commitSignals;return true;}assert(h==readyEvent);++readySignals;return readyOk;}
DWORD WaitForMultipleObjects(int count,HANDLE* waits,int waitAll,int timeout){
 assert(count==(expectAbort?3:2)&&waitAll==FALSE&&timeout==30000&&waits[0]==commitEvent&&waits[1]==parentHandle);
 if(expectAbort)assert(waits[2]==abortEvent);
 assert(waitCalls<2&&readySignals==waitCalls+1);
 const auto result=++waitCalls==1?initialWait:acceptanceWait;
 assert(result!=WAIT_OBJECT_0+2||expectAbort);return result;
}
// HANDLE
// STATE
// PARSE
// IS CHILD
// WAIT
// BEGIN
// COMPLETE
// CONFIRM
// CANCEL
void reset(){controllerChild=ControllerChildState{};
 parentAlive=signedParent=correctImage=readyOk=activeMatches=confirmedMatches=validHandles=abortInheritable=clearAbortOk=true;
 expectAbort=false;parentPid=10;initialWait=acceptanceWait=WAIT_OBJECT_0;readySignals=commitSignals=commitResets=waitCalls=0;
 inheritClears.clear();GlassSetupSourceLayout::directory.clear();
 args={L"setup",L"--controller-child",L"--controller-parent",L"11",L"--controller-ready",L"12",L"--controller-commit",L"13",L"--controller-record",std::wstring(128,'a'),L"--source-layout",L"D:\\original",L"--modify",L"--controller-startup-ack"};}
void addAbort(const wchar_t* value=L"14"){args.push_back(L"--controller-abort");args.push_back(value);expectAbort=true;}
int main(){std::wstring error;
 reset();addAbort();assert(BeginControllerChild(error));
 const std::vector<HANDLE> allHandles={abortEvent,parentHandle,readyEvent,commitEvent};
 assert(controllerChild.validated&&controllerChild.modify&&controllerChild.abort.value==abortEvent&&inheritClears==allHandles&&GlassSetupSourceLayout::directory==L"D:\\original");
 assert(CompleteControllerChild(true)&&controllerChild.commitReceived&&readySignals==1&&commitResets==1);
 assert(ConfirmControllerStartup(true)&&readySignals==2&&waitCalls==2);
 reset();assert(BeginControllerChild(error)&&!controllerChild.abort.value&&inheritClears.size()==3);
 assert(CompleteControllerChild(true)&&ConfirmControllerStartup(true)&&waitCalls==2&&commitResets==1);
 reset();args.push_back(L"--controller-cancel-ack");assert(BeginControllerChild(error));SignalControllerStartupCancellation();assert(!commitSignals&&!readySignals);
 assert(CompleteControllerChild(true));SignalControllerStartupCancellation();assert(commitSignals==1&&readySignals==2);
 reset();assert(BeginControllerChild(error)&&CompleteControllerChild(true));SignalControllerStartupCancellation();assert(commitSignals==0&&readySignals==1); // Old parent.
 for(int failure=0;failure<8;++failure){reset();
  if(failure==0)parentAlive=false;
  if(failure==1)signedParent=false;
  if(failure==2)parentPid=99;
  if(failure==3)correctImage=false;
  if(failure==4)validHandles=false;
  if(failure==5)args[3]=L"-1";
  if(failure==6)args[9]=std::wstring(128,wchar_t(0x161));
  if(failure==7)args[9]=L"short";
  assert(!BeginControllerChild(error)&&!controllerChild.validated&&readySignals==0);}
 for(const auto* invalid:{L"11",L"12",L"13",L"99",L"-1"}){
  reset();addAbort(invalid);assert(!BeginControllerChild(error)&&!controllerChild.validated&&inheritClears.empty());}
 reset();addAbort();abortInheritable=false;assert(!BeginControllerChild(error)&&!controllerChild.validated&&inheritClears.empty());
 reset();addAbort();clearAbortOk=false;assert(!BeginControllerChild(error)&&!controllerChild.validated&&inheritClears.size()==1);
 reset();assert(BeginControllerChild(error));assert(!CompleteControllerChild(false)&&readySignals==0&&waitCalls==0);
 reset();assert(BeginControllerChild(error));activeMatches=false;
 assert(!CompleteControllerChild(true)&&!controllerChild.commitReceived&&commitResets==0);
 for(const auto result:{DWORD(WAIT_TIMEOUT),DWORD(WAIT_OBJECT_0+1),DWORD(WAIT_OBJECT_0+2)}){
  reset();addAbort();initialWait=result;assert(BeginControllerChild(error)&&!CompleteControllerChild(true));
  assert(waitCalls==1&&readySignals==1&&commitResets==0&&!controllerChild.commitReceived);
  reset();addAbort();acceptanceWait=result;assert(BeginControllerChild(error)&&CompleteControllerChild(true));
  assert(!ConfirmControllerStartup(true)&&waitCalls==2&&readySignals==2&&commitResets==1);}
 for(bool mismatchedActive:{false,true}){
  reset();addAbort();assert(BeginControllerChild(error)&&CompleteControllerChild(true));
  activeMatches=!mismatchedActive;confirmedMatches=mismatchedActive;
  assert(!ConfirmControllerStartup(true)&&waitCalls==2);}
 reset();assert(BeginControllerChild(error)&&CompleteControllerChild(true));acceptanceWait=WAIT_TIMEOUT;
 assert(!ConfirmControllerStartup(true)&&waitCalls==2);
 reset();args.pop_back();assert(BeginControllerChild(error)&&!controllerChild.startupAckRequired);
 confirmedMatches=false;acceptanceWait=WAIT_TIMEOUT;
 assert(CompleteControllerChild(true)&&ConfirmControllerStartup(true)&&readySignals==1&&waitCalls==1&&commitResets==0);
 reset();args={L"setup"};assert(BeginControllerChild(error)&&!controllerChild.validated&&CompleteControllerChild(true));
 std::cout<<"PASS: child handle validation, READY/COMMIT, abort/timeout at both barriers, acceptance records and legacy parents\n";
}
'''
state=s[s.index('struct ControllerChildState {'):s.index('struct ControllerLock {')]
h=h.replace('// HANDLE',fn('struct ControllerHandle ')+ ';').replace('// STATE',state).replace('// PARSE',fn('bool ParseControllerHandle(')).replace('// IS CHILD',fn('bool IsControllerChild(')).replace('// WAIT',fn('static DWORD WaitForControllerParent(')).replace('// BEGIN',fn('bool BeginControllerChild(')).replace('// COMPLETE',fn('bool CompleteControllerChild(')).replace('// CONFIRM',fn('bool ConfirmControllerStartup(')).replace('// CANCEL',fn('void SignalControllerStartupCancellation('))
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(h);exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror','-fsanitize=address,undefined','-fno-pie','-no-pie',str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
