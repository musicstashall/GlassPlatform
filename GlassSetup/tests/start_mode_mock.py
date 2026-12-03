#!/usr/bin/env python3
"""g++ mock for the unified start-mode model (Авто / Вручную / Отключена).

Runs the real GlassShared / OpenGlassHostState mode code (Task Scheduler trigger
flags + SCM start type) against an in-memory model. Not Windows runtime coverage —
it verifies the logic and that the production sources still expose the gates the
UI, the shell menu and the installer rely on.
"""
from pathlib import Path
import os
import subprocess
import tempfile

root = Path(__file__).resolve().parents[2]


def read(path):
    return (root / path).read_text(encoding='utf-8')


def between(text, first, last):
    start = text.index(first)
    return text[start:text.index(last, start)]


tsc_header = read('GlassShared/include/TaskSchedulerCom.h')
tsc = read('GlassShared/src/TaskSchedulerCom.cpp')
state_header = read('GlassShared/include/OpenGlassHostState.h')
state = read('GlassShared/src/OpenGlassHostState.cpp')

task_start_mode = between(tsc_header, '    enum class TaskStartMode', '    /// Режим существующей задачи')
query_task_mode = between(tsc, '    TaskStartMode QueryTaskStartMode(IRegisteredTask* task) noexcept',
                         '    bool SetTaskStartMode(')
set_task_mode = tsc[tsc.index('    bool SetTaskStartMode('):tsc.rindex('}')]

service_name = between(state_header, '    inline constexpr wchar_t kOpenGlassHostServiceName[]',
                       '    inline constexpr wchar_t kOpenGlassHostExeName[]')
host_ui_state = between(state_header, '    enum class HostUiState', '    enum class OpenGlassBackend')
start_mode = between(state_header, '    enum class StartMode', '    [[nodiscard]] HostUiState QueryHostUiState()')
og_task_lookup = between(state, '        [[nodiscard]] bool OpenOgHostTaskByExactName(',
                         '        [[nodiscard]] bool TaskExistsViaSchtasks(')
og_modes_anon = between(state, '        [[nodiscard]] StartMode QueryServiceMode() noexcept',
                        '        [[nodiscard]] bool QueryServiceInstalledScm()')
og_caches = between(state, '    constexpr DWORD kCacheTtlMs', '    bool LegacyHostTaskExists() noexcept')
og_modes_public = between(state, '    StartMode QueryLegacyTaskMode() noexcept', '    bool IsHostProcessRunning() noexcept')

