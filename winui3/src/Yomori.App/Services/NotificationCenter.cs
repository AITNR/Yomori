// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 通知中心：主窗口右上角铃铛里的那串消息。
///
/// <para>本次运行最多保留 <see cref="MaxItems"/> 条。快照写入程序目录的
/// <c>notifications.json</c>，启动由 <see cref="ResetOnStartup"/> 清理。</para>
///
/// <para>⚠️ 线程纪律：本类**不做线程调度**，Add / MarkRead / Load 等访问
/// <see cref="Items"/> 的操作必须在 UI 线程调用（<see cref="Items"/> 是直接绑到界面的
/// ObservableCollection）。后台线程（更新检查、下载）要加通知，先在 VM 里 Post 回 UI 线程。</para>
///
/// <para>高频 Add / MarkRead / Remove / Clear 不再逐次同步写盘：它们在 UI 线程完成内存变更后，
/// 只生成一份很快的深拷贝快照，并由**至多一个、短生命周期**的后台任务在合并窗口结束后写最新快照。
/// 正常退出和 <see cref="Flush"/> 仍会同步写出最后状态；后台任务只碰快照，不碰 ObservableCollection。</para>
/// </summary>
public sealed class NotificationCenter
{
    /// <summary>最多保留多少条。再多的价值低于"翻不到最新那条"的代价。</summary>
    public const int MaxItems = 50;

    /// <summary>第一次产生变更后最多等这么久再开始后台写，用来合并连续操作。</summary>
    private static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly object ProcessExitGate = new();
    private static readonly List<WeakReference<NotificationCenter>> ProcessExitCenters = new();
    private static bool _processExitHooked;

    private readonly string _path;
    private readonly TimeSpan _writeDelay;

    /// <summary>保护最新快照与修订号；锁内不做文件 I/O。</summary>
    private readonly object _saveStateGate = new();

    /// <summary>串行化实际文件写入和启动删除，避免旧快照覆盖新快照。</summary>
    private readonly object _diskGate = new();
    private FailureLog.RepeatedFailure? _writeFailure;
    private string? _writeFailureStage;

    private sealed record Snapshot(string Correlation, List<AppNotification> Items);
    private Snapshot? _latestSnapshot;
    private long _generation;
    private long _mutationRevision;
    private long _attemptedRevision;
    private long _persistedRevision;
    private bool _writeTaskActive;
    private int _persistenceWriteCount;

    public NotificationCenter(string? path = null)
        : this(path, CoalesceDelay)
    {
    }

    // The desktop only projects the Host inbox. Never register a second process-exit
    // writer or even resolve the legacy application directory for this instance.
    internal static NotificationCenter CreateProjection() => new(null, TimeSpan.Zero, projection: true);

    internal void ReplaceProjection(IReadOnlyList<AppNotification> rows)
    {
        if (_path.Length != 0) throw new InvalidOperationException("仅展示视图可替换通知。");
        for (int index = 0; index < rows.Count; index++)
        {
            if (index < Items.Count && ReferenceEquals(Items[index], rows[index])) continue;
            var existing = Items.IndexOf(rows[index]);
            if (existing >= 0) Items.Move(existing, index);
            else Items.Insert(index, rows[index]);
        }
        while (Items.Count > rows.Count) Items.RemoveAt(Items.Count - 1);
        NotifyChanged(NewCorrelation());
    }

    /// <summary>测试可缩短/延长合并窗口；生产只走上面的默认构造。</summary>
    internal NotificationCenter(string? path, TimeSpan writeDelay)
        : this(path, writeDelay, projection: false)
    {
    }

    private NotificationCenter(string? path, TimeSpan writeDelay, bool projection)
    {
        if (projection) { _path = string.Empty; return; }
        _path = string.IsNullOrWhiteSpace(path)
            ? Path.Combine(AppPaths.BaseDir, "notifications.json")
            : path;
        _writeDelay = writeDelay < TimeSpan.Zero ? TimeSpan.Zero : writeDelay;
        RegisterForProcessExit(this);
    }

    /// <summary>通知列表，新的在前面（直接绑 ListView，别整体替换集合）。</summary>
    public ObservableCollection<AppNotification> Items { get; } = new();

    public int UnreadCount => Items.Count(item => !item.IsRead);

    public bool HasUnread => Items.Any(item => !item.IsRead);

