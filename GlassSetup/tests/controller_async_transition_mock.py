"""Run the actual UI/worker handoff methods under an intentionally blocked worker.

Portable fake window/COM/process APIs: not Win32/WebView2 acceptance.
"""
from pathlib import Path
import subprocess,tempfile
s=(Path(__file__).resolve().parents[1]/'src/main.cpp').read_text(encoding='utf-8')
def fn(token):
 a=s.index(token);b=s.index('{',a);depth=0
 for i in range(b,len(s)):
  depth+=(s[i]=='{')-(s[i]=='}')
  if not depth:return s[a:i+1]
 raise ValueError(token)
transition=fn('bool TransitionController(');complete=fn('void CompleteControllerTransition(')
cpp=r'''
#include <cassert>
#include <atomic>
#include <condition_variable>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
using HWND=int;using HRESULT=int;constexpr int kControllerPollTimer=11,kControllerTransitionComplete=13,COINIT_MULTITHREADED=0,IDS_ERR_CONTROLLER_PREPARE_PREFIX=7;
constexpr bool SUCCEEDED(HRESULT h){return h>=0;}
enum class ControllerTransition {Continue,Transferred,Cancelled,Failed};
std::mutex gateMutex;std::condition_variable cv;bool released=false;std::atomic_bool entered=false,posted=false;
bool timerOk=true;ControllerTransition workerResult=ControllerTransition::Continue;
int SetTimer(HWND,int,int,void*){return timerOk?1:0;}void KillTimer(HWND,int){}
int PostMessageW(HWND,int,int,int){posted=true;return 1;}HRESULT CoInitializeEx(void*,int){return 0;}void CoUninitialize(){}
namespace WizardTheme {void SetSystemCloseEnabled(HWND,bool){}}
namespace InstallLog {void LineFormat(const wchar_t*,...) {}}
ControllerTransition EnsureCurrentController(const std::wstring&,bool,const std::wstring&,std::wstring& error){
 entered=true;std::unique_lock<std::mutex> l(gateMutex);cv.wait(l,[]{return released;});
 if(workerResult==ControllerTransition::Failed)error=L"failure";return workerResult;
}
struct Installer {
 HWND window=1;bool closing_=false,maintenanceMode_=false,suppressFooterButtons_=false;
 bool controllerTransitionPending_=false,controllerTransitionReady_=false,controllerTransitionStopping_=false;
 std::thread controllerTransitionThread_;std::mutex controllerTransitionMutex_;
 ControllerTransition controllerTransitionResult_=ControllerTransition::Failed;std::wstring controllerTransitionError_,maintenanceFocusProduct_;
 int destroyed=0,errors=0,inspections=0,continuations=0,footer=0;
 void ConcealFooterForHandoff(){suppressFooterButtons_=true;}std::wstring Text(int){return L"prefix";}
 void ShowInstallError(const std::wstring&){++errors;}void DestroyWindow(HWND){++destroyed;}void ApplyFooterButtons(){++footer;}
 bool BeginProductInspection(){++inspections;return true;}void CompleteVersionCheck(){++continuations;}
 // TRANSITION
 // COMPLETE
};
void reset(ControllerTransition result){released=false;entered=posted=false;timerOk=true;workerResult=result;}
void run(ControllerTransition result){
 reset(result);Installer i;assert(i.TransitionController(L"verified"));
 while(!entered)std::this_thread::yield();
 assert(i.controllerTransitionPending_&&i.suppressFooterButtons_);i.CompleteControllerTransition();assert(!i.destroyed&&!i.inspections&&!i.errors);
 {std::lock_guard<std::mutex> lock(gateMutex);released=true;}cv.notify_all();while(!posted)std::this_thread::yield();
 i.CompleteControllerTransition();assert(!i.controllerTransitionPending_&&!i.suppressFooterButtons_);
 if(result==ControllerTransition::Continue)assert(i.inspections==1&&i.continuations==1&&i.footer==1&&!i.destroyed&&!i.errors);
 else if(result==ControllerTransition::Failed)assert(i.errors==1&&!i.destroyed&&!i.inspections);
 else assert(i.destroyed==1&&!i.errors&&!i.inspections);
 i.CompleteControllerTransition();
}
int main(){run(ControllerTransition::Continue);run(ControllerTransition::Transferred);run(ControllerTransition::Cancelled);run(ControllerTransition::Failed);
 reset(ControllerTransition::Continue);timerOk=false;Installer i;assert(i.TransitionController(L"x"));assert(i.errors==1&&!i.controllerTransitionPending_&&!i.controllerTransitionThread_.joinable());}
'''.replace('// TRANSITION',transition).replace('// COMPLETE',complete)
assert 'if (controllerTransitionPending_) return;' in fn('void CompleteVersionCheck(')
assert 'if (controllerTransitionPending_) return;' in fn('void RequestClose(')
assert 'controllerTransitionStopping_=true' in fn('void Cleanup(')
assert 'controllerTransitionThread_.join()' in fn('void JoinStartup(')
assert 'if (IsControllerChild()) { DestroyWindow(window); return; }' in fn('void CompleteStartupIfReady(')
assert 'selection_.platform64=selection_.platform32=selection_.glassSettings=selection_.openGlass=false' in fn('void CompleteStartupIfReady(')
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(cpp);exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-pthread','-Wall','-Wextra','-Werror','-Wno-misleading-indentation',str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True,timeout=10)
print('PASS: actual controller worker keeps UI path nonblocking; resume, cancel, errors and timer failure')