prefix = r'''
#include <atomic>
#include <cassert>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <iostream>
#include <map>
#include <memory>
#include <set>
#include <string>
#include <vector>

using DWORD = std::uint32_t; using LONG = long; using ULONGLONG = std::uint64_t;
using BOOL = int; using VARIANT_BOOL = short; using BSTR = wchar_t*; using HRESULT = long;
using SC_HANDLE = void*;
constexpr BOOL TRUE = 1, FALSE = 0;
constexpr VARIANT_BOOL VARIANT_TRUE = -1, VARIANT_FALSE = 0;
constexpr HRESULT S_OK = 0, E_FAIL = -1, E_OUTOFMEMORY = -2;
#define SUCCEEDED(hr) ((hr) >= 0)
#define FAILED(hr) ((hr) < 0)
constexpr DWORD SC_MANAGER_CONNECT = 1, SERVICE_QUERY_CONFIG = 2, SERVICE_CHANGE_CONFIG = 4;
constexpr DWORD SERVICE_BOOT_START = 0, SERVICE_SYSTEM_START = 1, SERVICE_AUTO_START = 2,
              SERVICE_DEMAND_START = 3, SERVICE_DISABLED = 4, SERVICE_NO_CHANGE = 0xffffffffu;
constexpr DWORD HEAP_ZERO_MEMORY = 0;
constexpr LONG TASK_UPDATE = 4;
constexpr int TASK_LOGON_NONE = 0;
constexpr int VT_BSTR = 8;

struct VARIANT { int vt = 0; BSTR bstrVal = nullptr; };
void VariantInit(VARIANT* v) { v->vt = 0; v->bstrVal = nullptr; }
BSTR SysAllocString(const wchar_t* s) {
    const std::size_t bytes = (std::wcslen(s) + 1) * sizeof(wchar_t);
    BSTR b = static_cast<BSTR>(std::malloc(bytes));
    std::memcpy(b, s, bytes);
    return b;
}
void SysFreeString(BSTR b) { std::free(b); }

// --- модель задачи планировщика ---
struct FakeTrigger { bool enabled = true; };
struct FakeSettings { bool enabled = true; };
struct FakeDefinition { FakeSettings settings; std::vector<FakeTrigger> triggers; };
struct FakeTask { std::wstring path; bool enabled = true; FakeDefinition def; };

struct Scenario {
    bool serviceExists = false, scmDenied = false, configFail = false, changeFail = false, heapFail = false;
    bool comFail = false, tsConnectOk = true, uiThread = false, definitionFail = false, updateFail = false;
    DWORD serviceType = SERVICE_DEMAND_START, lastStartType = 0;
    LONG lastFlags = 0; int lastLogon = -1;
    std::wstring lastFolder, lastName;
    int configChanges = 0, updates = 0, taskCacheInvalidations = 0;
    ULONGLONG now = 1000;
    std::map<std::wstring, FakeTask> tasks;
    std::set<std::wstring> folders;
} s;

template <class T> T* Make() {
    static std::vector<std::unique_ptr<T>> pool;
    pool.push_back(std::make_unique<T>());
    return pool.back().get();
}

namespace wil {
template <class T> struct com_ptr {
    T* p = nullptr;
    com_ptr() = default;
    T* get() const { return p; }
    T** put() { p = nullptr; return &p; }
    void attach(T* q) { p = q; }
    void reset() { p = nullptr; }
    explicit operator bool() const { return p != nullptr; }
    T* operator->() const { return p; }
    friend bool operator==(const com_ptr& a, std::nullptr_t) { return a.p == nullptr; }
    friend bool operator!=(const com_ptr& a, std::nullptr_t) { return a.p != nullptr; }
};
}

struct ITaskSettings { FakeSettings* p; HRESULT get_Enabled(VARIANT_BOOL* out); HRESULT put_Enabled(VARIANT_BOOL v); };
struct ITrigger { FakeTrigger* p; HRESULT get_Enabled(VARIANT_BOOL* out); HRESULT put_Enabled(VARIANT_BOOL v); };
struct ITriggerCollection { FakeDefinition* d; HRESULT get_Count(LONG* c); HRESULT get_Item(LONG i, ITrigger** out); };
struct ITaskDefinition { FakeDefinition* d; HRESULT get_Settings(ITaskSettings** out); HRESULT get_Triggers(ITriggerCollection** out); };
struct IRegisteredTask {
    FakeTask* t = nullptr;
    HRESULT get_Definition(ITaskDefinition** out); HRESULT get_Path(BSTR* out); HRESULT put_Enabled(VARIANT_BOOL v);
};
struct ITaskFolder {
    std::wstring path;
    HRESULT RegisterTaskDefinition(BSTR name, ITaskDefinition* def, LONG flags, VARIANT, VARIANT, int logonType,
                                   VARIANT, IRegisteredTask** out);
};
struct ITaskService { HRESULT GetFolder(BSTR path, ITaskFolder** out); };

ITaskService& FakeService() { static ITaskService svc; return svc; }

HRESULT ITaskSettings::get_Enabled(VARIANT_BOOL* out) { *out = p->enabled ? VARIANT_TRUE : VARIANT_FALSE; return S_OK; }
HRESULT ITaskSettings::put_Enabled(VARIANT_BOOL v) { p->enabled = v == VARIANT_TRUE; return S_OK; }
HRESULT ITrigger::get_Enabled(VARIANT_BOOL* out) { *out = p->enabled ? VARIANT_TRUE : VARIANT_FALSE; return S_OK; }
HRESULT ITrigger::put_Enabled(VARIANT_BOOL v) { p->enabled = v == VARIANT_TRUE; return S_OK; }
HRESULT ITriggerCollection::get_Count(LONG* c) { *c = static_cast<LONG>(d->triggers.size()); return S_OK; }
HRESULT ITriggerCollection::get_Item(LONG i, ITrigger** out) {
    if (i < 1 || i > static_cast<LONG>(d->triggers.size())) return E_FAIL;
    *out = Make<ITrigger>(); (*out)->p = &d->triggers[static_cast<std::size_t>(i - 1)];
    return S_OK;
}
HRESULT ITaskDefinition::get_Settings(ITaskSettings** out) { *out = Make<ITaskSettings>(); (*out)->p = &d->settings; return S_OK; }
HRESULT ITaskDefinition::get_Triggers(ITriggerCollection** out) { *out = Make<ITriggerCollection>(); (*out)->d = d; return S_OK; }
HRESULT IRegisteredTask::get_Definition(ITaskDefinition** out) {
    if (s.definitionFail) return E_FAIL;
    *out = Make<ITaskDefinition>(); (*out)->d = &t->def;
    return S_OK;
}
HRESULT IRegisteredTask::get_Path(BSTR* out) { *out = SysAllocString(t->path.c_str()); return S_OK; }
// IRegisteredTask::Enabled и ITaskSettings::Enabled — один и тот же флаг задачи.
HRESULT IRegisteredTask::put_Enabled(VARIANT_BOOL v) {
    t->enabled = v == VARIANT_TRUE; t->def.settings.enabled = t->enabled; return S_OK;
}
HRESULT ITaskFolder::RegisterTaskDefinition(BSTR name, ITaskDefinition* def, LONG flags, VARIANT, VARIANT, int logonType,
                                            VARIANT, IRegisteredTask** out) {
    if (s.updateFail) return E_FAIL;
    const std::wstring full = path == L"\\" ? std::wstring(L"\\") + name : path + L"\\" + name;
    auto it = s.tasks.find(full);
    if (it == s.tasks.end()) return E_FAIL;
    it->second.enabled = def->d->settings.enabled;
    it->second.def = *def->d;
    ++s.updates; s.lastFlags = flags; s.lastLogon = logonType; s.lastFolder = path; s.lastName = name;
    *out = Make<IRegisteredTask>(); (*out)->t = &it->second;
    return S_OK;
}
HRESULT ITaskService::GetFolder(BSTR path, ITaskFolder** out) {
    std::wstring p(path);
    if (p.size() > 1 && p.back() == L'\\') p.pop_back();
    if (!s.folders.count(p)) return E_FAIL;
    *out = Make<ITaskFolder>(); (*out)->path = p;
    return S_OK;
}

// --- Win32 SCM ---
struct QUERY_SERVICE_CONFIGW { DWORD dwStartType; };
SC_HANDLE OpenSCManagerW(void*, void*, DWORD) { return s.scmDenied ? nullptr : reinterpret_cast<SC_HANDLE>(1); }
SC_HANDLE OpenServiceW(SC_HANDLE, const wchar_t*, DWORD) { return s.serviceExists ? reinterpret_cast<SC_HANDLE>(2) : nullptr; }
BOOL CloseServiceHandle(SC_HANDLE) { return TRUE; }
void* GetProcessHeap() { return nullptr; }
void* HeapAlloc(void*, DWORD, DWORD bytes) { return s.heapFail ? nullptr : std::calloc(1, bytes); }
BOOL HeapFree(void*, DWORD, void* p) { std::free(p); return TRUE; }
BOOL QueryServiceConfigW(SC_HANDLE, QUERY_SERVICE_CONFIGW* cfg, DWORD, DWORD* needed) {
    if (needed) *needed = sizeof(QUERY_SERVICE_CONFIGW);
    if (!cfg || s.configFail) return FALSE;
    cfg->dwStartType = s.serviceType; return TRUE;
}
BOOL ChangeServiceConfigW(SC_HANDLE, DWORD, DWORD startType, DWORD, const wchar_t*, const wchar_t*, DWORD*,
                          const wchar_t*, const wchar_t*, const wchar_t*, const wchar_t*) {
    ++s.configChanges;
    if (s.changeFail) return FALSE;
    s.serviceType = startType; s.lastStartType = startType; return TRUE;
}
ULONGLONG GetTickCount64() { return s.now; }

namespace GlassShared::GlassPlatformTask { void InvalidateGlassAutorunTaskCache() noexcept { ++s.taskCacheInvalidations; } }
'''

