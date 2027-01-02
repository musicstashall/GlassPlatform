using GlassUIStudio.Services;

namespace GlassUIStudio;

// Жёлтое уведомление «у элемента нет состояния наведения»: поднимается при
// переключении пути трассировки на Hover и при выборе узла в режиме Hover,
// если анализ класса и стилей (HoverSupport) говорит, что элемент на
// наведение не перерисовывается. Сбор не блокирует: стимул всё равно
// пробует точки, а при нуле записей откатывается на перерисовку — но
// пользователь заранее знает, что Hover-трасса совпадёт с обычной.
public sealed partial class MainWindow
{
    private const string HoverUnavailableNoticeKey = "hover-unavailable";

    // Элемент, о котором сейчас говорит уведомление: смена элемента снимает
    // старое (включая закрытое крестиком) и объявляет новое заново.
    private IntPtr _hoverNoticeHwnd;
    private string _hoverNoticeClass = "";

    private void UpdateHoverAvailabilityNotice()
    {
        if (_traceStimulusMode != TraceStimulusMode.Hover || _selected is not { } selected || _selectedOffline)
        {
            HideHoverAvailabilityNotice();
            return;
        }
        var verdict = HoverSupport.Assess(selected.Hwnd, selected.ClassName, selected.Style, selected.ExStyle);
        StudioLog.Info($"hover availability: class={selected.ClassName} hwnd=0x{selected.Hwnd.ToInt64():X} " +
                       $"verdict={verdict.Availability}" +
                       (verdict.Reason.Length > 0 ? $" reason={verdict.Reason}" : ""));
        if (verdict.Availability != HoverAvailability.Unavailable)
        {
            HideHoverAvailabilityNotice();
            return;
        }
        if (_hoverNoticeHwnd != selected.Hwnd ||
            !string.Equals(_hoverNoticeClass, selected.ClassName, StringComparison.Ordinal))
            HideHoverAvailabilityNotice();
        _hoverNoticeHwnd = selected.Hwnd;
        _hoverNoticeClass = selected.ClassName;
        ShowNotice(HoverUnavailableNoticeKey, StudioNoticeSeverity.Caution,
            title: T("Trace_HoverUnavailableTitle"),
            message: F("Trace_HoverUnavailableBody", selected.ClassName, T("Trace_HoverReason" + verdict.Reason)),
            condition: () => _traceStimulusMode == TraceStimulusMode.Hover);
    }

    private void HideHoverAvailabilityNotice()
    {
        HideNotice(HoverUnavailableNoticeKey);
        _hoverNoticeHwnd = IntPtr.Zero;
        _hoverNoticeClass = "";
    }
}
