// Этап 7 (продолжение): HUD — один на пользователя.
//
// Правило (решение пользователя): включил HUD — занял; включает другой
// экземпляр — у предыдущего HUD гаснет; третий включил — гаснет у второго.
// Никаких отказов, очередей и ожиданий: побеждает тот, кто включил последним.
//
// Реализация: включение пишет карточку владельца (StudioArbiter), а каждый
// экземпляр с включённым HUD раз в 300 мс сверяет карточку с собой. Сверка
// идёт только пока HUD включён — у выключенного HUD никаких обращений к диску.
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;
using Microsoft.UI.Xaml;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    // Период сверки: 300 мс достаточно, чтобы «уступить» выглядело мгновенным,
    // но не читать карточку на каждом кадре.
    private const int HudOwnershipCheckMs = 300;

    private DispatcherTimer? _hudOwnershipTimer;
    // Самоподтверждение владения при пропавшей карточке — не чаще раза в 5 с,
    // чтобы сбой записи не превращался в поток предупреждений в журнале.
    private long _nextHudRepublishTick;
    // Тумблер меняется программно (уступка владения): обработчик не должен
    // принимать это за действие пользователя.
    private bool _syncingHudToggle;

    private void HudToggle_Checked(object sender, RoutedEventArgs e) => ClaimHudOwnership();

    private void HudToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_syncingHudToggle)
            return;
        ReleaseHudOwnership();
    }

    // Включение здесь: карточка перезаписывается нами, у прежнего владельца HUD
    // погаснет на его следующей сверке.
    private void ClaimHudOwnership()
    {
        if (_syncingHudToggle)
            return;
        StudioArbiter.PublishHudOwner(_projectFilePath ?? "", _studioHwnd);
        _nextHudRepublishTick = Environment.TickCount64 + 5000;
        SetHudEnabled(true);
        _hudOwnershipTimer ??= CreateHudOwnershipTimer();
        _hudOwnershipTimer.Start();
        StudioLog.Info("hud: on (owner card written).");
    }

    private void ReleaseHudOwnership()
    {
        _hudOwnershipTimer?.Stop();
        StudioArbiter.ReleaseHudOwner();
        SetHudEnabled(false);
        StudioLog.Info("hud: off.");
    }

    // Карточка владельца несёт имя открытого проекта: после открытия или
    // закрытия проекта её надо переписать, пока HUD включён здесь.
    private void RefreshHudOwnerCard()
    {
        if (HudToggle.IsChecked != true)
            return;
        StudioArbiter.PublishHudOwner(_projectFilePath ?? "", _studioHwnd);
    }

    private DispatcherTimer CreateHudOwnershipTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HudOwnershipCheckMs) };
        timer.Tick += (_, _) => CheckHudOwnership();
        return timer;
    }

    private void CheckHudOwnership()
    {
        // Карточки нет (почистили/снял прошлый владелец): подтверждаем владение
        // собой, иначе наш HUD останется «ничьим».
        if (!StudioArbiter.TryReadHudOwner(out var owner) || owner is null)
        {
            var now = Environment.TickCount64;
            if (now < _nextHudRepublishTick)
                return;
            _nextHudRepublishTick = now + 5000;
            StudioArbiter.PublishHudOwner(_projectFilePath ?? "", _studioHwnd);
            return;
        }
        if (owner.Pid == Environment.ProcessId)
            return;
        // Другой экземпляр включил HUD после нас — уступаем без вопросов.
        _hudOwnershipTimer?.Stop();
        SetHudEnabled(false);
        SetHudToggleChecked(false);
        StatusText.Text = F("Hud_TakenOverFormat", owner.Pid);
        StudioLog.Info($"hud: off (yielded to pid={owner.Pid}).");
    }

    private void SetHudToggleChecked(bool value)
    {
        _syncingHudToggle = true;
        try
        {
            HudToggle.IsChecked = value;
        }
        finally
        {
            _syncingHudToggle = false;
        }
    }
}
