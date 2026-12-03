"""Portable contract and mocked registry tests for the actual Setup language gate."""
from pathlib import Path
import subprocess
import tempfile

base=Path(__file__).resolve().parents[1]
s=(base/'src/main.cpp').read_text(encoding='utf-8')
code=s[s.index('constexpr wchar_t kSetupLanguageKey[]'):s.index('\nstd::wstring Text(UINT id)')]
gate=s[s.index('    void BeginInitialFlow()'):s.index('    void BeginStartup()')]
assert 'languageConfirmed && Shared::GlassInstallerLaunch::IsEulaAccepted(setupIdentity_.c_str())' in gate
assert gate.index('SetupLicenseIdentity()') < gate.index('languageActive_=true')
assert 'controllerLanguagePending_=!languageConfirmed' in gate
assert 'LanguageNativePreview()' in gate and 'IsWebView2RuntimeInstalled()' not in gate
identity=s[s.index('std::wstring SetupLicenseIdentity()'):s.index('bool SetupLanguageConfirmed(')]
assert 'SelfFileVersion()' in identity and 'SelfProductVersion()' not in identity
assert 'CALG_SHA_256' in identity and identity.count('Resource(')==3
assert 'WizardAssets::kLanguageDocumentUrl' in gate and 'LanguageWebFailure()' in gate
assert 'case kBeginStartup: BeginInitialFlow();' in s
commit=s[s.index('    void CompleteLanguageSelection()'):s.index('    void SubmitLanguage()')]
assert commit.index('SaveSetupLanguage(languageChoice_)') < commit.index('gLanguage=languageChoice_') < commit.index('BeginStartup();')
assert 'LanguageWebFailure(); return;' in commit or 'return;' in commit[:commit.index('gLanguage=languageChoice_')]
assert 'languageConfirmPending_' in s and 'case kLanguageConfirm:' in s
assert 'SetThreadUILanguage(gLanguage)' in commit
assert 'MarkSetupLanguageConfirmed(setupIdentity_)' in commit
assert 'MarkEulaAccepted' not in commit
assert 'IDR_LANGUAGE_PAGE RCDATA "language-selection.html"' in (base/'res/GlassSetup.rc').read_text(encoding='utf-8')
assert 'IDR_LANGUAGE_PAGE' not in (base/'GlassUnins/GlassUnins.rc').read_text(encoding='utf-8')
cpp=r'''
#include <cassert>
#include <cwchar>
#include <string>
#include <iostream>
using DWORD=unsigned;using LONG=long;using BYTE=unsigned char;using LANGID=unsigned short;using HKEY=int*;
constexpr int LANG_RUSSIAN=25,LANG_ENGLISH=9,SUBLANG_DEFAULT=1,SUBLANG_ENGLISH_US=1;
constexpr LANGID MAKELANGID(int a,int b){return a|(b<<10);} constexpr int PRIMARYLANGID(LANGID a){return a&1023;}
constexpr int ERROR_SUCCESS=0,RRF_RT_REG_SZ=2,REG_OPTION_NON_VOLATILE=0,KEY_SET_VALUE=1,REG_SZ=1;
HKEY HKEY_CURRENT_USER=nullptr;std::wstring stored;bool present=false,writeError=false,readError=false;int fakeKey;
LONG RegGetValueW(HKEY,const wchar_t*,const wchar_t*,int,void*,wchar_t* out,DWORD* bytes){
 if(!present||readError||(stored.size()+1)*sizeof(wchar_t)>*bytes)return 1;
 std::wcscpy(out,stored.c_str());return 0;
}
LONG RegCreateKeyExW(HKEY,const wchar_t*,int,void*,int,int,void*,HKEY* out,void*){if(writeError)return 1;*out=&fakeKey;return 0;}
LONG RegSetValueExW(HKEY,const wchar_t*,int,int,const BYTE* bytes,DWORD){if(writeError)return 1;stored=reinterpret_cast<const wchar_t*>(bytes);present=true;return 0;}
void RegCloseKey(HKEY){}
''' + code + r'''
int main(){
 LANGID l=MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US);
 assert(!ReadSetupLanguage(l)&&PRIMARYLANGID(l)==LANG_ENGLISH);
 assert(SaveSetupLanguage(MAKELANGID(LANG_RUSSIAN,SUBLANG_DEFAULT))&&stored==L"ru");
 assert(ReadSetupLanguage(l)&&PRIMARYLANGID(l)==LANG_RUSSIAN);
 assert(SaveSetupLanguage(MAKELANGID(LANG_ENGLISH,SUBLANG_ENGLISH_US))&&stored==L"en");
 assert(ReadSetupLanguage(l)&&PRIMARYLANGID(l)==LANG_ENGLISH);
 stored=L"bogus";assert(!ReadSetupLanguage(l)&&PRIMARYLANGID(l)==LANG_ENGLISH);
 stored=L"ru";readError=true;assert(!ReadSetupLanguage(l));readError=false;
 writeError=true;assert(!SaveSetupLanguage(l)&&stored==L"ru");
 std::wcout<<L"PASS: real HKCU language read/write functions with missing, invalid and denied registry\n";
}
'''
with tempfile.TemporaryDirectory() as d:
    src=Path(d)/'test.cpp';src.write_text(cpp,encoding='utf-8');exe=Path(d)/'test'
    subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror',str(src),'-o',str(exe)],check=True)
    subprocess.run([str(exe)],check=True)
print('PASS: startup gate, license identity, save ordering, WebView/fallback and Setup-only resource contracts')
