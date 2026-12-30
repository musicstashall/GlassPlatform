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
            TraceStimulusMode.Custom => "Trace_StimulusHintCustom",
            _ => "Trace_StimulusHintDefault",
        });
        ApplyTraceStimulusHintTint(_traceStimulusMode);
    }

    // Плашка подсказки: мягкая полупрозрачная тонировка по режиму стимула
    // (нейтральная — Default, синяя — Hover, зелёная — Scroll, фиолетовая —
    // Select). Текст остаётся обычным Primary, оттенок дают только фон,
    // рамка и значок — плашка не перебивает карточку акцентом.
    private void ApplyTraceStimulusHintTint(TraceStimulusMode mode)
    {
        // Цвета — единый источник TraceStimulusColors (этап 4: те же
        // оттенки несут бейдж узла и маркеры flyout трасс).
        (byte R, byte G, byte B) = TraceStimulusColors.For(mode);
        TraceStimulusHintPlate.Background =
            new SolidColorBrush(Windows.UI.Color.FromArgb(32, R, G, B));
        TraceStimulusHintPlate.BorderBrush =
            new SolidColorBrush(Windows.UI.Color.FromArgb(96, R, G, B));
        TraceStimulusHintIcon.Foreground =
            new SolidColorBrush(Windows.UI.Color.FromArgb(220, R, G, B));
    }

    private void TraceStimulus_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TraceStimulusCombo.SelectedIndex < 0)
            return;
        var previousMode = _traceStimulusMode;
        _traceStimulusMode = (TraceStimulusMode)TraceStimulusCombo.SelectedIndex;
        UpdateTraceStimulusHint();
        // Уход из ручного режима снимает зонд (запись останавливается внутри).
        if (previousMode == TraceStimulusMode.Custom && _traceStimulusMode != TraceStimulusMode.Custom)
            _ = CustomDeactivateAsync("Trace_StopManual");
        // Авто-трассировка выключена и заблокирована в ручном режиме.
        ApplyAutoProbeForMode();
        if (_probe is not null)
            _probe.MoveCursorAwayOnLock = _autoProbe;
        // Выбор режима пользователем: вид следует за выбором — показываем
        // сохранённую трассу этого режима у выбранного узла (или пустой
        // список, если её нет). Программная установка комбобокса (клик по
        // узлу, пункт меню узла) грузит трассу сама и сюда не попадает.
        if (!_syncingStimulusMode && _selected is { } selected)
            LoadStoredTraceForNode(selected, _selectedNode);
        StudioLog.Info($"trace stimulus mode={_traceStimulusMode}");
    }
}
