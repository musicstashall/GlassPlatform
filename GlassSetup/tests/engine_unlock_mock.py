#!/usr/bin/env python3
"""Exercise the actual Setup unlock methods with mocked Win32 and scanner calls.

This is not a Windows integration test. Run from any directory with Python 3
and a C++17 compiler (default: g++); no generated files enter the repository.
"""
from pathlib import Path
import os
import subprocess
import tempfile

root = Path(__file__).resolve().parents[2]
source = (root / "GlassSetup/src/InstallEngine.cpp").read_text(encoding="utf-8")

def extract(begin, end):
    start = source.index(begin)
    return source[start:source.index(end, start)]

signal = extract("void InstallEngine::SignalHold(", "bool InstallEngine::StopGlassPlatform(")
release = extract("bool InstallEngine::ReleaseLockedModules(", "bool InstallEngine::EnsureTempWorkspace(")
header = (root / "GlassSetup/src/WizardUnlockState.h").as_posix()
prefix = r'''
#include "HEADER_PATH"
#include "/home/user/GlassPlatform/GlassSetup/src/GlassProcedurePlan.h"
#include <atomic>
#include <cassert>
#include <chrono>
#include <condition_variable>
#include <cwchar>
#include <functional>
#include <iostream>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <vector>
#define GLASS_SETUP_NATIVE_MONITOR 1
using DWORD=unsigned; using ULONGLONG=unsigned long long;
#define _wcsicmp wcscasecmp
constexpr int INFINITE=-1;
struct SRWLOCK { std::mutex mutex; };
void AcquireSRWLockExclusive(SRWLOCK* p){p->mutex.lock();}
void ReleaseSRWLockExclusive(SRWLOCK* p){p->mutex.unlock();}
void AcquireSRWLockShared(SRWLOCK* p){p->mutex.lock();}
void ReleaseSRWLockShared(SRWLOCK* p){p->mutex.unlock();}
#define PRIMARYLANGID(x) (x)
constexpr int LANG_RUSSIAN=25;
int GetUserDefaultUILanguage(){return 0;}
struct Event { std::mutex mutex; std::condition_variable cv; bool signaled=false; };
using HANDLE=Event*;
void SetEvent(HANDLE e){std::lock_guard<std::mutex> l(e->mutex);e->signaled=true;e->cv.notify_all();}
void ResetEvent(HANDLE e){std::lock_guard<std::mutex> l(e->mutex);e->signaled=false;}
void WaitForSingleObject(HANDLE e,int){std::unique_lock<std::mutex> l(e->mutex);e->cv.wait(l,[&]{return e->signaled;});}
std::atomic<ULONGLONG> fakeTime{0};
ULONGLONG GetTickCount64(){return fakeTime.load();}
void Sleep(int n){fakeTime.fetch_add(n);}
namespace InstallLog { void Line(const wchar_t*){} template<class... A>void LineFormat(const wchar_t*,A...){} }
struct Harness {
 std::atomic_bool released{false},forceEntered{false},processEntered{false};
 std::atomic_int forceCalls{0},processCalls{0};
 // Which stages actually free the holders (false = nothing can free them).
 std::atomic_bool retrySucceeds{true}; // reused: stage 1 succeeds
 std::atomic_bool processSucceeds{true}; // stage 2 succeeds
 std::atomic_bool failAfterProcess{false};
 bool emptyInitially=false,failWatch=false,failNativeLoad=false,expectedLocal=true,expected64=true; int failAt=0;
 Event forceGate,processGate; std::atomic_int scans{0},loads{0},unloads{0};
};
static Harness* harness=nullptr;
namespace GlassInstallUnlock {
 struct ModuleHolder {std::wstring exe=L"example.exe",modules=L"GlassCore.dll";DWORD pid=42;};
 std::wstring FormatHolders(const std::vector<ModuleHolder>&){return L"holder";}
 void CloseMatchingProcessWindows(DWORD,const wchar_t*){}
 bool TargetIsWow64(DWORD){return false;}
 unsigned ForceUnloadHolders(const std::vector<ModuleHolder>& rows,const std::wstring&,const std::wstring&,
     const std::atomic_bool*){harness->forceEntered.store(true,std::memory_order_release);++harness->forceCalls;
   if(harness->retrySucceeds.load()&&!rows.empty())harness->released.store(true,std::memory_order_release);
   return rows.size();}
 bool UnlockProcesses(const std::vector<ModuleHolder>& rows,const std::atomic_bool*){
   harness->processEntered.store(true,std::memory_order_release);++harness->processCalls;
   if(harness->processSucceeds.load()&&!rows.empty())harness->released.store(true,std::memory_order_release);
   return !rows.empty();}
 std::vector<ModuleHolder> CollectHolders(const std::wstring&,const std::wstring&,bool,bool& failed,const std::atomic_bool*){
   const int n=++harness->scans;
   failed=(harness->failAt==n || (harness->failAfterProcess.load() && harness->processEntered.load()));
   if(failed || harness->emptyInitially || harness->released.load()) return {};
   return {ModuleHolder{}};
 }
 bool ForceUnloadHolder(const ModuleHolder&,const std::wstring&,const std::wstring&){
   harness->forceEntered.store(true,std::memory_order_release);WaitForSingleObject(&harness->forceGate,INFINITE);return true;
 }
 void UnlockProcess(DWORD,const wchar_t*){
   harness->processEntered.store(true,std::memory_order_release);WaitForSingleObject(&harness->processGate,INFINITE);
   harness->released.store(true,std::memory_order_release);
 }
}
namespace GlassInstallWatch {
 bool BeginLocalNativeMonitor(){++harness->loads;return !harness->failNativeLoad;}
 void EndLocalNativeMonitor(){++harness->unloads;}
 bool WaitUntilClearOrTimeout(int,const std::wstring& x64,const std::wstring& x86,bool need64,
     std::vector<GlassInstallUnlock::ModuleHolder>& rows,bool& failed,const std::atomic_bool* cancel,bool scanLocal){
   assert(scanLocal==harness->expectedLocal);assert(need64==harness->expected64);
   if(harness->failWatch){failed=true;return false;}
   rows=GlassInstallUnlock::CollectHolders(x64,x86,need64,failed,cancel);
   return !failed && rows.empty();
 }
}
bool IsProtectedProcessName(const wchar_t*){return false;}
class InstallEngine {
public:
 unsigned procedureMask_=0x2Fu;
 enum class HoldKind {None,Modules,Processes,MissingHelper,Settings}; enum class HoldAction {None,Retry,Unlock,ContinueRisk,Cancel};
 struct Labels {std::wstring unload=L"scan",forceUnload=L"force",unlockProcesses=L"process",nativeScanFailed=L"error";} labels_;
 SRWLOCK statusLock_; std::atomic_bool cancelRequested_{false},quietClose_{false},failed_{false};
 HoldKind holdKind_=HoldKind::None; std::atomic<HoldAction> holdAction_{HoldAction::None};
 std::atomic_bool holdRiskOnly_{false};
 bool HoldRiskOnly() const noexcept { return holdRiskOnly_.load(std::memory_order_acquire); }
 WizardUnlock::Activity unlockActivity_; Event gate; HANDLE holdGate_=&gate;
 std::wstring holdReport_,x64Dir_=L"x64",x86Dir_=L"x86"; bool scanNativeX64_=true,forceClean_=false;
 bool IsCancelRequested()const{return cancelRequested_.load(std::memory_order_acquire);}
 // Same observable the production engine exposes to the UI.
 HoldKind Current(){AcquireSRWLockExclusive(&statusLock_);auto k=holdKind_;ReleaseSRWLockExclusive(&statusLock_);return k;}
 bool UnlockAnimationVisible()const{return true;}
 void SyncUnlockAnimation(){}
 void SetFailure(const std::wstring&,unsigned){failed_.store(true);}
 int warnings=0;
 void AddFinishWarning(const std::wstring&,const std::wstring&){++warnings;}
 void SetStatus(const std::wstring&,int){}
 void SignalHold(HoldAction action) noexcept;
 bool ReleaseLockedModules() noexcept;
 HoldKind CurrentHold(){AcquireSRWLockExclusive(&statusLock_);auto k=holdKind_;ReleaseSRWLockExclusive(&statusLock_);return k;}
};
'''.replace("HEADER_PATH", header)
main = r'''
template<class F>void until(F predicate){
 auto deadline=std::chrono::steady_clock::now()+std::chrono::seconds(5);
 while(!predicate()){assert(std::chrono::steady_clock::now()<deadline);std::this_thread::yield();}
}
int main(){
 // Retry on the modules page = stage 1 only (force unload). The process stage
 // must NOT run from the same click: it belongs to the next page.
 for(auto action:{InstallEngine::HoldAction::Retry,InstallEngine::HoldAction::ContinueRisk,InstallEngine::HoldAction::Cancel}) {
   Harness h;h.retrySucceeds=true;h.failNativeLoad=false;harness=&h;InstallEngine e;bool result=false;
   std::thread worker([&]{result=e.ReleaseLockedModules();});
   until([&]{return e.Current()==InstallEngine::HoldKind::Modules;});
   e.SignalHold(action);worker.join();
   assert(result==(action!=InstallEngine::HoldAction::Cancel));
   assert(e.warnings==(action==InstallEngine::HoldAction::ContinueRisk?1:0));
   if(action==InstallEngine::HoldAction::Retry) {
     assert(h.forceCalls==1 && h.forceEntered);       // stage 1 ran exactly once
     assert(h.processCalls==0 && !h.processEntered);  // stage 2 only after its own page
   } else {
     assert(h.forceCalls==0 && h.processCalls==0);    // consent/decline touches nothing
   }
 }
 // The processes page runs stage 2 only, then rescans and finishes.
 {
   Harness h;h.retrySucceeds=false;harness=&h;InstallEngine e;bool result=false;
   std::thread worker([&]{result=e.ReleaseLockedModules();});
   until([&]{return e.Current()==InstallEngine::HoldKind::Modules;});
   assert(!e.HoldRiskOnly());                                   // stage 1 still on offer
   e.SignalHold(InstallEngine::HoldAction::Retry);              // stage 1
   until([&]{return e.Current()==InstallEngine::HoldKind::Processes;});
   assert(h.forceCalls==1 && h.processCalls==0);
   e.SignalHold(InstallEngine::HoldAction::Unlock);             // stage 2
   worker.join();
   assert(result && h.processCalls==1 && e.warnings==0);
 }
 // Scanner unavailable: neither stage may run; Retry only observes.
 for(int scenario:{0,1}) {
   Harness h;h.failNativeLoad=scenario==0;h.failWatch=scenario==1;harness=&h;InstallEngine e;bool result=false;
   std::thread worker([&]{result=e.ReleaseLockedModules();});
   until([&]{return e.Current()==InstallEngine::HoldKind::MissingHelper;});
   assert(!e.HoldRiskOnly()); // observing again stays the meaningful action
   e.SignalHold(InstallEngine::HoldAction::Retry);
   e.SignalHold(InstallEngine::HoldAction::ContinueRisk);worker.join();
   assert(result && !h.forceEntered && !h.processEntered && e.warnings==1);
 }
 // Already clean: nothing is touched.
 {
   Harness h;h.emptyInitially=true;harness=&h;InstallEngine e;
   assert(e.ReleaseLockedModules());assert(!h.forceEntered&&!h.processEntered);
 }
 // A held process that never frees up: the process page is offered twice, then
 // the modules page returns with "continue at risk" instead of looping.
 {
   Harness h;h.retrySucceeds.store(false);h.processSucceeds.store(false);harness=&h;InstallEngine e;bool result=false;
   std::thread worker([&]{result=e.ReleaseLockedModules();});
   until([&]{return e.Current()==InstallEngine::HoldKind::Modules;});
   e.SignalHold(InstallEngine::HoldAction::Retry);
   for(int round=0;round<2;++round){
     until([&]{return e.Current()==InstallEngine::HoldKind::Processes;});
     e.SignalHold(InstallEngine::HoldAction::Unlock);
   }
   until([&]{return e.Current()==InstallEngine::HoldKind::Modules;});
   assert(e.HoldRiskOnly()); // another "Retry" would change nothing
   e.SignalHold(InstallEngine::HoldAction::ContinueRisk);worker.join();
   assert(result && h.processCalls==2 && e.warnings==1);
 }
 for(unsigned mask:{1u,2u,4u,32u}) {
  Harness h;h.emptyInitially=true;harness=&h;
  h.expectedLocal=bool(mask&2u);h.expected64=bool(mask&1u);
  InstallEngine e;e.procedureMask_=mask;assert(e.ReleaseLockedModules());
  assert(h.loads==(h.expectedLocal?1:0));
 }
 std::cout<<"PASS: stage 1 = force unload on the modules page; stage 2 = stop/terminate on the processes page; both only after explicit consent; no hidden unload or kill\n";
}
'''

with tempfile.TemporaryDirectory(prefix="glass-unlock-test-") as directory:
    cpp = Path(directory) / "unlock.cpp"
    exe = Path(directory) / "unlock-test"
    cpp.write_text(prefix + signal + release + main, encoding="utf-8")
    compiler = os.environ.get("CXX", "g++")
    subprocess.run([compiler, "-std=c++17", "-g", "-fsanitize=address,undefined", "-fno-omit-frame-pointer",
                    "-pthread", str(cpp), "-o", str(exe)], check=True)
    subprocess.run([str(exe)], check=True)
