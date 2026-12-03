"""Actual window lookup with fake HWNDs and source checks for deferred display."""
from pathlib import Path
import subprocess,tempfile
root=Path(__file__).resolve().parents[2]
s=(root/'GlassSetup/src/InstallSupport/GlassMaintenanceLaunch.cpp').read_text(encoding='utf-8-sig')
a=s.index('static bool FindControllerWindow(');b=s.index('\nstatic DWORD WaitForControllerParent(',a)
fn=s[a:b]
h=r'''
#include <cwchar>
#include <cassert>
#include <cstdint>
#include <vector>
using DWORD=unsigned;using HWND=int;using LPARAM=intptr_t;using BOOL=int;
constexpr BOOL TRUE=1,FALSE=0;
struct RECT{long left,top,right,bottom;};
struct Item{unsigned pid;bool minimized;const wchar_t* name;RECT rect;bool readable=true,visible=true;};
std::vector<Item> windows;bool validated=true;unsigned parent=42;
struct {struct{int value=1;}parent;}controllerChild;
bool IsControllerChild(){return validated;}
unsigned GetProcessId(int handle){assert(handle==controllerChild.parent.value);return parent;}
bool IsIconic(HWND w){return windows[w-1].minimized;}
bool IsWindowVisible(HWND w){return windows[w-1].visible;}
void GetWindowThreadProcessId(HWND w,DWORD* out){*out=windows[w-1].pid;}
int GetClassNameW(HWND w,wchar_t* out,int){std::wcscpy(out,windows[w-1].name);return static_cast<int>(std::wcslen(out));}
bool GetWindowRect(HWND w,RECT* out){*out=windows[w-1].rect;return windows[w-1].readable;}
void EnumWindows(BOOL (*callback)(HWND,LPARAM),LPARAM arg){for(size_t i=0;i<windows.size();++i)if(!callback(static_cast<HWND>(i+1),arg))break;}
// FN
int main(){
 for(auto x:{-1800,0,234,2400}){
  windows={{99,false,L"GlassSetupWindow",{1,2,100,100}},
           {42,false,L"OtherWindow",{1,2,100,100}},
           {42,false,L"GlassSetupWindow",{x,-120,x+1000,480}}};
  RECT r{};assert(GetControllerParentWindowRect(r)&&r.left==x&&r.top==-120);
  validated=false;assert(!GetControllerParentWindowRect(r));validated=true;
  windows.back().rect.left+=33;assert(GetControllerParentWindowRect(r)&&r.left==x+33);
  windows.back().minimized=true;assert(!GetControllerParentWindowRect(r));
 }
 windows={{99,false,L"GlassSetupWindow",{1,2,100,100}},
          {42,false,L"OtherWindow",{2,3,100,100}},
          {42,true,L"GlassSetupWindow",{3,4,100,100}},
          {42,false,L"GlassSetupWindow",{4,5,100,100},false},
          {42,false,L"GlassSetupWindow",{5,6,5,100}},
          {42,false,L"GlassSetupWindow",{6,7,100,7}},
          {42,false,L"GlassSetupWindow",{7,8,100,100},true,false}};
 RECT r{111,222,333,444};
 assert(!FindControllerWindow(42,r,true)&&r.left==111&&r.top==222&&r.right==333&&r.bottom==444);
 assert(GetControllerParentWindowRect(r)&&r.left==7&&r.top==8);
 windows.push_back({42,false,L"GlassSetupWindow",{8,9,100,100}});
 assert(FindControllerWindow(42,r,true)&&r.left==8&&r.top==9);
 parent=0;assert(!GetControllerParentWindowRect(r)&&r.left==8);
 parent=42;windows.clear();assert(!GetControllerParentWindowRect(r)&&r.left==8);
}
'''.replace('// FN',fn)
main=(root/'GlassSetup/src/main.cpp').read_text(encoding='utf-8-sig')
create=main[main.index('    bool Create(int show) {'):main.index('        if (!PostMessageW(window,kBeginStartup,0,0))')]
assert create.index('GetControllerParentWindowRect')<create.index('CreateWindowExW(')
assert create.rindex('GetControllerParentWindowRect')<create.index('SetWindowPos(')
assert 'WS_VISIBLE' not in create
compact=''.join(' '.join(line for line in create.splitlines() if not line.lstrip().startswith('//')).split())
assert 'if(inheritPosition){finalX=parentBounds.left;finalY=parentBounds.top;}' in compact
assert compact.endswith('controllerWindowDeferred_=IsControllerChild();if(!controllerWindowDeferred_)ShowWindow(window,show);if(!controllerWindowDeferred_)UpdateWindow(window);')
show_ready=main[main.index('    void ShowReadyControllerWindow() {'):main.index('    void WebFailure(HRESULT hr)')]
assert 'if(controllerStartupAccepted_&&(webReady_||nativeStartupFallback_))ShowDeferredControllerWindow();' in ''.join(show_ready.split())
with tempfile.TemporaryDirectory() as d:
 p=Path(d)/'test.cpp';p.write_text(h);exe=Path(d)/'test'
 subprocess.run(['g++','-std=c++17','-Wall','-Wextra','-Werror',str(p),'-o',str(exe)],check=True)
 subprocess.run([str(exe)],check=True)
print('PASS: parent PID/class/validated-handoff filter, moved and negative coordinates; inheritance before create/show and after DPI sizing (fake Win32 APIs)')
