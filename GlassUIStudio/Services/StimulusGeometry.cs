using System.Runtime.InteropServices;

namespace GlassUIStudio.Services;

// Точка пункта из дерева доступности (вариант C плана TraceStimulusPlan.md):
// accHitTest/accLocation отдают экранный прямоугольник пункта списка, строки
// дерева или пункта заголовка — то, чего не знают ни класс окна, ни клиентский
// прямоугольник цели.
//
// Вызов межпроцессный и на занятой цели может зависнуть, а таймаута у MSAA
// нет: поэтому запрос идёт на отдельном потоке с ожиданием, а недоступность
// дерева — обычный отказ (стимул остаётся на догадках варианта A).
internal static class StimulusGeometry
{
    // Ожидание ответа. Пункт списка отвечает за единицы миллисекунд; занятая
    // цель не должна держать сбор, поэтому бюджет короткий.
    public const int TimeoutMs = 400;

    private const uint COINIT_APARTMENTTHREADED = 0x2;

    public readonly record struct Item(int X, int Y, int Width, int Height)
    {
        // Координаты центра — уже в клиентской области цели.
        public int CenterX => X + Width / 2;
        public int CenterY => Y + Height / 2;
        public bool IsUsable => Width > 2 && Height > 2;
    }

    [DllImport("oleacc.dll")]
    private static extern int AccessibleObjectFromPoint(
        NativeMethods.POINT ptScreen,
        [MarshalAs(UnmanagedType.Interface)] out object? accessible,
        [MarshalAs(UnmanagedType.Struct)] out object? child);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    // IAccessible (oleacc.h) как dual-интерфейс с полной таблицей методов:
    // вызов идёт напрямую по vtable, а не через IDispatch::Invoke. Прежнее
    // объявление с одним методом через DispId шло late binding'ом, и
    // прокси OleAcc стандартных контролов отвечал DISP_E_MEMBERNOTFOUND —
    // прямоугольник пункта не приходил ни для одного класса. Порядок и
    // сигнатуры членов — ровно как в oleacc.h: смещение в vtable решает всё.
    [ComImport]
    [Guid("618736E0-3C3D-11CF-810C-00AA00389B71")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IAccessible
    {
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_accParent();
        int get_accChildCount();
        [return: MarshalAs(UnmanagedType.IDispatch)] object get_accChild([MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.BStr)] string get_accName([MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.BStr)] string get_accValue([MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.BStr)] string get_accDescription([MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.Struct)] object get_accRole([MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.Struct)] object get_accState([MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.BStr)] string get_accHelp([MarshalAs(UnmanagedType.Struct)] object varChild);
        int get_accHelpTopic([MarshalAs(UnmanagedType.BStr)] out string pszHelpFile, [MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.BStr)] string get_accKeyboardShortcut([MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.Struct)] object get_accFocus();
        [return: MarshalAs(UnmanagedType.Struct)] object get_accSelection();
        [return: MarshalAs(UnmanagedType.BStr)] string get_accDefaultAction([MarshalAs(UnmanagedType.Struct)] object varChild);
        void accSelect(int flagsSelect, [MarshalAs(UnmanagedType.Struct)] object varChild);
        void accLocation(out int pxLeft, out int pyTop, out int pcxWidth, out int pcyHeight,
            [MarshalAs(UnmanagedType.Struct)] object varChild);
        [return: MarshalAs(UnmanagedType.Struct)] object accNavigate(int navDir, [MarshalAs(UnmanagedType.Struct)] object varStart);
        [return: MarshalAs(UnmanagedType.Struct)] object accHitTest(int xLeft, int yTop);
        void accDoDefaultAction([MarshalAs(UnmanagedType.Struct)] object varChild);
        void put_accName([MarshalAs(UnmanagedType.Struct)] object varChild, [MarshalAs(UnmanagedType.BStr)] string szName);
        void put_accValue([MarshalAs(UnmanagedType.Struct)] object varChild, [MarshalAs(UnmanagedType.BStr)] string szValue);
    }

    // Экранная точка -> прямоугольник пункта, уже в клиентских координатах
    // цели. false — дерево не ответило, пункта нет или он не внутри цели.
    public static bool TryItemAt(int screenX, int screenY, IntPtr owner, out Item item)
    {
        var result = default(Item);
        var ok = false;
        var done = new ManualResetEventSlim(false);
        // Свой поток нужен ради таймаута; STA — как у клиентов доступности,
        // иначе прокси MSAA может вести себя иначе, чем у инспектора.
        var thread = new Thread(() =>
        {
            try
            {
                ok = Query(screenX, screenY, out result);
            }
            catch (Exception ex)
            {
                StudioLog.Warn("stimulus geometry: accessibility query failed: " + ex.Message);
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true,
            Name = "stimulus-geometry",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (!done.Wait(TimeoutMs))
        {
            // Поток брошен: он завершится сам, когда цель ответит (или умрёт
            // вместе с процессом). Второй поток за ним не заводим.
            StudioLog.Warn($"stimulus geometry: accessibility timeout owner=0x{owner.ToInt64():X}");
            item = default;
            return false;
        }
        if (!ok || !result.IsUsable)
        {
            item = default;
            return false;
        }
        // Экранные координаты -> клиентские; пункт за пределами цели или
        // в её заголовке нам не нужен.
        var point = new NativeMethods.POINT { X = result.X, Y = result.Y };
        if (owner == IntPtr.Zero || !NativeMethods.ScreenToClient(owner, ref point))
        {
            item = default;
            return false;
        }
        item = result with { X = point.X, Y = point.Y };
        return true;
    }

    private static bool Query(int screenX, int screenY, out Item item)
    {
        item = default;
        var hr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED);
        try
        {
            var fromPoint = AccessibleObjectFromPoint(new NativeMethods.POINT { X = screenX, Y = screenY },
                out var accessible, out var child);
            if (fromPoint != 0 || accessible is not IAccessible acc)
            {
                StudioLog.Info($"stimulus geometry: no object at ({screenX},{screenY}) hr=0x{fromPoint:X8}");
                return false;
            }
            // child — VARIANT: VT_I4 (номер пункта) или VT_DISPATCH (вложенный
            // объект доступности). Ноль и пусто значат «само окно», а не пункт.
            // Тогда спрашиваем сам объект: accHitTest спускается на один уровень
            // (окно списка -> пункт), чего AccessibleObjectFromPoint мог не сделать.
            if (child is null || (child is int self && self == 0))
            {
                child = acc.accHitTest(screenX, screenY);
                if (child is null || (child is int again && again == 0))
                {
                    StudioLog.Info($"stimulus geometry: window itself at ({screenX},{screenY}), no item");
                    return false;
                }
            }
            // Вложенный объект: прямоугольник — его собственный (CHILDID_SELF).
            if (child is IAccessible nested)
            {
                acc = nested;
                child = 0;
            }
            acc.accLocation(out var left, out var top, out var width, out var height, child);
            item = new Item(left, top, width, height);
            if (!item.IsUsable)
                StudioLog.Info($"stimulus geometry: item at ({screenX},{screenY}) has empty rect " +
                               $"{width}x{height} child={DescribeChild(child)}");
            return item.IsUsable;
        }
        finally
        {
            if (hr >= 0)
                CoUninitialize();
        }
    }

    private static string DescribeChild(object? child) => child switch
    {
        null => "null",
        int id => id.ToString(),
        IAccessible => "object",
        _ => child.GetType().Name,
    };
}