    /// <summary>有新通知进来（用于摇铃铛）。</summary>
    public event EventHandler<AppNotification>? Added;

    /// <summary>未读数或已读状态变了（用于刷新红点、停止摇动）。</summary>
    public event EventHandler? Changed;

    public string FilePath => _path;

    /// <summary>仅供同程序集冒烟测试确认多次高频变更合并成了一次实际写入。</summary>
    internal int PersistenceWriteCount => Volatile.Read(ref _persistenceWriteCount);

    /// <summary>从磁盘读回来。文件不存在 / 内容坏了都当成"没有通知"，不抛。</summary>
    public void Load()
    {
        if (_path.Length == 0) throw new InvalidOperationException("展示视图不读取本地通知。");
        var correlation = NewCorrelation();
        InvalidatePendingPersistence();
        ApplyChange(Items.Clear, () => Items.Count == 0, "notification-center.clear-for-load", correlation);

        try
        {
            string json;
            lock (_diskGate)
            {
                EndWriteFailure(recovered: false);
                json = File.ReadAllText(_path, Encoding.UTF8);
            }

            var loaded = JsonSerializer.Deserialize<List<AppNotification>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });

            if (loaded is null)
            {
                FailureLog.Write("notification-center.invalid-history", correlation: correlation, level: FailureLog.Level.Warning);
                return;
            }