glass_shared = r'''
namespace GlassShared {
''' + task_start_mode + r'''
    struct BstrWrap {
        BSTR b = nullptr;
        explicit BstrWrap(const wchar_t* s) noexcept : b(::SysAllocString(s)) {}
        ~BstrWrap() noexcept { if (b) ::SysFreeString(b); }
        explicit operator bool() const noexcept { return b != nullptr; }
    };

''' + query_task_mode + '\n' + set_task_mode + r'''

    struct TaskSchedulerCom {
        bool Connect() noexcept { return s.tsConnectOk; }
        ITaskService* Service() const noexcept { return &FakeService(); }
        bool GetRegisteredTask(const wchar_t* folderPath, const wchar_t* taskName,
                               wil::com_ptr<IRegisteredTask>& out) noexcept {
            if (std::wstring(folderPath) != L"\\") return false;
            auto it = s.tasks.find(std::wstring(L"\\") + taskName);
            if (it == s.tasks.end()) return false;
            out.attach(Make<IRegisteredTask>()); out.get()->t = &it->second;
            return true;
        }
        bool FindTaskByNameRecursive(const wchar_t* taskName, wil::com_ptr<IRegisteredTask>& out,
                                     std::wstring* outFullPath) noexcept {
            for (auto& kv : s.tasks) {
                const auto pos = kv.first.find_last_of(L'\\');
                if (pos == std::wstring::npos || kv.first.substr(pos + 1) != taskName) continue;
                if (outFullPath) *outFullPath = kv.first;
                out.attach(Make<IRegisteredTask>()); out.get()->t = &kv.second;
                return true;
            }
            return false;
        }
    };
    bool IsSchedulerUiThread() noexcept { return s.uiThread; }
}
'''

