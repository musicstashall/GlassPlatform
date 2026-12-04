#pragma once

#if defined(_DEBUG)
namespace Shared::MenuMeasureDiagnostics
{
    // Measurement-only logging. No detours, no rendering changes. Rebuild both DLLs.
    inline constexpr bool kEnabled = false;
}
#endif
