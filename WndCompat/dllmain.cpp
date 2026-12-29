#include "WndPch.h"
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
#include <GlassLogClient.h> // Release: DebugLog.h его не тянет
#endif

// Глобальный HMODULE для process‑wide CBT‑hook
HMODULE g_hModule = nullptr;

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
    switch (reason)
    {
    case DLL_PROCESS_ATTACH:
        DisableThreadLibraryCalls(hModule);
        g_hModule = hModule;
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER)
        StartLogPreconnect();
#endif
        return TRUE;

    case DLL_PROCESS_DETACH:
        // На всякий случай обнулим, чтобы не держать висячую ссылку
        g_hModule = nullptr;
        return TRUE;

    case DLL_THREAD_ATTACH:
    case DLL_THREAD_DETACH:
        // Ничего не делаем — DisableThreadLibraryCalls уже вызван
        return TRUE;
    }

    return TRUE;
}
