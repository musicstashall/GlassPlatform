using System.Runtime.InteropServices;

namespace GlassUIStudio.Services;

/// <summary>Путь трассировки: чем вызывать отрисовку цели при взведённой записи.</summary>
public enum TraceStimulusMode
{
    Default = 0,
    Hover = 1,
    Scroll = 2,
    Select = 3,
    // Ручной зонд: без стимуляции, запись кнопками старта/стопа (ProbeTraceClient.Activate*/Capture*).
    Custom = 4,
}

// Синтетические стимулы отрисовки (ховер/скролл) для записи трассы без
// физического взаимодействия пользователя: сообщения мыши шлются окну
// цели при уже взведённой записи, детуры пишут вызванные ими paint-сессии.
// Восстановление состояния цели (позиция скролла, HOT кнопок) выполняется
// после выключения записи, поэтому восстановительные перерисовки в трассу
// не попадают, а повторные циклы стимула стартуют из того же состояния.
// См. StudioUi.md, "Trace log order".
public static class TraceStimulus
{
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_HSCROLL = 0x0114;
    private const uint WM_VSCROLL = 0x0115;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const int MK_LBUTTON = 0x0001;
    private const uint BM_GETSTATE = 0x00F2;
    private const int BST_HOT = 0x0200;
    private const int SB_HORZ = 0;
    private const int SB_VERT = 1;
    private const int SB_LINEDOWN = 1;
    private const int SB_THUMBPOSITION = 4;
    private const uint SIF_RANGE = 0x0001;
    private const uint SIF_POS = 0x0004;
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    public sealed record ScrollState(IntPtr Owner, bool HasVert, int VertPos, bool HasHorz, int HorzPos);

    // Hover-анимации стандартных контролов (fade через buffered paint
    // uxtheme: BeginBufferedAnimation держит from/to CompatDC на всю
    // длительность перехода и удаляет их в последнем кадре) длиннее
    // обычного окна сбора: стоп записи посреди анимации оставляет
    // открыватели CompatDC без закрывателей, а старт посреди уже идущей
    // анимации — закрыватели без открывателей. Поэтому hover-режим:
    // перед стимулом ждём тишины кольца и сбрасываем его (settle),
    // после стимула собираем не короче HoverMinimumMs и завершаем
    // только после HoverQuietMs без новых записей. Список классов с
    // hover-анимацией — StudioUi.md, "Trace stimulus modes".
    public const int HoverSettleQuietMs = 250;
    public const int HoverSettleTimeoutMs = 1500;
    public const int HoverMinimumMs = 1200;
    public const int HoverQuietMs = 450;

    private static IntPtr PackPoint(int x, int y) =>
        new IntPtr(unchecked((int)(((uint)(ushort)y << 16) | (ushort)x)));

    private static bool IsSelfOrDescendant(IntPtr candidate, IntPtr ancestor)
    {
        for (var p = candidate; p != IntPtr.Zero; p = NativeMethods.GetParent(p))
        {
            if (p == ancestor)
                return true;
        }
        return false;
    }

    // Точка клиентской области в экранных координатах и окно под этой
    // точкой (если оно — цель или её потомок; иначе сама цель).
    private static (IntPtr Hit, NativeMethods.POINT ClientPoint, NativeMethods.POINT ScreenPoint)
        StimulusTargetAt(IntPtr hwnd, NativeMethods.POINT client)
    {
        var screen = client;
        NativeMethods.ClientToScreen(hwnd, ref screen);
        var hit = NativeMethods.WindowFromPoint(screen);
        if (hit == IntPtr.Zero || !IsSelfOrDescendant(hit, hwnd))
            return (hwnd, client, screen);
        var hitClient = screen;
        NativeMethods.ScreenToClient(hit, ref hitClient);
        return (hit, hitClient, screen);
    }

