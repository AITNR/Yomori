using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Yomori.Services;

/// <summary>
/// UI 线程上的日志窗口。唯一的容量边界是接收顺序中的最后 N 行，包括隐藏诊断。
/// 磁盘输出不经过这里。没有日志页时保留字符串，但不建立 WinUI 行对象。
/// </summary>
internal sealed class LogDisplayWindow<T>(int capacity, Func<string, bool> isVisible, Func<string, string, T> create) where T : class
{
    private readonly Queue<string> _backlog = new();
    private readonly ResetCollection<string> _visible = new();
    private readonly ResetCollection<T> _filtered = new();
    private struct Entry
    {
        internal string? Level;
        internal T? Row;
    }

    private Entry[]? _entries;
    private int _head;
    private int _views;
    private string _filter = "all";

    internal ObservableCollection<string> Visible => _visible;
    internal ObservableCollection<T> Filtered => _filtered;
    internal bool HasHidden => _backlog.Count != _visible.Count;

    internal void Attach()
    {
        if (++_views != 1) return;
        _entries = new Entry[capacity];
        _head = 0;
        RebuildFilter();
    }

    internal void Detach()
    {
        if (_views == 0 || --_views != 0) return;
        _entries = null;
        _filtered.Clear();
    }

    internal void Append(string line)
    {
        _backlog.Enqueue(line);
        if (_backlog.Count > capacity)
        {
            var oldest = _backlog.Dequeue();
            // 依据投影中的实际首行，而不是假设开发者模式从未切换。
            if (_visible.Count != 0 && ReferenceEquals(_visible[0], oldest))
            {
                _visible.RemoveAt(0);
                if (_entries is { } entries)
                {
                    var remove = Accepts(entries[_head].Level ?? Level(oldest));
                    entries[_head] = default;
                    if (++_head == capacity) _head = 0;
                    if (remove) _filtered.RemoveAt(0);
                }
            }
        }
        if (!isVisible(line)) return;
        _visible.Add(line);
        if (_entries is not null && Project(_visible.Count - 1) is { } item) _filtered.Add(item);
    }

    internal void Filter(string value)
    {
        _filter = value;
        RebuildFilter();
    }

    internal void RefreshVisibility()
    {
        ResetEntries();
        _visible.ReplaceAll(_backlog.Where(isVisible));
        RebuildFilter();
    }

    internal string[] ClearWithUndo()
    {
        if (_backlog.Count == 0) return Array.Empty<string>();
        var saved = _backlog.ToArray();
        _backlog.Clear();
        ResetEntries();
        _visible.Clear();
        _filtered.Clear();
        return saved;
    }

    internal void Restore(IEnumerable<string> saved)
    {
        // 新日志可能在 5 秒的撤销窗口内到达；旧行在前，新行优先保留。
        var combined = saved.Concat(_backlog).TakeLast(capacity).ToArray();
        _backlog.Clear();
        foreach (var line in combined) _backlog.Enqueue(line);
        RefreshVisibility();
    }

    private void RebuildFilter()
    {
        if (_views != 0) _filtered.ReplaceAll(Rows());
    }

    private IEnumerable<T> Rows()
    {
        for (var i = 0; i < _visible.Count; ++i)
            if (Project(i) is { } row) yield return row;
    }

    // 投影只活在页面挂载期间。不可变行按到达位置缓存，重复切换筛选不再分配 N 个对象；
    // 相同文本的两条日志仍对应两个可独立选中的行。数组头随可见行淘汰而前移。
    private T? Project(int index)
    {
        var slot = _head + index;
        if (slot >= capacity) slot -= capacity;
        ref var entry = ref _entries![slot];
        var line = _visible[index];
        var level = entry.Level ??= Level(line);
        if (!Accepts(level)) return null;
        return entry.Row ??= create(line, level);
    }

    private void ResetEntries()
    {
        _head = 0;
        if (_entries is not null) Array.Clear(_entries);
    }

    private bool Accepts(string level) => _filter switch
    {
        "errors" => level == "Error",
        "warnings" => level is "Error" or "Warning",
        _ => true,
    };

    internal static string Level(string text) =>
        text.Contains("错误", StringComparison.Ordinal) || text.Contains("失败", StringComparison.Ordinal)
        || text.Contains("异常", StringComparison.Ordinal) || text.Contains("error", StringComparison.OrdinalIgnoreCase)
            ? "Error"
            : text.Contains("警告", StringComparison.Ordinal) || text.Contains("warn", StringComparison.OrdinalIgnoreCase)
                ? "Warning"
                : text.Contains("完成", StringComparison.Ordinal) || text.Contains("成功", StringComparison.Ordinal)
                  || text.Contains("已保存", StringComparison.Ordinal)
                    ? "Success"
                    : "Info";

    private sealed class ResetCollection<TItem> : ObservableCollection<TItem>
    {
        internal void ReplaceAll(IEnumerable<TItem> entries)
        {
            CheckReentrancy();
            Items.Clear();
            foreach (var item in entries) Items.Add(item);
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }
}
