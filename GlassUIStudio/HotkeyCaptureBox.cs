using GlassUIStudio.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace GlassUIStudio;

/// <summary>
/// Поле записи горячего клавиши — адаптация MahApps.Metro HotKeyBox
/// (src/MahApps.Metro/Controls/HotKeyBox.cs) под WinUI 3: read-only
/// TextBox получает фокус, и PreviewKeyDown перехватывает нажатое
/// сочетание до того, как оно уйдёт в обработку текста/акселераторов.
/// Модификаторы берутся по физическому состоянию клавиш
/// (InputKeyboardSource.GetKeyStateForCurrentThread), клавиши-модификаторы
/// сами по себе пропускаются, Esc отменяет текущую запись, Back/Delete
/// без модификаторов снимает сочетание. Требуется хотя бы один из
/// Ctrl/Alt/Win — одиночные клавиши глобальным хоткеем быть не могут.
/// </summary>
public sealed partial class HotkeyCaptureBox : UserControl
{
    /// <summary>Сочетание записано пользователем (или сброшено в «нет»).</summary>
    public event Action<uint, uint>? CombinationCaptured;

    private bool _capturing;

    /// <summary>Текст-подсказка на время записи (пока поле в фокусе).</summary>
    public string PromptText { get; set; } = "";

    /// <summary>Текст при отсутствии сочетания (vk = 0).</summary>
    public string NoneText { get; set; } = "";

    public uint Modifiers { get; private set; }
    public uint VirtualKeyCode { get; private set; }

    /// <summary>Идёт запись: главное окно не должно перехватывать Esc.</summary>
    public bool IsCapturing => _capturing;

    public HotkeyCaptureBox()
    {
        InitializeComponent();
    }

    public void SetCombination(uint modifiers, uint vk)
    {
        Modifiers = modifiers;
        VirtualKeyCode = vk;
        RefreshText();
    }

    public void RefreshText()
    {
        if (!_capturing)
            CaptureTextBox.Text = DescribeCurrent();
    }

    private string DescribeCurrent() => VirtualKeyCode == 0
        ? NoneText
        : StudioHotkey.Describe(Modifiers, VirtualKeyCode);

    private void CaptureTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        _capturing = true;
        if (!string.IsNullOrEmpty(PromptText))
            CaptureTextBox.Text = PromptText;
        CaptureTextBox.SelectAll();
    }

    private void CaptureTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _capturing = false;
        CaptureTextBox.Text = DescribeCurrent();
    }

    private void CaptureTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_capturing)
            return;
        var key = e.Key;
        // Tab уводит фокус штатно, модификаторы ждём в составе сочетания.
        if (key == VirtualKey.Tab || IsModifierKey(key))
            return;
        e.Handled = true;
        if (key == VirtualKey.Escape)
        {
            _capturing = false;
            CaptureTextBox.Text = DescribeCurrent();
            return;
        }
        var modifiers = CurrentModifiers();
        if ((key is VirtualKey.Back or VirtualKey.Delete) && modifiers == 0)
        {
            ApplyCombination(0, 0);
            return;
        }
        if ((modifiers & (StudioHotkey.ModControl | StudioHotkey.ModAlt | StudioHotkey.ModWin)) == 0)
            return;
        ApplyCombination(modifiers, (uint)key);
    }

    private void ApplyCombination(uint modifiers, uint vk)
    {
        Modifiers = modifiers;
        VirtualKeyCode = vk;
        CaptureTextBox.Text = DescribeCurrent();
        CombinationCaptured?.Invoke(modifiers, vk);
    }

    private static bool IsModifierKey(VirtualKey key) => key is
        VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl or
        VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift or
        VirtualKey.Menu or VirtualKey.LeftWindows or VirtualKey.RightWindows;

    private static uint CurrentModifiers()
    {
        uint modifiers = 0;
        if (IsDown(VirtualKey.Control) || IsDown(VirtualKey.LeftControl) || IsDown(VirtualKey.RightControl))
            modifiers |= StudioHotkey.ModControl;
        if (IsDown(VirtualKey.Menu))
            modifiers |= StudioHotkey.ModAlt;
        if (IsDown(VirtualKey.Shift) || IsDown(VirtualKey.LeftShift) || IsDown(VirtualKey.RightShift))
            modifiers |= StudioHotkey.ModShift;
        if (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows))
            modifiers |= StudioHotkey.ModWin;
        return modifiers;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key) == CoreVirtualKeyStates.Down;
}
