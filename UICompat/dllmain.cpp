#include "UiPch.h"
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
#include <GlassLogClient.h> // Release: DebugLog.h его не тянет
#endif

#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
namespace
{
    // R3 (NC latency): прогрев лог-воркера со стартер-потока в DllMain —
    // первый DebugLog в Initialize иначе платит создание потока воркера
    // на bootstrap-потоке (в холодном SEH ~500 мс, WndCompat preMs).
    DWORD WINAPI LogPreconnectStarterProc(LPVOID pv) noexcept
    {
        HMODULE hRef = static_cast<HMODULE>(pv);
        Shared::Log::GlassLogClient::Instance().Preconnect();
        if (hRef)
            FreeLibrary(hRef);
        return 0;
    }

    void StartLogPreconnect() noexcept
    {
        HMODULE hRef = nullptr;
        if (!GetModuleHandleExW(
                GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN,
                reinterpret_cast<LPCWSTR>(&LogPreconnectStarterProc),
                &hRef))
            return;
        const HANDLE hThread = CreateThread(nullptr, 0, &LogPreconnectStarterProc, hRef, 0, nullptr);
        if (hThread)
            CloseHandle(hThread);
        else
            FreeLibrary(hRef);
    }
}
#endif

BOOL APIENTRY DllMain(HMODULE hModule, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(hModule);
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
        StartLogPreconnect();
#endif
    }
    return TRUE;
}
