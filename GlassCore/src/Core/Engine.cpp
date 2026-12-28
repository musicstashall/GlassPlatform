#include "CorePch.h"
#include "Core\Engine.h"
#include <GlassLogClient.h> // Release: DebugLog.h его не тянет

#include <cstdio>

#include <Core/Intercept/Hooks.h>
#include <Core/Intercept/IATRegistry.h>
#include "Subsystems\Animation.h"
#include "Subsystems\Menu.h"
#include "Subsystems\Tooltip.h"
#include "Subsystems\Controls.h"
#include "Subsystems\RenderText.h"
#include "Subsystems\ThemePaintRegistry.h"
#include "Subsystems\TextGlowClientRegistry.h"
#include "Subsystems\TextInkClientRegistry.h"
#include <Hooks/DropDown.h>
#include <Hooks/PaintTrace.h>
#include <Hooks/PatchProvider.h>
#include <Hooks/ApiProbe.h>
#include <Hooks/ComboLBox.h>
#include <Hooks/MonthCal.h>
#include <Hooks/DirectUI.h>
#include <Hooks/Button.h>
#include <Hooks/delphi/TToggleSwitchHooks.h>
#include <Hooks/delphi/TBackgroundHooks.h>
#include <Hooks/delphi/TInputIcons.h>
#include <Hooks/delphi/TPanelDraw.h>
#include <Hooks/delphi/RestoratorImages.h>
#include <Hooks/delphi/RestoratorCheckerboard.h>
#include <Hooks/delphi/THexDumpDraw.h>
#include <Hooks/delphi/TResVersionEditorDraw.h>
#include <Hooks/delphi/THintWindowDraw.h>
#include <Hooks/UpDown.h>
#include <Hooks/forms/FormsHooks.h>
#include <Subsystems/CtlColorProbe.h>
#include <Hooks/Static.h>
#include <Hooks/TreeView.h>
#include <Hooks/ListView.h>
#include <Hooks/ScrollBar.h>
#include <Hooks/Rebar.h>
#include <Hooks/delphi/TCoolBarDraw.h>
#include <Hooks/Tab.h>
#include <Hooks/Header.h>
#include <Hooks/Toolbar.h>
#include <Subsystems/PaintDispatcher.h>
#include <Hooks/RootWindowHooks.h>
#include <Hooks/EditControl.h>
#include <Hooks/UiRibbonHooks.h>
#include <Hooks/IeServer.h>
#include <Hooks/ExplorerFrame.h>
#include <Hooks/ImmersiveHooks.h>
#include <Hooks/ProgressBar.h>
#include <Hooks/StatusBar.h>
#include <Hooks/DateTimePicker.h>
#include <Hooks/ListBox.h>
#include <Hooks/ComboBoxControl.h>
#include <Hooks/TaskbarHooks.h>
#include <DXHelper.h>

namespace GlassCore::Engine
{
    static std::atomic<bool> g_initialized{ false };
    static std::atomic<bool> g_initInProgress{ false };
    static std::atomic<bool> g_initFailed{ false };
    // Последний успешно начатый шаг Initialize (для диагностики AV / soft-abort).
    static std::atomic<unsigned> g_initStep{ 0 };
    static std::atomic<ULONGLONG> g_initStartTick{ 0 };
    static std::atomic<HMODULE> g_module{ nullptr };

