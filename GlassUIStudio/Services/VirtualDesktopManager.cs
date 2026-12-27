using System.Runtime.InteropServices;

namespace GlassUIStudio.Services;

/// <summary>
/// IVirtualDesktopManager (shell32): узнать виртуальный стол окна и
/// перенести окно на другой стол. Нужен активации окна студии: если студия
/// живёт на чужом столе, SetForegroundWindow «активирует» её невидимо.
/// </summary>
internal static class VirtualDesktopManager
{
    private static readonly Guid Clsid = new("AA509089-CC2E-4C46-8C8E-4A3A8DFF008F");

    public static IVirtualDesktopManager? Create()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(Clsid);
            return type is null ? null : Activator.CreateInstance(type) as IVirtualDesktopManager;
        }
        catch
        {
            return null;
        }
    }

    // Только первые методы интерфейса: порядок слотов vtable в COM-обёртке
    // задаётся порядком объявления, хвост (CanMoveWindowToDesktop и новее)
    // не нужен.
    [ComImport]
    [Guid("AA509089-CC2E-4C46-8C8E-4A3A8DFF008F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IVirtualDesktopManager
    {
        bool IsWindowOnCurrentVirtualDesktop(IntPtr hwnd);
        Guid GetWindowDesktopId(IntPtr hwnd);
        void MoveWindowToDesktop(IntPtr hwnd, Guid desktopId);
    }
}
