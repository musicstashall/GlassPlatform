// Уведомления студии: те же правила, что у GlassSettings
// (Services/NoticePresentationPolicy.cs), но без страниц и прокрутки.
//
// Категорий три, за каждой закреплён цвет:
//   Critical — красный: анализ заблокирован, данные потеряны;
//   Caution  — жёлтый: нужно внимание, часто с кнопкой действия;
//   Success  — зелёный: общее уведомление, внимания не требует.
//
// Мест показа два, и уведомление показывается только в одном из них за раз.
// Зеркало (карточка над средней колонкой, её ширины) — объявление: уведомления
// проходят через него по очереди, по одному. Штатное место (NoticeStripHost под
// лентой) — постоянное: там копятся все уведомления, каждое своей полосой на всю
// ширину окна, и ничего не заменяется. Полоса встаёт туда, когда объявление
// закончилось, — пока карточка на экране, второй копии того же уведомления в
// окне нет. Видно три полосы, остальные — прокруткой: высота считается по
// настоящей высоте полосы, поэтому накопленные уведомления не отбирают окно у
// рабочей области.
//
// Карточка выезжает сверху и уходит вверх, за ту же кромку. Закрывается она:
//   * первой активностью пользователя в окне (нажатие, колесо, клавиша) —
//     уведомление остаётся своей полосой в штатном месте;
//   * когда её время вышло, а в очереди ждёт следующее: очередь двигается
//     только так — NoticeMirrorDwellMs на карточку. Если ждать нечего,
//     карточка висит до активности: таймер не уводит её сам по себе;
//   * крестиком — уведомление снимается целиком, полосы тоже не будет.
// Во всех случаях, кроме крестика, полоса появляется ровно тогда, когда карточка
// ушла: объявление и полоса никогда не висят на экране одновременно.
// Зелёное уведомление без кнопки действия не закрепляется вовсе: как в
// GlassSettings (IsInformationalMirrorOnly), оно живёт только в зеркале.
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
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

    /// <summary>Полоса в штатном месте (null — у уведомления её нет).</summary>
    public InfoBar? Bar;

    /// <summary>
    /// Условие уведомления: false — состояние, о котором оно рассказывает, ушло.
    /// Проверяется там, где уведомление занимает своё место (полоса после
    /// объявления, карточка из очереди): устаревшее уведомление не показывается.
    /// </summary>
    public Func<bool>? Condition;
}

public sealed partial class MainWindow
{
    // Начальный сдвиг выезда: карточка ~90 px высотой, запас — за верхний край.
    private const double NoticeSlideFromY = -112;

    // Уход — за ту же кромку, откуда приехали.
    private const double NoticeSlideToY = NoticeSlideFromY;

    // Сколько карточка зеркала висит, прежде чем её сменит следующая в очереди.
    private const int NoticeMirrorDwellMs = 3000;

    // Штатное место показывает три уведомления, остальное — прокруткой. Высоту
    // полосы не фиксируем: она зависит от шрифта и масштаба экрана, поэтому
    // считаем её по настоящей высоте полосы, а 48 — запасной вариант
    // (InfoBarMinHeight), пока ни одна полоса ещё не измерена.
    private const int NoticeStripVisibleNotices = 3;
    private const double NoticeStripBarFallbackHeight = 48;

    private readonly Dictionary<string, StudioNotice> _notices = new(StringComparer.Ordinal);

    // Очередь зеркала: ключи уведомлений, ждущих своей карточки.
    private readonly List<string> _mirrorQueue = new();

    // Ключ уведомления, которое сейчас в зеркале, и момент его показа.
    private string? _mirrorKey;
    private long _mirrorShownAtMs;

    private DispatcherQueueTimer? _mirrorDwell;

    // Карточка уже уехала из очереди, но анимация ухода ещё идёт: пока она на
    // экране, полосы у этого уведомления тоже быть не должно.
    private string? _mirrorClosingKey;
    private Storyboard? _noticeShowBoard;
    private Storyboard? _noticeHideBoard;
    private bool _noticeActivityHooked;

