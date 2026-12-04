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
}
#endif
