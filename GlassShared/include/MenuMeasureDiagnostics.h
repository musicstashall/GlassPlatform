#pragma once

#if defined(_DEBUG)
namespace Shared::MenuMeasureDiagnostics
{
    // Measurement-only logging. Rebuild both DLLs.
    inline constexpr bool kEnabled = false;
    // Diagnostic A/B only: omit this measure call's OnUxHooksBegin/End pair.
    // Does NOT clear an inherited outer UxHooks flag or disable other detours.
    // Also enables WndCompat measure logs. Never used in Release.
    inline constexpr bool kBypassUxHooksBracket = false;
    // Independent A/B: suppress platform dark-mode kick only in GUIMenu.exe,
    // Win10 build 17763..21999. Restart the process; does not undo previous calls.
    inline constexpr bool kBypassWin10GuiMenuDarkModeKick = false;
    // Narrow follow-up: retain app-mode/refresh/flush, skip only window allow-dark.
    // Set the combined switch above false when testing this one.
    inline constexpr bool kBypassWin10GuiMenuWindowDarkModeKick = false;
}
#endif