open_glass_state = r'''
namespace Shared::OpenGlassHostState {
''' + service_name + '\n' + host_ui_state + '\n' + start_mode + r'''
    bool ServiceInstalled() noexcept { return s.serviceExists && !s.scmDenied; }

    namespace
    {
        constexpr wchar_t kOgHostTaskNameCurrent[] = L"OpenGlass Host";
        constexpr wchar_t kOgHostTaskNameLegacy[] = L"OpenGlass Legacy Host";

        struct ComInitGuard
        {
            HRESULT hr = E_FAIL;
            bool needUninit = false;
            ComInitGuard() noexcept { hr = s.comFail ? E_FAIL : S_OK; }
            ~ComInitGuard() noexcept {}
        };

''' + og_task_lookup + '\n' + og_modes_anon + r'''
    } // namespace

''' + og_caches + '\n' + og_modes_public + r'''
}
'''

main = r'''
FakeTask& AddTask(const wchar_t* path, bool enabled, std::vector<bool> triggers) {
    FakeTask t; t.path = path; t.enabled = enabled; t.def.settings.enabled = enabled;
    for (bool e : triggers) t.def.triggers.push_back(FakeTrigger{ e });
    const std::wstring full(path);
    const auto pos = full.find_last_of(L'\\');
    s.folders.insert(pos == 0 ? std::wstring(L"\\") : full.substr(0, pos));
    return s.tasks.emplace(full, std::move(t)).first->second;
}
IRegisteredTask* Wrap(FakeTask& t) { IRegisteredTask* r = Make<IRegisteredTask>(); r->t = &t; return r; }
void reset() {
    s = Scenario{};
    Shared::OpenGlassHostState::InvalidateCache();  // реальный сброс кэшей
    s.taskCacheInvalidations = 0;
}

int main() {
    using GlassShared::TaskStartMode;
    using namespace Shared::OpenGlassHostState;

    // --- QueryTaskStartMode: флаг задачи + флаги триггеров ---
    {
        reset(); FakeTask& t = AddTask(L"\\T", true, { true }); IRegisteredTask* r = Wrap(t);
        assert(GlassShared::QueryTaskStartMode(r) == TaskStartMode::Auto);
        t.def.triggers[0].enabled = false;
        assert(GlassShared::QueryTaskStartMode(r) == TaskStartMode::Manual);   // триггеры сняты → только вручную
        t.def.triggers.clear();
        assert(GlassShared::QueryTaskStartMode(r) == TaskStartMode::Manual);   // триггеров нет
        t.def.settings.enabled = false;
        assert(GlassShared::QueryTaskStartMode(r) == TaskStartMode::Disabled); // задача выключена
        s.definitionFail = true;
        assert(GlassShared::QueryTaskStartMode(r) == TaskStartMode::Unknown);
        assert(GlassShared::QueryTaskStartMode(nullptr) == TaskStartMode::Unknown);
    }

    // --- SetTaskStartMode: Отключена / Вручную / Авто ---
    {
        reset(); FakeTask& t = AddTask(L"\\T", true, { true, false }); IRegisteredTask* r = Wrap(t);
        assert(GlassShared::SetTaskStartMode(&FakeService(), r, TaskStartMode::Disabled));
        assert(!t.enabled && !t.def.settings.enabled);
        assert(t.def.triggers[0].enabled && !t.def.triggers[1].enabled);       // флаги триггеров не трогаем
        assert(s.updates == 0);                                                // без перерегистрации определения
        assert(GlassShared::SetTaskStartMode(&FakeService(), r, TaskStartMode::Manual));
        assert(t.enabled && t.def.settings.enabled && !t.def.triggers[0].enabled && !t.def.triggers[1].enabled);
        assert(s.updates == 1 && s.lastFlags == TASK_UPDATE && s.lastLogon == TASK_LOGON_NONE);
        assert(s.lastFolder == L"\\" && s.lastName == L"T");
        assert(GlassShared::QueryTaskStartMode(r) == TaskStartMode::Manual);
        assert(GlassShared::SetTaskStartMode(&FakeService(), r, TaskStartMode::Auto));
        assert(t.def.triggers[0].enabled && t.def.triggers[1].enabled);
        assert(GlassShared::QueryTaskStartMode(r) == TaskStartMode::Auto);
        assert(!GlassShared::SetTaskStartMode(&FakeService(), r, TaskStartMode::Unknown));
        assert(!GlassShared::SetTaskStartMode(nullptr, r, TaskStartMode::Auto));
        assert(!GlassShared::SetTaskStartMode(&FakeService(), nullptr, TaskStartMode::Auto));
        s.updateFail = true;
        assert(!GlassShared::SetTaskStartMode(&FakeService(), r, TaskStartMode::Manual));
    }
    {   // задача в подпапке: путь папки берётся из IRegisteredTask::Path
        reset(); FakeTask& t = AddTask(L"\\Folder\\Sub\\Name", false, { true }); IRegisteredTask* r = Wrap(t);
        assert(GlassShared::SetTaskStartMode(&FakeService(), r, TaskStartMode::Auto));
        assert(s.lastFolder == L"\\Folder\\Sub" && s.lastName == L"Name");
        assert(t.enabled && t.def.triggers[0].enabled);
    }

    // --- служба: AUTO / DEMAND / DISABLED ---
    {
        reset(); s.serviceExists = true; s.serviceType = SERVICE_DISABLED;
        assert(QueryOrchestrationMode() == StartMode::Disabled);
        s.serviceType = SERVICE_AUTO_START; s.now += 1600; assert(QueryOrchestrationMode() == StartMode::Auto);
        s.serviceType = SERVICE_DEMAND_START; s.now += 1600; assert(QueryOrchestrationMode() == StartMode::Manual);
        s.serviceType = SERVICE_BOOT_START; s.now += 1600; assert(QueryOrchestrationMode() == StartMode::Auto);
        s.serviceType = SERVICE_SYSTEM_START; s.now += 1600; assert(QueryOrchestrationMode() == StartMode::Auto);
        // кэш TTL 1500 мс
        s.serviceType = SERVICE_DISABLED;
        assert(QueryOrchestrationMode() == StartMode::Auto);
        s.now += 1499; assert(QueryOrchestrationMode() == StartMode::Auto);
        s.now += 1; assert(QueryOrchestrationMode() == StartMode::Disabled);
        s.configFail = true; s.now += 1600; assert(QueryOrchestrationMode() == StartMode::Manual); // конфиг не прочитан
    }
    {   // service-first: legacy-задача не перекрывает службу
        reset(); s.serviceExists = true; s.serviceType = SERVICE_DEMAND_START;
        AddTask(L"\\OpenGlass Host", true, { true });
        assert(QueryOrchestrationMode() == StartMode::Manual);
    }
    {   // legacy-задача: текущее имя первым, режим по триггерам
        reset(); AddTask(L"\\OpenGlass Host", true, { true });
        AddTask(L"\\Folder\\OpenGlass Legacy Host", true, { false });
        assert(QueryOrchestrationMode() == StartMode::Auto);
        assert(QueryLegacyTaskMode() == StartMode::Auto);
        s.tasks[L"\\OpenGlass Host"].def.triggers[0].enabled = false; s.now += 1600;
        assert(QueryOrchestrationMode() == StartMode::Manual);
        s.tasks[L"\\OpenGlass Host"].enabled = false; s.tasks[L"\\OpenGlass Host"].def.settings.enabled = false;
        s.now += 1600;
        assert(QueryOrchestrationMode() == StartMode::Disabled);
    }
    { reset(); assert(QueryOrchestrationMode() == StartMode::None); assert(QueryLegacyTaskMode() == StartMode::None); }
    {   // UI-поток: холодный кэш не обходит планировщик; службу спрашиваем и с UI
        reset(); s.uiThread = true; AddTask(L"\\OpenGlass Host", true, { true });
        assert(QueryOrchestrationMode() == StartMode::None);
        s.uiThread = false; assert(QueryOrchestrationMode() == StartMode::Auto);
        s.uiThread = true; s.serviceExists = true; s.serviceType = SERVICE_DISABLED; s.now += 1600;
        assert(QueryOrchestrationMode() == StartMode::Disabled);
    }
    {   // COM / планировщик недоступны
        reset(); s.comFail = true; AddTask(L"\\OpenGlass Host", true, { true });
        assert(QueryOrchestrationMode() == StartMode::None);
        reset(); s.tsConnectOk = false; AddTask(L"\\OpenGlass Host", true, { true });
        assert(QueryOrchestrationMode() == StartMode::None);
    }

    // --- SetOrchestrationMode: служба ---
    {
        reset(); s.serviceExists = true; s.serviceType = SERVICE_DEMAND_START;
        assert(QueryOrchestrationMode() == StartMode::Manual);            // кэш заполнен
        assert(SetOrchestrationMode(StartMode::Auto));
        assert(s.serviceType == SERVICE_AUTO_START && s.configChanges == 1 && s.taskCacheInvalidations == 1);
        assert(QueryOrchestrationMode() == StartMode::Auto);              // кэш сброшен, TTL не ждём
        assert(SetOrchestrationMode(StartMode::Manual)); assert(s.serviceType == SERVICE_DEMAND_START);
        assert(SetOrchestrationMode(StartMode::Disabled)); assert(s.serviceType == SERVICE_DISABLED);
        assert(!SetOrchestrationMode(StartMode::None)); assert(s.configChanges == 3);
        s.changeFail = true; assert(!SetOrchestrationMode(StartMode::Auto));
    }
    {   // SetOrchestrationMode: legacy-задачи обоих имён (в т.ч. в подпапке)
        reset(); AddTask(L"\\OpenGlass Host", true, { true });
        AddTask(L"\\Folder\\OpenGlass Legacy Host", true, { true });
        assert(SetOrchestrationMode(StartMode::Manual));
        for (auto& kv : s.tasks) assert(kv.second.enabled && !kv.second.def.triggers[0].enabled);
        assert(s.updates == 2 && s.taskCacheInvalidations == 1);
        assert(SetOrchestrationMode(StartMode::Disabled));
        for (auto& kv : s.tasks) assert(!kv.second.enabled && !kv.second.def.settings.enabled);
        assert(SetOrchestrationMode(StartMode::Auto));
        for (auto& kv : s.tasks) assert(kv.second.enabled && kv.second.def.triggers[0].enabled);
    }
    {   // SetLegacyTaskMode: только задачи; кэш сбрасывается
        reset(); AddTask(L"\\OpenGlass Host", true, { true });
        assert(QueryOrchestrationMode() == StartMode::Auto);             // кэш заполнен
        assert(SetLegacyTaskMode(StartMode::Manual)); assert(s.taskCacheInvalidations == 1);
        assert(QueryOrchestrationMode() == StartMode::Manual);           // без ожидания TTL
        reset(); assert(!SetLegacyTaskMode(StartMode::Manual));          // задач нет
        reset(); AddTask(L"\\OpenGlass Host", true, { true });
        assert(!SetLegacyTaskMode(StartMode::None));
    }

    std::cout << "PASS: start-mode model: task triggers + SCM start type; service-first; cache TTL; no silent enable\n";
}
'''

