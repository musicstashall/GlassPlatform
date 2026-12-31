using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using GlassUIStudio.Models;
using GlassUIStudio.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace GlassUIStudio;

public sealed partial class MainWindow : Window
{

    // ── Копирование параметров таблиц ─────────────────────────────────────
    // Выделение текста — нативное для TextBlock с IsTextSelectionEnabled:
    // двойной клик выбирает слово, протяжка с зажатой кнопкой — диапазон.
    // Копирование: Ctrl+C (PreviewKeyDown списка — детерминированно, в
    // отличие от плавающего поведения встроенного копирования TextBlock)
    // или пункт «Копировать» контекстного меню ячейки. Без выделения меню
    // копирует полный текст ячейки.
    private void ParamList_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.C)
            return;
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        if ((ctrl & Windows.UI.Core.CoreVirtualKeyStates.Down) == 0)
            return;
        if (FindSelectedParamText(sender as DependencyObject) is { } textBlock)
        {
            CopyParamText(textBlock);
            e.Handled = true;
        }
    }

    private void ParamList_ContextRequested(object sender, ContextRequestedEventArgs e)
    {
        if (FindParamTextBlock(e.OriginalSource as DependencyObject) is not { } textBlock)
            return;
        var item = new MenuFlyoutItem { Text = "Копировать", Tag = textBlock };
        item.Click += CopyParamMenuItem_Click;
        var flyout = new MenuFlyout();
        flyout.Items.Add(item);
        // WASDK 2.1: позиция — TryGetPosition (как в GlassSettings), прямого
        // GetPosition у ContextRequestedEventArgs в этой проекции нет.
        if (e.TryGetPosition(textBlock, out var position))
            flyout.ShowAt(textBlock, position);
        else
            flyout.ShowAt(textBlock);
        e.Handled = true;
    }

    private void CopyParamMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: TextBlock textBlock })
            CopyParamText(textBlock);
    }

    private static void CopyParamText(TextBlock textBlock)
    {
        var text = !string.IsNullOrEmpty(textBlock.SelectedText) ? textBlock.SelectedText : textBlock.Text;
        if (string.IsNullOrEmpty(text))
            return;
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    private static TextBlock? FindParamTextBlock(DependencyObject? source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBlock textBlock)
                return textBlock;
        }
        return null;
    }

    private static TextBlock? FindSelectedParamText(DependencyObject? root)
    {
        if (root is null)
            return null;
        var stack = new Stack<DependencyObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current is TextBlock textBlock && !string.IsNullOrEmpty(textBlock.SelectedText))
                return textBlock;
            var count = VisualTreeHelper.GetChildrenCount(current);
            for (var i = count - 1; i >= 0; --i)
                stack.Push(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    private static List<CallParamRow> BuildElementParamRows(WindowElement info)
    {
        var rect = info.HighlightRect;
        var rows = new List<CallParamRow>
        {
            new() { Name = "Class name", Value = info.ClassName },
            new() { Name = "HWND", Value = "0x" + info.Hwnd.ToInt64().ToString("X") },
            new() { Name = "Size", Value = $"{info.Rect.Width} × {info.Rect.Height}" },
            new() { Name = "Position", Value = $"{info.Rect.Left}, {info.Rect.Top}" },
            new() { Name = "Screen coordinates",
                    Value = $"{rect.Left}, {rect.Top}, {rect.Right}, {rect.Bottom}" },
            // Размеры и позиция выше — либо с экрана прямо сейчас, либо из
            // сохранённого снимка: у свёрнутого окна живая геометрия
            // припаркована, и карточка обязана сказать, что она показывает.
            new() { Name = "Geometry",
                    Value = string.IsNullOrEmpty(info.GeometrySource)
                        ? "live"
                        : "snapshot · " + info.GeometrySource },
            new() { Name = "Window text", Value = string.IsNullOrWhiteSpace(info.Title) ? "—" : info.Title },
            new() { Name = "Process",
                    Value = $"{info.ExeName} · {info.ProcessArch} · PID {info.ProcessId}" },
            // Стиль и расширенный стиль — строки самой таблицы (захардкоженные
            // английские имена), а не повторяющие их записи под таблицей.
            // ExStyle берётся из элемента (у офлайн-заглушек — сохранённый
            // в карте, живое окно для чтения не нужно).
            new() { Name = "Style", Value = FormatStyleValue(info.Style, WsStyleBits) },
            new() { Name = "ExStyle", Value = FormatStyleValue(info.ExStyle, WsExStyleBits) },
        };
        for (var i = 0; i < rows.Count; i++)
            rows[i].IsAltRow = i % 2 == 1;
        return rows;
    }

    // Значение строки стиля: hex-маска и расшифровка известных битов одним
    // списком через « | » — длинная строка живёт в таблице с горизонтальной
    // прокруткой, а не чипами под ней.
    private static string FormatStyleValue(uint style, (uint Bit, string Name)[] bits)
    {
        var names = new List<string>();
        foreach (var (bit, name) in bits)
        {
            if ((style & bit) != 0)
                names.Add(name);
        }
        var hex = "0x" + style.ToString("X8");
        return names.Count == 0 ? hex : hex + " (" + string.Join(" | ", names) + ")";
    }

    private void UpdateElementCard(WindowElement info)
    {
        // Карточка — только таблица параметров, включая строки Style/ExStyle;
        // дублирующих записей (мета, прямоугольник, чипы стилей) под ней нет.
        ElementTitleText.Text = T("Element_Title");
        ElementParamsList.Items.Clear();
        foreach (var row in BuildElementParamRows(info))
            ElementParamsList.Items.Add(row);
        RefreshPlatformToggle();
    }

    private static readonly (uint Bit, string Name)[] WsStyleBits =
    [
        (0x80000000, "WS_POPUP"), (0x40000000, "WS_CHILD"), (0x10000000, "WS_VISIBLE"),
        (0x2000000, "WS_CLIPCHILDREN"), (0x4000000, "WS_CLIPSIBLINGS"), (0x8000000, "WS_DISABLED"),
        (0xC00000, "WS_CAPTION"), (0x800000, "WS_BORDER"), (0x400000, "WS_DLGFRAME"),
        (0x100000, "WS_HSCROLL"), (0x200000, "WS_VSCROLL"), (0x80000, "WS_SYSMENU"),
        (0x40000, "WS_THICKFRAME"), (0x20000, "WS_MINIMIZEBOX"), (0x10000, "WS_MAXIMIZEBOX"),
    ];

    private static readonly (uint Bit, string Name)[] WsExStyleBits =
    [
        (0x00000008, "WS_EX_TOPMOST"), (0x00000020, "WS_EX_TRANSPARENT"),
        (0x00000080, "WS_EX_TOOLWINDOW"), (0x00080000, "WS_EX_LAYERED"),
        (0x08000000, "WS_EX_NOACTIVATE"), (0x00000100, "WS_EX_CLIENTEDGE"),
        (0x00000200, "WS_EX_STATICEDGE"), (0x00000800, "WS_EX_WINDOWEDGE"),
        (0x00004000, "WS_EX_DOCKED"), (0x00008000, "WS_EX_PALETTEWINDOW"),
        (0x00010000, "WS_EX_APPWINDOW"), (0x00080000, "WS_EX_COMPOSITED"),
        (0x00200000, "WS_EX_NOREDIRECTIONBITMAP"),
    ];

    private void ClearElementCard()
    {
        ElementParamsList.Items.Clear();
        ElementParamsList.Items.Add(new CallParamRow
        {
            Name = "Class name",
            Value = "No element selected",
        });
    }

    private string PlatformArchForToggle() =>
        _selected?.ProcessArch ?? (Environment.Is64BitProcess ? "x64" : "x86");

    // Иконка кнопки платформы в командной строке: Play — запуск, Stop — остановка.
    private void SetPlatformToggleIcon(bool running) =>
        PlatformToggleButton.Icon = new FontIcon { Glyph = running ? "\uE71A" : "\uE768" };

    private void RefreshPlatformToggle()
    {
        if (_platformBusy)
            return;
        var arch = PlatformArchForToggle();
        // Единственный признак — Instance-мьютекс хоста (критерий самой
        // платформы). Control-окно цели здесь НЕ запасной вариант: в
        // зависшей/невыгрузившейся цели оно остаётся после остановки и
        // даёт ложное «запущена».
        var running = PlatformLauncher.IsPlatformRunning(arch);
        if (running != _platformRunningShown)
        {
            _platformRunningShown = running;
            StudioLog.Info($"platform toggle state arch={arch} running={running}");
        }
        // Зондовая выгрузка при работающей платформе бессмысленна: образ
        // GlassCore принадлежит движку, выгружать его нельзя.
        UnloadProbeToggle.IsEnabled = !running;
        _syncingPlatformToggle = true;
        try
        {
            PlatformToggleButton.IsChecked = running; // IsOn есть только у ToggleSwitch
            PlatformToggleButton.Label = F(running ? "Btn_StopPlatformFormat" : "Btn_StartPlatformFormat", arch);
            SetPlatformToggleIcon(running);
        }
        finally
        {
            _syncingPlatformToggle = false;
        }
    }

    private void PlatformToggle_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingPlatformToggle)
            return;
        // Надпись меняется сразу по клику, не дожидаясь подтверждения
        // состоянием; финальный RefreshPlatformToggle сверит с фактом.
        PlatformToggleButton.Label = F("Btn_StopPlatformFormat", PlatformArchForToggle());
        SetPlatformToggleIcon(running: true);
        _ = SetPlatformAsync(start: true);
    }

    private void PlatformToggle_Unchecked(object sender, RoutedEventArgs e)
    {
        if (_syncingPlatformToggle)
            return;
        PlatformToggleButton.Label = F("Btn_StartPlatformFormat", PlatformArchForToggle());
        SetPlatformToggleIcon(running: false);
        _ = SetPlatformAsync(start: false);
    }

    private async Task SetPlatformAsync(bool start)
    {
        var arch = PlatformArchForToggle();
        var info = _selected;
        _platformBusy = true;
        PlatformToggleButton.IsEnabled = false;
        try
        {
            if (start)
            {
                StatusText.Text = F("Platform_StartingFormat", arch);
                StudioLog.Info($"platform toggle ON arch={arch} pid={info?.ProcessId}");
                // Зонд внутри GlassCore останавливаем до старта движка:
                // два набора Detours в одной цепочке портят вызовы. DLL
                // при этом не выгружаем — образ нужен движку.
                if (info is not null && !await _traceClient.StopProbeAsync(info.ProcessId))
                {
                    StatusText.Text = T("Platform_ProbeStopFailed");
                    StudioLog.Warn($"platform start blocked pid={info.ProcessId}: probe is still active");
                    return;
                }
                var started = await Task.Run(() => PlatformLauncher.TryStartPlatform(arch, out _));
                if (!started)
                {
                    StatusText.Text = T("Platform_StartFailed");
                    return;
                }
                var connected = false;
                if (info is not null)
                {
                    for (var i = 0; i < 40 && !connected; i++)
                    {
                        await Task.Delay(250);
                        connected = PlatformLauncher.HasControlWindow(info.ProcessId);
                    }
                    StudioLog.Info($"platform launch arch={arch} connected={connected}");
                    StatusText.Text = connected
                        ? F("Platform_ConnectedFormat", info.ExeName)
                        : F("Platform_StartedNotConnectedFormat", info.ExeName);
                    if (connected && !IsCustomMode)
                        _ = RunTraceAsync();
                }
                else
                {
                    StatusText.Text = F("Platform_StartingFormat", arch);
                }
            }
            else
            {
                StatusText.Text = F("Platform_StoppingFormat", arch);
                StudioLog.Info($"platform toggle OFF arch={arch} pid={info?.ProcessId}");
                var requested = await Task.Run(() => PlatformLauncher.TryStopPlatform(arch, out _));
                if (!requested)
                {
                    StatusText.Text = T("Platform_StopFailed");
                    return;
                }
                for (var i = 0; i < 40 && PlatformLauncher.IsPlatformRunning(arch); i++)
                    await Task.Delay(250);
                StatusText.Text = T("Platform_Stopped");
                StudioLog.Info($"platform stop arch={arch} running={PlatformLauncher.IsPlatformRunning(arch)}");
            }
        }
        finally
        {
            _platformBusy = false;
            PlatformToggleButton.IsEnabled = true;
            RefreshPlatformToggle();
        }
    }

}
