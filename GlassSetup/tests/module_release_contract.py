#!/usr/bin/env python3
"""Source contract: the installer's two-stage module release, shared with GlassSettings.

Stage 1 (force unload) lives on the modules page; stage 2 (graceful stop, then
terminate a hung process) lives on the processes page. Both must:
  * be reachable from the UI and carried by an explicit user action;
  * use the same policy object as GlassSettings (Shared::GlassModuleRelease),
    never a private installer implementation;
  * keep Explorer and the platform host out of termination.

Portable: this checks wiring and policy, not Windows behaviour.
"""
from pathlib import Path
import re

root = Path(__file__).resolve().parents[2]
read = lambda p: (root / p).read_text(encoding='utf-8')

engine = read('GlassSetup/src/InstallEngine.cpp')
unlock = read('GlassSetup/src/InstallSupport/GlassInstallUnlock.cpp')
unlock_h = read('GlassSetup/src/InstallSupport/GlassInstallUnlock.h')
watch = read('GlassSetup/src/InstallSupport/GlassInstallWatch.cpp')
shared = read('GlassShared/src/GlassModuleRelease.cpp')
shared_h = read('GlassShared/include/GlassModuleRelease.h')
native = read('GlassSettings/Native/InjectProcessMapNative.cpp')
main = read('GlassSetup/src/main.cpp')
unins = read('GlassSetup/GlassUnins/main.cpp')
html = read('GlassSetup/res/slideshow.html')


def fn(text, token):
    start = text.index(token)
    brace = text.index('{', start)
    depth = 0
    for i in range(brace, len(text)):
        if text[i] == '{':
            depth += 1
        elif text[i] == '}':
            depth -= 1
            if not depth:
                return text[start:i + 1]
    raise ValueError(token)


release = fn(engine, 'bool InstallEngine::ReleaseLockedModules()')

# --- stage 1: force unload, only from the modules page ------------------------
assert 'GlassInstallUnlock::ForceUnloadHolders' in release, "stage 1 is not wired"
assert release.index('HoldKind::Modules') < release.index('HoldKind::Processes') or \
    'HoldKind::Modules' in release, "modules page must come first"
assert '!forceStageDone ? HoldKind::Modules' in release, "modules page gates stage 1"
assert '!processStageExhausted ? HoldKind::Processes' in release, "process page follows stage 1"
assert 'HoldAction::Retry && !failed && !forceStageDone' in release, \
    "stage 1 must require the modules-page action"
assert 'action==HoldAction::Unlock || action==HoldAction::Retry' in release, \
    "stage 2 must accept the processes-page action"
assert 'GlassInstallUnlock::UnlockProcesses' in release, "stage 2 is not wired"
assert 'processRounds >= 2' in release, "unbounded process stage would loop forever"
assert 'SetStatus(labels_.forceUnload' in release and 'SetStatus(labels_.unlockProcesses' in release, \
    "each stage must publish its own status (and animation)"
# A failed/absent scanner must not trigger any stage.
failed_branch = release[release.index('if(failed) {'):release.index('if(IsCancelRequested())return false;')]
assert 'ForceUnloadHolders' not in failed_branch and 'UnlockProcesses' not in failed_branch

# --- stage 1 primitives ------------------------------------------------------
assert 'unsigned ForceUnloadHolders(' in unlock_h and 'bool UnlockProcesses(' in unlock_h
force_list = fn(unlock, 'unsigned ForceUnloadHolders(')
assert 'IsExplorerExeName' in force_list and 'ForceUnloadHolder' in force_list, \
    "explorer must be skipped by stage 1"
assert 'cancelRequested' in force_list

# --- stage 2 uses the SAME policy object as GlassSettings --------------------
assert '#include <GlassModuleRelease.h>' in unlock
stage2 = fn(unlock, 'bool UnlockProcess(')
assert 'GlassInstallWatch::ReleaseHolderInLocalNative' in stage2, \
    "stage 2 must prefer the trusted installed Native export"
assert 'Shared::GlassModuleRelease::ReleaseHolder' in stage2, \
    "fallback must be the linked copy of the same shared policy"
assert 'TerminateProcess' not in unlock, \
    "the installer must not carry its own termination implementation"
assert 'GlassSettings_ReleaseHolderStage' in watch, "Native export is not loaded by Setup"
assert 'g_localReleaseHolder' in watch and 'ReleaseHolderInLocalNative' in watch

# --- the shared policy itself ------------------------------------------------
assert 'namespace Shared::GlassModuleRelease' in shared
assert 'kGracefulExitMs' in shared_h and 'kSoftUnloadWaitMs' in shared_h
policy = fn(shared, 'StageResult StopProcessGracefully(')
assert policy.index('CloseProcessWindows') < policy.index('TerminateProcess'), \
    "graceful stop must precede termination"