            var invalid = loaded.Count(item => item is null);
            if (invalid > 0)
                FailureLog.Write("notification-center.invalid-history-rows", correlation: correlation, level: FailureLog.Level.Warning,
                    observations: invalid);
            foreach (var item in loaded
                         .Where(item => item is not null)
                         .OrderByDescending(item => item.CreatedAt)
                         .Take(MaxItems))
            {
                ApplyChange(() => Items.Add(item), () => Items.Contains(item), "notification-center.load-item", item.Id);
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.notification-center.load.aeff3e7b", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("notification-center.load", error, correlation, level: FailureLog.Level.Warning);
        }
    }

    /// <summary>
    /// 启动时清空：内存里的历史清掉，落盘文件一并删除。
    ///
    /// <para>为什么不再"开机还在"：铃铛里的更新提醒、下载回执都是**当下这一刻**的状态 ——
    /// 上次开机会话里那条「安装包已下载」，这次启动时安装包可能早就装完删了，
    /// 点它只会报"文件不存在"。启动检查更新本来就会在 6 秒后再查一遍并按需重新挂一条，
    /// 留着旧的那条只会变成误导。</para>
    ///
    /// <para>⚠️ 与 <see cref="Load"/> 是互斥的两种启动策略，产品里只用这一个；
    /// <see cref="Load"/> 留着是因为「落盘/读回/损坏容错」这套能力自身还要能被冒烟验证。</para>
    /// </summary>
    public void ResetOnStartup()
    {
        if (_path.Length == 0) throw new InvalidOperationException("展示视图不重置本地通知。");
        var correlation = NewCorrelation();
        InvalidatePendingPersistence();
        ApplyChange(Items.Clear, () => Items.Count == 0, "notification-center.clear-for-reset", correlation);

        try
        {
            lock (_diskGate)
            {
                EndWriteFailure(recovered: false);
                File.Delete(_path);
            }
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.notification-center.reset-on-startup.c5c15b76", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("notification-center.reset-history", error, correlation, level: FailureLog.Level.Warning);
        }

        NotifyChanged(correlation);
    }

    /// <summary>加一条并排队写盘，返回新条目。</summary>
    public AppNotification Add(
        string title,
        string body,
        string kind,
        string actionKind = AppNotificationActions.None,
        string actionTarget = "")
    {
        return Insert(new AppNotification
        {
            Title = title ?? string.Empty,
            Body = body ?? string.Empty,
            Kind = kind,
            ActionKind = actionKind,
            ActionTarget = actionTarget ?? string.Empty,
        });
    }

    private AppNotification Insert(AppNotification item)
    {
        ApplyChange(() => Items.Insert(0, item), () => Items.Contains(item), "notification-center.insert-item", item.Id);
        Trim();
        QueueSave(item.Id);
        var subscribers = Added;
        if (subscribers is not null)
        {
            foreach (EventHandler<AppNotification> subscriber in subscribers.GetInvocationList())
            {
                try { subscriber(this, item); }
                catch (Exception error) { FailureLog.Write("notification-center.added-observer", error, item.Id); }
            }
        }
        NotifyChanged(item.Id);
        return item;
    }

    /// <summary>同一渠道和版本共用一条消息，刷新正文时保留阅读和下载状态。</summary>
    public AppNotification UpsertUpdate(string body, UpdateNotificationDetails update)
    {
        var existing = Items.FirstOrDefault(item => item.Update is { } details
            && string.Equals(details.Channel, update.Channel, StringComparison.Ordinal)
            && string.Equals(details.Version, update.Version, StringComparison.Ordinal));

        if (existing is null)
        {
            return Insert(new AppNotification
            {
                Title = $"发现新版本 {update.Version}",
                Body = body,
                Kind = AppNotificationKinds.Update,
                Update = update,
            });
        }

        if (existing.Update != update || existing.Body != body)
        {
            ApplyChange(() => existing.Update = update, () => existing.Update == update, "notification-center.update-details", existing.Id);
            var newBody = body ?? string.Empty;
            ApplyChange(() => existing.Body = newBody, () => existing.Body == newBody, "notification-center.update-body", existing.Id);
            QueueSave(existing.Id);
            NotifyChanged(existing.Id);
        }

        return existing;
    }

    /// <summary>
    /// 同标题的不重复堆叠，而是**就地换成新的一条**（已读状态保留）。
    ///
    /// 供可以按标题合并的通用通知使用。版本更新使用 <see cref="UpsertUpdate"/>。
    /// </summary>
    /// <returns>新加的那条；已有同标题时返回 null（但列表里那条已经被换掉了）。</returns>
    public AppNotification? AddIfNew(
        string title,
        string body,
        string kind,
        string actionKind = AppNotificationActions.None,
        string actionTarget = "")
    {
        var existing = Items.FirstOrDefault(item => string.Equals(item.Title, title, StringComparison.Ordinal));

        if (existing is null)
        {
            return Add(title, body, kind, actionKind, actionTarget);
        }

        ApplyChange(() => Items.Remove(existing), () => !Items.Contains(existing), "notification-center.replace-item", existing.Id);
        Insert(new AppNotification
        {
            IsRead = existing.IsRead,
            Title = title ?? string.Empty,
            Body = body ?? string.Empty,
            Kind = kind,
            ActionKind = actionKind,
            ActionTarget = actionTarget ?? string.Empty,
        });

        return null;
    }

    /// <summary>把某条标成已读（已读的不重复通知界面）。</summary>
    public void MarkRead(AppNotification? item)
    {
        SetRead(item, true);
    }

    public void MarkUnread(AppNotification item)
    {
        SetRead(item, false);
    }

    private void SetRead(AppNotification? item, bool isRead)
    {
        if (item is null || item.IsRead == isRead || !Items.Contains(item))
        {
            return;
        }

        ApplyReadState(item, isRead);
        QueueSave(item.Id);
        NotifyChanged(item.Id);
    }

    /// <summary>全部标为已读。</summary>
    public void MarkAllRead()
    {
        var unread = Items.Where(item => !item.IsRead).ToArray();
        if (unread.Length == 0) return;
        foreach (var item in unread) ApplyReadState(item, true);

        var correlation = NewCorrelation();
        QueueSave(correlation);
        NotifyChanged(correlation);
    }

    /// <summary>删掉一条。</summary>
    public void Remove(AppNotification? item)
    {
        if (item is null || !Items.Contains(item))
        {
            return;
        }

        ApplyChange(() => Items.Remove(item), () => !Items.Contains(item), "notification-center.remove-item", item.Id);
        QueueSave(item.Id);
        NotifyChanged(item.Id);
    }

    /// <summary>清空全部（界面上有确认）。</summary>
    public void Clear()
    {
        if (Items.Count == 0)
        {
            return;
        }

        var correlation = NewCorrelation();
        ApplyChange(Items.Clear, () => Items.Count == 0, "notification-center.clear-items", correlation);
        QueueSave(correlation);
        NotifyChanged(correlation);
    }

    /// <summary>
    /// 立即把当前最新快照同步写到磁盘。
    ///
    /// <para>正常退出由 <see cref="AppDomain.ProcessExit"/> 自动调用；测试或其他显式收尾点也可直接调用。
    /// 它只读后台写者持有的快照，不访问 <see cref="Items"/>，因此退出回调线程也可以安全调用。</para>
    /// </summary>
    public void Flush() => TryFlush();

    internal bool TryFlush()
    {
        Snapshot? snapshot;
        long generation;
        long revision;
        lock (_saveStateGate)
        {
            snapshot = _latestSnapshot;
            generation = _generation;
            revision = _mutationRevision;
        }

        if (snapshot is null)
        {
            return true;
        }

        return TryPersistSnapshot(generation, revision, snapshot);
    }

    private void Trim()
    {
        while (Items.Count > MaxItems)
        {
            var removed = Items[^1];
            ApplyChange(() => Items.RemoveAt(Items.Count - 1), () => !Items.Contains(removed),
                "notification-center.trim-item", removed.Id);
        }
    }

    private static void ApplyReadState(AppNotification item, bool isRead) =>
        ApplyChange(() => item.IsRead = isRead, () => item.IsRead == isRead, "notification-center.apply-read-state", item.Id);

    private static void ApplyChange(Action change, Func<bool> applied, string operation, string correlation)
    {
        try { change(); }
        catch (Exception error)
        {
            FailureLog.Write(operation, error, correlation);
            if (!applied()) throw;
        }
    }

    private void NotifyChanged(string correlation)
    {
        var subscribers = Changed;
        if (subscribers is null) return;
        foreach (EventHandler subscriber in subscribers.GetInvocationList())
        {
            try { subscriber(this, EventArgs.Empty); }
            catch (Exception error) { FailureLog.Write("notification-center.changed-observer", error, correlation); }
        }
    }

    private static string NewCorrelation() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// 在 UI 线程取一份不可变（就本类而言）的值快照，随后至多启动一个后台写者。
    /// 后面的变更只替换"最新快照"，不会形成无界队列。
    /// </summary>
    private void QueueSave(string correlation)
    {
        if (_path.Length == 0) return;
        Snapshot snapshot;
        try { snapshot = new Snapshot(correlation, SnapshotItems()); }
        catch (Exception error)
        {
            FailureLog.Write("notification-center.capture-snapshot", error, correlation);
            return;
        }
        lock (_saveStateGate)
        {
            _mutationRevision++;
            _latestSnapshot = snapshot;

            if (!_writeTaskActive)
            {
                StartWriteTaskLocked();
            }
        }
    }

    private void StartWriteTaskLocked()
    {
        _writeTaskActive = true;
        var generation = _generation;
        var correlation = _latestSnapshot?.Correlation;

        try
        {
            _ = Task.Run(() => WriteAfterDelayAsync(generation, correlation));
        }
        catch (Exception error)
        {
            _writeTaskActive = false;
            FailureLog.Write("notification-center.schedule-write", error, correlation);
        }
    }

    private async Task WriteAfterDelayAsync(long generation, string? initialCorrelation)
    {
        try
        {
            if (_writeDelay > TimeSpan.Zero)
            {
                await Task.Delay(_writeDelay).ConfigureAwait(false);
            }

            Snapshot? snapshot;
            long revision;
            lock (_saveStateGate)
            {
                if (generation != _generation ||
                    _latestSnapshot is null ||
                    _mutationRevision <= _attemptedRevision)
                {
                    _writeTaskActive = false;
                    StartWriteTaskIfNeededLocked();
                    return;
                }

                snapshot = _latestSnapshot;
                revision = _mutationRevision;
            }

            TryPersistSnapshot(generation, revision, snapshot);

            lock (_saveStateGate)
            {
                _writeTaskActive = false;

                if (generation != _generation || _mutationRevision > _attemptedRevision)
                {
                    StartWriteTaskIfNeededLocked();
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("notification-center.background-write", error, initialCorrelation);
            lock (_saveStateGate)
            {
                _writeTaskActive = false;
                StartWriteTaskIfNeededLocked();
            }
        }
    }

    /// <summary>调用方必须持有 <see cref="_saveStateGate"/>。</summary>
    private void StartWriteTaskIfNeededLocked()
    {
        if (_writeTaskActive ||
            _latestSnapshot is null ||
            _mutationRevision <= _attemptedRevision)
        {
            return;
        }

        StartWriteTaskLocked();
    }

    /// <summary>
    /// 写一份快照；修订号与代次检查保证 Reset/Load/Flush 之后旧任务不会把旧内容写回来。
    /// 写入失败时记录原因，下次变更或显式 Flush 重试最新快照。
    /// </summary>
    private bool TryPersistSnapshot(long generation, long revision, Snapshot snapshot)
    {
        lock (_diskGate)
        {
            lock (_saveStateGate)
            {
                if (generation != _generation)
                {
                    return false;
                }

                if (revision <= _persistedRevision)
                {
                    if (revision > _attemptedRevision)
                    {
                        _attemptedRevision = revision;
                    }

                    return true;
                }
            }

            Interlocked.Increment(ref _persistenceWriteCount);
            var success = TryWriteSnapshotToDisk(snapshot);

            lock (_saveStateGate)
            {
                if (generation == _generation)
                {
                    if (revision > _attemptedRevision)
                    {
                        _attemptedRevision = revision;
                    }

                    if (success && revision > _persistedRevision)
                    {
                        _persistedRevision = revision;
                    }
                }
            }

            return success;
        }
    }

    private bool TryWriteSnapshotToDisk(Snapshot snapshot)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (!ArtifactFileWriter.Publish(_path, stream => JsonSerializer.Serialize(stream, snapshot.Items, WriteOptions),
                    "notification-center.history", "json", snapshot.Correlation, ReportFailure)) return false;
            EndWriteFailure(recovered: true);
            return true;
        }
        catch (Exception error)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.delegated.notification-center.try-write-snapshot.c519d17d", handledRoute: true);
            ReportFailure("notification-center.history.prepare-directory", error);
            return false;
        }

        void ReportFailure(string stage, Exception error)
        {
            if (_writeFailureStage != stage)
            {
                EndWriteFailure(recovered: false);
                _writeFailureStage = stage;
                _writeFailure = new FailureLog.RepeatedFailure(stage);
            }
            _writeFailure!.Report(error, snapshot.Correlation);
        }
    }

    // All history writes and failure summaries hold _diskGate.
    private void EndWriteFailure(bool recovered)
    {
        _writeFailure?.End(recovered);
        _writeFailure = null;
        _writeFailureStage = null;
    }

    private List<AppNotification> SnapshotItems() => Items.Select(CloneForPersistence).ToList();

    /// <summary>
    /// 只复制真正落盘的字段。进度是瞬时 UI 状态（<see cref="AppNotification.Progress"/> 本身也不序列化），
    /// 后台线程因此不会读到仍在 UI 线程上变化的通知对象。
    /// </summary>
    private static AppNotification CloneForPersistence(AppNotification item) => new()
    {
        Id = item.Id,
        Title = item.Title,
        Body = item.Body,
        Kind = item.Kind,
        CreatedAt = item.CreatedAt,
        IsRead = item.IsRead,
        ActionKind = item.ActionKind,
        ActionTarget = item.ActionTarget,
        Update = item.Update,
    };

    /// <summary>Load / Reset 使在途快照失效；下一次 QueueSave 会使用新的代次。</summary>
    private void InvalidatePendingPersistence()
    {
        lock (_saveStateGate)
        {
            _generation++;
            _latestSnapshot = null;
            _mutationRevision++;
            _attemptedRevision = _mutationRevision;
        }
    }

    private static void RegisterForProcessExit(NotificationCenter center)
    {
        lock (ProcessExitGate)
        {
            for (var i = ProcessExitCenters.Count - 1; i >= 0; i--)
            {
                if (!ProcessExitCenters[i].TryGetTarget(out _))
                {
                    ProcessExitCenters.RemoveAt(i);
                }
            }

            ProcessExitCenters.Add(new WeakReference<NotificationCenter>(center));
            if (_processExitHooked)
            {
                return;
            }

            _processExitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += FlushAllOnProcessExit;
        }
    }

    private static void FlushAllOnProcessExit(object? sender, EventArgs e)
    {
        NotificationCenter[] centers;
        lock (ProcessExitGate)
        {
            var live = new List<NotificationCenter>(ProcessExitCenters.Count);
            foreach (var reference in ProcessExitCenters)
            {
                if (reference.TryGetTarget(out var center))
                {
                    live.Add(center);
                }
            }

            centers = live.ToArray();
        }

        foreach (var center in centers)
        {
            try
            {
                center.Flush();
            }
            catch (Exception error)
            {
                FailureLog.Write("notification-center.flush-on-exit", error);
            }
            finally
            {
                lock (center._diskGate) center.EndWriteFailure(recovered: false);
            }
        }
    }
}
