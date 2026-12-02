"""Execute WebHost navigation and deferred-window helpers with portable Win32 seams.

These are not WebView2 or Windows UI acceptance tests.
"""
from pathlib import Path
import subprocess,tempfile
root=Path(__file__).resolve().parents[2]
main=(root/'GlassSetup/src/main.cpp').read_text(encoding='utf-8')
host=(root/'GlassSetup/src/WizardUi/WebHost.cpp').read_text(encoding='utf-8')
def fn(source,token):
 a=source.index(token);b=source.index('{',a);d=0
 for i in range(b,len(source)):
  d+=(source[i]=='{')-(source[i]=='}')
  if d==0:return source[a:i+1]
 raise ValueError(token)
nav=fn(host,'HRESULT WebHost::NavigateSetupDocument(')
show=fn(main,'void ShowDeferredControllerWindow(')
ready=fn(main,'void ShowReadyControllerWindow(')
source=r'''
#include <cassert>
#include <memory>
#include <string>
#include <utility>
using HRESULT=long;constexpr HRESULT E_FAIL=-1,E_OUTOFMEMORY=-2;constexpr int SW_SHOWNOACTIVATE=4,kControllerWebTimer=10;
namespace InstallLog {void Line(const wchar_t*){}}
namespace WizardAssets {std::wstring DocumentUrl(bool ru){return ru?L"fixed?lang=ru":L"fixed?lang=en";}}
struct FakeWeb {std::wstring url;HRESULT result=0;HRESULT Navigate(const wchar_t* s){url=s;return result;}};
struct WebHost {
 struct Events {int token;};
 struct Session {bool active=true;FakeWeb* web=nullptr;void* controller=nullptr;std::wstring document;Events events{};};
 std::shared_ptr<Session> session_;
 HRESULT NavigateSetupDocument(bool russian,Events events) noexcept;
};
// NAV
int shows=0,kills=0;void ShowWindow(int,int){++shows;}void KillTimer(int,int){++kills;}
struct Installer {bool controllerWindowDeferred_=false,webReady_=false,webBridgeReady_=false;int window=1;
// SHOW
// READY
};
int main(){
 WebHost host;assert(host.NavigateSetupDocument(true,{1})==E_FAIL);
 host.session_=std::make_shared<WebHost::Session>();FakeWeb web;
 host.session_->web=&web;host.session_->controller=&web;
 assert(host.NavigateSetupDocument(true,{7})==0&&web.url==L"fixed?lang=ru"&&host.session_->events.token==7);
 assert(host.NavigateSetupDocument(false,{8})==0&&web.url==L"fixed?lang=en"&&host.session_->events.token==8);
 host.session_->active=false;assert(host.NavigateSetupDocument(true,{9})==E_FAIL&&web.url==L"fixed?lang=en");
 Installer child;child.controllerWindowDeferred_=true;child.webReady_=true;child.ShowReadyControllerWindow();assert(shows==0);
 child.webBridgeReady_=true;child.ShowReadyControllerWindow();assert(shows==1&&kills==1&&!child.controllerWindowDeferred_);
 child.ShowReadyControllerWindow();assert(shows==1&&kills==1);
 Installer fallback;fallback.controllerWindowDeferred_=true;fallback.ShowDeferredControllerWindow();assert(shows==2&&kills==2);
}
'''.replace('// NAV',nav).replace('// SHOW',show).replace('// READY',ready)
complete=fn(main,'void CompleteStartupIfReady(')
assert complete.index('controllerWindowDeferred_') < complete.index('FinalizeControllerStartup(true)')
assert '(!webReady_ || !webBridgeReady_)' in complete
start=fn(main,'void BeginStartup(')
assert 'kControllerWebTimer,kWebWaitTimeoutMs' in start
assert 'reuseLanguageWeb_ || IsWebView2RuntimeInstalled()' in start
assert 'nativeStartupFallback_=true; ShowDeferredControllerWindow()' in start
create=fn(main,'bool Create(int show)')
assert 'controllerWindowDeferred_=IsControllerChild() && inheritPosition' in create
assert 'if (!controllerWindowDeferred_) ShowWindow(window, show);' in create
initialize=fn(main,'void InitializeWebView()')
assert 'web_.NavigateSetupDocument' in initialize and 'web_.Start(' in initialize
assert 'if (FAILED(hr)) { web_.Close(); WebFailure(hr); return; }' in initialize
webready=fn(main,'void OnWebReady(')
assert webready.index('ShowContentControls();') < webready.index('ShowReadyControllerWindow();')
assert webready.index('SyncWebViewState();') < webready.index('ShowReadyControllerWindow();')
failure=fn(main,'void WebFailure(')
assert 'nativeStartupFallback_=true' in failure and 'ShowDeferredControllerWindow()' in failure
assert 'if(w==kControllerWebTimer)' in main and 'web_.Close(); WebFailure(HRESULT_FROM_WIN32(ERROR_TIMEOUT)); CompleteStartupIfReady();' in main
assert 'versionCheckAwaitingWeb_ && !webReady_' in main and 'web_.Close(); WebFailure(HRESULT_FROM_WIN32(ERROR_TIMEOUT));' in main
assert 'if (StartupLoading() && !webReady_ && nativeStartupFallback_)' in fn(main,'void RenderContent(')
assert 'reuseLanguageWeb_ || !StartupLoading()' in fn(main,'void ShowContentControls(')
with tempfile.TemporaryDirectory() as tmp:
 p=Path(tmp)/'test.cpp';p.write_text(source);exe=Path(tmp)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror',str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
print('PASS: restricted document navigation, deferred child display, startup ACK gating and bounded fallback (mock seams)')
