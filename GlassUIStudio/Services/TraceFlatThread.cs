using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;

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

    // Записи трассы этого потока в порядке поступления. Номер строки — внутри потока.
    public List<TraceRawEntry> Raw { get; } = new();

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
