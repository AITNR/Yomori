using Yomori.Models;
using Yomori.Services;

namespace Yomori.UseCases.Scheduling;

internal enum ImportPolicy { EmptyOnly, Merge }
internal enum ImportResult { Cancelled, Stale, Saved, RefreshFailed }

// 页面仅持有预览摘要和一次性确认权，不能替换待保存的文档或策略。
internal sealed class CalendarImportRequest(string summary, Func<Func<bool>, Func<bool>, ImportResult> commit)
{
    private int _consumed;
    internal string Summary { get; } = summary;

    internal ImportResult Confirm(bool accepted, Func<bool> editorCurrent, Func<bool> reloadPage)
    {
        if (Interlocked.Exchange(ref _consumed, 1) != 0) return ImportResult.Stale;
        return accepted ? commit(editorCurrent, reloadPage) : ImportResult.Cancelled;
    }
}

internal sealed class CalendarImportCommands(
    Func<CalendarDocument> read, Func<DailyPlanDocument> readLegacy,
    Func<IEnumerable<TaskConfig>> tasks, Func<IEnumerable<CalendarImportScope>> scopes,
    Func<DateOnly> today, Func<bool> idle, Action backup,
    Func<CalendarDocument, long, bool> saveImport, Func<bool> refreshClock)
{
    internal bool CanOffer(CalendarDocument document) => !CalendarImport.HasAnyRules(document) && HasLegacyImportData();

    private static bool HasData(DailyPlanDocument legacy, IEnumerable<TaskConfig> source)
    {
        static bool HasChannels(DailySchedule? schedule) => schedule?.Channels?.Any(choice => choice is not null) == true;
        return legacy.Week.Any(HasChannels) || (legacy.Days?.Count ?? 0) > 0 || (legacy.Runs?.Count ?? 0) > 0 ||
            source.Any(task => task is not null && !task.IsFinishTask && (task.IsScriptTask || task.IsWaitTask));
    }

    internal bool HasLegacyImportData()
    {
        try { return HasData(readLegacy(), tasks()); }
        catch (Exception error)
        {
            FailureLog.Write("calendar.legacy-check", error, level: FailureLog.Level.Warning);
            return true; // 保留入口，让实际预览报告读取错误。
        }
    }

    internal CalendarImportRequest Preview(ImportPolicy policy, bool includeQueues, long? expectedRevision = null)
    {
        if (!idle()) throw new InvalidOperationException("请等待执行结束后再导入。");
        var current = read();
        if (expectedRevision.HasValue && current.Revision != expectedRevision.Value)
            throw new InvalidOperationException("安排已变化，请重新读取后预览导入。");
        if (policy == ImportPolicy.EmptyOnly && CalendarImport.HasAnyRules(current))
            throw new InvalidOperationException("已有新版排期，请到任务设置中预览合并导入。");
        var legacy = readLegacy();
        var source = tasks().ToArray();
        if (!HasData(legacy, source)) throw new InvalidOperationException("没有可导入的旧版数据。");
        var preview = CalendarImport.Preview(current, source, legacy, scopes(), includeQueues, today());
        return new CalendarImportRequest(preview.Summary, (editorCurrent, reloadPage) =>
            Commit(policy, current.Revision, preview.Document, editorCurrent, reloadPage));
    }

    private ImportResult Commit(ImportPolicy policy, long revision, CalendarDocument draft,
        Func<bool> editorCurrent, Func<bool> reloadPage)
    {
        if (!editorCurrent() || !idle()) return ImportResult.Stale;
        var latest = read();
        if (latest.Revision != revision || (policy == ImportPolicy.EmptyOnly && CalendarImport.HasAnyRules(latest)))
            return ImportResult.Stale;
        backup();
        if (!editorCurrent() || !idle() || !saveImport(draft, revision)) return ImportResult.Stale;

        // 已落盘：即使时钟不可用也尝试重新加载页面，不允许重放写入。
        var clockReady = false;
        try { clockReady = refreshClock(); }
        catch (Exception error) { FailureLog.Write("calendar-import.refresh-clock", error); }
        try { return reloadPage() && clockReady ? ImportResult.Saved : ImportResult.RefreshFailed; }
        catch (Exception error)
        {
            FailureLog.Write("calendar-import.refresh-page", error);
            return ImportResult.RefreshFailed;
        }
    }
}
