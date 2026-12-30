using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;

namespace GlassUIStudio.Services;

// Режим уведомления об изменении диапазона видимых строк.
public enum TraceVisibleChangeMode
{
    // Одно уведомление Reset: источник пересматривается целиком. Дешёвый
    // путь (замер шага 0: полный Reset 151k строк через IList — 19 мс).
    Reset,
    // Пошаговые Add/Remove/Replace: нужны встроенным переходам контейнеров
    // и будущей анимации разворота. На больших дельтах дороже Reset
    // (замер шага 0: 50k строк — ~1.9 с в Debug).
    Range,
}

// Видимые строки дерева потока: строки, у которых все предки раскрыты, в порядке
// обхода (предок раньше потомков). Раскрытие и сворачивание меняют только
// непрерывный диапазон поддерева, поэтому список остаётся плоским и годится для
// виртуализированного ListView.
//
// Источник реализует необобщённый IList (замер шага 0: без него Reset на 151k
// строк даёт ~1.5 с ступора и не обновляет содержимое; с ним — 19 мс).
// Для потребителей IList список только для чтения (как массив): изменения —
// через ReplaceRange/ReplaceAll с одним уведомлением.
public sealed class TraceVisibleRowList : IReadOnlyList<TraceLogRowViewModel>, INotifyCollectionChanged, IList
{
    private readonly List<TraceLogRowViewModel> _items = new();

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public int Count => _items.Count;

    public TraceLogRowViewModel this[int index] => _items[index];

    public int IndexOf(TraceLogRowViewModel row) => _items.IndexOf(row);

    // Замена всего содержимого одним уведомлением Reset.
    public void ReplaceAll(IReadOnlyList<TraceLogRowViewModel> items)
    {
        _items.Clear();
        _items.AddRange(items);
        RaiseReset();
    }

    // Замена диапазона одной операцией. Пустая замена уведомлений не поднимает.
    public void ReplaceRange(int index, int removeCount, IReadOnlyList<TraceLogRowViewModel> insert,
        TraceVisibleChangeMode mode = TraceVisibleChangeMode.Reset)
    {
        if (removeCount == 0 && insert.Count == 0)
            return;
        List<TraceLogRowViewModel>? removed = null;
        if (mode == TraceVisibleChangeMode.Range && removeCount > 0)
            removed = _items.GetRange(index, removeCount);
        _items.RemoveRange(index, removeCount);
        _items.InsertRange(index, insert);
        if (mode == TraceVisibleChangeMode.Range)
        {
            RaiseRange(index, removed, insert);
            return;
        }
        RaiseReset();
    }

    public void Clear()
    {
        _items.Clear();
        RaiseReset();
    }

    private void RaiseReset() =>
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));

    private void RaiseRange(int index, List<TraceLogRowViewModel>? removed, IReadOnlyList<TraceLogRowViewModel> insert)
    {
        if (removed is { Count: > 0 } && insert.Count > 0)
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Replace, (IList)new List<TraceLogRowViewModel>(insert), (IList)removed, index));
        else if (insert.Count > 0)
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Add, (IList)new List<TraceLogRowViewModel>(insert), index));
        else if (removed is { Count: > 0 })
            CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(
                NotifyCollectionChangedAction.Remove, (IList)removed, index));
    }

    public IEnumerator<TraceLogRowViewModel> GetEnumerator() => _items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // IList для виртуализации ListView: только чтение. Мутация через
    // ReplaceRange/ReplaceAll, иначе — NotSupportedException.
    bool IList.IsFixedSize => false;

    bool IList.IsReadOnly => true;

    object? IList.this[int index]
    {
        get => _items[index];
        set => throw new NotSupportedException("Mutate TraceVisibleRowList via ReplaceRange/ReplaceAll.");
    }

    int IList.Add(object? value) =>
        throw new NotSupportedException("Mutate TraceVisibleRowList via ReplaceRange/ReplaceAll.");

    void IList.Clear() =>
        throw new NotSupportedException("Mutate TraceVisibleRowList via ReplaceRange/ReplaceAll.");

    bool IList.Contains(object? value) => value is TraceLogRowViewModel row && _items.Contains(row);

    int IList.IndexOf(object? value) => value is TraceLogRowViewModel row ? _items.IndexOf(row) : -1;

    void IList.Insert(int index, object? value) =>
        throw new NotSupportedException("Mutate TraceVisibleRowList via ReplaceRange/ReplaceAll.");

    void IList.Remove(object? value) =>
        throw new NotSupportedException("Mutate TraceVisibleRowList via ReplaceRange/ReplaceAll.");

    void IList.RemoveAt(int index) =>
        throw new NotSupportedException("Mutate TraceVisibleRowList via ReplaceRange/ReplaceAll.");

    void ICollection.CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

    bool ICollection.IsSynchronized => false;

    object ICollection.SyncRoot => this;
}

