// Этап 7 (продолжение): HUD — один на пользователя, обмен по каналу сообщений.
//
// Правило: включил HUD — занял; включает другой — у предыдущего HUD гаснет.
// Одна запись владельца на все экземпляры, один держатель HUD. Взаимодействие
// идёт по окну владельца (StudioHudChannel):
//   * включение читает запись, проверяет, живы ли pid и окно, и шлёт в это окно
//     сообщение «отпусти HUD»;
//   * владелец по сообщению гасит свой HUD, снимает тумблер и стирает запись;
//   * новый владелец записывает себя и включает HUD.
// Запись, за которой уже нет ни процесса, ни окна, владельцем не считается:
// её стирает и перезаписывает на себя тот, кто включает HUD. Опроса нет —
// всё происходит по сообщению.
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;
using Microsoft.UI.Xaml;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    private static readonly UIntPtr HudSubclassId = new(0x4753); // "GS"

    // Окно, которому принадлежит канал: сабкласс-процедура статическая.
    private static MainWindow? s_hudChannelTarget;
    private static readonly NativeMethods.SubclassProc HudSubclassProc = OnHudChannelMessage;
    private bool _hudSubclassInstalled;
    private bool _syncingHudToggle;

    private void InstallHudChannel()
    {
        if (_studioHwnd == IntPtr.Zero || _hudSubclassInstalled)
            return;
        if (StudioHudChannel.ReleaseMessage == 0)
        {
            StudioLog.Warn("hud channel: release message is unavailable; HUD is not arbitrated.");
            return;
        }
        s_hudChannelTarget = this;
        _hudSubclassInstalled = NativeMethods.SetWindowSubclass(
            _studioHwnd, HudSubclassProc, HudSubclassId, IntPtr.Zero);
        if (!_hudSubclassInstalled)
            StudioLog.Warn("hud channel: window subclassing failed; HUD is not arbitrated.");
        else
            StudioLog.Info($"hud channel: ready hwnd=0x{_studioHwnd.ToInt64():X} msg=0x{StudioHudChannel.ReleaseMessage:X}");
    }

    private void CloseHudChannel()
    {
        StudioHudChannel.ClearOwner(_studioHwnd);
        if (_hudSubclassInstalled && _studioHwnd != IntPtr.Zero)
            NativeMethods.RemoveWindowSubclass(_studioHwnd, HudSubclassProc, HudSubclassId);
        _hudSubclassInstalled = false;
        s_hudChannelTarget = null;
    }

    private static IntPtr OnHudChannelMessage(
        IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data)
    {
        if (msg == StudioHudChannel.ReleaseMessage)
        {
            s_hudChannelTarget?.OnHudReleaseRequested(wParam.ToInt32());
            return IntPtr.Zero;
        }
        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    // Пришло «отпусти HUD» от другого экземпляра (pid в wParam): гасим свой
    // HUD и стираем свою запись. Работаем на UI-потоке, обработчик короткий.
    private void OnHudReleaseRequested(int requesterPid)
    {
        if (HudToggle.IsChecked != true)
        {
            StudioLog.Info($"hud channel: release request from pid={requesterPid} ignored; HUD is off here.");
            return;
        }
        SetHudEnabled(false);
        SetHudToggleChecked(false);
        StudioHudChannel.ClearOwner(_studioHwnd);
        StatusText.Text = requesterPid > 0
            ? F("Hud_TakenOverFormat", requesterPid)
            : T("Hud_TakenOverUnknown");
        StudioLog.Info($"hud channel: HUD released for pid={requesterPid}.");
    }

    private void HudToggle_Checked(object sender, RoutedEventArgs e) => ClaimHudOwnership();

    private void HudToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_syncingHudToggle)
            return;
        StudioHudChannel.ClearOwner(_studioHwnd);
        SetHudEnabled(false);
        StudioLog.Info("hud: off.");
    }

    // Включение HUD: спросить текущего владельца, записать себя, включить.
    private void ClaimHudOwnership()
    {
        if (_syncingHudToggle)
            return;
        StudioHudChannel.Claim(_studioHwnd, out var previousPid);
        SetHudEnabled(true);
        if (previousPid > 0)
            StatusText.Text = F("Hud_TookOverFormat", previousPid);
        StudioLog.Info(previousPid > 0
            ? $"hud: on (took over from pid={previousPid})."
            : "hud: on (claimed).");
    }

    // Запись владельца несёт только pid/hwnd/время старта, но переиздаём её
    // при смене проекта: так владелец остаётся «свежим» после долгой работы.
    private void RefreshHudOwnerRecord()
    {
        if (HudToggle.IsChecked != true)
            return;
        StudioHudChannel.PublishOwner(_studioHwnd);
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
