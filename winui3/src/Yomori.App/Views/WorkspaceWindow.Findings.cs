using Yomori.Contracts;
using Yomori.Services;

namespace Yomori;

internal sealed partial class WorkspaceWindow
{
    private readonly Microsoft.UI.Xaml.Controls.TextBlock _findingText = Text(14);
    private Guid _findingLease, _findingEpoch;
    private int _nextFinding;
    private string? _findingBatch;
    private bool _findingPending;
    private async Task ReleaseFindingsAsync()
    {
        _findingText.Text = "";
        _nextFinding = 0;
        _findingPending = false;
        if (_findingBatch is not string batch) return;
        _findingBatch = null;
        try { await _client.SendAsync(new("release-findings", Target: batch, Lease: _findingLease), _findingEpoch); }
        catch (Exception error) { FailureLog.Write("workspace.findings-release", error, batch, localOnly: true); }
    }
    private async Task ReadFindingsAsync(int offset)
    {
        if (_selectedRun is not string batch) throw new InvalidOperationException("请先打开已结束的运行记录。");
        if (batch != _findingBatch || _findingEpoch != View.Position.Epoch)
        {
            await ReleaseFindingsAsync();
            _findingBatch = batch;
            _findingEpoch = View.Position.Epoch;
            _findingLease = Guid.NewGuid();
            offset = 0;
        }
        var reply = await ReadAsync(new("findings", Target: batch, Lease: _findingLease, Offset: offset), _findingEpoch);
        if (reply.ObjectId != _findingBatch || reply.Findings is not { } findings) return;
        _findingPending = findings.Phase == "analyzing";
        _nextFinding = reply.More ? offset + Protocol.PageSize : 0;
        var status = findings.Phase switch
        {
            "analyzing" => "正在补充分析", "complete" => "已整理", "cached" => "复用已整理结果",
            "busy" => "分析繁忙，稍后重试", "rules" => "按已有日志标记筛选", _ => "模型不可用，仅显示已有标记"
        };
        _findingText.Text = $"异常与警告 · {status} · 第 {offset / Protocol.PageSize + 1} 页" +
            (findings.Rows.Length == 0 ? " · 暂无记录" : string.Concat(findings.Rows.Select(r =>
                $"\n{r.Time} · {ChannelName(r.Channel)} · {r.Task} · {r.Text}")));
        _findingText.StartBringIntoView();
    }
}
