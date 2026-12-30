// Уведомления студии: те же правила, что у GlassSettings
// (Services/NoticePresentationPolicy.cs), но без страниц и прокрутки.
//
// Категорий три, за каждой закреплён цвет:
//   Critical — красный: анализ заблокирован, данные потеряны;
//   Caution  — жёлтый: нужно внимание, часто с кнопкой действия;
//   Success  — зелёный: общее уведомление, внимания не требует.
//
// Показ в два шага. Сначала зеркало — карточка, выезжающая сверху над средней
// колонкой окна (её ширина равна ширине этой колонки). Через
// NoticeMirrorDwellMs уведомление переезжает в штатное место под лентой
// (NoticeStripHost) и растягивается по всей ширине окна. Крестик в зеркале
// отменяет закрепление — в штатное место такое уведомление не попадает.
// Зелёное уведомление без кнопки действия не закрепляется вовсе: как в
// GlassSettings (IsInformationalMirrorOnly), оно живёт только в зеркале.
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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

    // Сколько зеркало висит до переезда в штатное место.
    private const int NoticeMirrorDwellMs = 3000;

    private readonly Dictionary<string, StudioNotice> _notices = new(StringComparer.Ordinal);
    private StudioNotice? _mirrorNotice;
    private DispatcherQueueTimer? _mirrorDwell;
    private Storyboard? _noticeShowBoard;
    private Storyboard? _noticeHideBoard;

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
            _mirrorDwell?.Stop();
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
        _mirrorDwell?.Stop();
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
        StartNoticeMirrorDwell(notice);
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

    private void StartNoticeMirrorDwell(StudioNotice notice)
    {
        _mirrorDwell?.Stop();
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(NoticeMirrorDwellMs);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (!ReferenceEquals(_mirrorNotice, notice) || notice.Dismissed)
                return;
            // Общее уведомление в штатное место не переезжает.
            if (IsMirrorOnlyNotice(notice))
            {
                _mirrorNotice = null;
                HideNoticeMirror();
                return;
            }
            PinNotice(notice);
        };
        _mirrorDwell = timer;
        timer.Start();
    }

    private void AnimateNoticeMirrorIn()
    {
        if (NoticeMirrorCard is null || NoticeMirrorSlide is null)
            return;
        if (NoticeMirrorCard.Visibility == Visibility.Visible)
            return;
        _noticeHideBoard?.Stop();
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
        NoticeMirrorCard.Visibility = Visibility.Visible;
        NoticeMirrorCard.Opacity = 1;
        NoticeMirrorSlide.Y = 0;
    }

    private void HideNoticeMirror()
    {
        if (NoticeMirrorCard is null || NoticeMirrorSlide is null ||
            NoticeMirrorCard.Visibility != Visibility.Visible)
            return;
        _noticeShowBoard?.Stop();
        _noticeHideBoard?.Stop();
        var board = new Storyboard();
        var slide = new DoubleAnimation
        {
            From = 0,
            To = NoticeSlideFromY,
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
        board.Completed += (_, _) =>
        {
            if (ReferenceEquals(_noticeHideBoard, board) && NoticeMirrorCard is not null)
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
        // Крестик в зеркале: в штатное место уведомление уже не попадёт.
        notice.Dismissed = true;
        _mirrorDwell?.Stop();
        _mirrorNotice = null;
        HideNoticeMirror();
        notice.OnDismissed?.Invoke();
        StudioLog.Info($"notice dismissed in the mirror: {notice.Key}");
    }

    private void NoticeMirrorAction_Click(object sender, RoutedEventArgs e)
    {
        if (_mirrorNotice is { } notice)
            InvokeNoticeAction(notice);
    }

    // ── Штатное место под лентой ───────────────────────────────────────────

    private void PinNotice(StudioNotice notice)
    {
        if (NoticeStripHost is null)
            return;
        _mirrorDwell?.Stop();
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
        var action = notice.Action;
        // Действие закрывает уведомление: оно уже выполнено.
        HideNotice(notice.Key);
        action?.Invoke();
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
