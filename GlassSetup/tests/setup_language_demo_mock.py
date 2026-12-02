"""Execute the production language entry/commit methods with fake Win32/WebView.

Both _DEBUG and release are compiled. This is not a Windows UI test.
"""
from pathlib import Path
import os
import subprocess
import tempfile

s=(Path(__file__).resolve().parents[1]/'src/main.cpp').read_text(encoding='utf-8')
def method(token):
    start=s.index(token); brace=s.index('{',start); depth=1; end=brace+1
    while depth:
        depth+=(s[end]=='{')-(s[end]=='}');end+=1
    return s[start:end]
methods='\n'.join(method(name) for name in (
    '[[nodiscard]] bool LanguagePreview()', '[[nodiscard]] bool LanguageNativePreview()',
    'void BeginInitialFlow()', 'void CompleteLanguageSelection()'))
prefix=r'''
#include <cassert>
#include <cwchar>
#include <iostream>
#include <string>
using LANGID=unsigned short;using HWND=int*;using LPARAM=long long;using WPARAM=unsigned long long;
using UINT=unsigned;using HRESULT=long;
constexpr bool FAILED(HRESULT h){return h<0;}
constexpr int LANG_RUSSIAN=25,LANG_ENGLISH=9,SUBLANG_DEFAULT=1,SUBLANG_ENGLISH_US=1;
constexpr LANGID MAKELANGID(int a,int b){return a|(b<<10);} constexpr int PRIMARYLANGID(LANGID a){return a&1023;}
constexpr unsigned WS_CLIPCHILDREN=1,WS_CLIPSIBLINGS=2,WS_EX_CONTROLPARENT=4,SS_CENTER=8,WS_GROUP=16,
 CBS_DROPDOWNLIST=32,WS_VSCROLL=64,WS_TABSTOP=128,BS_PUSHBUTTON=256;
constexpr int IDC_WEBHOST=100,CB_ADDSTRING=1,CB_SETCURSEL=2,WM_SETFONT=3,DM_SETDEFID=4,
 SW_SHOW=1,SW_SHOWNA=2,FALSE=0,TRUE=1,MB_OK=0,MB_ICONERROR=0,kLanguageWebTimer=9,kWebWaitTimeoutMs=10000;
LANGID gLanguage=MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US); bool gSavedSetupLanguage=false;
bool native=false,tour=false,accepted=false,runtime=true,saveOk=true,child=false;int probes=0,saves=0,acceptChecks=0,identityChecks=0,errors=0;
bool IsControllerChild(){return child;}
namespace InstallLog {void Line(const wchar_t*){} void LineFormat(const wchar_t*,...){}}
bool HasCommandLineSwitch(const wchar_t* name){return std::wstring(name)==L"--demo-native"?native:tour;}
std::wstring SetupLicenseIdentity(){++identityChecks;return L"identity";}
namespace Shared {namespace GlassInstallerLaunch {bool IsEulaAccepted(const wchar_t*){++acceptChecks;return accepted;}}}
bool SaveSetupLanguage(LANGID){++saves;return saveOk;}
void SetThreadUILanguage(LANGID){} void KillTimer(HWND,int){} int SetTimer(HWND,int,int,void*){return 1;}
void EnableWindow(HWND,int){} void ShowWindow(HWND,int){} void InvalidateRect(HWND,void*,int){}
void DestroyWindow(HWND){} void MessageBoxW(HWND,const wchar_t*,const wchar_t*,int){++errors;}
long long SendMessageW(HWND,int,WPARAM,LPARAM){return 0;}
bool IsWebView2RuntimeInstalled(){++probes;return runtime;}
namespace WizardTheme {void AttachButtonScope(HWND){} void DetachButtonScope(HWND){}}
namespace WizardAssets {constexpr wchar_t kLanguageDocumentUrl[]=L"language";}
struct Web {
 struct Events {void* context;void(*ready)(void*);void(*failure)(void*,HRESULT);void(*message)(void*,const std::wstring&);};
 int starts=0,closes=0;void Start(HWND,HWND,void*,bool,const wchar_t*,bool,Events,const wchar_t*){++starts;}
 void Close(){++closes;}void SetVisible(bool){} HRESULT PostJson(const wchar_t*){return 0;}
};
void* gInstance=nullptr;
struct Installer {
 static constexpr int kLanguageComboId=4922,kLanguageNextId=4923,kLanguageCancelId=4924;
 bool reuseLanguageWeb_=false;
 bool closing_=false,startupStarted_=false,languageActive_=false,languageWebPending_=false,languageWebReady_=false,languageConfirmPending_=false;
 LANGID languageChoice_=0;int calls=0,fallback=0,labels=0,fake=1; HWND window=&fake,languageHost_=nullptr,languageLabel_=nullptr,languageHint_=nullptr,
 languageCombo_=nullptr,languageNext_=nullptr,languageCancel_=nullptr;void* font_=nullptr;void* heading_=nullptr;void* small_=nullptr;Web web_;
 HWND Control(const wchar_t*,const wchar_t*,unsigned,int,unsigned=0){return &fake;}
 void ShowDeferredControllerWindow(){}
 void BeginStartup(){++calls;startupStarted_=true;}
 void LanguageWebFailure(){++fallback;languageWebPending_=false;}
 void LanguageWebReady(){} void LanguageWebMessage(const std::wstring&){} void UpdateLanguageLabels(){++labels;} void LayoutLanguage(){}
 // METHODS
};
void reset(){native=tour=accepted=child=false;runtime=saveOk=true;probes=saves=acceptChecks=identityChecks=errors=0;
 gSavedSetupLanguage=false;gLanguage=MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);}
'''
main=r'''
int main(){
#ifdef _DEBUG
 reset();native=true;accepted=true;gSavedSetupLanguage=true;
 Installer n;n.BeginInitialFlow();assert(n.languageActive_&&n.fallback==1&&n.web_.starts==0&&probes==0);
 assert(n.calls==0&&identityChecks==0&&acceptChecks==0);
 n.languageChoice_=MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT);n.CompleteLanguageSelection();
 assert(n.calls==1&&!n.languageActive_&&PRIMARYLANGID(gLanguage)==LANG_RUSSIAN&&saves==0);
 reset();tour=true;accepted=true;gSavedSetupLanguage=true;
 Installer t;t.BeginInitialFlow();assert(t.languageActive_&&t.web_.starts==1&&probes==1&&identityChecks==0&&acceptChecks==0);
 t.languageChoice_=MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT);t.CompleteLanguageSelection();
 assert(t.calls==1&&!t.languageActive_&&PRIMARYLANGID(gLanguage)==LANG_RUSSIAN&&saves==0);
 reset();tour=true;runtime=false;Installer f;f.BeginInitialFlow();
 assert(f.languageActive_&&f.fallback==1&&f.web_.starts==0&&probes==1);f.CompleteLanguageSelection();assert(f.calls==1&&saves==0);
 reset();native=tour=true;Installer both;both.BeginInitialFlow();assert(both.fallback==1&&probes==0&&both.web_.starts==0);
#else
 reset();native=tour=true;accepted=true;gSavedSetupLanguage=true;
 Installer release;release.BeginInitialFlow();assert(release.calls==1&&!release.languageActive_&&identityChecks==1&&acceptChecks==1);
#endif
 reset();accepted=true;gSavedSetupLanguage=true;Installer skip;skip.BeginInitialFlow();
 assert(skip.calls==1&&!skip.languageActive_&&identityChecks==1&&acceptChecks==1);
 reset();child=true;gSavedSetupLanguage=true;accepted=false;Installer inherited;inherited.BeginInitialFlow();
 assert(inherited.calls==1&&!inherited.languageActive_&&identityChecks==0&&acceptChecks==0&&saves==0);
 reset();child=true;gSavedSetupLanguage=false;Installer noSaved;noSaved.BeginInitialFlow();assert(noSaved.languageActive_&&noSaved.calls==0);
 reset();gSavedSetupLanguage=true;accepted=false;Installer first;first.BeginInitialFlow();
 assert(first.calls==0&&first.languageActive_&&first.web_.starts==1);
 saveOk=false;first.CompleteLanguageSelection();assert(first.calls==0&&first.languageActive_&&saves==1&&errors==1);
 saveOk=true;first.languageChoice_=MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT);first.CompleteLanguageSelection();
 assert(first.calls==1&&!first.languageActive_&&saves==2&&PRIMARYLANGID(gLanguage)==LANG_RUSSIAN&&gSavedSetupLanguage);
 reset();Installer reuse;reuse.BeginInitialFlow();reuse.languageWebReady_=true;reuse.CompleteLanguageSelection();
 assert(reuse.calls==1&&reuse.reuseLanguageWeb_&&reuse.web_.closes==0&&reuse.languageHost_!=nullptr);
 reset();runtime=false;Installer absent;absent.BeginInitialFlow();assert(absent.fallback==1&&absent.web_.starts==0);
 // A cancelled gate never invokes the commit: cancellation dispatch closes the window.
 assert(saves==0&&absent.calls==0);
 std::cout<<"PASS: real language gate/commit, preview mode isolation, native/WebView routing and release policy\n";
}
'''
with tempfile.TemporaryDirectory(prefix='glass-language-demo-') as d:
    src=Path(d)/'test.cpp';src.write_text(prefix.replace('// METHODS',methods)+'\n'+main,encoding='utf-8')
    for debug in (False,True):
        exe=Path(d)/('debug' if debug else 'release')
        cmd=[os.environ.get('CXX','g++'),'-std=c++17','-Wall','-Wextra','-Werror',str(src),'-o',str(exe)]
        if debug: cmd.append('-D_DEBUG')
        subprocess.run(cmd,check=True);subprocess.run([str(exe)],check=True)
assert 'LOWORD(w)==kLanguageCancelId || LOWORD(w)==IDCANCEL) RequestClose()' in s
