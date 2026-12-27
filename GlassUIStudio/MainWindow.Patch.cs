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

    // Зеркало GlassShared::GlassPatchWindowMatches (этап 3): класс exact/prefix,
    // родитель, popup (info.IsPopup считается тем же правилом, что нативно),
    // styleMask. Нормализация класса остаётся платформенной (её в студии нет).
    private bool _traceStimulusWide = true;

    // Подпись «Путь трассировки» и комбобокс — в одной строке напротив
    // друг друга, пока хватает ширины (подпись + отступ + минимум
    // комбобокса); уже — комбобокс уходит на вторую строку во всю
    // ширину карточки. Кнопка трассы живёт внизу карточки отдельно.
    private void TraceStimulusRow_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateTraceStimulusLayout(e.NewSize.Width);
    }

    private void UpdateTraceStimulusLayout(double availableWidth)
    {
        if (availableWidth <= 0)
            return;
        var wide = availableWidth >= TraceStimulusLabelText.ActualWidth + 8 + TraceStimulusCombo.MinWidth;
        if (wide == _traceStimulusWide)
            return;
        _traceStimulusWide = wide;
        if (wide)
        {
            Grid.SetRow(TraceStimulusCombo, 0);
            Grid.SetColumn(TraceStimulusCombo, 1);
            Grid.SetColumnSpan(TraceStimulusCombo, 1);
        }
        else
        {
            Grid.SetRow(TraceStimulusCombo, 1);
            Grid.SetColumn(TraceStimulusCombo, 0);
            Grid.SetColumnSpan(TraceStimulusCombo, 2);
        }
    }

    // Подсказка под комбобоксом: что анализируется в выбранном режиме
    // и как с ним работать. Обновляется при выборе режима и при смене
    // языка (ApplyLanguage).
    private void UpdateTraceStimulusHint()
    {
        TraceStimulusHint.Text = T(_traceStimulusMode switch
        {
            TraceStimulusMode.Hover => "Trace_StimulusHintHover",
            TraceStimulusMode.Scroll => "Trace_StimulusHintScroll",
            TraceStimulusMode.Select => "Trace_StimulusHintSelect",
            _ => "Trace_StimulusHintDefault",
        });
    }

    private void TraceStimulus_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TraceStimulusCombo.SelectedIndex < 0)
            return;
        _traceStimulusMode = (TraceStimulusMode)TraceStimulusCombo.SelectedIndex;
        UpdateTraceStimulusHint();
        if (_probe is not null)
            _probe.MoveCursorAwayOnLock = _autoProbe;
        StudioLog.Info($"trace stimulus mode={_traceStimulusMode}");
    }
}