    // Карточка уезжает: анимация ухода ещё идёт, и её Completed не должен
    // погасить уведомление, которое уже заняло зеркало.
    private bool _mirrorHiding;

    /// <summary>Уведомление в зеркале (по ключу — объект мог быть заменён обновлением).</summary>
    private StudioNotice? MirrorNotice =>
        _mirrorKey is not null && _notices.TryGetValue(_mirrorKey, out var notice) ? notice : null;

    // Зелёное уведомление без действия — только зеркало
    // (GlassSettings: NoticePresentationPolicy.IsInformationalMirrorOnly).
    private static bool IsMirrorOnlyNotice(StudioNotice notice) =>
        notice.Severity == StudioNoticeSeverity.Success && notice.Action is null;

    // ── Показ и снятие ─────────────────────────────────────────────────────

    /// <summary>
    /// Показывает уведомление: сначала его объявляет зеркало (в порядке очереди),
    /// и только когда карточка ушла, уведомление встаёт полосой в штатное место,
    /// где и остаётся. Повторный вызов с тем же ключом обновляет текст уже
    /// показанного — это нужно и для смены языка, и для повторной проверки
    /// состояния.
    /// </summary>
    private void ShowNotice(string key, StudioNoticeSeverity severity, string title,
        string message, string actionText = "", Action? action = null,
        Action? onDismissed = null, Func<bool>? condition = null)
    {
        if (NoticeMirrorCard is null || NoticeStripHost is null || NoticeStripPanel is null)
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
            Condition = condition,
        };
        if (_notices.TryGetValue(key, out var previous))
        {
            notice.Dismissed = previous.Dismissed;
            notice.Bar = previous.Bar;
            _notices[key] = notice;
            // Крестик в зеркале или в полосе: до смены состояния не возвращаем.
            if (notice.Dismissed)
                return;
            // Полоса уже стоит: меняется только текст. Если её не было, полоса
            // появляется лишь тогда, когда уведомление уже не объявляется в
            // зеркале (иначе дождётся, пока карточка уйдёт).
            PinNoticeIfAnnounced(notice);
            ApplyNoticeToBar(notice);
            if (string.Equals(_mirrorKey, key, StringComparison.Ordinal))
            {
                // Карточка уже про это уведомление: обновляем текст на месте и
                // отсчитываем срок показа заново — новый текст надо прочитать.
                ShowNoticeMirrorCard(notice);
                _mirrorShownAtMs = Environment.TickCount64;
                if (_mirrorQueue.Count > 0)
                    ScheduleMirrorAdvance();
            }
            return;
        }
        _notices[key] = notice;
        // Сначала объявление: полоса встанет в штатное место, когда карточка
        // уйдёт (PinNoticeIfAnnounced из AdvanceMirror). Зелёные без действия
        // полосы не получают вовсе.
        QueueNoticeMirror(key);
    }

    /// <summary>Снимает уведомление: и полосу, и место в очереди, и карточку.</summary>
    private void HideNotice(string key)
    {
        if (!_notices.TryGetValue(key, out var notice))
            return;
        RemoveNoticeBar(notice);
        _notices.Remove(key);
        _mirrorQueue.Remove(key);
        if (string.Equals(_mirrorKey, key, StringComparison.Ordinal))
            AdvanceMirror();
    }

    /// <summary>
    /// Снимает все уведомления: полосы в штатном месте, очередь зеркала и саму
    /// карточку. Открытие проекта начинает новую сессию, а уведомления прежней
    /// (переполнение кольца, расхождение разрядности, свёрнутая или пропавшая
    /// цель, зелёные подтверждения записи) к открытому проекту не относятся.
    /// Снятие здесь — не крестик пользователя: OnDismissed не вызывается, и
    /// условие, которое осталось в силе, поднимет своё уведомление заново уже на
    /// дереве проекта.
    /// </summary>
    private void ClearAllNotices()
    {
        foreach (var notice in _notices.Values)
            RemoveNoticeBar(notice);
        var count = _notices.Count;
        _notices.Clear();
        _mirrorQueue.Clear();
        _mirrorDwell?.Stop();
        _mirrorDwell = null;
        _mirrorKey = null;
        _mirrorClosingKey = null;
        // Уход карточки не анимируем: сцена меняется целиком, а доигранная
        // анимация ухода успела бы вернуть полосу только что снятому уведомлению.
        var hideBoard = _noticeHideBoard;
        _noticeHideBoard = null;
        hideBoard?.Stop();
        _noticeShowBoard?.Stop();
        _noticeShowBoard = null;
        _mirrorHiding = false;
        HideNoticeMirror(animate: false);
        UpdateNoticeStripHeight();
        StudioLog.Info($"notices cleared: {count}.");
    }

    // ── Очередь зеркала ────────────────────────────────────────────────────

    private void QueueNoticeMirror(string key)
    {
        if (!_mirrorQueue.Contains(key))
            _mirrorQueue.Add(key);
        // Зеркало свободно — показываем сразу, иначе ждём своей очереди.
        if (_mirrorKey is null)
            ShowNextMirrorNotice();
        else
            ScheduleMirrorAdvance();
    }

    private void ShowNextMirrorNotice()
    {
        _mirrorDwell?.Stop();
        _mirrorDwell = null;
        // Уход предыдущей карточки мог быть прерван следующей (анимация не
        // доехала до конца). Полоса у той уведомления всё равно должна встать:
        // объявление закончилось, терять его нельзя.
        if (_mirrorClosingKey is { } closing)
        {
            _mirrorClosingKey = null;
            if (_notices.TryGetValue(closing, out var closingNotice))
                PinNoticeIfAnnounced(closingNotice);
        }
        while (_mirrorQueue.Count > 0)
        {
            var key = _mirrorQueue[0];
            _mirrorQueue.RemoveAt(0);
            if (!_notices.TryGetValue(key, out var notice) || notice.Dismissed)
                continue;
            // Условие отпало, пока уведомление ждало очереди: объявлять нечего.
            if (notice.Condition is { } condition && !condition())
            {
                RemoveNoticeBar(notice);
                _notices.Remove(key);
                continue;
            }
            _mirrorKey = key;
            _mirrorShownAtMs = Environment.TickCount64;
            ShowNoticeMirrorCard(notice);
            // Пока ждать нечего, карточка висит: очередь двигает её, а не таймер.
            if (_mirrorQueue.Count > 0)
                ScheduleMirrorAdvance();
            return;
        }
        _mirrorKey = null;
    }

    // Карточка закрылась: следующая в очереди выезжает сразу после того, как
    // предыдущая уехала вверх. instant — крестик: он гасит карточку мгновенно,
    // без анимации ухода.
    private void AdvanceMirror(bool instant = false)
    {
        _mirrorDwell?.Stop();
        _mirrorDwell = null;
        if (_mirrorKey is null)
        {
            ShowNextMirrorNotice();
            return;
        }
        var key = _mirrorKey;
        _mirrorKey = null;
        _mirrorClosingKey = key;
        // Полоса встаёт только теперь: пока карточка на экране, того же
        // уведомления в штатном месте нет. Дальше — следующая карточка очереди.
        HideNoticeMirror(animate: !instant, onHidden: () => RetireMirrorCard(key));
    }

    // Карточка ушла: уведомление встаёт своей полосой в штатном месте, и очередь
    // едет дальше. При мгновенном закрытии (крестик) это происходит сразу.
    private void RetireMirrorCard(string key)
    {
        if (string.Equals(_mirrorClosingKey, key, StringComparison.Ordinal))
            _mirrorClosingKey = null;
        if (_notices.TryGetValue(key, out var notice))
            PinNoticeIfAnnounced(notice);
        ShowNextMirrorNotice();
    }

    // Время показа карточки вышло, а в очереди есть следующее: меняем карточку.
    private void ScheduleMirrorAdvance()
    {
        _mirrorDwell?.Stop();
        _mirrorDwell = null;
        if (_mirrorKey is null)
            return;
        var remaining = NoticeMirrorDwellMs - (Environment.TickCount64 - _mirrorShownAtMs);
        if (remaining <= 0)
        {
            AdvanceMirror();
            return;
        }
        var key = _mirrorKey;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(remaining);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (string.Equals(_mirrorKey, key, StringComparison.Ordinal))
                AdvanceMirror();
        };
        _mirrorDwell = timer;
        timer.Start();
    }

    // ── Активность пользователя ────────────────────────────────────────────
    //
    // Первое осознанное действие в окне закрывает карточку (уведомление остаётся
    // своей полосой), и очередь едет дальше. Слушаем на корне окна с
    // handledEventsToo: кнопки и списки помечают нажатия обработанными, но
    // активность пользователя от этого не перестаёт быть активностью. Наведение
    // мыши действием не считаем — иначе карточка исчезала бы от случайного
    // движения курсора.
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
        if (_mirrorKey is null)
            return;
        // Нажатие внутри самой карточки — это работа с уведомлением, а не уход
        // от него: кнопка действия и крестик должны успеть получить клик.
        if (e.OriginalSource is DependencyObject source && IsInsideNoticeMirror(source))
            return;
        AdvanceMirror();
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

    // ── Зеркало ────────────────────────────────────────────────────────────

    private void ShowNoticeMirrorCard(StudioNotice notice)
    {
        if (NoticeMirrorCard is null)
            return;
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
        AnimateNoticeMirrorIn();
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

    // Уход зеркала: карточка уезжает вверх, откуда пришла. onHidden — что делать
    // после того, как она уехала (следующая карточка очереди).
    private void HideNoticeMirror(bool animate = true, Action? onHidden = null)
    {
        if (NoticeMirrorCard is null || NoticeMirrorSlide is null ||
            NoticeMirrorCard.Visibility != Visibility.Visible)
        {
            onHidden?.Invoke();
            return;
        }
        _noticeShowBoard?.Stop();
        _noticeHideBoard?.Stop();
        if (!animate)
        {
            _mirrorHiding = false;
            NoticeMirrorCard.Visibility = Visibility.Collapsed;
            NoticeMirrorCard.Opacity = 0;
            NoticeMirrorSlide.Y = NoticeSlideToY;
            onHidden?.Invoke();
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
            onHidden?.Invoke();
        };
        board.Begin();
    }

    // Крестик гасит карточку мгновенно и снимает уведомление целиком — вместе
    // с полосой в штатном месте. Очередь едет дальше.
    private void NoticeMirrorClose_Click(object sender, RoutedEventArgs e)
    {
        if (MirrorNotice is { } notice)
        {
            DismissNotice(notice);
            StudioLog.Info($"notice dismissed in the mirror: {notice.Key}");
        }
        AdvanceMirror(instant: true);
    }

    // Кнопка действия в зеркале: карточка уходит, уведомление остаётся — его
    // полоса стоит в штатном месте, кнопка в ней снова доступна. Само действие
    // выполняется первым: если оно снимет условие, полоса тут же и уйдёт, а не
    // мигнёт на экране.
    private void NoticeMirrorAction_Click(object sender, RoutedEventArgs e)
    {
        if (MirrorNotice is not { } notice)
            return;
        InvokeNoticeAction(notice);
        // Действие могло снять уведомление (HideNotice уже закрыл карточку).
        if (_notices.ContainsKey(notice.Key))
            AdvanceMirror();
    }

    // ── Штатное место под лентой ───────────────────────────────────────────

    // Полоса встаёт, когда уведомление уже не объявляется: зеркало — это
    // объявление, и одно и то же уведомление не показывается в двух местах
    // одновременно. Пока карточка на экране или ждёт своей очереди, полосы нет;
    // снятое уведомление полосы не получает; зелёное без действия — тоже.
    // Переход зеркала в штатное место — последняя проверка условия: пока карточка
    // висела, состояние могло уйти (окно цели нашлось), и тогда уведомление
    // снимается целиком, а не встаёт устаревшей полосой.
    private void PinNoticeIfAnnounced(StudioNotice notice)
    {
        if (notice.Bar is not null || notice.Dismissed || IsMirrorOnlyNotice(notice))
            return;
        if (string.Equals(_mirrorKey, notice.Key, StringComparison.Ordinal) ||
            string.Equals(_mirrorClosingKey, notice.Key, StringComparison.Ordinal) ||
            _mirrorQueue.Contains(notice.Key))
            return;
        if (notice.Condition is { } condition && !condition())
        {
            HideNotice(notice.Key);
            return;
        }
        PinNotice(notice);
    }

    private void PinNotice(StudioNotice notice)
    {
        if (NoticeStripHost is null || NoticeStripPanel is null)
            return;
        // Новая полоса встаёт последней. Если пользователь уже пролистал до
        // конца, прокрутка идёт за ней; если читает старые — остаётся на месте.
        var follow = NoticeStripHost.ScrollableHeight <= 0 ||
                     NoticeStripHost.VerticalOffset >= NoticeStripHost.ScrollableHeight - 4;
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
        // Полосы копятся: новое уведомление встаёт последним и ничего не заменяет.
        bar.SizeChanged += (_, _) => UpdateNoticeStripHeight();
        NoticeStripPanel.Children.Add(bar);
        UpdateNoticeStripHeight();
        if (follow)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (NoticeStripHost is not null && NoticeStripHost.ScrollableHeight > 0)
                    NoticeStripHost.ChangeView(null, NoticeStripHost.ScrollableHeight, null, true);
            });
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

    private void RemoveNoticeBar(StudioNotice notice)
    {
        if (notice.Bar is { } bar && NoticeStripPanel is not null)
            NoticeStripPanel.Children.Remove(bar);
        notice.Bar = null;
        UpdateNoticeStripHeight();
    }

    // Высота штатного места — три полосы и два промежутка между ними. Берём
    // самую высокую из стоящих полос: многострочное уведомление выше обычного, и
    // три таких тоже должны влезать целиком. Дальше включается прокрутка, и
    // накопленные уведомления больше не отбирают место у рабочей области.
    private void UpdateNoticeStripHeight()
    {
        if (NoticeStripHost is null || NoticeStripPanel is null)
            return;
        // Пустое штатное место схлопывается целиком: иначе его верхнее поле
        // (10) оставалось между лентой и карточками даже без уведомлений.
        NoticeStripHost.Visibility = NoticeStripPanel.Children.Count == 0
            ? Visibility.Collapsed
            : Visibility.Visible;
        var barHeight = NoticeStripBarFallbackHeight;
        foreach (var child in NoticeStripPanel.Children)
        {
            if (child is FrameworkElement element && element.ActualHeight > barHeight)
                barHeight = element.ActualHeight;
        }
        var spacing = NoticeStripPanel.Spacing;
        NoticeStripHost.MaxHeight = barHeight * NoticeStripVisibleNotices +
                                    spacing * (NoticeStripVisibleNotices - 1);
    }

    // Крестик полосы: уведомление снимается целиком, как и в зеркале.
    private void DismissPinnedNotice(StudioNotice notice)
    {
        DismissNotice(notice);
        if (string.Equals(_mirrorKey, notice.Key, StringComparison.Ordinal))
            AdvanceMirror();
        StudioLog.Info($"notice dismissed in the strip: {notice.Key}");
    }

    // Уведомление снимается пользователем: полосы нет, в очередь не возвращается.
    private void DismissNotice(StudioNotice notice)
    {
        RemoveNoticeBar(notice);
        _mirrorQueue.Remove(notice.Key);
        notice.Dismissed = true;
        notice.OnDismissed?.Invoke();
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
