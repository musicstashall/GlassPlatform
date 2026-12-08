"""Exercise Setup startup and embedded navigation with portable Win32 seams."""
import os
from pathlib import Path
import re
import subprocess
import tempfile

root = Path(__file__).resolve().parents[2]
main = (root/'GlassSetup/src/main.cpp').read_text(encoding='utf-8')
host = (root/'GlassSetup/src/WizardUi/WebHost.cpp').read_text(encoding='utf-8')
header = (root/'GlassSetup/src/WizardUi/WebHost.h').read_text(encoding='utf-8')


def fn(source, token):
    start = source.index(token)
    brace = source.index('{', start)
    depth = 0
    for part in re.finditer(r'"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'|//[^\n]*|/\*[\s\S]*?\*/|[{}]', source[brace:]):
        depth += (part[0] == '{') - (part[0] == '}')
        if depth == 0:
            return source[start:brace+part.end()]
    raise ValueError(token)


worker = fn(main, 'void StartupWorker(')
ack = fn(worker, 'if (!startupStop_.load(std::memory_order_acquire) && SUCCEEDED(com))')
assert worker.index('result.ok=SUCCEEDED(com)') < worker.index(ack) < worker.index('startupResult_=std::move(result)')
assert worker.count('FinalizeControllerStartup(') == ack.count('FinalizeControllerStartup(') == 2
complete = fn(main, 'void CompleteStartupIfReady(')
assert 'FinalizeControllerStartup(' not in complete
start = fn(main, 'void BeginStartup(')
assert 'IsWebView2RuntimeInstalled()' not in start and 'nativeStartupFallback_=true' not in start
assert 'if (!controllerLanguagePending_)' in start and 'PostWebViewInit();' in start
assert complete.index('controllerStartupAccepted_=true;') < complete.index('BeginLanguageSelection();')
assert 'if (IsControllerChild()) { DestroyWindow(window); return; }' in start
create = fn(main, 'bool Create(int show)')
assert 'WS_VISIBLE' not in create
assert 'controllerWindowDeferred_=IsControllerChild();' in create
assert 'if (!controllerWindowDeferred_) ShowWindow(window, show);' in create
assert 'if (!controllerWindowDeferred_) UpdateWindow(window);' in create
initialize = fn(main, 'void InitializeWebView()')
assert 'web_.NavigateSetupDocument' in initialize and 'web_.Start(' in initialize
assert 'if (FAILED(hr)) { web_.Close(); WebFailure(hr); return; }' in initialize
assert 'Checking your system and installed components' not in fn(main, 'void RenderContent(')
html=(root/'GlassSetup/res/slideshow.html').read_text(encoding='utf-8')
assert 'setup-loading-message' not in html and 'Проверяем систему и установленные компоненты' not in html
show=fn(main,'void ShowDeferredControllerWindow(')
assert show.index('RedrawWindow(')<show.index('ShowWindow(')<show.rindex('RedrawWindow(')
assert 'PaintFooterBackground(dc);' in main.split('case WM_ERASEBKGND:',1)[1].split('return 1;',1)[0]
footer=fn(main,'void ApplyFooterButtons(')
cancel_visible=footer.split('const bool cancelVisible=',1)[1].split(';',1)[0]
assert 'handoff' not in cancel_visible and 'Page::Checking' not in cancel_visible
assert 'EnableWindow(cancel_,cancelVisible && !controllerTransitionPending_ && !checkingClosePending_' in footer
close=fn(main,'void RequestClose(')
assert close.index('inspectStop_.store')<close.index('CompleteCheckingClose();')<close.rindex('DestroyWindow(')
assert 'CancelSynchronousIo(handle)' in fn(main,'bool InterruptCheckingWorker(')
assert 'if (!inspectionPending && !versionPending)' in fn(main,'void CompleteCheckingClose(')
assert 'reuseLanguageWeb_ || !StartupLoading()' in fn(main, 'void ShowContentControls(')
join = fn(main, 'void JoinStartup(')
assert join.index('banner_.reset();') < join.index('bannerStream_.Reset();')
assert main.index('gInstaller.JoinStartup();') < main.index('Gdiplus::GdiplusShutdown(')

sync = fn(main, 'void SyncWebViewState(').split('const auto unlock=')[0] + '}'
# The unlock-animation resync is a separate method with its own coverage
# (module_release_contract / engine_unlock_mock): stub only that method here so
# this test keeps pinning the continuation logic with the real call in place.
assert 'SyncUnlockAnimation();' in sync
ids = ', '.join(sorted(set(re.findall(r'\bIDS_[A-Z0-9_]+\b', complete + sync))))
methods = '\n'.join(fn(main, name) for name in (
    'void PostWebViewInit(', '[[nodiscard]] bool StartupLoading(', 'void ShowDeferredControllerWindow(',
    'void ShowReadyControllerWindow(', 'void OnWebReady(', 'void CompleteWebViewStartup(', 'void WebFailure(',
))
source = r'''
#include <atomic>
#include <cassert>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>
using HRESULT=long;
using UINT=unsigned;
constexpr HRESULT S_OK=0,E_FAIL=-1,E_OUTOFMEMORY=-2;
bool FAILED(HRESULT hr){return hr<0;}
bool SUCCEEDED(HRESULT hr){return !FAILED(hr);}
HRESULT HRESULT_FROM_WIN32(int error){return -error;}
constexpr int SW_SHOW=5,SW_HIDE=0,kControllerWebTimer=10,kStartupPollTimer=5,kFadeTimer=2,
    kInitWebView=11,kWebWaitTimer=8,kWebWaitTimeoutMs=10000,ERROR_TIMEOUT=1460;
constexpr int LANG_RUSSIAN=25,gLanguage=LANG_RUSSIAN;
int PRIMARYLANGID(int lang){return lang;}
enum : UINT { @IDS@ };
std::wstring Text(int){return L"label";}
std::wstring JsStringLiteral(const std::wstring& value){return L"\""+value+L"\"";}
namespace WizardAssets {std::wstring DocumentUrl(bool ru){return ru?L"fixed?lang=ru":L"fixed?lang=en";}}
namespace InstallLog {void Line(const wchar_t*){} template<class... T> void LineFormat(const wchar_t*,T...) {}}
namespace GlassInstallMsi {
 constexpr int kProductSymbolsX64=20,kProductSymbolsX86=21;

 constexpr int kProductSettingsX64=1,kProductSettingsX86=2,kProductOpenGlassResourcesX64=3;
 bool IsProductInstalled(int){return false;}
}
struct FakeWeb {
 std::wstring url;
 HRESULT result=S_OK;
 HRESULT Navigate(const wchar_t* s){url=s;return result;}
};
struct WebHost {
 struct Events {int token;};
 struct Session {bool active=true;FakeWeb* web=nullptr;void* controller=nullptr;std::wstring document;Events events{};};
 std::shared_ptr<Session> session_;
 mutable std::vector<std::wstring> messages;
 bool visible=false;
 int closes=0;
 HRESULT NavigateSetupDocument(bool russian,Events events) noexcept;
 HRESULT PostJson(const wchar_t* json) const {messages.emplace_back(json);return S_OK;}
 void SetVisible(bool value){visible=value;}
 void Close(){++closes;visible=false;}
};
@NAV@
@WEB_STATE@
@SEND_INIT@
@SEND_STATE@
struct Window {
 int shows=0,updates=0,closed=0,posts=0;
 bool timer=false,timerOk=true,postOk=true;
};
void ShowWindow(Window* w,int command){if(command==SW_SHOW){assert(!w->closed);++w->shows;}}
constexpr unsigned RDW_INVALIDATE=1,RDW_ERASE=2,RDW_UPDATENOW=4,RDW_ALLCHILDREN=8;
void RedrawWindow(Window* w,void*,void*,unsigned flags){assert(flags==15);++w->updates;}
void DestroyWindow(Window* w){assert(!w->shows);++w->closed;}
void KillTimer(Window* w,int id){if(id==kControllerWebTimer)w->timer=false;}
bool SetTimer(Window* w,int id,int ms,void*){
 assert(id==kControllerWebTimer && ms==kWebWaitTimeoutMs);
 return w->timer=w->timerOk;
}
bool PostMessageW(Window* w,int msg,int,int){assert(msg==kInitWebView && w->timer);++w->posts;return w->postOk;}
int GetLastError(){return 1;}
void SetWindowTextW(Window*,const wchar_t*){}
struct Selection {bool symbols64=false,symbols32=false;
 bool independentSettings=false,settings64=false,settings32=false,openGlassResources=false,
     platform64=false,platform32=false,openGlass=false,secureUxTheme=false;
 void SyncSettings(bool){}
};
struct StartupResult {
 bool ok=false,runtimeInstalled=true,os64=false;
 std::wstring platformVersion,eulaText,openGlassDir;
 Selection installed;
 int secureUxThemeState=0,openGlass=0;
};
enum class Page { Welcome, Components, Certificate };
struct Installer {
 Window top,surface;
 Window* window=&top;
 Window* webHost_=&surface;
 Window* eula_=nullptr;
 bool child=true,controllerWindowDeferred_=true,controllerStartupAccepted_=false,closing_=false,
     webReady_=false,webBridgeReady_=false,webDocumentReady_=false,reuseLanguageWeb_=false,
     nativeStartupFallback_=false,webInitPosted_=false,webStartupExpected_=false,transitioning_=false,
     startupPending_=true,startupReady_=false,versionCheckAwaitingWeb_=false,controlsReady_=true,
      maintenanceMode_=false,controllerLanguagePending_=false,languageActive_=false,bootstrapRuntimeIfWebFails_=false;
 HRESULT webError_=S_OK;
 WebHost web_;
 WebState webState_;
 std::mutex startupMutex_;
 std::thread startupThread_;
 StartupResult startupResult_;
 std::atomic<bool> startupStop_{false};
 Selection installedSelection_,selection_;
 Page page_=Page::Welcome;
 std::wstring platformVersion_,eulaText_,openGlassStartupDir_,maintenanceFocusProduct_;
 int secureUxThemeState_=0,openGlassStartup_=0,errors=0,ackCalls=0;
 bool ackOk=true;
 struct {bool modify=false;std::wstring productCode;} launchCmd_;
 bool IsControllerChild(){return child;}
 bool NativeDemo(){return false;}
 bool SimulationBuild(){return false;}
 bool MaintenanceProductAbsent(const std::wstring&){return false;}
 bool AuthorizeMaintenanceModifyLaunch(){return false;}
 void ClampSecureUxThemeSelection(){}
 void ContinueVersionCheck(){}
  int runtimeInstalls=0;
  void StartRuntimeInstallation(){++runtimeInstalls;}
  void BeginLanguageSelection(){assert(controllerStartupAccepted_&&startupReady_);languageActive_=true;}
 void ShowInstallError(const std::wstring&){++errors;}
 void InvalidateContent(){}
 void UpdateErrorPulseTimer(){}
 void ReconcileDownloads(){}
 void SyncUnlockAnimation(){}
 void UpdateNextText(){}
 void ResumeVersionCheckAfterWeb(){}
 void ShowContentControls(){web_.SetVisible(webReady_);}
 void SetPage(Page value){page_=value;ShowContentControls();}
 bool FinalizeControllerStartup(bool ok){++ackCalls;assert(ok || !child);return ackOk;}
 int GetCurrentProcessId(){return 1;}
 bool FinishWorker(bool ok,HRESULT com=S_OK){
    StartupResult result;
    result.ok=ok;
    @ACK@
    return result.ok;
 }
 void DeliverResult(bool ok,bool runtime=true){
    startupResult_.ok=ok;startupResult_.runtimeInstalled=runtime;startupResult_.eulaText=L"localized EULA and GPL";
    startupReady_=true;CompleteStartupIfReady();
 }
 HRESULT HandleReadyMessage(const std::wstring& message){@BRIDGE@ return E_FAIL;}
 int Timer(int w){@TIMEOUT@ return -1;}
 @METHODS@
 @COMPLETE@
 @SYNC@
};
int main(){
 WebHost host;
 assert(host.NavigateSetupDocument(true,{1})==E_FAIL);
 host.session_=std::make_shared<WebHost::Session>();FakeWeb web;
 host.session_->web=&web;host.session_->controller=&web;
 assert(host.NavigateSetupDocument(true,{7})==S_OK && web.url==L"fixed?lang=ru" && host.session_->events.token==7);
 assert(host.NavigateSetupDocument(false,{8})==S_OK && web.url==L"fixed?lang=en" && host.session_->events.token==8);
 host.session_->active=false;
 assert(host.NavigateSetupDocument(true,{9})==E_FAIL && web.url==L"fixed?lang=en");

 Installer doneFirst;
 doneFirst.PostWebViewInit();
 assert(doneFirst.top.timer && !doneFirst.top.shows);
 doneFirst.webState_.SendInit(doneFirst.web_,L"stale init");
 doneFirst.webState_.SendState(doneFirst.web_,L"cached state");
 doneFirst.web_.messages.clear();
 assert(doneFirst.FinishWorker(true) && doneFirst.ackCalls==1 && !doneFirst.webReady_);
 doneFirst.DeliverResult(true);
 assert(doneFirst.controllerStartupAccepted_ && !doneFirst.top.shows && doneFirst.top.timer);
 assert(doneFirst.top.posts==1 && doneFirst.webState_.NeedsInit() && doneFirst.web_.messages.empty());
 doneFirst.OnWebReady();
 assert(!doneFirst.webReady_ && !doneFirst.web_.visible && !doneFirst.top.shows && doneFirst.top.timer);
 doneFirst.HandleReadyMessage(L"ready");
 assert(doneFirst.web_.visible && doneFirst.top.shows==1 && doneFirst.top.updates==2 && !doneFirst.top.timer);
 assert(doneFirst.web_.messages.size()==1);
 const std::wstring init=doneFirst.web_.messages.front();
 assert(init.find(L"\"type\":\"init\"")!=std::wstring::npos);
 assert(init.find(L"\"locale\":\"ru\"")!=std::wstring::npos);
 assert(init.find(L"\"eula\":\"localized EULA and GPL\"")!=std::wstring::npos);
 doneFirst.webState_.SendState(doneFirst.web_,L"cached state");
 assert(doneFirst.web_.messages.size()==2);
 doneFirst.OnWebReady();doneFirst.HandleReadyMessage(L"ready");doneFirst.CompleteStartupIfReady();
 assert(doneFirst.top.shows==1 && doneFirst.ackCalls==1 && doneFirst.web_.messages.size()==2);

 Installer webFirst;
 webFirst.PostWebViewInit();webFirst.HandleReadyMessage(L"ready");
 assert(!webFirst.webReady_ && !webFirst.web_.visible && webFirst.top.timer);
 webFirst.OnWebReady();
 assert(webFirst.webReady_ && webFirst.web_.visible && !webFirst.top.shows && !webFirst.top.timer);
 assert(webFirst.web_.messages.size()==1 && webFirst.web_.messages.front()==L"{\"type\":\"setup-loading\",\"locale\":\"ru\"}");
 assert(webFirst.webState_.NeedsInit());
 webFirst.DeliverResult(webFirst.FinishWorker(true));
 assert(webFirst.top.shows==1 && webFirst.ackCalls==1 && webFirst.web_.messages.size()==2);
 assert(webFirst.web_.messages.back()==init);

 Installer timeout;
 timeout.PostWebViewInit();timeout.OnWebReady();timeout.Timer(kControllerWebTimer);
 assert(timeout.web_.closes==1 && timeout.nativeStartupFallback_ && !timeout.top.timer);
 assert(!timeout.webDocumentReady_ && !timeout.webBridgeReady_ && !timeout.top.shows);
 timeout.DeliverResult(timeout.FinishWorker(true));assert(timeout.top.shows==1 && timeout.ackCalls==1);
 Installer acceptedThenFailed;
 acceptedThenFailed.PostWebViewInit();
 acceptedThenFailed.DeliverResult(acceptedThenFailed.FinishWorker(true));
 assert(!acceptedThenFailed.top.shows);
 acceptedThenFailed.WebFailure(E_FAIL);
 assert(acceptedThenFailed.nativeStartupFallback_ && !acceptedThenFailed.web_.visible);
 assert(acceptedThenFailed.top.shows==1 && !acceptedThenFailed.top.timer && acceptedThenFailed.ackCalls==1);
 Installer mainWindow;
 mainWindow.child=mainWindow.controllerWindowDeferred_=false;
 mainWindow.PostWebViewInit();assert(mainWindow.top.timer);
 mainWindow.HandleReadyMessage(L"ready");mainWindow.Timer(kControllerWebTimer);
 assert(mainWindow.web_.closes==1 && mainWindow.nativeStartupFallback_ && !mainWindow.webBridgeReady_);
 Installer absent;
  absent.PostWebViewInit();
  absent.DeliverResult(absent.FinishWorker(true),false);
  assert(absent.top.shows==0 && absent.top.posts==1 && absent.runtimeInstalls==0);
  absent.versionCheckAwaitingWeb_=true;absent.WebFailure(E_FAIL);
  assert(absent.top.shows==1 && absent.runtimeInstalls==1);
  Installer newVersion;
  newVersion.controllerLanguagePending_=true;
  newVersion.DeliverResult(newVersion.FinishWorker(true));
  assert(newVersion.ackCalls==1&&newVersion.languageActive_&&newVersion.startupPending_&&newVersion.top.posts==0);
  newVersion.CompleteStartupIfReady();assert(newVersion.startupReady_);
  newVersion.languageActive_=false;newVersion.PostWebViewInit();newVersion.CompleteStartupIfReady();
  assert(!newVersion.startupPending_&&newVersion.top.posts==1&&newVersion.ackCalls==1);
 Installer timerError;
 timerError.top.timerOk=false;timerError.PostWebViewInit();
 assert(timerError.nativeStartupFallback_ && timerError.top.posts==0 && timerError.top.shows==0);
 Installer postError;
 postError.top.postOk=false;postError.PostWebViewInit();
 assert(postError.nativeStartupFallback_ && !postError.top.timer && postError.top.shows==0);

 Installer refused;
 refused.PostWebViewInit();refused.OnWebReady();refused.HandleReadyMessage(L"ready");
 refused.ackOk=false;
 refused.DeliverResult(refused.FinishWorker(true));
 assert(refused.ackCalls==1 && refused.top.closed==1 && !refused.top.shows && !refused.controllerStartupAccepted_);
 Installer failed;
 failed.PostWebViewInit();failed.Timer(kControllerWebTimer);
 failed.DeliverResult(failed.FinishWorker(false));
 assert(failed.ackCalls==0 && failed.top.closed==1 && !failed.top.shows && !failed.controllerStartupAccepted_);
 Installer stopped;
 stopped.startupStop_=true;
 assert(!stopped.FinishWorker(false) && stopped.ackCalls==0);
 Installer comFailed;
 assert(!comFailed.FinishWorker(false,E_FAIL) && comFailed.ackCalls==0);
}
'''
for name, snippet in {
    'IDS': ids, 'NAV': fn(host, 'HRESULT WebHost::NavigateSetupDocument('),
    'WEB_STATE': fn(header, 'class WebState final') + ';',
    'SEND_INIT': fn(host, 'bool WebState::SendInit('), 'SEND_STATE': fn(host, 'void WebState::SendState('),
    'ACK': ack, 'BRIDGE': fn(main, 'if (message==L"ready")'),
    'TIMEOUT': fn(main, 'if(w==kControllerWebTimer)'),
    'METHODS': methods, 'COMPLETE': complete, 'SYNC': sync,
}.items():
    source = source.replace(f'@{name}@', snippet)

with tempfile.TemporaryDirectory(prefix='glass-webview-continuity-') as tmp:
    cpp = Path(tmp)/'test.cpp'
    exe = Path(tmp)/('test.exe' if os.name == 'nt' else 'test')
    cpp.write_text(source, encoding='utf-8')
    subprocess.run([os.environ.get('CXX', 'g++'), '-std=c++17', '-Wall', '-Wextra', '-Werror',
                    str(cpp), '-o', str(exe)], check=True)
    subprocess.run([str(exe)], check=True)
print('PASS: restricted navigation, independent cache ACK, child visibility, timeout/fallback and EULA init reset')
