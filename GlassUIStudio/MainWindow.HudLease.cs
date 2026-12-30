// Этап 7 (продолжение): HUD — эксклюзивный ресурс между экземплярами студии.
//
// Глобальная горячая клавиша зонда эксклюзивна на уровне ОС (RegisterHotKey),
// а HUD — нет: у каждого экземпляра своя кнопка захвата, и два включённых HUD
// означают два прицеливания с LL-хуками, курсором и ESC одновременно. Поэтому
// включение HUD захватывает токен StudioArbiter:
//   * свободен — включаем HUD здесь;
//   * занят — просим владельца уступить и коротко ждём токен на таймере UI;
//   * уступили — включаем HUD здесь, прежний владелец гасит свой;
//   * не уступили — HUD остаётся выключенным, в строке состояния — кто держит.
// Аренда снимается при выключении тумблера и при закрытии студии.
using GlassUIStudio.Services;
using GlassUIStudio.Services.Project;
using Microsoft.UI.Xaml;

namespace GlassUIStudio;

public sealed partial class MainWindow
{
    private const int HudClaimRetryMs = 100;
    private const int HudClaimTimeoutMs = 1500;

    private StudioHudLease? _hudLease;
    private DispatcherTimer? _hudClaimTimer;
    private long _hudClaimDeadline;
    // Экземпляр, который держал HUD на момент отказа: карточка к моменту
    // таймаута может быть уже переписана или удалена.
    private StudioSessionInfo? _hudBlocker;
    // Тумблер меняется программно (захват/уступка): обработчики не должны
    // приниматься за действие пользователя.
    private bool _syncingHudToggle;

    private void HudToggle_Checked(object sender, RoutedEventArgs e) => ClaimHud();

    private void HudToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_syncingHudToggle)
            return;
        // Пользователь выключил тумблер, пока шёл спор за токен: ожидание
        // снимаем, иначе оно включит HUD уже после отказа.
        StopHudClaimTimer();
        _hudBlocker = null;
        ReleaseHudLease();
        SetHudEnabled(false);
    }

    private void ClaimHud()
    {
        if (_syncingHudToggle)
            return;
        if (_hudLease is not null)
        {
            // Уже владеем: повторный клик только подтверждает видимость.
            SetHudEnabled(true);
            return;
        }
        if (StudioArbiter.TryAcquireHud(out var lease) && lease is not null)
        {
            AttachHudLease(lease);
            SetHudEnabled(true);
            return;
        }
        // Занято другим экземпляром: просим уступить и ждём токен на таймере.
        StudioArbiter.AskHudOwnerToStandDown(out _hudBlocker);
        _hudClaimDeadline = Environment.TickCount64 + HudClaimTimeoutMs;
        _hudClaimTimer ??= CreateHudClaimTimer();
        _hudClaimTimer.Start();
        StudioLog.Info("hud lease: token is held elsewhere; waiting for stand-down.");
    }

    private DispatcherTimer CreateHudClaimTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(HudClaimRetryMs) };
        timer.Tick += (_, _) =>
        {
            if (StudioArbiter.TryAcquireHud(out var lease) && lease is not null)
            {
                StopHudClaimTimer();
                AttachHudLease(lease);
                SetHudEnabled(true);
                return;
            }
            if (Environment.TickCount64 < _hudClaimDeadline)
                return;
            StopHudClaimTimer();
            RefuseHudClaim();
        };
        return timer;
    }

    private void StopHudClaimTimer() => _hudClaimTimer?.Stop();

    private void AttachHudLease(StudioHudLease lease)
    {
        _hudLease?.Dispose();
        _hudLease = lease;
        lease.Preempted += OnHudLeasePreempted;
        StudioArbiter.WriteHudOwnerCard(_projectFilePath ?? "", _studioHwnd);
        StudioLog.Info("hud enabled here; owner card written.");
    }

    // Карточка владельца несёт имя открытого проекта: после открытия или
    // закрытия проекта её надо переписать, иначе отказ/уступка назовут
    // устаревший проект.
    private void RefreshHudOwnerCard()
    {
        if (_hudLease is null)
            return;
        StudioArbiter.WriteHudOwnerCard(_projectFilePath ?? "", _studioHwnd);
    }

    private void ReleaseHudLease()
    {
        var lease = _hudLease;
        if (lease is null)
            return;
        _hudLease = null;
        lease.Preempted -= OnHudLeasePreempted;
        lease.Dispose();
    }

    // Другой экземпляр просит HUD: приходим на UI-поток (мьютекс отпускается
    // там же, где захвачен) и гасим HUD молча, оставив строку состояния.
    private void OnHudLeasePreempted()
    {
        if (!DispatcherQueue.TryEnqueue(OnHudPreemptedOnUi))
            StudioLog.Warn("hud lease: preemption arrived while the UI queue was shutting down.");
    }

    private void OnHudPreemptedOnUi()
    {
        if (_hudLease is null)
            return;
        ReleaseHudLease();
        SetHudEnabled(false);
        SetHudToggleChecked(false);
        StudioArbiter.TryReadHudOwner(out var owner);
        StatusText.Text = owner is null
            ? T("Hud_TakenOverUnknown")
            : F("Hud_TakenOverFormat", owner.Pid);
        StudioLog.Info("hud lease: preempted; HUD turned off here"
            + (owner is null ? "" : $", new owner pid={owner.Pid}"));
    }

    private void RefuseHudClaim()
    {
        SetHudToggleChecked(false);
        SetHudEnabled(false);
        StudioArbiter.TryReadHudOwner(out var owner);
        owner ??= _hudBlocker;
        _hudBlocker = null;
        StatusText.Text = owner is null
            ? T("Hud_OccupiedUnknown")
            : F("Hud_OccupiedFormat", HudOwnerProjectName(owner), owner.Pid);
        StudioLog.Warn("hud lease: claim refused"
            + (owner is null ? "" : $"; held by pid={owner.Pid}"));
    }

    private static string HudOwnerProjectName(StudioSessionInfo owner)
    {
        if (string.IsNullOrWhiteSpace(owner.ProjectPath))
            return "-";
        var name = Path.GetFileNameWithoutExtension(owner.ProjectPath);
        return string.IsNullOrEmpty(name) ? "-" : name;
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
