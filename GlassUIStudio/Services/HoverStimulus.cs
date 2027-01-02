using System.Runtime.InteropServices;

namespace GlassUIStudio.Services;

// Единая реализация hover-стимула: уход (S3), затем проверяемая лестница
// (S4) и sweep последним шагом — как решено в TraceStimulusPlan.md.
// Оба пути сбора (сессионный и пробный) вызывают только её: раньше последова-
// тельность была продублирована, и правка одного пути обходила другой.
internal static class HoverStimulus
{
    // Сколько ждём записей после одного движения. У hover-анимации первый кадр
    // приходит быстрее, но тема может перерисовать пункт не сразу.
    public const int AttemptBudgetMs = 350;

    // Пауза перед «проездом» внутри цели — как было у кнопок (150 мс).
    public const int FollowUpDelayMs = 150;

    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint QueryTimeoutMs = 200;
    private const int SM_CXVSCROLL = 2;
    private const int SB_VERT = 1;
    private const uint SIF_RANGE = 0x0001;
    private const uint SIF_PAGE = 0x0002;
    private const uint SIF_POS = 0x0004;

    // Стили, от которых зависит, загорится ли пункт вообще.
    private const uint LVS_TYPEMASK = 0x0003;
    private const uint LVS_REPORT = 0x0001;
    private const uint LVS_SMALLICON = 0x0002;
    private const uint LVS_LIST = 0x0003;
    private const uint LVS_EX_TRACKSELECT = 0x00000008;
    private const uint TVS_HASBUTTONS = 0x0001;
    private const uint TVS_TRACKSELECT = 0x0200;
    private const uint HDS_HOTTRACK = 0x0004;
    private const uint TBSTYLE_FLAT = 0x0800;

    // Сообщения, у которых нет указателей в параметрах: только они безопасны
    // между процессами (TraceStimulusPlan.md, §4 вариант A).
    private const uint LVM_FIRST = 0x1000;
    private const uint LVM_GETITEMCOUNT = LVM_FIRST + 4;
    private const uint LVM_GETHEADER = LVM_FIRST + 31;
    private const uint LVM_GETITEMSPACING = LVM_FIRST + 51;
    private const uint LVM_GETEXTENDEDLISTVIEWSTYLE = LVM_FIRST + 55;
    // LVM_GETITEMSPACING: wParam TRUE — расстояние в виде мелких значков,
    // FALSE — в виде крупных (это не индекс списка изображений LVSIL_*).
    // Для отчёта и мелких значков нужен TRUE: крупный шаг (~75 px) уводил
    // «первую строку» на несколько строк вниз, а «следующую» — за край.
    private const int SpacingSmallIcons = 1;
    private const int SpacingLargeIcons = 0;

    private const uint TVM_FIRST = 0x1100;
    private const uint TVM_GETCOUNT = TVM_FIRST + 5;
    private const uint TVM_GETINDENT = TVM_FIRST + 6;
    private const uint TVM_GETITEMHEIGHT = TVM_FIRST + 28;

    private const uint HDM_FIRST = 0x1200;
    private const uint HDM_GETITEMCOUNT = HDM_FIRST + 0;

    private const uint TB_GETITEMCOUNT = 0x0447;
    private const uint TCM_FIRST = 0x1300;
    private const uint TCM_GETITEMCOUNT = TCM_FIRST + 4;

    // Что вышло из стимула. Строку лога собирает вызывающий путь: у него свой
    // префикс (`probe stage=...` или `session trace ...`).
    public sealed record Outcome(
        StimulusClass Class,
        string Kind,
        string Note,
        IntPtr Hit,
        int Attempts,
        int X,
        int Y,
        int Records,
        bool Sweep)
    {
        public bool Painted => Records > 0;
    }

    // S3 выполняет вызывающий путь — до settle и сброса кольца: уход поднимает
    // fade-out, и он должен попасть в «тишину» settle, а не в голову трассы
    // открывателями CompatDC без закрывателей.
    public static void Prepare(StimulusTarget target)
    {
        if (target.Hwnd == IntPtr.Zero)
            return;
        // Точка (1,1) у списка в режиме отчёта — его заголовок: уход шлётся и
        // ему (он мог быть горячим), и самой цели.
        var hit = TraceStimulus.ResolvePoint(target.Hwnd, 1, 1).Hit;
        TraceStimulus.LeavePoint(target.Hwnd);
        if (hit != IntPtr.Zero && hit != target.Hwnd)
            TraceStimulus.LeavePoint(hit);
    }