    static void LogInitStep(unsigned step) noexcept
    {
        g_initStep.store(step, std::memory_order_release);
        // Пофазовый тайминг старта (OutputDebugString виден в отладчике
        // даже в LogViewer-процессе, где pipe-лог подавлен): последняя
        // напечатанная фаза перед паузой — виновник медленного старта.
        const ULONGLONG startTick = g_initStartTick.load(std::memory_order_relaxed);
        if (startTick != 0)
        {
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Engine] init step=%u ms=%llu\n",
                step, GetTickCount64() - startTick);
        }
    }

    [[nodiscard]] bool IsReady() noexcept
    {
        return g_initialized.load(std::memory_order_acquire);
    }

    [[nodiscard]] bool InitFailed() noexcept
    {
        return g_initFailed.load(std::memory_order_acquire);
    }

    [[nodiscard]] bool IsActive() noexcept
    {
        // g_module remains set through engine shutdown. A failed initialization
        // also keeps ownership: AbortPartialInit may already have installed hooks.
        return g_initialized.load(std::memory_order_acquire) ||
               g_initInProgress.load(std::memory_order_acquire) ||
               g_initFailed.load(std::memory_order_acquire) ||
               g_module.load(std::memory_order_acquire) != nullptr;
    }

    bool Initialize(HMODULE module)
    {
        // H63: g_initialized только после успешного конца. H53 ставил true в начале —
        // AV в HWiNFO оставлял «полу-Engine», Shutdown зависал, Compat не выгружался.
        if (g_initialized.load(std::memory_order_acquire))
            return true;

        // H64: после SEH-abort не ретраить Initialize (повторный AV / CRT).
        if (g_initFailed.load(std::memory_order_acquire))
            return false;

        bool expected = false;
        if (!g_initInProgress.compare_exchange_strong(
                expected, true, std::memory_order_acq_rel, std::memory_order_acquire))
        {
            while (g_initInProgress.load(std::memory_order_acquire) &&
                   !g_initialized.load(std::memory_order_acquire) &&
                   !g_initFailed.load(std::memory_order_acquire))
            {
                Sleep(1);
            }
            return g_initialized.load(std::memory_order_acquire);
        }

        if (g_initialized.load(std::memory_order_acquire))
        {
            g_initInProgress.store(false, std::memory_order_release);
            return true;
        }

        if (g_initFailed.load(std::memory_order_acquire))
        {
            g_initInProgress.store(false, std::memory_order_release);
            return false;
        }

        const ULONGLONG initStartTick = GetTickCount64();
        g_initStartTick.store(initStartTick, std::memory_order_relaxed);

        // Зонд при незапущенной платформе (этап 5): полная инициализация
        // сначала снимает ApiProbe — детуры зонда и продуктовые не сосуществуют.
        // If a detour cannot be removed, do not install the product hooks on
        // top of a partially stopped probe. Гейт IsActive: в обычном процессе
        // платформы (LogViewer и др.) зонд не запускался — Stop() там лишний
        // вызов с drain-ожиданиями на старте каждого процесса; в master его
        // в Initialize не было вовсе.
        if (GlassCore::ApiProbe::IsActive())
        {
            const ULONGLONG stopStart = GetTickCount64();
            const bool stopped = GlassCore::ApiProbe::Stop();
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Engine] ApiProbe stop at init ok=%d ms=%llu\n",
                stopped ? 1 : 0, GetTickCount64() - stopStart);
            if (!stopped)
            {
                g_initInProgress.store(false, std::memory_order_release);
                return false;
            }
        }

        g_module = module;
        LogInitStep(1);
        // Инициализация Buffered Paint API (требуется для BeginBufferedPaint)
        BufferedPaintInit();
        LogInitStep(2);
        // Адреса DrawThemeBackgroundEx/DrawThemeText в uxtheme — до Hooks::Install, иначе при
        // ScanExistingModules: Prepare должен выставить адреса uxtheme до первой paint-сессии DirectUI (DTBEx).
        GlassCore::DirectUI::Prepare();
        LogInitStep(3);
        // 1) Устанавливаем минихук (скан модулей + LdrDllNotification)
        GlassCore::Hooks::Install();
        LogInitStep(4);

        // 2) Подготовка подсистем (без включения хуков)
        GlassCore::Menu::Prepare();
        GlassCore::Tooltip::Prepare();
        GlassCore::Controls::Prepare();
        GlassCore::Text::Prepare();
        GlassCore::DropDown::Prepare();
        GlassCore::ComboLBox::Prepare();
        GlassCore::ComboBoxControl::Prepare();
        GlassCore::MonthCal::Prepare();
        GlassCore::ProgressBarControl::Prepare();
        GlassCore::StatusBarControl::Prepare();
        GlassCore::DateTimePickerControl::Prepare();
        GlassCore::ListBoxControl::Prepare();
        GlassCore::DirectUI::Prepare();
        GlassCore::Button::Prepare();
        GlassCore::UpDownControl::Prepare();
        GlassCore::Hooks::Immersive::Prepare();
        GlassCore::StaticControl::Prepare();
        GlassCore::TreeViewControl::Prepare();
        GlassCore::ListViewControl::Prepare();
        GlassCore::ScrollBar::Prepare();
        GlassCore::RebarControl::Prepare();
        GlassCore::CoolBarControl::Prepare();
        GlassCore::TabControl::Prepare();
        GlassCore::HeaderControl::Prepare();
        GlassCore::ToolbarControl::Prepare();
        GlassCore::EditControl::Prepare();
        GlassCore::IeServerControl::Prepare();
        GlassCore::ExplorerFrameControl::Prepare();
        LogInitStep(5); // после всех Prepare

        // 3) Запуск подсистем (резолвим адреса, готовим trampolines)
        GlassCore::Menu::Startup();
        GlassCore::Tooltip::Startup();
        GlassCore::Controls::Startup();
        GlassCore::ThemePaint::LoadFromRegistry();
        GlassCore::ThemePaint::RefreshCachedForegroundWindow();
        GlassCore::Text::Startup();
        GlassCore::DropDown::Startup();
        GlassCore::ComboLBox::Startup();
        GlassCore::ComboBoxControl::Startup();
        GlassCore::DirectUI::Startup();
        LogInitStep(6); // до Button/Forms/Root Startup
        // Button, StaticControl и MonthCal регистрируют провайдеров до PaintDispatcher::Startup
        GlassCore::Button::Startup();
        GlassCore::DelphiToggle::Startup();
        GlassCore::DelphiBackground::Startup();
        GlassCore::DelphiPanel::Startup();
        GlassCore::RestoratorCheckerboard::Startup();
        GlassCore::RestoratorImages::Startup();
        GlassCore::DelphiHexDump::Startup();
        GlassCore::DelphiResVersionEditor::Startup();
        GlassCore::DelphiHint::Startup();
        GlassCore::UpDownControl::Startup();
        GlassCore::FormsHooks::Startup();
        GlassCore::Hooks::Immersive::Startup();
        GlassCore::StaticControl::Startup();
        GlassCore::TreeViewControl::Startup();
        GlassCore::ListViewControl::Startup();
        GlassCore::ScrollBar::Startup();
        GlassCore::RebarControl::Startup();
        GlassCore::CoolBarControl::Startup();
        GlassCore::TabControl::Startup();
        GlassCore::HeaderControl::Startup();
        GlassCore::ToolbarControl::Startup();
        GlassCore::MonthCal::Startup();
        GlassCore::ProgressBarControl::Startup();
        GlassCore::StatusBarControl::Startup();
        GlassCore::ListBoxControl::Startup();
        GlassCore::DateTimePickerControl::Startup();
        GlassCore::EditControl::Startup();
        GlassCore::DelphiInputIcons::Startup();
        GlassCore::UiRibbon::Startup();
        GlassCore::Root::Startup();
        GlassCore::PatchProvider::Startup(); // этап 4: сессионные провайдеры патча
        GlassCore::ExplorerFrameControl::Startup();
        GlassCore::IeServerControl::Startup();
        // PaintDispatcher запускается последним среди Startup — провайдеры уже зарегистрированы
        GlassCore::PaintDispatcher::Startup();
        // Предпрогрев исполняемых страниц трамплинов — вне видимых paint-кадров.
        GlassCore::Hooks::IATRegistry::Instance().PreallocatePages(2);

        // WinUI backdrop hooks: включаются по жизненному циклу PopupWindowSiteBridge
        // (первый Attach / последний Detach) через WndCompat -> экспорт GlassCore.

        g_initialized.store(true, std::memory_order_release);
        g_initInProgress.store(false, std::memory_order_release);
        // Постоянная тайминг-диагностика старта процесса платформы
        // (LogViewer и др.): суммарное время Initialize одной строкой.
        DebugLog(DBG_IMPORTANT, L"[GlassCore][Engine] Initialize done ms=%llu\n",
            GetTickCount64() - initStartTick);
        return true;
    }

    void AbortPartialInit() noexcept
    {
        if (g_initialized.load(std::memory_order_acquire))
            return;

        const unsigned step = g_initStep.load(std::memory_order_acquire);

        // H64/H66: AV после Hooks::Install (step>=4, доказано HWiNFO) — снять IAT.
        // H65 soft-without-Uninstall → UAF HookHelper/strcmp (дамп) + hang unload. Не повторять.
        if (step >= 4)
            GlassCore::Hooks::Uninstall();
        g_module = nullptr;
        g_initFailed.store(true, std::memory_order_release);
        g_initInProgress.store(false, std::memory_order_release);
    }

    bool InitializeSealed(HMODULE module) noexcept
    {
        if (g_initialized.load(std::memory_order_acquire))
            return true;
        if (g_initFailed.load(std::memory_order_acquire))
            return false;

        __try
        {
            return Initialize(module);
        }
        __except (EXCEPTION_EXECUTE_HANDLER)
        {
            AbortPartialInit();
            return false;
        }
    }

    void HostExitShutdown() noexcept
    {
        // Ступень 1 выгрузки зонда — первой, как в Shutdown: платформенный
        // стоп в master останавливал пробу внутри ComboLBox::Shutdown.
        // Только если зонд реально активен: в probe-less процессах Stop()
        // добавлял drain-ожидания к каждому завершению (регрессия LogViewer).
        if (GlassCore::ApiProbe::IsActive())
            (void)GlassCore::ApiProbe::Stop();

        if (!g_initialized.exchange(false))
            return;

        GlassCore::PaintTrace::DetachAll();
        GlassCore::Animation::ShutdownHostExit();
        BufferedPaintUnInit();
        GlassCore::Hooks::Uninstall();
        Shared::DXHelper::ReleaseAllLazyGraphicsResources();
        g_module = nullptr;
    }

    void Shutdown()
    {
        const ULONGLONG shutdownStartTick = GetTickCount64();
        // Ступень 1 единой выгрузки GlassCore — первой ступенью платформенного
        // стопа, до PaintTrace и подсистем, и даже в образе без движка
        // (probe-only: GlassCore_Shutdown мог прийти до инициализации):
        // GlassCompat освобождает образ только при неактивном зонде
        // (гейт GlassCore_IsApiProbeActive), а зонд обязан остановиться здесь,
        // как проба останавливалась в master внутри ComboLBox::Shutdown.
        if (GlassCore::ApiProbe::IsActive() && !GlassCore::ApiProbe::Stop())
            DebugLog(DBG_WARNING, L"[GlassCore][Engine] ApiProbe stop incomplete at shutdown; probe image must stay loaded\n");

        if (!g_initialized.exchange(false))
        {
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Engine] Shutdown (not initialized) ms=%llu\n",
                GetTickCount64() - shutdownStartTick);
            return;
        }

        {
            const ULONGLONG paintTraceTick = GetTickCount64();
            GlassCore::PaintTrace::DetachAll();
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Engine] Shutdown PaintTrace detach ms=%llu\n",
                GetTickCount64() - paintTraceTick);
        }

        // 0) Сначала останавливаем анимационный поток
        {
            const ULONGLONG animTick = GetTickCount64();
            GlassCore::Animation::Shutdown();
            DebugLog(DBG_IMPORTANT, L"[GlassCore][Engine] Shutdown Animation ms=%llu\n",
                GetTickCount64() - animTick);
        }

        GlassCore::Hooks::TaskbarHooks::Shutdown();

        GlassCore::Root::Shutdown();
        GlassCore::UiRibbon::Shutdown();
        GlassCore::ExplorerFrameControl::Shutdown();

        // 1) Остановка подсистем
        GlassCore::Menu::Shutdown();
        GlassCore::Tooltip::Shutdown();
        GlassCore::Controls::Shutdown();
        GlassCore::Text::Shutdown();
        GlassCore::ThemePaint::ClearThemePaintPreviewAlpha();
        GlassCore::ThemePaint::ClearCachedForegroundWindow();
        GlassCore::ThemePaint::ClearAllThemePaintRootNcState();
        GlassCore::TextGlow::ClearAllTextGlowClients();
        GlassCore::TextInk::ClearAllTextInkClients();
        GlassCore::DropDown::Shutdown();
        GlassCore::ComboBoxControl::Shutdown();
        GlassCore::ComboLBox::Shutdown();
        GlassCore::MonthCal::Shutdown();
        GlassCore::DateTimePickerControl::Shutdown();
        GlassCore::ListBoxControl::Shutdown();
        GlassCore::StatusBarControl::Shutdown();
        GlassCore::ProgressBarControl::Shutdown();
        GlassCore::DirectUI::Shutdown();
        GlassCore::DelphiHint::Shutdown();
        GlassCore::DelphiResVersionEditor::Shutdown();
        GlassCore::DelphiHexDump::Shutdown();
        GlassCore::RestoratorImages::Shutdown();
        GlassCore::RestoratorCheckerboard::Shutdown();
        GlassCore::DelphiPanel::Shutdown();
        GlassCore::DelphiInputIcons::Shutdown();
        GlassCore::DelphiBackground::Shutdown();
        GlassCore::DelphiToggle::Shutdown();
        GlassCore::Button::Shutdown();
        GlassCore::UpDownControl::Shutdown();
        GlassCore::FormsHooks::Shutdown();
        GlassCore::CtlColorProbe::Shutdown();
        GlassCore::Hooks::Immersive::Shutdown();
        GlassCore::StaticControl::Shutdown();
        GlassCore::TreeViewControl::Shutdown();
        GlassCore::ScrollBar::Shutdown();
        GlassCore::ListViewControl::Shutdown();
        GlassCore::RebarControl::Shutdown();
        GlassCore::CoolBarControl::Shutdown();
        GlassCore::TabControl::Shutdown();
        GlassCore::HeaderControl::Shutdown();
        GlassCore::ToolbarControl::Shutdown();
        GlassCore::EditControl::Shutdown();
        GlassCore::IeServerControl::Shutdown();

        // PaintDispatcher выключается последним — после всех контролов
        GlassCore::PaintDispatcher::Shutdown();

        BufferedPaintUnInit();
        // 2) Снимаем минихук до освобождения DComp/D3D/D2D: иначе детур может обратиться к уже
        // уничтоженным COM-объектам (AV в d3d11/dcomp и т.п.).
        GlassCore::Hooks::Uninstall();

        Shared::DXHelper::ReleaseAllLazyGraphicsResources();

        g_module = nullptr;

        DebugLog(DBG_IMPORTANT, L"[GlassCore][Engine] Shutdown done ms=%llu\n",
            GetTickCount64() - shutdownStartTick);
#if defined(GLASS_ENABLE_LOGGING) && !defined(GLASS_LOG_SERVER) && defined(_DEBUG)
        Shared::Log::GlassLogClient::Instance().Stop();
#endif
    }

    void Tick()
    {
    }
}