with tempfile.TemporaryDirectory(prefix='glass-start-mode-') as temp:
    cpp = Path(temp) / 'start_mode.cpp'
    exe = Path(temp) / 'start_mode'
    cpp.write_text(prefix + glass_shared + open_glass_state + main, encoding='utf-8')
    env = dict(os.environ)
    env.setdefault('ASAN_OPTIONS', 'detect_leaks=0')
    # 16-байтные std::atomic<Cache> (ULONGLONG + enum) на Linux требуют libatomic.
    subprocess.run([os.environ.get('CXX', 'g++'), '-std=c++17', '-Wall', '-Wextra', '-Werror',
                    '-fsanitize=address,undefined', str(cpp), '-o', str(exe), '-latomic'], check=True, env=env)
    subprocess.run([str(exe)], check=True, env=env)

# --- source gates: «Отключена» нигде не включается молча ---
platform_task = read('GlassShared/src/GlassPlatformTask.cpp')
launch = read('GlassShared/src/OpenGlassHostLaunch.cpp')
native = read('GlassSettings/Native/OpenGlassHostTask.cpp')
presence_native = read('GlassSettings/Native/PlatformPresenceNative.cpp')
shell = read('GlassShellExt/DesktopShellActions.cpp')
rundll = read('GlassCompat/src/EntryRundll.cpp')
engine = read('GlassSetup/src/InstallEngine.cpp')
guard = read('GlassShared/src/OpenGlassDwmGuard.cpp')
row = read('GlassSettings/Controls/PlatformSchedulerRow.cs')
stackable_xaml = read('GlassSettings/Controls/PlatformSchedulerStackableActions.xaml')