    public static Outcome Run(StimulusTarget target, Func<int> readRecords, CancellationToken ct = default)
    {
        var type = StimulusPlan.Classify(target.ClassName, target.Style, target.ExStyle);
        if (target.Hwnd == IntPtr.Zero)
            return new Outcome(type, "none", "no-window", IntPtr.Zero, 0, 0, 0, 0, false);

        var facts = ReadFacts(target, type);
        var points = StimulusPlan.Points(type, target.Width, target.Height, facts);
        if (type == StimulusClass.CompositionOnly || points.Count == 0)
        {
            // Композиция не рисует GDI: движения бессмысленны, и сбор должен
            // откатиться на перерисовку без стимула, а не ждать пустого кольца.
            // Имя не note: в конце метода своя note, и вложенная переменная с
            // тем же именем — CS0136.
            var reason = facts.Note.Length > 0 ? facts.Note : "no-gdi-paint";
            return new Outcome(type, "none", reason, IntPtr.Zero, 0, 0, 0, 0, false);
        }

        // Вариант C: точный прямоугольник пункта из дерева доступности, если он
        // ответил. Пункт идёт первым кандидатом, догадки остаются запасными.
        if (StimulusPlan.WantsGeometry(type))
        {
            var first = points[0];
            var firstHit = TraceStimulus.ResolvePoint(target.Hwnd, first.X, first.Y);
            if (firstHit.Hit != IntPtr.Zero &&
                StimulusGeometry.TryItemAt(firstHit.ScreenX, firstHit.ScreenY, target.Hwnd, out var item))
                points = StimulusPlan.Refine(points, target.Width, target.Height,
                    item.CenterX, item.CenterY);
        }

        // Кольцо уже сброшено вызывающим путём после settle: всё, что придёт
        // теперь, вызвано только стимулом.
        var baseline = readRecords();
        var attempts = 0;
        IntPtr hit = IntPtr.Zero;
        var used = default(StimulusCandidate);
        var kind = "";
        var sweep = false;
        // Точки, разрешившиеся в дочернее окно цели (заголовок списка и т.п.):
        // не постятся и не засчитываются — см. StimulusPlan.RequiresOwnSurface.
        var ownSurface = StimulusPlan.RequiresOwnSurface(type);
        var skippedChild = 0;

        foreach (var candidate in points)
        {
            ct.ThrowIfCancellationRequested();
            if (attempts >= StimulusPlan.MaxCandidates)
                break;
            attempts++;
            if (!TryPost(target.Hwnd, candidate.X, candidate.Y, ownSurface, out hit, ref skippedChild))
                continue;
            if (WaitForRecords(readRecords, baseline, AttemptBudgetMs, ct))
            {
                used = candidate;
                kind = candidate.Kind;
                break;
            }
            hit = IntPtr.Zero;
        }

        // Sweep — последний шаг, но не для кнопочных типов: вся их поверхность
        // одна горячая область, и если центр ничего не дал, другая точка внутри
        // того же контрола тоже не даст (только лишние полторы секунды).
        var allowSweep = type is not (StimulusClass.Button or StimulusClass.TextInput);
        if (hit == IntPtr.Zero && allowSweep)
        {
            // Трасса после sweep содержит несколько переходов, поэтому строка
            // лога помечает его sweep=1.
            sweep = true;
            // Sweep начинается под заголовком списка: его полоса — чужой hover.
            foreach (var sweepPoint in StimulusPlan.Sweep(target.Width, target.Height, facts.HeaderHeight))
            {
                ct.ThrowIfCancellationRequested();
                attempts++;
                if (!TryPost(target.Hwnd, sweepPoint.X, sweepPoint.Y, ownSurface, out hit, ref skippedChild))
                    continue;
                if (WaitForRecords(readRecords, baseline, AttemptBudgetMs, ct))
                {
                    used = sweepPoint;
                    kind = sweepPoint.Kind;
                    break;
                }
                hit = IntPtr.Zero;
            }
        }

        // «Проезд» внутри той же цели — только у кнопочных типов и только после
        // успешной точки: у пунктов он уводил бы на соседний пункт.
        if (hit != IntPtr.Zero && used.Nudge is { } nudge)
        {
            Thread.Sleep(FollowUpDelayMs);
            var ignored = 0;
            if (TryPost(target.Hwnd, nudge.X, nudge.Y, ownSurface, out _, ref ignored))
                kind += "+nudge";
        }

        var records = readRecords() - baseline;
        var note = facts.Note;
        if (skippedChild > 0)
            note = note.Length > 0 ? $"{note};child-skipped={skippedChild}" : $"child-skipped={skippedChild}";
        if (hit == IntPtr.Zero)
            note = note.Length > 0 ? $"{note};no-records" : "no-records";
        return new Outcome(type, kind.Length > 0 ? kind : "none", note, hit, attempts,
            used.X, used.Y, Math.Max(0, records), sweep);
    }

    // ownSurface: точка, разрешившаяся не в саму цель, а в её дочернее окно,
    // не постится — иначе записи чужого hover (заголовок списка) засчитались
    // бы цели. skippedChild считает такие отказы для строки лога.
    private static bool TryPost(IntPtr hwnd, int x, int y, bool ownSurface, out IntPtr hit, ref int skippedChild)
    {
        var resolved = TraceStimulus.ResolvePoint(hwnd, x, y);
        hit = resolved.Hit;
        if (hit == IntPtr.Zero)
            return false;
        if (ownSurface && hit != hwnd)
        {
            skippedChild++;
            hit = IntPtr.Zero;
            return false;
        }
        TraceStimulus.PostMove(hit, resolved.X, resolved.Y);
        return true;
    }

