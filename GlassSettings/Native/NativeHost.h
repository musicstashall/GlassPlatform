#pragma once

#include <Windows.h>
#include <Core/TextPreviewExport.h>

namespace GlassSettingsNative
{
    [[nodiscard]] bool LoadGlassCoreDll() noexcept;
    [[nodiscard]] bool EnsureGlassCoreRuntime() noexcept;
    [[nodiscard]] bool IsGlassRuntimeLoaded() noexcept;
    void ShutdownGlassRuntime() noexcept;
    [[nodiscard]] bool CanShowTextVisualTuningDialog() noexcept;
}

extern "C"
{
    __declspec(dllexport) BOOL WINAPI GlassSettings_LoadGlassCoreDll() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_EnsureGlassCoreRuntime() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsGlassRuntimeLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_ReapplyOpenRootBackdropsIfEngineLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_ResetReapplyFingerprintIfEngineLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_PostLiveRootBackdropReapplyAllIfEngineLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_PostLiveRootBackdropReapplyAppliedIfEngineLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_InvalidateThemedChromeOnTrackedRootsIfEngineLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_InvalidateTextGlowClientsOnTrackedRootsIfEngineLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_PostLiveRootColorizationToAppliedRootsIfEngineLoaded(
        LPARAM liveRootScope) noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_ReloadRenderTextInkFromRegistryIfEngineLoaded() noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_SetRenderTextPreviewGlobalGlow(
        const void* data, size_t byteCount) noexcept;
    __declspec(dllexport) HRESULT WINAPI GlassSettings_PaintTextPreviewToBuffer(
        BYTE* bgraPremul,
        int width,
        int height,
        int stride,
        const GlassCoreTextPreviewRequest* request,
        BOOL interactiveDuringGesture) noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_FillMessageLogFont(LOGFONTW* outFont) noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_FillPreviewLogFont(LOGFONTW* outFont, int pointSize) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_LoadSystemFontsSpiCache() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_ApplySystemFontsSpi(
        const BOOL workCustom[6],
        const BYTE* workLogFonts,
        DWORD workLogFontsBytes,
        const BYTE* refLogFonts,
        DWORD refLogFontsBytes,
        UINT flags,
        int* outMenuLfHeight) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryCopyCachedNonClientMetrics(BYTE* buffer, DWORD bufferBytes) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryCopyCachedIconLogFont(BYTE* buffer, DWORD bufferBytes) noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_ShutdownGlassRuntime() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_PickExecutableFile(
        HWND owner, wchar_t* pathBuffer, DWORD cchPath) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_PickImageFile(
        HWND owner, wchar_t* pathBuffer, DWORD cchPath) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_PickFolder(
        HWND owner, wchar_t* pathBuffer, DWORD cchPath) noexcept;

    __declspec(dllexport) BOOL WINAPI GlassSettings_CanShowTextVisualTuningDialog() noexcept;

    __declspec(dllexport) int WINAPI GlassSettings_QueryOpenGlassHostUiState() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_LegacyHostTaskExists() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryStartOpenGlassHostNoWait() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryLaunchOpenGlassStartup() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryLaunchOpenGlassShutdown() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_RemoveLegacyHostTaskCompletely() noexcept;
    __declspec(dllexport) int WINAPI GlassSettings_QueryGlassAutorunUiState() noexcept;
    __declspec(dllexport) int WINAPI GlassSettings_QueryGlassAutorunUiStateForArch(int arch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_GlassAutorunTaskExists() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_GlassAutorunTaskExistsForArch(int arch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SignalPlatformStop() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SignalPlatformStopForArch(int arch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_WaitForPlatformStopped(DWORD timeoutMs) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_WaitForPlatformStoppedForArch(int arch, DWORD timeoutMs) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_StopOrphanAutorunTaskInstanceForArch(int arch) noexcept;
    /// false — задача «Отключена» или запуск отклонён планировщиком.
    __declspec(dllexport) BOOL WINAPI GlassSettings_StartPlatform() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_StartPlatformForArch(int arch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SetGlassAutorunTaskSchedulerEnabled(BOOL enable) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SetGlassAutorunTaskSchedulerEnabledForArch(int arch, BOOL enable) noexcept;
    /// Режим запуска задачи платформы: 0=None, 1=Auto, 2=Manual, 3=Disabled.
    __declspec(dllexport) int WINAPI GlassSettings_QueryGlassAutorunModeForArch(int arch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SetGlassAutorunModeForArch(int arch, int mode) noexcept;
    /// Режим запуска оркестрации OpenGlass (служба или legacy-задача): 0=None, 1=Auto, 2=Manual, 3=Disabled.
    __declspec(dllexport) int WINAPI GlassSettings_QueryOpenGlassOrchestrationMode() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SetOpenGlassOrchestrationMode(int mode) noexcept;
    /// Флаги питания/простоя задачи автозапуска уже безопасны для хоста?
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsAutorunTaskPowerIndependentForArch(int arch) noexcept;
    /// Перерегистрация задачи без зависимости от питания (нужны права администратора).
    __declspec(dllexport) BOOL WINAPI GlassSettings_ApplyAutorunTaskPowerIndependenceForArch(int arch) noexcept;
    /// Обновить Local\\GlassPlatform.TrayXamlPolicy.v4 до SignalReloadRender (UICompat / AppContainer).
    /// v4 (88→108 байт): + SurfaceSlot tooltip (StartMenuExperienceHost tooltips).
    __declspec(dllexport) BOOL WINAPI GlassSettings_PublishTrayXamlPolicy() noexcept;

    __declspec(dllexport) BOOL WINAPI GlassSettings_BeginShellExtensionChange(BOOL registerNotUnregister) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsShellExtensionOperationInProgress() noexcept;
    __declspec(dllexport) DWORD WINAPI GlassSettings_GetShellExtensionLastOpMessageId() noexcept;
    __declspec(dllexport) DWORD WINAPI GlassSettings_CopyShellExtensionLastErrorMessage(
        wchar_t* buffer, DWORD cch) noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_NotifyShellCachesAfterRegistrationChange() noexcept;
    /// 0 — не зарегистрировано, 1 — классическое меню (HKCU IContextMenu), 2 — компактное меню Win11 (sparse).
    __declspec(dllexport) DWORD WINAPI GlassSettings_GetShellMenuModeV1() noexcept;
    /// Доверие подписанту GlassShellSparse.msix: 0 unknown/Win10, 1 trusted, 2 untrusted, 3 msix нет, 4 без подписи;
    /// subjectOut — Subject сертификата («CN=…»). Ничего не пишет в хранилища.
    __declspec(dllexport) DWORD WINAPI GlassSettings_GetShellSignerTrustV1(wchar_t* subjectOut, DWORD cchSubject) noexcept;
    /// По явному выбору пользователя добавляет сертификат разработчика (подписант GlassShellSparse.msix) в
    /// LocalMachine\TrustedPeople — единственная запись в хранилища сертификатов во всей платформе.
    /// Возвращает ShellSparsePackage::SparseSignerTrustResult: 0 добавлен, 1 уже доверен, 2 msix нет,
    /// 3 без подписи, 4 подписант не автор, 5 ошибка хранилища (lastErrorOut), 6 неизвестно; 7 — Windows 10.
    __declspec(dllexport) DWORD WINAPI GlassSettings_TrustShellSignerV1(
        wchar_t* subjectOut, DWORD cchSubject, DWORD* lastErrorOut) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryReadPresenceSnapshot(
        void* snapshotOut) noexcept;
    __declspec(dllexport) HANDLE WINAPI GlassSettings_OpenPresenceChangedEvent() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsInjectMapAvailable() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryReadInjectMapSlots(
        void* outSlots, DWORD maxSlots, DWORD* outCount) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_ClearInjectMapPidForArch(
        DWORD arch,
        DWORD pid) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryReadInjectMapSlotsForArch(
        DWORD arch, void* outSlots, DWORD maxSlots, DWORD* outCount) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_RequestProcessUnload(DWORD pid) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_ForceUnloadProcess(DWORD pid) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsX86ForceUnloadAgentAvailable() noexcept;
    /// Штатная остановка держателя: WM_CLOSE + ожидание, затем TerminateProcess.
    /// explorer.exe не завершается (мягкий запрос + окна ФП). Общая политика
    /// Shared::GlassModuleRelease — та же, что применяет установщик.
    __declspec(dllexport) BOOL WINAPI GlassSettings_StopProcessHolder(DWORD pid, const wchar_t* exeName) noexcept;
    /// StageResult Shared::GlassModuleRelease (0..4); *started==FALSE — цель пропущена
    /// как защищённая/чужая, ничего не выполнялось.
    __declspec(dllexport) int WINAPI GlassSettings_ReleaseHolderStage(
        DWORD pid, const wchar_t* exeName, BOOL* started) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryGetAutorunGlassCompatInstallRootForArch(
        int arch,
        wchar_t* buf,
        DWORD cch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_HasShellInjectResiduals() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_HasShellInjectResidualsForArch(int arch) noexcept;
    /// 0=Idle, 1=Running, 2=Stopping, 3=Residual (GlassPlatformTask::InjectLifecycleUi).
    __declspec(dllexport) int WINAPI GlassSettings_QueryInjectLifecycleUiForArch(int arch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_RefreshInjectResidualStickyForArch(int arch) noexcept;
    // Setup may OR Shared::InjectModuleScan::kNativeLocalInstallerScan (and,
    // after the 'GSI2' handshake, kNativeDeferForeignExplorer) into maxResults;
    // normal callers continue to pass the plain output-buffer capacity.
    __declspec(dllexport) BOOL WINAPI GlassSettings_ScanGlassModules(
        const DWORD* pids,
        DWORD pidsCount,
        void* outResults,
        DWORD maxResults,
        DWORD* outCount) noexcept;
    /// Shared::InjectModuleScan::ScanDiag of the last strict scan on this thread
    /// (why it failed, or which explorer.exe was deferred to the x64 scan).
    __declspec(dllexport) BOOL WINAPI GlassSettings_GetLastScanDiag(void* outDiag, DWORD cb) noexcept;
    void CALLBACK GlassSettings_UnlockerW(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show);
    void CALLBACK GlassSettings_ShellExtRegisterW(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;
    void CALLBACK GlassSettings_ShellExtRegisterSetupV1W(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;
    /// Setup (rundll32, с правами администратора): `/installroot "<root>"` — доверие сертификату разработчика
    /// из подписи <root>\GlassShellSparse\GlassShellSparse.msix. Код выхода 0 или 0x47535400|результат.
    void CALLBACK GlassSettings_ShellSignerTrustSetupV1W(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsOpenGlassNotificationWindowPresent() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsOpenGlassBackdropPipelineActive() noexcept;
    /// Pipeline/модуль OG или служба/задача — можно писать Composition/DWM policy.
    __declspec(dllexport) BOOL WINAPI GlassSettings_ShouldApplyDwmCompositionPolicy() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsOpenGlassHostProcessRunning() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_OpenGlassOrchestrationInstalled() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_TryGetOpenGlassServiceBinPath(
        wchar_t* buffer, DWORD cchBuffer) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsOpenGlassServiceRunning() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_InstallOpenGlassService(const wchar_t* exePath) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_StartOpenGlassService() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_StopOpenGlassService() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_RemoveOpenGlassService() noexcept;

    // --- «Сторож» падений DWM после старта OpenGlass (GlassShared::OpenGlassDwmGuard) ---
    __declspec(dllexport) BOOL WINAPI GlassSettings_OpenGlassDwmGuard_Arm(DWORD armedBy, const wchar_t* ogVersion) noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_OpenGlassDwmGuard_Disarm() noexcept;
    __declspec(dllexport) DWORD WINAPI GlassSettings_OpenGlassDwmGuard_QueryState() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_OpenGlassDwmGuard_IsWatching() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_OpenGlassDwmGuard_IsQuarantined() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_OpenGlassDwmGuard_ShouldSuppressOpenGlassStart(const wchar_t* installedOgVersion) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_OpenGlassDwmGuard_ClearQuarantine() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_OpenGlassDwmGuard_GetQuarantineInfo(DWORD* crashCountOut, DWORD* reasonOut) noexcept;

    __declspec(dllexport) void WINAPI GlassSettings_InvalidateOGCache() noexcept;

    __declspec(dllexport) HRESULT WINAPI GlassSettings_TryBuildSymbolModuleDownloadInfo(
        const wchar_t* modulePath,
        wchar_t* pdbFileName,
        DWORD cchPdbFileName,
        wchar_t* symbolIdentifier,
        DWORD cchSymbolIdentifier,
        wchar_t* downloadUrl,
        DWORD cchDownloadUrl) noexcept;

    // applyVisualStyle != 0: uxtheme #65 (flags: 0 без шрифтов, 65 со шрифтами).
    // applyDwmPolicy != 0: OpenGlass DWM policy (no-op без OG). При живом GlassCompat host — обычно false.
    __declspec(dllexport) HRESULT WINAPI GlassSettings_ApplyVisualStyleAndDwmPolicy(
        const wchar_t* msstylesPath,
        const wchar_t* colorStyle,
        const wchar_t* size,
        int flags,
        BOOL applyVisualStyle,
        BOOL applyDwmPolicy) noexcept;

    __declspec(dllexport) void WINAPI GlassSettings_ApplyDwmPolicyOnVisualStyleChange() noexcept;

    struct GlassSettings_SecureUxThemeNativeQuery
    {
        BOOL Wow64Process;
        int NativeMachine;
        int ProcessMachine;
        BOOL LocalDllPresent;
        int LocalDllMachine;
        BOOL LocalDllArchMatchesOs;
        BOOL SystemDll4Present;
        BOOL SystemLegacyDllPresent;
        BOOL ThemeUiProxyPresent;
        BOOL LoadedEventPresent;
        DWORD WinlogonGlobalFlag;
        DWORD ExplorerGlobalFlag;
        DWORD SettingsGlobalFlag;
        DWORD LogonUiGlobalFlag;
        DWORD DwmGlobalFlag;
        BOOL WinlogonHasOurToken;
        BOOL WinlogonHasLegacyExact;
        BOOL ExplorerHasLegacyExact;
        BOOL SettingsHasLegacyExact;
        BOOL LogonUiHasLegacyExact;
        BOOL DwmHasLegacyExact;
        BOOL OfficialMsiPresent;
        BOOL OfficialNameMatches;
        BOOL OfficialPublisherMatches;
        BOOL ComProxyHijacked;
        wchar_t LocalDllPath[260];
        wchar_t SystemDll4Path[260];
        wchar_t SystemLegacyDllPath[260];
        wchar_t OfficialVersion[64];
        wchar_t OfficialProductName[128];
        wchar_t OfficialPublisher[128];
        wchar_t WinlogonVerifierDlls[512];
    };

    __declspec(dllexport) HRESULT WINAPI GlassSettings_SecureUxThemeQuery(
        GlassSettings_SecureUxThemeNativeQuery* out) noexcept;
    __declspec(dllexport) HRESULT WINAPI GlassSettings_SecureUxThemeActivate(
        const wchar_t* payloadFolder, BOOL reactivate) noexcept;
    __declspec(dllexport) HRESULT WINAPI GlassSettings_SecureUxThemeDeactivate() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SecureUxThemeEnsureLoaded() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SecureUxThemeCheckCleanupPending() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_SecureUxThemeTryDeleteSystemFiles() noexcept;
    /// Проверка известных параметров реестра платформы (Shared::RegistrySanity).
    /// Возвращает число некорректных значений; applyFixes — удалить их (умолчания не пишутся).
    __declspec(dllexport) DWORD WINAPI GlassSettings_ValidateRegistryState(BOOL applyFixes) noexcept;
    /// Базовые AttachList и BlockList текущего пользователя, если ключ пуст.
    /// Код: 0 ничего не писалось, 1 Attach, 2 Block, 3 оба, -1 сбой записи.
    __declspec(dllexport) int WINAPI GlassSettings_SeedDefaultProcessLists() noexcept;
    /// Legacy GlassUnins style-only preparation in OS-native rundll32.
    /// Does not remove IFEO/COM registrations or system files.
    /// Код выхода: биты 1 неверные аргументы, 2 перезагрузка, 4 стиль не восстановлен,
    /// 8 деактивация не удалась, 16 внешний SecureUxTheme (ничего не изменено).
    __declspec(dllexport) void CALLBACK GlassSettings_SecureUxThemeSetupV1W(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;
    /// OS-native stock .theme preparation via ThemeManager2 + optional font apply.
    /// V2 exit: 0 success, nonzero failure (new builds return the actual HRESULT).
    /// Never unregisters SecureUxTheme; the original MSI owns removal.
    __declspec(dllexport) void CALLBACK GlassSettings_SecureUxThemePrepareRemovalV2W(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;
    /// Query exit values: 0 unavailable, 1 inactive, 2 active, 3 activation pending, 4 deactivation pending, 5 external, 6 conflict.
    __declspec(dllexport) void CALLBACK GlassSettings_SecureUxThemeQueryStateV1W(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;
    /// Activation exit values: 0 active, 2 restart pending, 8 activation failed, 16 external installation (untouched).
    __declspec(dllexport) void CALLBACK GlassSettings_SecureUxThemeActivateSetupV1W(HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;

    /// Одноразовый билет HKLM для запуска GlassSetup.exe --modify из GlassSettings (UAC).
    __declspec(dllexport) void CALLBACK GlassSettings_IssueMaintenanceSetupTicketV1W(
        HWND hwnd, HINSTANCE instance, LPWSTR cmdLine, int show) noexcept;

    /// Built-in BlockList: единственный список в ProcessBlockList.h.
    __declspec(dllexport) DWORD WINAPI GlassSettings_GetBuiltInBlockListCount() noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_CopyBuiltInBlockListAt(
        DWORD index, wchar_t* buffer, DWORD cch) noexcept;
    __declspec(dllexport) BOOL WINAPI GlassSettings_IsBuiltInBlockList(const wchar_t* exeName) noexcept;

    enum GlassSettingsCrashProgressKind : unsigned int
    {
        GlassSettingsCrashProgressModule = 1,
        GlassSettingsCrashProgressModulesDone = 2,
        GlassSettingsCrashProgressSymbolStart = 3,
        GlassSettingsCrashProgressSymbolComplete = 4,
        GlassSettingsCrashProgressSymbolFailure = 5,
        GlassSettingsCrashProgressWalking = 6,
        GlassSettingsCrashProgressComplete = 7,
    };
    using GlassSettingsCrashProgressCallback = void (WINAPI*)(void* context, DWORD kind, DWORD current, DWORD total, const wchar_t* name);

    /// Встроенный анализ минидампа (SEH-защищённый StackWalkEx x64/x86 + .pdata + CALL-кандидаты).
    __declspec(dllexport) HRESULT WINAPI GlassSettings_AnalyzeCrashDumpV1(
        const wchar_t* dumpPath,
        const wchar_t* symbolPath,
        BOOL allowRemoteSymbols,
        char** outUtf8Json,
        DWORD* outByteLen) noexcept;
    __declspec(dllexport) HRESULT WINAPI GlassSettings_AnalyzeCrashDumpV2(
        const wchar_t* dumpPath,
        const wchar_t* symbolPath,
        BOOL allowRemoteSymbols,
        GlassSettingsCrashProgressCallback progress,
        void* progressContext,
        char** outUtf8Json,
        DWORD* outByteLen) noexcept;
    __declspec(dllexport) void WINAPI GlassSettings_FreeCrashDumpText(char* ptr) noexcept;

    /// Проверка цифровой подписи Authenticode файла (WinVerifyTrust + имя подписанта).
    __declspec(dllexport) HRESULT WINAPI GlassSettings_VerifyAuthenticodeFile(
        const wchar_t* filePath,
        wchar_t* signerOut,
        DWORD cchSigner) noexcept;

    /// Маски продуктов для GlassSettings_RunUpdateCheck (UpdateCheckNative.cpp).
    enum GlassSettingsUpdateProduct : DWORD
    {
        GlassSettings_UpdateProductGlass = 1u << 0,
        GlassSettings_UpdateProductOpenGlass = 1u << 1,
        GlassSettings_UpdateProductSecureUxTheme = 1u << 2,
        GlassSettings_UpdateProductAll = GlassSettings_UpdateProductGlass
            | GlassSettings_UpdateProductOpenGlass | GlassSettings_UpdateProductSecureUxTheme,
    };

    /// Единый механизм проверки обновлений (UpdateCheckNative.cpp): хост платформы
    /// вызывает его через rundll32 (GlassSettings_CheckUpdatesSilentRundll),
    /// GlassSettings — напрямую отсюда. Расписание (UpdateCheckInterval +
    /// <Product>UpdateLastCheckUtc), выбор продуктов по битности хоста/процесса
    /// и запись pending в реестр решает сама реализация. Общий билд Glass
    /// проверяет только x64-процесс (на x86-only установке — x86). При
    /// allowNotifyLaunch и включённом WindowsNotificationsEnabled новый pending
    /// дополнительно запускает GlassSettings.exe --notify-updates для тоста.
    __declspec(dllexport) BOOL WINAPI GlassSettings_RunUpdateCheck(
        BOOL force, BOOL allowNotifyLaunch, DWORD productMask) noexcept;

    /// Вход для rundll32: rundll32 GlassSettings.Native.dll,GlassSettings_CheckUpdatesSilentRundll
    /// (GLASS_UPDATECHECK_FORCE=1 — принудительно, в обход интервала).
    __declspec(dllexport) void WINAPI GlassSettings_CheckUpdatesSilentRundll(
        HWND hwnd, HINSTANCE hinst, LPSTR lpszCmdLine, int nCmdShow) noexcept;
}