    // Центр клиентской области цели и окно под этой точкой. Имя отличается от
    // записи StimulusTarget намеренно: метод и тип не должны спорить.
    private static (IntPtr Hit, NativeMethods.POINT ClientPoint, NativeMethods.POINT ScreenPoint)
        TargetPoint(IntPtr hwnd)
    {
        var client = new NativeMethods.POINT();
        if (hwnd == IntPtr.Zero || !NativeMethods.GetClientRect(hwnd, out var rect))
            return (hwnd, client, client);
        client.X = rect.Left + rect.Width / 2;
        client.Y = rect.Top + rect.Height / 2;
        return StimulusTargetAt(hwnd, client);
    }

    // Ждать, пока счётчик кольца не меняется quietMs (и, если заданы,
    // minimumElapsedMs уже прошло от startTick64) — синхронно для
    // рабочего потока probe-пути и асинхронно для session-пути.
    // Возвращает false при таймауте (непрерывная отрисовка/анимация).
    public static bool WaitForQuiet(Func<int> readCount, int quietMs, int timeoutMs,
        long startTick64 = 0, int minimumElapsedMs = 0, CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var count = readCount();
        var lastChange = Environment.TickCount64;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = Environment.TickCount64;
            if (now >= deadline)
                return false;
            Thread.Sleep(25);
            var next = readCount();
            now = Environment.TickCount64;
            if (next != count)
            {
                count = next;
                lastChange = now;
            }
            else if (now - lastChange >= quietMs &&
                     (minimumElapsedMs <= 0 || startTick64 == 0 || now - startTick64 >= minimumElapsedMs))
                return true;
        }
    }

    public static async Task<bool> WaitForQuietAsync(Func<int> readCount, int quietMs, int timeoutMs,
        long startTick64 = 0, int minimumElapsedMs = 0, CancellationToken ct = default)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var count = readCount();
        var lastChange = Environment.TickCount64;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = Environment.TickCount64;
            if (now >= deadline)
                return false;
            await Task.Delay(25, ct);
            var next = readCount();
            now = Environment.TickCount64;
            if (next != count)
            {
                count = next;
                lastChange = now;
            }
            else if (now - lastChange >= quietMs &&
                     (minimumElapsedMs <= 0 || startTick64 == 0 || now - startTick64 >= minimumElapsedMs))
                return true;
        }
    }

    // Точка стимула: окно под ней и её координаты в клиентской области этого
    // окна, плюс экранные координаты (нужны дереву доступности).
    public readonly record struct ResolvedPoint(IntPtr Hit, int X, int Y, int ScreenX, int ScreenY);

    // Разрешить точку клиентской области цели в окно, которому её слать.
    // Планировщик стимула считает точки в координатах цели, а сообщение должно
    // уйти окну под точкой: у списка это может быть его заголовок, и именно
    // поэтому тип элемента решает, какие точки вообще предлагать.
    public static ResolvedPoint ResolvePoint(IntPtr hwnd, int clientX, int clientY)
    {
        if (hwnd == IntPtr.Zero)
            return new ResolvedPoint(IntPtr.Zero, clientX, clientY, 0, 0);
        var client = new NativeMethods.POINT { X = clientX, Y = clientY };
        var (hit, hitClient, screen) = StimulusTargetAt(hwnd, client);
        return new ResolvedPoint(hit, hitClient.X, hitClient.Y, screen.X, screen.Y);
    }

    // Одно синтетическое движение курсора в уже разрешённое окно.
    public static void PostMove(IntPtr hit, int x, int y)
    {
        if (hit == IntPtr.Zero || !NativeMethods.IsWindow(hit))
            return;
        NativeMethods.PostMessageW(hit, WM_MOUSEMOVE, IntPtr.Zero, PackPoint(x, y));
    }

    // Уход без восстановления (S3 плана): уводим «курсор» и шлём
    // WM_MOUSELEAVE, чтобы у пункта не осталось hot-состояния перед входом.
    public static void LeavePoint(IntPtr hit)
    {
        if (hit == IntPtr.Zero || !NativeMethods.IsWindow(hit))
            return;
        NativeMethods.PostMessageW(hit, WM_MOUSEMOVE, IntPtr.Zero, PackPoint(-8, -8));
        NativeMethods.PostMessageW(hit, WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
    }

    // Select: поставить каретку в поле ввода и выделить несколько пикселей
    // (примерно один символ) синтетическим drag'ом. Режим рассчитан на
    // текстовые поля; на контролах другого типа ответственность за
    // результат несёт пользователь. Перед drag — быстрый клик в ту же
    // точку: он сбрасывает текущее выделение (чистый старт теста) и
    // ставит каретку. Сообщения шлются без задержек: очередь окна
    // сохраняет порядок, drag успевает отрисоваться.
    // Возвращает окно, которому слали сообщения (для RestoreSelect).
    public static IntPtr SendSelect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !NativeMethods.GetClientRect(hwnd, out var rect) ||
            rect.Width <= 0 || rect.Height <= 0)
            return hwnd;
        var start = new NativeMethods.POINT
        {
            X = rect.Left + Math.Min(8, Math.Max(1, rect.Width / 4)),
            Y = rect.Top + rect.Height / 2,
        };
        var (hit, client, _) = StimulusTargetAt(hwnd, start);
        const int dragPixels = 10;
        NativeMethods.PostMessageW(hit, WM_MOUSEMOVE, IntPtr.Zero, PackPoint(client.X, client.Y));
        // Клик без перемещения: сброс текущего выделения и установка каретки.
        NativeMethods.PostMessageW(hit, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), PackPoint(client.X, client.Y));
        NativeMethods.PostMessageW(hit, WM_LBUTTONUP, IntPtr.Zero, PackPoint(client.X, client.Y));
        NativeMethods.PostMessageW(hit, WM_LBUTTONDOWN, new IntPtr(MK_LBUTTON), PackPoint(client.X, client.Y));
        for (var step = 2; step <= dragPixels; step += 2)
        {
            NativeMethods.PostMessageW(hit, WM_MOUSEMOVE, new IntPtr(MK_LBUTTON),
                PackPoint(client.X + step, client.Y));
        }
        var endX = client.X + dragPixels;
        NativeMethods.PostMessageW(hit, WM_LBUTTONUP, IntPtr.Zero, PackPoint(endX, client.Y));
        NativeMethods.PostMessageW(hit, WM_MOUSEMOVE, IntPtr.Zero, PackPoint(endX, client.Y));
        return hit;
    }

    // Увести «курсор» из поля после Select (выделение/каретка остаются
    // как есть: это результат стимула, а не hover-состояние кнопки).
    public static void RestoreSelect(IntPtr hit)
    {
        if (hit == IntPtr.Zero || !NativeMethods.IsWindow(hit))
            return;
        NativeMethods.PostMessageW(hit, WM_MOUSEMOVE, IntPtr.Zero, PackPoint(-8, -8));
        NativeMethods.PostMessageW(hit, WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
    }

    // Увести «курсор» из элемента и сбросить HOT кнопкам: move за пределы +
    // явный WM_MOUSELEAVE; проверка BM_GETSTATE/BST_HOT с повторами.
    public static void RestoreHover(IntPtr hit)
    {
        if (hit == IntPtr.Zero || !NativeMethods.IsWindow(hit))
            return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            NativeMethods.PostMessageW(hit, WM_MOUSEMOVE, IntPtr.Zero, PackPoint(-8, -8));
            NativeMethods.PostMessageW(hit, WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
            if (NativeMethods.SendMessageTimeoutW(hit, BM_GETSTATE, IntPtr.Zero, IntPtr.Zero,
                    SMTO_ABORTIFHUNG, 100, out var state) == IntPtr.Zero)
                return; // окно не отвечает — восстановление best-effort
            if ((state.ToUInt64() & BST_HOT) == 0)
                return;
            Thread.Sleep(60);
        }
        StudioLog.Warn($"trace stimulus: button still HOT after restore hit=0x{hit.ToInt64():X}");
    }

    private static bool TryReadScroll(IntPtr hwnd, int bar, out int pos)
    {
        pos = 0;
        var info = new NativeMethods.SCROLLINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
            fMask = SIF_RANGE | SIF_POS,
        };
        if (!NativeMethods.GetScrollInfo(hwnd, bar, ref info))
            return false;
        pos = info.nPos;
        return true;
    }

    // Сохранить позицию скролла: владелец — само окно или ближайшие предки
    // с рабочим GetScrollInfo.
    public static ScrollState? SaveScroll(IntPtr hwnd)
    {
        var owner = hwnd;
        for (var depth = 0; depth < 4 && owner != IntPtr.Zero; depth++)
        {
            var hasVert = TryReadScroll(owner, SB_VERT, out var vert);
            var hasHorz = TryReadScroll(owner, SB_HORZ, out var horz);
            if (hasVert || hasHorz)
                return new ScrollState(owner, hasVert, vert, hasHorz, horz);
            owner = NativeMethods.GetParent(owner);
        }
        return null;
    }

    // Синтетическая прокрутка: колесо мыши по точке стимула (+ классический
    // SB_LINEDOWN владельцу скроллбара для контролей без обработчика колеса).
    // Возвращает сохранённое состояние для RestoreScroll.
    public static ScrollState? SendScroll(IntPtr hwnd)
    {
        var saved = SaveScroll(hwnd);
        var (hit, _, screen) = TargetPoint(hwnd);
        var wheelParam = new IntPtr(unchecked((int)((uint)(ushort)(-120) << 16)));
        for (var i = 0; i < 3; i++)
        {
            NativeMethods.PostMessageW(hit, WM_MOUSEWHEEL, wheelParam, PackPoint(screen.X, screen.Y));
        }
        if (saved is not null)
        {
            NativeMethods.SendMessageTimeoutW(saved.Owner, WM_VSCROLL,
                new IntPtr(SB_LINEDOWN), IntPtr.Zero, SMTO_ABORTIFHUNG, 300, out _);
        }
        return saved;
    }

    public static void RestoreScroll(ScrollState? saved)
    {
        if (saved is null || !NativeMethods.IsWindow(saved.Owner))
            return;
        if (saved.HasVert)
            RestoreAxis(saved.Owner, SB_VERT, WM_VSCROLL, saved.VertPos);
        if (saved.HasHorz)
            RestoreAxis(saved.Owner, SB_HORZ, WM_HSCROLL, saved.HorzPos);
        // Сброс hover-трекинга скроллбара + перерисовка фрейма: после
        // синтетической прокрутки ползунок сместился из-под неподвижного
        // курсора, и скроллбар оставался без темы до следующего
        // физического наведения. Курсор уведён ещё в LockAt, движение
        // было заблокировано до снимка; виртуальный уход и frame repaint
        // возвращают обычное тематическое состояние сразу.
        NativeMethods.PostMessageW(saved.Owner, WM_MOUSEMOVE, IntPtr.Zero, PackPoint(-8, -8));
        NativeMethods.PostMessageW(saved.Owner, WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
        WindowProbe.Repaint(saved.Owner);
    }

    private static void RestoreAxis(IntPtr owner, int bar, uint scrollMessage, int pos)
    {
        var info = new NativeMethods.SCROLLINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
            fMask = SIF_POS,
            nPos = pos,
        };
        NativeMethods.SetScrollInfo(owner, bar, ref info, true);
        var thumbParam = new IntPtr(unchecked((int)(((uint)(ushort)pos << 16) | (uint)SB_THUMBPOSITION)));
        NativeMethods.SendMessageTimeoutW(owner, scrollMessage, thumbParam, IntPtr.Zero,
            SMTO_ABORTIFHUNG, 500, out _);
        if (TryReadScroll(owner, bar, out var actual) && actual != pos)
            StudioLog.Warn($"trace stimulus: scroll restore mismatch bar={bar} saved={pos} actual={actual}");
    }
}
