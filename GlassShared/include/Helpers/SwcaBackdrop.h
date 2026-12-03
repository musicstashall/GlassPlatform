#pragma once
#include <Windows.h>
#include <dwmapi.h>
#include <string_view>

namespace Shared::SwcaBackdrop
{
    struct WindowBackdropWriteResult
    {
        BOOL SetAttempted{};
        BOOL SetSucceeded{};
        DWORD SetError{};
        DWORD AccentState{};
        DWORD AccentFlags{};
        DWORD TintAbgr{};
        BOOL ClipRequired{};
        HRESULT ClipResult{};
    };

    /// Реестр BWM: тип эффекта (engine 0…8); для part=Root — Root\Active|Inactive\EffectType.
    /// skipNcRendering: если true, пропускает TriggerWindowNCRendering (для отложенного вызова после cloaking).
    void SetWindowBackdrop(HWND hwnd, BOOL dropShadow, DWORD tintAbgr, int effectTypeReg, bool skipNcRendering = false,
        bool flyoutBackdrop = false, WindowBackdropWriteResult* result = nullptr) noexcept;

    void SetImmersiveDarkMode(HWND hwnd, BOOL dark) noexcept;

    /// Win10: принудительно завершить DWM composition commit уже записанного ET3/ET4
    /// через 1px size transition. Вызывается только владельцем HWND; root-путь сам решает,
    /// когда такой commit нужен. Нужен GlassSettings после записи на скрытый HWND и при
    /// смене tint без смены AccentState.
    [[nodiscard]] bool CommitWin10WindowBackdrop(HWND hwnd, bool flush) noexcept;

    /// Читает `part` (например `Root`), подмешивает альфу из GlassOpacity, применяет SWCA + рамку Win11 + переход DWM.
    void ApplyChromeFromBwmPart(HWND hwnd, bool darkMode, std::wstring_view part) noexcept;

    /// Win10 (<22000): true, если для hwnd уже выполнен переход в SWCA Acrylic (4)
    /// и окно по-прежнему находится в ACCENT_ENABLE_ACRYLICBLURBEHIND.
    [[nodiscard]] bool IsWin10AcrylicPrimed(HWND hwnd) noexcept;

    /// Win11: окно подходит для прозрачного SWCA-акрилового заголовка
    /// (GA_ROOT, WS_THICKFRAME/WS_DLGFRAME, не layered/UWP/tray/tooltip/tool-window,
    /// не IsHwndBackdropExempt, root-режим = SWCA).
    [[nodiscard]] bool IsWin11AcrylicTitlebarEligible(HWND hwnd) noexcept;

    /// Win11: для hwnd уже применён ненулевой режим заголовка (окно помечено property).
    [[nodiscard]] bool IsWin11AcrylicTitlebarApplied(HWND hwnd) noexcept;

    /// Win11: отложенно переутверждает caption NONE (+blur/extend) на потоке-владельце
    /// после WM_NCACTIVATE/WM_ACTIVATE, когда приложение/DWM успели вернуть системный заголовок.
    void ReassertWin11AcrylicTitlebar(HWND hwnd) noexcept;

    /// Timer ID интерполяции тинта active↔inactive (WndCompat dispatcher на потоке-владельце).
    inline constexpr UINT_PTR kSwcaTintTimerId = 0x4751;

    /// SWCA (Win11 ET 4/5, Win10 ET 3/4): прочитать текущий тинт из WCA_ACCENT_POLICY
    /// (или из кэша последнего применённого тинта, если GWCA не отдаёт accent policy).
    [[nodiscard]] bool TryGetSwcaAccentTint(HWND hwnd, DWORD& outAbgr) noexcept;

    /// `Root\StateTintAnimation` (1 — включено; нет ключа или 0 — выключено).
    [[nodiscard]] bool IsSwcaTintAnimationEnabled() noexcept;

    /// `Root\StateTintAnimationDuration` в мс (пресеты UI: 100/200/300/400; допускается 50…1000).
    [[nodiscard]] UINT ReadSwcaTintAnimationDurationMs() noexcept;