start_platform = between(platform_task, '    bool StartPlatform(PlatformArch arch, bool enableIfDisabled) noexcept',
                         '    bool SignalPlatformStop() noexcept')
assert 'if (!enableIfDisabled)\n                return false;' in start_platform
assert 'SetGlassAutorunTaskSchedulerEnabled(arch, true)' in start_platform  # только явный вызов установщика
assert 'if (!enabled)\n            return false;' in launch                 # legacy OG: без /ENABLE
assert 'if (!enabled)\n            return false;' in native                 # GlassSettings.Native: без /ENABLE
start_service = between(presence_native, '    __declspec(dllexport) BOOL WINAPI GlassSettings_StartOpenGlassService()',
                        '    __declspec(dllexport) BOOL WINAPI GlassSettings_StopOpenGlassService()')
assert 'SERVICE_DEMAND_START' not in start_service and 'ChangeServiceConfigW' not in start_service
assert 'StartServiceW' in start_service
assert 'SetGlassAutorunTaskSchedulerEnabled(true)' not in rundll
assert 'GS::QueryGlassAutorunUiState(arch) == GS::AutorunUiState::Disabled' in shell
assert 'if (ui == GS::AutorunUiState::Ready)' in shell
assert 'GP::StartPlatform(arch, true)' in engine                              # установщик — явное включение
assert 'Shared::OpenGlassHostState::SetLegacyTaskMode(StartMode::Manual)' in guard

