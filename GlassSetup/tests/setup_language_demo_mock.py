"""Execute the production language entry/commit methods with fake Win32/WebView.

Both _DEBUG and release are compiled. This is not a Windows UI test.
"""
from pathlib import Path
import os
import re
import subprocess
import tempfile

s=(Path(__file__).resolve().parents[1]/'src/main.cpp').read_text(encoding='utf-8')
def method(token):
    start=s.index(token)
    brace=s.index('{',start)
    depth=0
    for part in re.finditer(r'"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'|//[^\n]*|/\*[\s\S]*?\*/|[{}]', s[brace:]):
        depth+=(part[0]=='{')-(part[0]=='}')
        if depth==0:
            return s[start:brace+part.end()]
    raise ValueError(token)
methods='\n'.join(method(name) for name in (
    '[[nodiscard]] bool LanguagePreview()', '[[nodiscard]] bool LanguageNativePreview()',
    'void BeginInitialFlow()', 'void BeginLanguageSelection()', 'void CompleteLanguageSelection()', 'void LanguageWebReady()',
    'void LanguageWebMessage(', 'void SubmitLanguage()'))
startup=method('void BeginStartup()')
assert 'const bool themed=themeDetoursInstalled_;' in startup
assert 'StartupWorker(target,themed,slowStartup);' in startup
controls=method('void InitializeControls()')
assert 'webHost_ = reuseLanguageWeb_ ? languageHost_ : Control(' in controls
assert 'if (reuseLanguageWeb_) languageHost_=nullptr;' in controls
prefix=r'''
#include <algorithm>
#include <array>
#include <cassert>
#include <cwchar>
#include <iostream>
#include <string>
#include <vector>
using LANGID=unsigned short;using HWND=int*;using LPARAM=long long;using WPARAM=unsigned long long;
using UINT=unsigned;using HRESULT=long;
constexpr int LANG_RUSSIAN=25,LANG_ENGLISH=9,SUBLANG_DEFAULT=1,SUBLANG_ENGLISH_US=1;
 constexpr LANGID MAKELANGID(int a,int b){return static_cast<LANGID>(a|(b<<10));} constexpr int PRIMARYLANGID(LANGID a){return a&1023;}
constexpr unsigned WS_CLIPCHILDREN=1,WS_CLIPSIBLINGS=2,WS_EX_CONTROLPARENT=4,SS_CENTER=8,WS_GROUP=16,
 CBS_DROPDOWNLIST=32,WS_VSCROLL=64,WS_TABSTOP=128,BS_PUSHBUTTON=256;
constexpr int IDC_WEBHOST=100,CB_ADDSTRING=1,CB_SETCURSEL=2,WM_SETFONT=3,DM_SETDEFID=4,
 SW_SHOW=1,SW_SHOWNA=2,FALSE=0,TRUE=1,MB_OK=0,MB_ICONERROR=0,kLanguageWebTimer=9,kWebWaitTimeoutMs=10000,kLanguageConfirm=10;
 LANGID gLanguage=MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US), savedLanguage=0, threadLanguage=0;
 bool gSavedSetupLanguage=false;
 bool native=false,tour=false,accepted=false,runtime=true,saveOk=true,child=false,themeOk=true;
 int probes=0,saves=0,acceptChecks=0,identityChecks=0,errors=0,themeInstalls=0,confirmPosts=0;
 std::vector<HWND> destroyed;
 bool FAILED(HRESULT hr){return hr<0;}
 bool IsControllerChild(){assert(themeInstalls==1);return child;}
 namespace InstallLog {void Line(const wchar_t*){}}
 bool HasCommandLineSwitch(const wchar_t* name){return std::wstring(name)==L"--demo-native"?native:tour;}
 std::wstring SetupLicenseIdentity(){assert(themeInstalls==1);++identityChecks;return L"identity";}
 namespace Shared {namespace GlassInstallerLaunch {bool IsEulaAccepted(const wchar_t*){++acceptChecks;return accepted;}}}
 bool SaveSetupLanguage(LANGID language){++saves;if(saveOk)savedLanguage=language;return saveOk;}
 void SetThreadUILanguage(LANGID language){threadLanguage=language;}
 void KillTimer(HWND,int){} int SetTimer(HWND,int,int,void*){return 1;}
 bool PostMessageW(HWND,int msg,WPARAM,LPARAM){assert(msg==kLanguageConfirm);++confirmPosts;return true;}
 void EnableWindow(HWND,int){} void ShowWindow(HWND,int){} void InvalidateRect(HWND,void*,int){}
 void DestroyWindow(HWND control){destroyed.push_back(control);}
 void MessageBoxW(HWND,const wchar_t*,const wchar_t*,int){++errors;}
 long long SendMessageW(HWND,int,WPARAM,LPARAM){return 0;}
 std::wstring confirmedIdentity;
 bool SetupLanguageConfirmed(const std::wstring& identity){return gSavedSetupLanguage&&confirmedIdentity==identity;}
 bool MarkSetupLanguageConfirmed(const std::wstring& identity){confirmedIdentity=identity;return true;}
 constexpr int IDR_EULA=0,IDR_GPL=1,IDS_GPL_APPENDIX=2;
 int Resource(int id,int=0){return id;}
 std::wstring Utf8(int){return L"license";} std::wstring Text(int){return L"appendix";}
 namespace WizardTheme {
 bool InstallDetours(){++themeInstalls;return themeOk;}
 void AttachButtonScope(HWND){assert(themeInstalls==1);}
 void DetachButtonScope(HWND){}
 }
namespace WizardAssets {constexpr wchar_t kLanguageDocumentUrl[]=L"language";}
struct Web {
 struct Events {void* context;void(*ready)(void*);void(*failure)(void*,HRESULT);void(*message)(void*,const std::wstring&);};
 int starts=0,closes=0;bool visible=false;Events events{};std::vector<std::wstring> messages;
 void Start(HWND,HWND,void*,bool,const wchar_t*,bool,Events callbacks,const wchar_t*){++starts;events=callbacks;}
 void Close(){++closes;visible=false;}void SetVisible(bool value){visible=value;}
 HRESULT PostJson(const wchar_t* json){messages.emplace_back(json);return 0;}
 void Focus(){}
};
void* gInstance=nullptr;
struct Installer {
 static constexpr int kLanguageComboId=4922,kLanguageNextId=4923,kLanguageCancelId=4924;
   bool reuseLanguageWeb_=false,themeDetoursInstalled_=false,controllerStartupAccepted_=false,controllerLanguagePending_=false;
   std::wstring setupIdentity_;
   struct {std::wstring eulaText;} startupResult_;
   void ShowDeferredControllerWindow(){} void InitializeControls(){} void PostWebViewInit(){} void CompleteStartupIfReady(){}
  bool closing_=false,startupStarted_=false,languageActive_=false,languageWebPending_=false,languageWebReady_=false,languageConfirmPending_=false;
  LANGID languageChoice_=0;int calls=0,fallback=0,labels=0,fake=1,controlCount=0;std::array<int,6> handles{};
  HWND window=&fake,languageHost_=nullptr,languageLabel_=nullptr,languageHint_=nullptr,
  languageCombo_=nullptr,languageNext_=nullptr,languageCancel_=nullptr;void* font_=nullptr;void* heading_=nullptr;void* small_=nullptr;Web web_;
  HWND Control(const wchar_t*,const wchar_t*,unsigned,int,unsigned=0){assert(themeInstalls==1);return &handles.at(controlCount++);}
  void BeginStartup(){assert(themeInstalls==1 && themeDetoursInstalled_==themeOk);++calls;startupStarted_=true;}
  void LanguageWebFailure(){++fallback;languageWebPending_=false;}
  void UpdateLanguageLabels(){++labels;} void LayoutLanguage(){}
 // METHODS
};
  void reset(){native=tour=accepted=child=false;runtime=saveOk=themeOk=true;confirmedIdentity.clear();
  probes=saves=acceptChecks=identityChecks=errors=themeInstalls=confirmPosts=0;
  savedLanguage=threadLanguage=0;destroyed.clear();
  gSavedSetupLanguage=false;gLanguage=MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);}
'''
main=r'''
int main(){
#ifdef _DEBUG
 reset();native=true;accepted=true;gSavedSetupLanguage=true;
 Installer n;n.BeginInitialFlow();assert(n.languageActive_&&n.fallback==1&&n.web_.starts==0&&probes==0);
  assert(n.calls==0&&identityChecks==1&&acceptChecks==0);
 n.languageChoice_=MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT);n.CompleteLanguageSelection();
 assert(n.calls==1&&!n.languageActive_&&PRIMARYLANGID(gLanguage)==LANG_RUSSIAN&&saves==0);
 reset();tour=true;accepted=true;gSavedSetupLanguage=true;
  Installer t;t.BeginInitialFlow();assert(t.languageActive_&&t.web_.starts==1&&probes==0&&identityChecks==1&&acceptChecks==0);
 t.languageChoice_=MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT);t.CompleteLanguageSelection();
 assert(t.calls==1&&!t.languageActive_&&PRIMARYLANGID(gLanguage)==LANG_RUSSIAN&&saves==0);
 reset();tour=true;runtime=false;Installer f;f.BeginInitialFlow();
  assert(f.languageActive_&&f.fallback==0&&f.web_.starts==1&&probes==0);f.web_.events.failure(f.web_.events.context,-1);f.CompleteLanguageSelection();assert(f.calls==1&&saves==0);
 reset();native=tour=true;Installer both;both.BeginInitialFlow();assert(both.fallback==1&&probes==0&&both.web_.starts==0);
#else
  reset();native=tour=true;accepted=true;gSavedSetupLanguage=true;confirmedIdentity=L"identity";
 Installer release;release.BeginInitialFlow();assert(release.calls==1&&!release.languageActive_&&identityChecks==1&&acceptChecks==1);
#endif
  reset();accepted=true;gSavedSetupLanguage=true;confirmedIdentity=L"identity";Installer skip;skip.BeginInitialFlow();
 assert(skip.calls==1&&!skip.languageActive_&&identityChecks==1&&acceptChecks==1);
  reset();child=true;gSavedSetupLanguage=true;confirmedIdentity=L"identity";Installer inherited;inherited.BeginInitialFlow();
  assert(inherited.calls==1&&!inherited.languageActive_&&!inherited.controllerLanguagePending_&&identityChecks==1&&acceptChecks==0&&saves==0);
   reset();child=true;gSavedSetupLanguage=true;confirmedIdentity=L"older";Installer noSaved;noSaved.BeginInitialFlow();
   assert(noSaved.calls==1&&!noSaved.languageActive_&&noSaved.controllerLanguagePending_&&noSaved.controlCount==0&&probes==0);
   assert(identityChecks==1&&acceptChecks==0&&saves==0);
  reset();gSavedSetupLanguage=true;themeOk=false;Installer first;first.BeginInitialFlow();
  first.BeginInitialFlow();
  assert(first.calls==0&&first.languageActive_&&first.web_.starts==1&&themeInstalls==1&&!first.themeDetoursInstalled_);
  const HWND languageHost=first.languageHost_;
  const auto callbacks=first.web_.events;
  callbacks.ready(callbacks.context);
  assert(first.web_.messages.back()==L"{\"type\":\"language-init\",\"language\":\"en\",\"preview\":false}");
  callbacks.message(callbacks.context,L"language-confirm:ru");
  assert(confirmPosts==0&&PRIMARYLANGID(first.languageChoice_)==LANG_ENGLISH);
  callbacks.message(callbacks.context,L"language:ru");
  assert(PRIMARYLANGID(first.languageChoice_)==LANG_RUSSIAN&&PRIMARYLANGID(gLanguage)==LANG_ENGLISH&&saves==0);
  first.SubmitLanguage();
  assert(first.languageConfirmPending_&&first.web_.messages.back()==L"{\"type\":\"language-submit\"}"&&saves==0);
  callbacks.message(callbacks.context,L"language-confirm:ru");
  assert(confirmPosts==1&&saves==0);
  saveOk=false;first.CompleteLanguageSelection();
  assert(first.calls==0&&first.languageActive_&&saves==1&&errors==1&&savedLanguage==0&&threadLanguage==0);
  assert(first.web_.visible&&destroyed.empty());
  saveOk=true;first.SubmitLanguage();callbacks.message(callbacks.context,L"language-confirm:ru");
  assert(confirmPosts==2&&saves==1);
  first.CompleteLanguageSelection();
  assert(first.calls==1&&!first.languageActive_&&saves==2&&gSavedSetupLanguage);
  assert(PRIMARYLANGID(gLanguage)==LANG_RUSSIAN&&savedLanguage==gLanguage&&threadLanguage==gLanguage);
  assert(first.reuseLanguageWeb_&&first.web_.closes==0&&first.web_.visible&&first.languageHost_==languageHost);
  assert(destroyed.size()==5&&std::find(destroyed.begin(),destroyed.end(),languageHost)==destroyed.end());
   assert(acceptChecks==0&&!accepted&&confirmedIdentity==L"identity");
   reset();Installer absent;absent.BeginInitialFlow();assert(absent.fallback==0&&absent.web_.starts==1);
   absent.web_.events.failure(absent.web_.events.context,-1);assert(absent.fallback==1);
  assert(saves==0&&absent.calls==0);
  const HWND nativeHost=absent.languageHost_;
  absent.SubmitLanguage();
  assert(absent.calls==1&&saves==1&&!absent.reuseLanguageWeb_&&absent.web_.closes==1&&absent.languageHost_==nullptr);
  assert(destroyed.size()==6&&std::find(destroyed.begin(),destroyed.end(),nativeHost)!=destroyed.end());
  std::cout<<"PASS: theme order, language gate, host-owned save, WebView reuse and preview isolation\n";
}
'''
with tempfile.TemporaryDirectory(prefix='glass-language-demo-') as d:
    src=Path(d)/'test.cpp';src.write_text(prefix.replace('// METHODS',methods)+'\n'+main,encoding='utf-8')
    for debug in (False,True):
        exe=Path(d)/(('debug' if debug else 'release')+('.exe' if os.name=='nt' else ''))
        cmd=[os.environ.get('CXX','g++'),'-std=c++17','-Wall','-Wextra','-Werror',str(src),'-o',str(exe)]
        if debug: cmd.append('-D_DEBUG')
        subprocess.run(cmd,check=True);subprocess.run([str(exe)],check=True)
assert 'LOWORD(w)==kLanguageCancelId || LOWORD(w)==IDCANCEL) RequestClose()' in s
