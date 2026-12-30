// Этап 7 (продолжение): HUD — один на пользователя, обмен по каналу сообщений.
//
// Правило: включил HUD — занял; включает другой — у предыдущего HUD гаснет.
// Одна запись владельца на все экземпляры, один держатель HUD. Важна не запись,
// а хуки: держатель навешивает WH_MOUSE_LL и WH_KEYBOARD_LL, и Windows зовёт
// хуки всех процессов — пока прежний держатель их не снял, две студии делят
// курсор, ESC и прицел.
//
// Порядок (StudioHudChannel):
//   * включение читает запись, проверяет живость pid и окна и шлёт в это окно
//     сообщение «отпусти HUD» синхронным SendMessage — вызов возвращается, когда
//     держатель уже отпустил захват;
//   * владелец по сообщению отменяет сессию захвата (именно это снимает хуки),
//     гасит HUD, снимает тумблер, стирает запись и отвечает, что хуков нет;
//   * только после такого ответа новый владелец записывает себя и включает HUD;
//     не подтвердили — HUD остаётся выключенным, запись за держателем.
// Запись, за которой уже нет ни процесса, ни окна, владельцем не считается:
// хуков за ней нет, её стирает и перезаписывает на себя тот, кто включает HUD.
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
            return s_hudChannelTarget?.OnHudReleaseRequested(wParam.ToInt32()) ?? IntPtr.Zero;
        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    // Пришло «отпусти HUD» от другого экземпляра (pid в wParam). Отвечаем 1
    // только когда хуки действительно сняты: пока они живы, второй захват
    // включать нельзя. Работаем на UI-потоке, обработчик короткий.
    private IntPtr OnHudReleaseRequested(int requesterPid)
    {
        var hadHud = HudToggle.IsChecked == true;
        // Отмена сессии — это и есть освобождение хуков мыши и клавиатуры.
        var released = _probe?.ReleaseForHandover() ?? true;
        if (released)
        {
            // Строку состояния меняем, только если HUD здесь был включён: иначе
            // «HUD отключён: другая студия включила его у себя» сообщало бы о
            // том, чего не было, — HUD здесь просто не был включён.
            if (hadHud)
            {
                SetHudToggleChecked(false);
                StatusText.Text = requesterPid > 0
                    ? F("Hud_TakenOverFormat", requesterPid)
                    : T("Hud_TakenOverUnknown");
            }
            StudioHudChannel.ClearOwner(_studioHwnd);
            StudioLog.Info($"hud channel: hooks released for pid={requesterPid} (hadHud={hadHud}).");
            return new IntPtr(1);
        }
        // Захват не снялся (overlay-поток занят): остаёмся держателем, запись не
        // трогаем — повторное сообщение придёт, когда он освободится.
        StatusText.Text = T("Hud_ReleaseFailed");
        StudioLog.Warn($"hud channel: could not release hooks for pid={requesterPid}; still the owner.");
        return IntPtr.Zero;
    }

    private void HudToggle_Checked(object sender, RoutedEventArgs e) => ClaimHudOwnership();

    private void HudToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_syncingHudToggle)
            return;
        StudioHudChannel.ClearOwner(_studioHwnd);
        // Строку футера пишем до выключения захвата: подсказка обязана
        // отреагировать на тумблер, даже если оверлей ответит ошибкой.
        StatusText.Text = ReadyStatusText();
        StudioLog.Info("hud: off.");
        try
        {
            SetHudEnabled(false);
        }
        catch (Exception ex)
        {
            // Сбой оверлея не должен ни оставить хуки, ни сорвать обработчик.
            StudioLog.Warn("hud toggle off failed: " + ex.Message);
            App.LogCrash("MainWindow.HudToggle_Unchecked", ex);
        }
    }

    // Включение HUD: спросить держателя, дождаться снятия его хуков и только
    // тогда записать себя и включить HUD.
    private void ClaimHudOwnership()
    {
        if (_syncingHudToggle)
            return;
        var claim = StudioHudChannel.Claim(_studioHwnd);
        if (!claim.Acquired)
        {
            SetHudToggleChecked(false);
            StatusText.Text = claim.RecordFailed
                ? T("Hud_OwnerNotSaved")
                : F("Hud_HeldByFormat", claim.HeldByPid);
            return;
        }
        // Строку футера пишем до включения захвата и вне try: подсказка «включите
        // HUD» не должна оставаться на экране при уже включённом HUD, даже если
        // оверлей потом ответит ошибкой. ReadyStatusText читает сам тумблер,
        // поэтому текст сразу соответствует новому состоянию.
        StatusText.Text = claim.HeldByPid > 0
            ? F("Hud_TookOverFormat", claim.HeldByPid)
            : ReadyStatusText();
        StudioLog.Info(claim.HeldByPid > 0
            ? $"hud: on (took over from pid={claim.HeldByPid})."
            : "hud: on (claimed).");
        try
        {
            SetHudEnabled(true);
        }
        catch (Exception ex)
        {
            StudioLog.Warn("hud toggle on failed: " + ex.Message);
            App.LogCrash("MainWindow.ClaimHudOwnership", ex);
        }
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
