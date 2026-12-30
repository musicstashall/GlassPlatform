// Уведомления студии: те же правила, что у GlassSettings
// (Services/NoticePresentationPolicy.cs), но без страниц и прокрутки.
//
// Категорий три, за каждой закреплён цвет:
//   Critical — красный: анализ заблокирован, данные потеряны;
//   Caution  — жёлтый: нужно внимание, часто с кнопкой действия;
//   Success  — зелёный: общее уведомление, внимания не требует.
//
// Показ в два шага. Сначала зеркало — карточка, выезжающая сверху над средней
// колонкой окна (её ширина равна ширине этой колонки). Своего таймера у зеркала
// нет: оно висит, пока пользователь не тронул окно. Первая активность в окне
// (нажатие, колесо, клавиша) уводит зеркало вверх, а уведомление остаётся в
// штатном месте под лентой (NoticeStripHost) полосой на всю ширину окна.
// Кнопка действия в зеркале его тоже уводит, но уведомление при этом остаётся:
// его полоса встаёт в штатное место, и кнопка в ней доступна для повтора.
// Крестик в зеркале гасит его мгновенно и закрепления не даёт — такое
// уведомление в штатное место не попадает. Зелёное уведомление без кнопки
// действия не закрепляется вовсе: как в GlassSettings
// (IsInformationalMirrorOnly), оно живёт только в зеркале.
using GlassUIStudio.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Collections.Generic;

namespace GlassUIStudio;

/// <summary>Категория уведомления: цвет и место показа.</summary>
internal enum StudioNoticeSeverity
{
    /// <summary>Красное: анализ заблокирован или данные потеряны.</summary>
    Critical,

    /// <summary>Жёлтое: нужно внимание пользователя.</summary>
    Caution,

    /// <summary>Зелёное: общее уведомление, в штатном месте не закрепляется.</summary>
    Success,
}

/// <summary>Одно уведомление: ключ, категория, тексты и необязательное действие.</summary>
internal sealed class StudioNotice
{
    public string Key = "";
    public StudioNoticeSeverity Severity;
    public string Title = "";
    public string Message = "";
    public string ActionText = "";
    public Action? Action;
    public Action? OnDismissed;

    /// <summary>Крестик пользователя: уведомление не возвращается до смены состояния.</summary>
    public bool Dismissed;

    /// <summary>Полоса в штатном месте (null — уведомление ещё в зеркале).</summary>
    public InfoBar? Bar;
}

public sealed partial class MainWindow
{
    // Начальный сдвиг выезда: карточка ~90 px высотой, запас — за верхний край.
    private const double NoticeSlideFromY = -112;

    // Шаг ухода зеркала вверх: та же величина, что и выезд, чтобы карточка
    // уходила ровно за ту кромку, из-за которой появилась.
    private const double NoticeSlideToY = NoticeSlideFromY;

    private readonly Dictionary<string, StudioNotice> _notices = new(StringComparer.Ordinal);
    private StudioNotice? _mirrorNotice;
    private Storyboard? _noticeShowBoard;
    private Storyboard? _noticeHideBoard;
    private bool _noticeActivityHooked;
    // Карточка уезжает: анимация ухода ещё идёт, и её Completed не должен
    // погасить уведомление, которое уже заняло зеркало.
    private bool _mirrorHiding;

    // Зелёное уведомление без действия — только зеркало
    // (GlassSettings: NoticePresentationPolicy.IsInformationalMirrorOnly).
    private static bool IsMirrorOnlyNotice(StudioNotice notice) =>
        notice.Severity == StudioNoticeSeverity.Success && notice.Action is null;

    // ── Показ и снятие ─────────────────────────────────────────────────────

    /// <summary>
    /// Показывает уведомление: сначала зеркало, затем (кроме зелёных без
    /// действия) полоса в штатном месте. Повторный вызов с тем же ключом
    /// обновляет текст уже показанного уведомления — это нужно и для смены
    /// языка, и для повторной проверки состояния.
    /// </summary>
    private void ShowNotice(string key, StudioNoticeSeverity severity, string title,
        string message, string actionText = "", Action? action = null,
        Action? onDismissed = null, bool animate = true)
    {
        if (NoticeMirrorCard is null || NoticeStripHost is null)
            return;
        var notice = new StudioNotice
        {
            Key = key,
            Severity = severity,
            Title = title,
            Message = message,
            ActionText = actionText,
            Action = action,
            OnDismissed = onDismissed,
        };
        if (_notices.TryGetValue(key, out var previous))
        {
            notice.Dismissed = previous.Dismissed;
            // Уже закреплено: полоса остаётся на месте, меняется только текст.
            if (previous.Bar is not null)
            {
                notice.Bar = previous.Bar;
                _notices[key] = notice;
                ApplyNoticeToBar(notice);
                return;
            }
            // Крестик в зеркале: до смены состояния уведомление не возвращаем.
            if (previous.Dismissed)
            {
                _notices[key] = notice;
                return;
            }
        }
        _notices[key] = notice;
        // Зелёная карточка уже сообщает о результате действия (проект открыт,
        // файл записан). Уведомление о состоянии — «окно цели не найдено»,
        // «окно цели свёрнуто», переполнение кольца — не вытесняет её из
        // зеркала: такое уведомление сразу встаёт полосой в штатное место, где
        // ему и место, а подтверждение остаётся видимым.
        if (_mirrorNotice is { } mirror && IsMirrorOnlyNotice(mirror) && !IsMirrorOnlyNotice(notice))
        {
            PinNotice(notice);
            return;
        }
        ShowNoticeMirror(notice, animate);
    }