# --- UI: меню из двух режимов, «Удалить» только через тумблер установки ---
stackable_code = read('GlassSettings/Controls/PlatformSchedulerStackableActions.xaml.cs')
assert 'x:Name="MenuPrimary" Click="MenuPrimary_OnClick"' in stackable_xaml
assert 'x:Name="MenuSecondary" Click="MenuSecondary_OnClick"' in stackable_xaml
for gone in ('MenuDelete', 'MenuToggle'):
    assert gone not in stackable_xaml and gone not in stackable_code and gone not in row
for gone in ('OnMenuDeleteClick', 'OnMenuToggleClick', 'RemoveGlassTaskAsync', 'ApplyAutostartToggleAsync'):
    assert gone not in row
assert 'public event EventHandler<RoutedEventArgs>? MenuPrimaryClicked;' in stackable_code
assert 'public event EventHandler<RoutedEventArgs>? MenuSecondaryClicked;' in stackable_code
set_menu = between(stackable_code, '    public void SetMenuTexts(string primary, string secondary)',
                   '    public void SetSplitEnabled(bool enabled)')
assert 'MenuPrimary.Text = primary;' in set_menu and 'MenuSecondary.Text = secondary;' in set_menu

chrome = between(row, '    private void ApplyModeChrome(PlatformStartMode mode)', '    /// <summary>Меню кнопки')
assert 'var startable = mode is PlatformStartMode.Auto or PlatformStartMode.Manual;' in chrome
assert 'PlatformStartMode.Auto => GlassSettingsResources.Get("Status_Ready")' in chrome
assert 'PlatformStartMode.Manual => GlassSettingsResources.Get("Status_Manual")' in chrome
assert '_ => GlassSettingsResources.Get("Status_Disabled")' in chrome
assert '_stackable.SetPrimaryActionBlocked(!startable);' in chrome