    /// Подготавливает интерполяцию GradientColor (ABGR) от from к to; состояние — в window properties.
    /// Win11 ET 4 → AccentFlags=0, ET 5 → MODERN_ACRYLIC_RECIPE; Win10 ET 3 → BLURBEHIND,
    /// ET 4 → ACRYLICBLURBEHIND, с флагами последнего применения (blur-rect/border).
    /// SPI_GETCLIENTAREAANIMATION. true — нужно запустить таймер (WM_GLASS_SWCA_TINT_ANIM).
    [[nodiscard]] bool PrepareSwcaTintAnimation(
        HWND hwnd, DWORD fromAbgr, DWORD toAbgr, int effectTypeReg) noexcept;

    /// Запускает анимацию перехода тинта от текущего применённого тинта к toAbgr для
    /// собственного host-окна (например, GlassSettings) на потоке-владельце окна с учётом
    /// общих параметров анимации окон рабочего стола (`Root\StateTintAnimation`,
    /// `Root\StateTintAnimationDuration` при durationMs == 0 и `SPI_GETCLIENTAREAANIMATION`).
    /// На Win10 ET4 для развёрнутого окна (IsZoomed) возвращает false (1px шаг высоты невозможен),
    /// позволяя вызывающей стороне применить целевой тинт синхронно.
    [[nodiscard]] bool StartHostSwcaTintAnimation(
        HWND hwnd, DWORD toAbgr, int effectTypeReg, UINT durationMs = 0u) noexcept;

    /// Запускает SetTimer на потоке-владельце окна (вызывать из обработчика WM_GLASS_SWCA_TINT_ANIM).
    void StartSwcaTintAnimation(HWND hwnd) noexcept;

    /// Один кадр интерполяции; false — анимация завершена/неактивна (таймер можно убить).
    [[nodiscard]] bool TickSwcaTintAnimation(HWND hwnd) noexcept;

    /// Сбрасывает состояние интерполяции (смена эффекта/NoBackdrop/detach).
    void CancelSwcaTintAnimation(HWND hwnd) noexcept;

    [[nodiscard]] bool IsSwcaTintAnimationActive(HWND hwnd) noexcept;

    /// Win10 (<22000): обновляет область обрезки SWCA-бэкдропа через DwmpUpdateAccentBlurRect
    /// (dwmapi.dll ordinal 159) по видимым границам DWMWA_EXTENDED_FRAME_BOUNDS, чтобы
    /// SWCA не выступал на невидимую DWM-рамку окон (WS_THICKFRAME / WS_DLGFRAME) слева/справа/снизу.
    /// При reset=true сбрасывает область в {-1,0,0,0} и снимает маркер с окна.
    /// При force=false пропускает повторный вызов DWM, если вычисленный rect не изменился.
    void SyncWin10AccentBlurRect(HWND hwnd, bool reset = false, bool force = false, bool log = true) noexcept;

    /// Win10 (<22000): помечает активный цикл ресайза/перетаскивания (WM_ENTERSIZEMOVE/WM_EXITSIZEMOVE),
    /// чтобы во время live-ресайза использовать кэшированные отступы рамки без отставания DWMWA_EXTENDED_FRAME_BOUNDS.
    /// При active=false снимает флаг и синхронизирует итоговый rect.
    void SetWin10SizeMoveActive(HWND hwnd, bool active) noexcept;

    /// Win10 (<22000): true во время синхронного 1px-толчка KickWin10AcrylicWindowSize (h-1 ↔ h),
    /// чтобы RootSubclassProc подавлял WM_WINDOWPOSCHANGED/WM_SIZE и не вызывал перевёрстку
    /// и мерцание содержимого окна (DirectUI/UIRibbon/ListView), пока DWM пересобирает акрил.
    [[nodiscard]] bool IsWin10AcrylicKickActive(HWND hwnd) noexcept;

    /// Диагностический счётчик подавленных WM_WINDOWPOSCHANGED/WM_SIZE во время 1px-толчка.
    void NotifyWin10AcrylicKickSuppressed() noexcept;

    /// Win10 (<22000): очищает локальный кэш и window property обрезки SWCA при WM_NCDESTROY / detach.
    void ClearWin10AccentBlurRectCache(HWND hwnd) noexcept;
}
