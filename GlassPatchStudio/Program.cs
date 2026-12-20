// Вход только для Debug: в Release используется генерируемый WinUI Main (свой bootstrap WASDK),
// поэтому порядок инициализации сверяйте на обеих конфигурациях (паттерн GlassSettings/Program.cs).
#if DEBUG
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace GlassPatchStudio;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        _ = args;
        ComWrappersSupport.InitializeComWrappers();

        Application.Start(p =>
        {
            _ = p;
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            new App();
        });
    }
}
#endif