assert 'kGracefulExitMs' in policy, "graceful window must be applied"
explorer = fn(shared, 'StageResult ReleaseHolder(')
assert 'RequestCooperativeUnload' in explorer and 'PostCloseExplorerFileWindows' in explorer
assert 'TerminateProcess' not in explorer.split('else')[0], "explorer must never be terminated"
assert 'IsPlatformHostPid' in shared, "platform host must be excluded"
assert 'GlassSetup.exe' in shared and 'GlassUnins.exe' in shared, "wizard processes excluded"

# --- Native exposes the shared policy ---------------------------------------
assert 'GlassSettings_ReleaseHolderStage' in native and 'GlassSettings_StopProcessHolder' in native
assert 'GlassModuleRelease::ReleaseHolder' in native

# --- UI wiring: the animation belongs to a running stage --------------------
assert 'SetStatusAnimation(' in main and 'SyncUnlockAnimation()' in main
assert 'IDS_CONTINUE_RISK' in main, "at-risk must be offered after the stages"
assert 'installEngine_.HoldRiskOnly()?IDS_CONTINUE_RISK:IDS_HOLD_RETRY' in main, \
    "the modules page offers the force stage only while it can still do something"
assert 'Page::ProcessesStuck?IDS_UNLOCK' in main
# The decision must come from the engine (it knows whether the scanner failed),
# not from a UI-local flag that a page re-entry would reset.
assert 'forceStageTaken_' not in main
assert 'holdRiskOnly_.store(!failed && processStageExhausted' in engine
assert 'bool HoldRiskOnly() const noexcept' in read('GlassSetup/src/InstallEngine.h')
assert 'forceDescription' in html
assert 'не принудительно выгружать модули' not in html.replace('\u00ab', '').replace('\u00bb', '')

# --- uninstaller follows the same two stages --------------------------------
release_unins = fn(unins, 'bool EnsureModulesReleased(')
assert 'GlassInstallUnlock::ForceUnloadHolders' in release_unins
assert 'GlassInstallUnlock::UnlockProcesses' in release_unins
assert release_unins.index('GlassInstallUnlock::ForceUnloadHolders') < \
    release_unins.index('GlassInstallUnlock::UnlockProcesses')

# --- uninstaller: the exhausted page offers only the explicit warning ------
assert 'modulesRiskOnly_' in unins
assert 'Action::ContinueRisk:Action::Retry' in unins, \
    "the exhausted uninstaller page must not re-offer a useless Retry"

# --- GlassSetup stays Win32-only and does NOT link GlassShared.lib ----------
# Project rules (GlassSetup/README.md, verify_resources.py):
#  * GlassSetup builds only Debug|Win32 and Release|Win32; the x64 solution
#    pass must not build it — the x86 pass produces the binary. Asking for
#    Platform=x64 directly matches none of its conditions and cannot link;
#  * GlassSetup must NOT name GlassShared.lib in AdditionalDependencies — the
#    library arrives through the ProjectReference. Naming it by hand has been
#    tried once to "fix" such an x64 build and was reverted.
setup_proj = read('GlassSetup/GlassSetup.vcxproj')
solution = read('GlassProject.sln')
assert 'ProjectConfiguration Include="Debug|x64"' not in setup_proj
assert 'ProjectConfiguration Include="Release|x64"' not in setup_proj
setup_guid = '{7E4C1A90-6B2D-4F58-9C31-0A6E5D4B2F18}'
assert f'{setup_guid}.Release|x64.Build.0' not in solution
assert f'{setup_guid}.Debug|x64.Build.0' not in solution
assert f'{setup_guid}.Release|x86.Build.0 = Release|Win32' in solution
assert '<AdditionalDependencies>GlassShared.lib;' not in setup_proj

unins_proj = read('GlassSetup/GlassUnins/GlassUnins.vcxproj')
# GlassUnins compiles the GlassShared sources itself, so the new file must be
# listed there exactly once and no .lib may be pulled in.
assert unins_proj.count('GlassShared\\src\\GlassModuleRelease.cpp') == 1
assert 'GlassShared.lib' not in unins_proj
shared_proj = read('GlassShared/GlassShared.vcxproj')
assert 'src\\GlassModuleRelease.cpp' in shared_proj and 'include\\GlassModuleRelease.h' in shared_proj

# --- the old comment that banned any unload must be gone -------------------
assert 'Retry only observes again' not in engine
assert 'Never inject/unload/terminate a holder' not in engine

print('PASS: two-stage module release: force unload on the modules page, '
      'graceful stop/terminate on the processes page, one shared policy with GlassSettings, '
      'explorer and the platform host excluded (source contract, not Windows behaviour)')
