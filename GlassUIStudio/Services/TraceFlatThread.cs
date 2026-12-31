using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace GlassUIStudio.Services;

// Поток плоского вида: своя вкладка и свой список строк, как у дерева.
// Ширина содержимого выставляется окном по общим ширинам колонок.
public sealed class TraceFlatThread : INotifyPropertyChanged
{
    private string _header = "";
    private double _contentWidth;
    private bool _canClose = true;

    public TraceFlatThread(uint threadId)
    {
        ThreadId = threadId;
    }

    public uint ThreadId { get; }

    // Вкладка: буква потока, число строк трассы и свой оттенок язычка.
    // ThreadId остаётся в тултипе — на вкладке он ничего не значит.
    private string _tabLabel = "";
    public string TabLabel
    {
        get => _tabLabel;
        set
        {
            if (_tabLabel == value)
                return;
            _tabLabel = value;
            Raise(nameof(TabLabel));
        }
    }

    private int _lineCount;
    public int LineCount
    {
        get => _lineCount;
        set
        {
            if (_lineCount == value)
                return;
            _lineCount = value;
            Raise(nameof(LineCount));
            Raise(nameof(LineCountText));
        }
    }

    public string LineCountText => TraceThreadTabStyle.LinesText(_lineCount);

    // При быстрой записи каждая строка — ещё и пересборка текста в привязке
    // вкладки. Подпись обновляется не чаще раза в 150 мс, а точное число
    // ставит FlushLineCount, когда запись дочитана.
    private const int LineCountThrottleMs = 150;
    private long _lineCountTicks;

    public void NoteLineCount(int lines)
    {
        var now = Environment.TickCount64;
        if (now - _lineCountTicks < LineCountThrottleMs)
            return;
        _lineCountTicks = now;
        LineCount = lines;
    }

    public void FlushLineCount(int lines)
    {
        _lineCountTicks = 0;
        LineCount = lines;
    }

    // Смена языка: подпись «N строк» собирается из ресурса, поэтому её надо
    // перечитать, не дожидаясь новой строки трассы.
    public void RefreshTabCaption() => Raise(nameof(LineCountText));

    // Язычок не подкрашен, пока поток один: кисть выдаёт окно со своего
    // потока (TraceThreadTabStyle объектов XAML не создаёт).
    private Brush? _tabTint;
    public Brush? TabTint
    {
        get => _tabTint;
        set
        {
            if (ReferenceEquals(_tabTint, value))
                return;
            _tabTint = value;
            Raise(nameof(TabTint));
        }
    }

    private string _tabTooltip = "";
    public string TabTooltip
    {
        get => _tabTooltip;
        set
        {
            if (_tabTooltip == value)
                return;
            _tabTooltip = value;
            Raise(nameof(TabTooltip));
        }
    }

    public string Header
    {
        get => _header;
        set
        {
            if (_header == value)
                return;
            _header = value;
            Raise(nameof(Header));
        }
    }

    // Закрытие вкладки запрещено во время сбора трассы.
    public bool CanClose
    {
        get => _canClose;
        set
        {
            if (_canClose == value)
                return;
            _canClose = value;
            Raise(nameof(CanClose));
        }
    }

    // Следовать за последней строкой во время записи. Снимается, когда пользователь
    // прокрутил список вверх, и снова включается, когда он дошёл до конца.
    public bool FollowTail { get; set; } = true;

    public ObservableCollection<TraceFlatRow> Rows { get; } = new();

    // Самая длинная строка API в потоке (символы): для ширины содержимого.
    public int MaxApiChars { get; set; }

    public double ContentWidth
    {
        get => _contentWidth;
        set
        {
            if (Math.Abs(_contentWidth - value) < 0.5)
                return;
            _contentWidth = value;
            Raise(nameof(ContentWidth));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
