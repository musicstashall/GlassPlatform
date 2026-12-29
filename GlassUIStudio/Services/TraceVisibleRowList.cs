using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;

namespace GlassUIStudio.Services;

// Видимые строки дерева потока: строки, у которых все предки раскрыты, в порядке
// обхода (предок раньше потомков). Раскрытие и сворачивание меняют только
// непрерывный диапазон поддерева, поэтому список остаётся плоским и годится для
// виртуализированного ListView. Изменение диапазона — одно уведомление Reset:
// пошаговые Insert на сотнях тысяч строк дают квадратичную стоимость.
public sealed class TraceVisibleRowList : IReadOnlyList<TraceLogRowViewModel>, INotifyCollectionChanged
{
    private readonly List<TraceLogRowViewModel> _items = new();

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public int Count => _items.Count;

    public TraceLogRowViewModel this[int index] => _items[index];

    public int IndexOf(TraceLogRowViewModel row) => _items.IndexOf(row);

    // Замена диапазона одной операцией; уведомление — Reset.
    public void ReplaceRange(int index, int removeCount, IReadOnlyList<TraceLogRowViewModel> insert)
    {
        _items.RemoveRange(index, removeCount);
        _items.InsertRange(index, insert);
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public void Clear()
    {
        _items.Clear();
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public IEnumerator<TraceLogRowViewModel> GetEnumerator() => _items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

// Операции над видимыми строками. Не трогают UI: только модель и список.
public static class TraceVisibleRows
{
    // Полная пересборка по корням: видимы корни и потомки раскрытых строк.
    public static void Rebuild(TraceThreadLogViewModel thread)
    {
        var output = new List<TraceLogRowViewModel>(thread.Rows.Count);
        AppendVisible(thread.RootRows, output);
        thread.VisibleRows.Clear();
        thread.VisibleRows.ReplaceRange(0, 0, output);
    }

    // Раскрыть или свернуть строку. Скрытая строка (предок свёрнут) меняет
    // только модель: видимого диапазона у неё нет.
    public static void SetExpanded(TraceThreadLogViewModel thread, TraceLogRowViewModel row, bool expanded)
    {
        if (row.Node.Expanded == expanded || !row.Node.HasChildren)
            return;
        row.Node.Expanded = expanded;
        row.NotifyExpansionChanged();
        var index = thread.VisibleRows.IndexOf(row);
        if (index < 0)
            return;
        if (expanded)
        {
            var added = new List<TraceLogRowViewModel>();
            AppendVisible(row.Children, added);
            thread.VisibleRows.ReplaceRange(index + 1, 0, added);
            return;
        }
        // Потомки идут непрерывно за строкой и имеют бо́льший уровень.
        var end = index + 1;
        while (end < thread.VisibleRows.Count && thread.VisibleRows[end].Level > row.Level)
            end++;
        thread.VisibleRows.ReplaceRange(index + 1, end - index - 1, System.Array.Empty<TraceLogRowViewModel>());
    }

    private static void AppendVisible(IEnumerable<TraceLogRowViewModel> rows, List<TraceLogRowViewModel> output)
    {
        foreach (var row in rows)
        {
            output.Add(row);
            if (row.Node.Expanded)
                AppendVisible(row.Children, output);
        }
    }
}
