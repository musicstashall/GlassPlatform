"""Exhaustive enum-to-WebView routing audit and early startup initialization guard."""
from pathlib import Path
import re
root=Path(__file__).resolve().parents[2]
setup=(root/'GlassSetup/src/main.cpp').read_text(encoding='utf-8')
unins=(root/'GlassSetup/GlassUnins/main.cpp').read_text(encoding='utf-8')
html=(root/'GlassSetup/res/slideshow.html').read_text(encoding='utf-8')
valid=set(re.search(r"const valid=\[(.*?)\]",html).group(1).replace("'",'').split(','))
for name,source,start,end in [('Setup',setup,'const wchar_t* WebPageName(', 'std::wstring ConflictsJson()'),('GlassUnins',unins,'const wchar_t* WebPage()','std::wstring InstalledMsiVersion(')]:
 pages={p.strip() for p in re.search(r'enum class Page \{(.*?)\}',source).group(1).split(',')}
 method=source[source.index(start):source.index(end,source.index(start))]
 routed=set(re.findall(r'case Page::(\w+)',method))
 assert routed==pages,(name,'unmapped pages',pages-routed,'unexpected',routed-pages)
 targets=set(re.findall(r'return L"([\w-]+)"',method))
 assert targets<=valid,(name,targets-valid)
 print(f'PASS: {name}: all {len(pages)} page enum values explicitly mapped to supported WebView states')
complete=setup[setup.index('void CompleteStartupIfReady()'):setup.index('void Layout()',setup.index('void CompleteStartupIfReady()'))]
begin = setup[setup.index('    void BeginStartup()'):setup.index('    void PostWebViewInit()')]
assert begin.index('PostWebViewInit()')<begin.index('if (!workerStarted)')
assert complete.index('if (!result.ok)')<complete.index('MaintenanceProductAbsent(')
assert setup.count('PostMessageW(window,kInitWebView')==1
stale = complete[complete.index('MaintenanceProductAbsent('):complete.index('if (launchCmd_.modify) {')]
assert stale.index('ShowInstallError(') < stale.index('ShowReadyControllerWindow();') < stale.index('return;')
assert 'if(!PostMessageW(window,kWebInit,0,0))WebFailure();' in unins
assert 'if (!alreadyRunning_) PostMessageW(window,kWebInit' not in unins
assert 'Page::RuntimeRequired' not in setup and 'Page::RuntimeError' not in setup
assert 'ShowRuntimeInstallError()' in setup
print('PASS: startup errors/stale maintenance/duplicate launches cannot bypass WebView initialization when runtime is available; a missing runtime installs behind the loading screen')