// Операции над видимыми строками. Не трогают UI: только модель и список.
public static class TraceVisibleRows
{
    // Чистый расчёт переключения: без изменений модели и списка.
    // Index < 0 — скрытая строка (предок свёрнут): меняется только модель.
    public readonly record struct TraceVisibleToggle(
        TraceLogRowViewModel Row, bool Expand, int Index, int RemoveCount, List<TraceLogRowViewModel> Insert);

    public static bool TryPlanToggle(
        TraceThreadLogViewModel thread, TraceLogRowViewModel row, bool expanded, out TraceVisibleToggle plan)
    {
        plan = default;
        if (row.Node.Expanded == expanded || !row.Node.HasChildren)
            return false;
        var index = thread.VisibleRows.IndexOf(row);
        var insert = new List<TraceLogRowViewModel>();
        var removeCount = 0;
        if (expanded)
        {
            if (index >= 0)
                AppendVisible(row.Children, insert);
        }
        else if (index >= 0)
        {
            // Потомки идут непрерывно за строкой и имеют бо́льший уровень.
            var end = index + 1;
            while (end < thread.VisibleRows.Count && thread.VisibleRows[end].Level > row.Level)
                end++;
            removeCount = end - index - 1;
        }
        plan = new TraceVisibleToggle(row, expanded, index, removeCount, insert);
        return true;
    }

    // Единственное изменение модели и списка: флаг, замена диапазона,
    // одно уведомление. Восстановление прокрутки/выбора/фокуса — в шаге 2.
    public static void ApplyToggle(
        TraceThreadLogViewModel thread, in TraceVisibleToggle plan,
        TraceVisibleChangeMode mode = TraceVisibleChangeMode.Reset)
    {
        plan.Row.Node.Expanded = plan.Expand;
        plan.Row.NotifyExpansionChanged();
        if (plan.Index < 0)
            return;
        thread.VisibleRows.ReplaceRange(plan.Index + 1, plan.RemoveCount, plan.Insert, mode);
    }

    // Раскрыть или свернуть строку. Скрытая строка (предок свёрнут) меняет
    // только модель: видимого диапазона у неё нет.
    public static void SetExpanded(TraceThreadLogViewModel thread, TraceLogRowViewModel row, bool expanded)
    {
        if (!TryPlanToggle(thread, row, expanded, out var plan))
            return;
        ApplyToggle(thread, in plan);
    }

    // Пакетно раскрыть всех свёрнутых предков строки одним уведомлением.
    // Нужно показу найденной/выбранной строки и переносу выбора между видами.
    // Возвращает false, если всё уже раскрыто (без уведомлений).
    public static bool ExpandAncestors(TraceThreadLogViewModel thread, TraceLogRowViewModel row)
    {
        var changed = false;
        for (var parent = row.Parent; parent is not null; parent = parent.Parent)
        {
            if (!parent.Node.Expanded && parent.Node.HasChildren)
            {
                parent.Node.Expanded = true;
                parent.NotifyExpansionChanged();
                changed = true;
            }
        }
        if (!changed)
            return false;
        Rebuild(thread);
        return true;
    }

    // Полная пересборка по корням одним уведомлением Reset: видимы корни
    // и потомки раскрытых строк.
    public static void Rebuild(TraceThreadLogViewModel thread)
    {
        var output = new List<TraceLogRowViewModel>(thread.Rows.Count);
        AppendVisible(thread.RootRows, output);
        thread.VisibleRows.ReplaceAll(output);
    }

    // Индекс строк по сырому индексу записи (TraceLogNode.RawIndex): перенос
    // выбора между плоским видом и деревом. Строки стабильны всю проекцию
    // (меняется только видимость), строится один раз вместе с Rows.
    public static void BuildRawIndex(TraceThreadLogViewModel thread)
    {
        var byRaw = new TraceLogRowViewModel?[thread.Rows.Count];
        foreach (var row in thread.Rows)
        {
            var rawIndex = row.Node.RawIndex;
            if (rawIndex >= 0 && rawIndex < byRaw.Length)
                byRaw[rawIndex] = row;
        }
        thread.RowByRawIndex = byRaw;
    }

    // Итеративный обход без рекурсии: глубина цепочек реальных трасс
    // заранее неизвестна, стек потока под неё не резервируем.
    private static void AppendVisible(IList<TraceLogRowViewModel> rows, List<TraceLogRowViewModel> output)
    {
        var stack = new Stack<(IList<TraceLogRowViewModel> nodes, int next)>();
        stack.Push((rows, 0));
        while (stack.Count > 0)
        {
            var (nodes, next) = stack.Pop();
            if (next >= nodes.Count)
                continue;
            var row = nodes[next];
            output.Add(row);
            stack.Push((nodes, next + 1));
            if (row.Node.Expanded && row.Children.Count > 0)
                stack.Push((row.Children, 0));
        }
    }
}