    /// <summary>Снимает уведомление: и зеркало, и полосу (условие ушло).</summary>
    private void HideNotice(string key)
    {
        if (!_notices.TryGetValue(key, out var notice))
            return;
        if (notice.Bar is { } bar && NoticeStripHost is not null)
            NoticeStripHost.Children.Remove(bar);
        notice.Bar = null;
        if (ReferenceEquals(_mirrorNotice, notice))
        {
            _mirrorNotice = null;
            HideNoticeMirror();
        }
        _notices.Remove(key);
    }

    // ── Зеркало ────────────────────────────────────────────────────────────

    private void ShowNoticeMirror(StudioNotice notice, bool animate)
    {
        if (NoticeMirrorCard is null)
            return;
        // Зеркало одно. Другое уведомление, занимавшее его, уходит в штатное
        // место: иначе новое просто стёрло бы его с экрана, а условие того
        // уведомления никуда не делось.
        if (_mirrorNotice is { } current && !string.Equals(current.Key, notice.Key, StringComparison.Ordinal))
            SettleNoticeMirror(current);
        _mirrorNotice = notice;
        var (background, foreground, glyph) = NoticeSkin(notice.Severity);
        NoticeMirrorCard.Background = background;
        NoticeMirrorIcon.Glyph = glyph;
        NoticeMirrorIcon.Foreground = foreground;
        NoticeMirrorTitle.Text = notice.Title;
        NoticeMirrorTitle.Visibility = string.IsNullOrEmpty(notice.Title)
            ? Visibility.Collapsed
            : Visibility.Visible;
        NoticeMirrorBody.Text = notice.Message;
        var hasAction = notice.Action is not null && !string.IsNullOrEmpty(notice.ActionText);
        NoticeMirrorAction.Content = notice.ActionText;
        NoticeMirrorAction.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            NoticeMirrorAction, notice.ActionText);
        PositionNoticeMirror();
        if (animate)
            AnimateNoticeMirrorIn();
        else
            ShowNoticeMirrorImmediately();
    }

    /// <summary>Зеркало стоит над средней колонкой и повторяет её ширину.</summary>
    private void PositionNoticeMirror()
    {
        if (NoticeMirrorCard is null || CenterGrid is null || NoticePopupHost is null)
            return;
        var width = CenterGrid.ActualWidth;
        if (double.IsNaN(width) || width <= 0)
            return;
        double left = 0;
        try
        {
            left = CenterGrid.TransformToVisual(NoticePopupHost)
                .TransformPoint(new Windows.Foundation.Point(0, 0)).X;
        }
        catch (Exception ex)
        {
            StudioLog.Warn("notice mirror position failed: " + ex.Message);
        }
        NoticeMirrorCard.Width = width;
        NoticeMirrorCard.HorizontalAlignment = HorizontalAlignment.Left;
        NoticeMirrorCard.Margin = new Thickness(Math.Max(0, left), 8, 0, 0);
    }

    // Средняя колонка поменяла ширину (сплиттер): зеркало повторяет её размер.
    private void CenterGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (NoticeMirrorCard is { Visibility: Visibility.Visible })
            PositionNoticeMirror();
    }

    // ── Активность пользователя ────────────────────────────────────────────
    //
    // Первое осознанное действие в окне уводит зеркало в штатное место. Слушаем
    // события на корне окна с handledEventsToo: кнопки и списки помечают нажатия
    // обработанными, но активность пользователя от этого не перестаёт быть
    // активностью. Наведение мыши действием не считаем — иначе зеркало исчезало
    // бы от случайного движения курсора.
    private void InstallNoticeActivityHandlers()
    {
        if (_noticeActivityHooked || RootGrid is null)
            return;
        _noticeActivityHooked = true;
        RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(RootGrid_NoticeActivity), true);
        RootGrid.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(RootGrid_NoticeActivity), true);
        RootGrid.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(RootGrid_NoticeActivity), true);
    }

    private void RootGrid_NoticeActivity(object sender, RoutedEventArgs e)
    {
        if (_mirrorNotice is not { } notice)
            return;
        // Нажатие внутри самой карточки — это работа с уведомлением, а не уход
        // от него: кнопка действия и крестик должны успеть получить клик.
        if (e.OriginalSource is DependencyObject source && IsInsideNoticeMirror(source))
            return;
        SettleNoticeMirror(notice);
    }

    private bool IsInsideNoticeMirror(DependencyObject node)
    {
        if (NoticeMirrorCard is null)
            return false;
        try
        {
            for (DependencyObject? current = node; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (ReferenceEquals(current, NoticeMirrorCard))
                    return true;
            }
        }
        catch (Exception ex)
        {
            StudioLog.Warn("notice mirror hit test failed: " + ex.Message);
        }
        return false;
    }

    // Зеркало уходит вверх, уведомление остаётся полосой под лентой. Зелёное
    // (IsMirrorOnlyNotice) просто уходит: в штатном месте ему делать нечего.
    private void SettleNoticeMirror(StudioNotice notice)
    {
        if (!ReferenceEquals(_mirrorNotice, notice) || notice.Dismissed)
            return;
        if (IsMirrorOnlyNotice(notice))
        {
            _mirrorNotice = null;
            HideNoticeMirror();
            return;
        }
        PinNotice(notice);
    }

    private void AnimateNoticeMirrorIn()
    {
        if (NoticeMirrorCard is null || NoticeMirrorSlide is null)
            return;
        // Уже стоит и никуда не уезжает: меняем только текст.
        if (NoticeMirrorCard.Visibility == Visibility.Visible && !_mirrorHiding)
            return;
        _noticeHideBoard?.Stop();
        // Ссылку снимаем: остановленная анимация ухода не должна погасить
        // карточку, в которую уже встало новое уведомление.
        _noticeHideBoard = null;
        _mirrorHiding = false;
        NoticeMirrorCard.Visibility = Visibility.Visible;
        _noticeShowBoard?.Stop();
        var board = new Storyboard();
        var slide = new DoubleAnimation
        {
            From = NoticeSlideFromY,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(260),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, NoticeMirrorSlide);
        Storyboard.SetTargetProperty(slide, "Y");
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(260),
        };
        Storyboard.SetTarget(fade, NoticeMirrorCard);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(slide);
        board.Children.Add(fade);
        _noticeShowBoard = board;
        board.Begin();
    }

    private void ShowNoticeMirrorImmediately()
    {
        if (NoticeMirrorCard is null || NoticeMirrorSlide is null)
            return;
        _noticeShowBoard?.Stop();
        _noticeHideBoard?.Stop();
        _noticeHideBoard = null;
        _mirrorHiding = false;
        NoticeMirrorCard.Visibility = Visibility.Visible;
        NoticeMirrorCard.Opacity = 1;
        NoticeMirrorSlide.Y = 0;
    }

    // Уход зеркала: карточка уезжает вверх, откуда пришла. Крестик этого не
    // ждёт — там зеркало гаснет мгновенно (HideNoticeMirror(animate: false)).
    private void HideNoticeMirror(bool animate = true)
    {
        if (NoticeMirrorCard is null || NoticeMirrorSlide is null ||
            NoticeMirrorCard.Visibility != Visibility.Visible)
            return;
        _noticeShowBoard?.Stop();
        _noticeHideBoard?.Stop();
        if (!animate)
        {
            _mirrorHiding = false;
            NoticeMirrorCard.Visibility = Visibility.Collapsed;
            NoticeMirrorCard.Opacity = 0;
            NoticeMirrorSlide.Y = NoticeSlideToY;
            return;
        }
        var board = new Storyboard();
        var slide = new DoubleAnimation
        {
            From = 0,
            To = NoticeSlideToY,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn },
        };
        Storyboard.SetTarget(slide, NoticeMirrorSlide);
        Storyboard.SetTargetProperty(slide, "Y");
        var fade = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(180),
        };
        Storyboard.SetTarget(fade, NoticeMirrorCard);
        Storyboard.SetTargetProperty(fade, "Opacity");
        board.Children.Add(slide);
        board.Children.Add(fade);
        _noticeHideBoard = board;
        _mirrorHiding = true;
        board.Completed += (_, _) =>
        {
            // Остановленную анимацию не считаем: зеркало уже показывает другое
            // уведомление, и гасить его нельзя.
            if (!ReferenceEquals(_noticeHideBoard, board) || NoticeMirrorCard is null)
                return;
            _mirrorHiding = false;
            NoticeMirrorCard.Visibility = Visibility.Collapsed;
        };
        board.Begin();
    }

    private void NoticeMirrorClose_Click(object sender, RoutedEventArgs e)
    {
        var notice = _mirrorNotice;
        if (notice is null)
        {
            HideNoticeMirror();
            return;
        }
        // Крестик в зеркале: в штатное место уведомление уже не попадёт,
        // поэтому зеркало гаснет мгновенно, без анимации ухода.
        notice.Dismissed = true;
        _mirrorNotice = null;
        HideNoticeMirror(animate: false);
        notice.OnDismissed?.Invoke();
        StudioLog.Info($"notice dismissed in the mirror: {notice.Key}");
    }

    // Кнопка действия в зеркале: зеркало уходит, уведомление остаётся — его
    // полоса встаёт в штатное место, кнопка в ней снова доступна. Само действие
    // выполняется первым: если оно снимет условие, полоса тут же и уйдёт, а не
    // мигнёт на экране.
    private void NoticeMirrorAction_Click(object sender, RoutedEventArgs e)
    {
        if (_mirrorNotice is not { } notice)
            return;
        InvokeNoticeAction(notice);
        if (_notices.TryGetValue(notice.Key, out var current) && !current.Dismissed)
            SettleNoticeMirror(current);
    }

    // ── Штатное место под лентой ───────────────────────────────────────────

    private void PinNotice(StudioNotice notice)
    {
        if (NoticeStripHost is null)
            return;
        if (ReferenceEquals(_mirrorNotice, notice))
        {
            _mirrorNotice = null;
            HideNoticeMirror();
        }
        var bar = new InfoBar
        {
            Severity = NoticeSeverityOf(notice.Severity),
            Title = notice.Title,
            Message = notice.Message,
            IsClosable = true,
            IsOpen = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0),
        };
        if (notice.Action is not null && !string.IsNullOrEmpty(notice.ActionText))
        {
            // Кнопка действия встаёт в свою колонку перед крестиком — с
            // отступом от его левого края.
            var action = new Button
            {
                Content = notice.ActionText,
                MinWidth = 120,
                Margin = new Thickness(0, 0, 8, 0),
            };
            ToolTipService.SetToolTip(action, notice.ActionText);
            action.Click += (_, _) => InvokeNoticeAction(notice);
            bar.ActionButton = action;
        }
        bar.CloseButtonClick += (_, _) => DismissPinnedNotice(notice);
        notice.Bar = bar;
        NoticeStripHost.Children.Add(bar);
        StudioLog.Info($"notice pinned: {notice.Key}");
    }

    private void ApplyNoticeToBar(StudioNotice notice)
    {
        if (notice.Bar is not { } bar)
            return;
        bar.Severity = NoticeSeverityOf(notice.Severity);
        bar.Title = notice.Title;
        bar.Message = notice.Message;
        if (bar.ActionButton is Button action && !string.IsNullOrEmpty(notice.ActionText))
        {
            action.Content = notice.ActionText;
            ToolTipService.SetToolTip(action, notice.ActionText);
        }
    }

    private void DismissPinnedNotice(StudioNotice notice)
    {
        if (notice.Bar is { } bar && NoticeStripHost is not null)
            NoticeStripHost.Children.Remove(bar);
        notice.Bar = null;
        notice.Dismissed = true;
        notice.OnDismissed?.Invoke();
        StudioLog.Info($"notice dismissed in the strip: {notice.Key}");
    }

    private void InvokeNoticeAction(StudioNotice notice)
    {
        // Действие уведомление не закрывает: «Восстановить» и «Найти окно» могут
        // понадобиться снова — окно не развернулось, процесс ещё не запущен.
        // Полосу снимает состояние (окно подключилось, условие ушло), а не клик.
        notice.Action?.Invoke();
    }

    // ── Категория → цвет ───────────────────────────────────────────────────

    private static InfoBarSeverity NoticeSeverityOf(StudioNoticeSeverity severity) => severity switch
    {
        StudioNoticeSeverity.Critical => InfoBarSeverity.Error,
        StudioNoticeSeverity.Caution => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Success,
    };

    // Красная / жёлтая / зелёная подложка с тем же цветом иконки.
    private static (Brush? Background, Brush? Foreground, string Glyph) NoticeSkin(
        StudioNoticeSeverity severity) => severity switch
    {
        StudioNoticeSeverity.Critical => (
            NoticeBrush("SystemFillColorCriticalBackgroundBrush"),
            NoticeBrush("SystemFillColorCriticalBrush"),
            "\uE783"),
        StudioNoticeSeverity.Caution => (
            NoticeBrush("SystemFillColorCautionBackgroundBrush"),
            NoticeBrush("SystemFillColorCautionBrush"),
            "\uE7BA"),
        _ => (
            NoticeBrush("SystemFillColorSuccessBackgroundBrush"),
            NoticeBrush("SystemFillColorSuccessBrush"),
            "\uE73E"),
    };

    private static Brush? NoticeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) ? value as Brush : null;
}