    private static bool WaitForRecords(Func<int> readRecords, int baseline, int budgetMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (readRecords() > baseline)
                return true;
            if (Environment.TickCount64 >= deadline)
                return false;
            Thread.Sleep(25);
        }
    }

    // ── Факты о содержимом ───────────────────────────────────────────────────
    // Только запросы без указателей: указатель чужого процесса не разыменовать
    // (вариант D отклонён), а вариант B — нативная правка, которой здесь нет.
    private static StimulusFacts ReadFacts(StimulusTarget target, StimulusClass type)
    {
        var scroll = VerticalScrollVisible(target.Hwnd);
        switch (type)
        {
            case StimulusClass.TreeView:
            {
                var row = Query(target.Hwnd, TVM_GETITEMHEIGHT, IntPtr.Zero);
                var indent = Query(target.Hwnd, TVM_GETINDENT, IntPtr.Zero);
                var track = (target.Style & TVS_TRACKSELECT) != 0;
                var glyphs = (target.Style & TVS_HASBUTTONS) != 0;
                return StimulusFacts.Empty with
                {
                    ItemCount = Query(target.Hwnd, TVM_GETCOUNT, IntPtr.Zero),
                    RowHeight = row,
                    Indent = glyphs ? indent : indent / 2,
                    VerticalScroll = scroll,
                    TrackSelect = track,
                    Note = track ? "" : "no-track-select",
                };
            }
            case StimulusClass.ListView:
            {
                var view = target.Style & LVS_TYPEMASK;
                var report = view == LVS_REPORT;
                var smallIcons = report || view == LVS_SMALLICON || view == LVS_LIST;
                var spacing = Query(target.Hwnd, LVM_GETITEMSPACING,
                    new IntPtr(smallIcons ? SpacingSmallIcons : SpacingLargeIcons));
                var row = (int)((uint)spacing >> 16); // LOWORD — cx, HIWORD — cy
                var headerHeight = 0;
                var header = new IntPtr(Query(target.Hwnd, LVM_GETHEADER, IntPtr.Zero));
                if (header != IntPtr.Zero && NativeMethods.GetWindowRect(header, out var headerRect))
                    headerHeight = Math.Max(0, headerRect.Bottom - headerRect.Top);
                var extended = (uint)Query(target.Hwnd, LVM_GETEXTENDEDLISTVIEWSTYLE, IntPtr.Zero);
                var track = (extended & LVS_EX_TRACKSELECT) != 0;
                return StimulusFacts.Empty with
                {
                    ItemCount = Query(target.Hwnd, LVM_GETITEMCOUNT, IntPtr.Zero),
                    RowHeight = row,
                    HeaderHeight = report ? headerHeight : 0,
                    ReportView = report,
                    ScrollBarWidth = Math.Max(0, NativeMethods.GetSystemMetrics(SM_CXVSCROLL)),
                    VerticalScroll = scroll,
                    TrackSelect = track,
                    Note = track ? "" : "no-track-select",
                };
            }
            case StimulusClass.Header:
            {
                var hot = (target.Style & HDS_HOTTRACK) != 0;
                return StimulusFacts.Empty with
                {
                    ItemCount = Query(target.Hwnd, HDM_GETITEMCOUNT, IntPtr.Zero),
                    HotTrack = hot,
                    Note = hot ? "" : "no-hot-track",
                };
            }
            case StimulusClass.Toolbar:
                return StimulusFacts.Empty with
                {
                    ItemCount = Query(target.Hwnd, TB_GETITEMCOUNT, IntPtr.Zero),
                    HotTrack = (target.Style & TBSTYLE_FLAT) != 0,
                    Note = (target.Style & TBSTYLE_FLAT) != 0 ? "" : "no-flat-style",
                };
            case StimulusClass.Tab:
                return StimulusFacts.Empty with
                {
                    ItemCount = Query(target.Hwnd, TCM_GETITEMCOUNT, IntPtr.Zero),
                };
            case StimulusClass.ScrollBar:
                return StimulusFacts.Empty with { VerticalScroll = scroll };
            default:
                return StimulusFacts.Empty;
        }
    }

    private static bool VerticalScrollVisible(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return false;
        var info = new NativeMethods.SCROLLINFO
        {
            cbSize = (uint)Marshal.SizeOf<NativeMethods.SCROLLINFO>(),
            fMask = SIF_RANGE | SIF_PAGE | SIF_POS,
        };
        if (!NativeMethods.GetScrollInfo(hwnd, SB_VERT, ref info))
            return false;
        return (long)info.nMax - info.nMin + 1 > info.nPage;
    }

    private static int Query(IntPtr hwnd, uint message, IntPtr wParam)
    {
        if (hwnd == IntPtr.Zero)
            return 0;
        var sent = NativeMethods.SendMessageTimeoutW(hwnd, message, wParam, IntPtr.Zero,
            SMTO_ABORTIFHUNG, QueryTimeoutMs, out var result);
        return sent == IntPtr.Zero ? 0 : (int)result.ToUInt64();
    }
}