menu = between(row, '    private void ApplyMenuTexts(PlatformStartMode mode)', '    private void OnStatusSplitClick()')
assert ('PlatformStartMode.Auto => (GlassSettingsResources.Get("Status_ModeManual"), '
        'GlassSettingsResources.Get("Status_ModeDisable"))') in menu
assert ('PlatformStartMode.Manual => (GlassSettingsResources.Get("Status_ModeAuto"), '
        'GlassSettingsResources.Get("Status_ModeDisable"))') in menu
assert '_ => (GlassSettingsResources.Get("Status_ModeAuto"), GlassSettingsResources.Get("Status_ModeManual"))' in menu
assert '_stackable.SetMenuTexts(primary, secondary);' in menu

assert 'private void OnMenuPrimaryClick() => _ = ApplyModeFromMenuAsync(primary: true);' in row
assert 'private void OnMenuSecondaryClick() => _ = ApplyModeFromMenuAsync(primary: false);' in row
apply = between(row, '    private async Task ApplyModeFromMenuAsync(bool primary)', '    private PlatformStartMode QueryMode()')
assert '? current == PlatformStartMode.Auto ? PlatformStartMode.Manual : PlatformStartMode.Auto' in apply
assert '? PlatformStartMode.Disabled' in apply and ': PlatformStartMode.Manual;' in apply
assert 'if (target == PlatformStartMode.Disabled)\n                await StopForDisableAsync()' in apply
assert 'NativeHostInterop.InvalidateOGCache();' in apply
assert 'RefreshSnapshotSynchronouslyFromDirectQueries' in apply and 'NotifyLifecycleChanged();' in apply
assert 'OpenGlassDwmGuardService.NotifyUserEnabledAutostart();' in apply
for lang in ('ru-RU', 'en-US'):
    resw = read(f'GlassSettings/Strings/{lang}/Resources.resw')
    for key in ('Status_Manual', 'Status_ModeAuto', 'Status_ModeManual', 'Status_ModeDisable'):
        assert f'name="{key}"' in resw, f'{lang}: {key}'
    assert 'Status_DeleteTask' not in resw

print('PASS: start-mode source gates: no silent enable; two-item mode menu; installer keeps explicit enable')
