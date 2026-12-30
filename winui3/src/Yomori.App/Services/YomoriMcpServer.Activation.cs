using System.Diagnostics;
using System.Text.Json;

namespace Yomori.Services;

public sealed partial class YomoriMcpServer
{
    private async Task<object> WindowToolAsync(JsonElement args, CancellationToken lifetime)
    {
        if (args.ValueKind != JsonValueKind.Object) return Err("缺少窗口参数");
        var action = (McpConfiguration.Text(args, "action") ?? "list").Trim().ToLowerInvariant();
        if (action is not ("list" or "activate" or "restore" or "close"))
            return Err($"不支持的窗口动作：{action}（可选 list / activate / restore / close）");

        var channelQuery = McpConfiguration.Text(args, "channel") ?? McpConfiguration.Text(args, "channel_id");
        var exe = (McpConfiguration.Text(args, "process_exe") ?? "").Trim();
        var windowRef = McpConfiguration.Text(args, "window_ref") ?? "";
        if (args.TryGetProperty("window_ref", out var supplied) && (supplied.ValueKind != JsonValueKind.String ||
            supplied.GetString() != windowRef || !WindowActivation.Token(windowRef))) return Err("WINDOW_REF_INVALID");

        if (exe.Length > 0 && (exe.Length is < 5 or > 255 || !exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            exe.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            return Err("process_exe 需为带 .exe 后缀的进程文件名，不含路径");

        if (action != "list" && exe.Length == 0)
            return Err($"{action} 需要提供目标进程文件名 process_exe");

        var (ch, err) = await ResolveChannelAsync(channelQuery, preferConnected: true).ConfigureAwait(false);
        if (ch is null) return Err(err);
        if (ch.Server is not { IsOnline: true } server)
            return Err($"通道「{ch.Name}」未连接或会话代理离线（可先调用 yomori_connect）");

        if (!SkyListenerCurrent(lifetime)) return Err("MCP 已关闭");

        if (action == "list")
        {
            var inspect = await server.CallMcpAsync(new McpCallFrame { Op = "fullscreen_inspect", Text = exe, Key = windowRef },
                TimeSpan.FromSeconds(5), lifetime).ConfigureAwait(false);
            if (inspect.Ok && !string.IsNullOrEmpty(inspect.Data))
            {
                var info = JsonSerializer.Deserialize<JsonElement>(inspect.Data);
                return Ok(new
                {
                    channelId = ch.Id, channelName = ch.Name,
                    windows = info.TryGetProperty("windows", out var w) ? w : default,
                    partial = info.TryGetProperty("partial", out var p) && p.ValueKind == JsonValueKind.True,
                });
            }
            if (args.TryGetProperty("window_ref", out _))
                return Err(string.IsNullOrEmpty(inspect.Error) ? "WINDOW_REF_INVALID" : inspect.Error);
            if (exe.Length > 0 && server.CurrentGeneration is string listGen && server.CaptureEpoch(listGen) is int listEpoch)
            {
                var session = RdpSessionService.FindSession(ch.User);
                if (session is { IsActive: true })
                {
                    var fallback = await server.ActivateWindowAsync(listGen, listEpoch, session.Id, exe,
                        () => !lifetime.IsCancellationRequested, static () => { }, lifetime,
                        new McpCallFrame { Op = "windows_list", ProcessExe = exe }).ConfigureAwait(false);
                    if (fallback.Ok) return Ok(JsonSerializer.Deserialize<JsonElement>(fallback.Data));
                }
            }
            return Err(string.IsNullOrEmpty(inspect.Error) ? "无法枚举通道窗口" : inspect.Error);
        }

        if (server.CurrentGeneration is not string generation || server.CaptureEpoch(generation) is not int epoch)
            return Err("会话代理连接已更换，请重试");
        using var sharing = CodexObservationGuard.BeginMcp(ChannelControlTarget.Resolve(ch.Id, ch.User, Models.RdpTargets.IsLocal(ch.Host), server));
        if (sharing.Blocked) return Err(CodexObservationGuard.BusyReason);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(lifetime, sharing.Token);
        if (!await _inputGate.WaitAsync(TimeSpan.FromSeconds(5), waiting.Token).ConfigureAwait(false))
            return Err("当前通道输入繁忙，请稍后重试");
        try
        {
            if (waiting.IsCancellationRequested || !SkyListenerCurrent(lifetime) || server.CaptureEpoch(generation) != epoch)
                return Err("会话代理连接已更换，请重试");
            var session = RdpSessionService.FindSession(ch.User);
            using var host = Process.GetCurrentProcess();
            if (session is not { IsActive: true } || session.Id == host.SessionId)
                return Err("目标通道当前无活动副会话，无法激活窗口");

            void Retire()
            {
                foreach (var pipe in _pipes.Values)
                    if (!pipe.Continuous && pipe.Origin is { } source && source.Channel == ch.Id && source.Generation == generation && source.Epoch == epoch)
                        pipe.Stop();
                foreach (var frame in _frames.Values)
                    if (frame.Server == server && frame.Channel == ch.Id && frame.Generation == generation && frame.Epoch == epoch &&
                        frame.Gate.RequestRetirement()) RetireFrame(frame);
            }

            bool SameRun(GroupKey k, int videoEpoch) => k.Video.CanBeCanceled && k.Server == server &&
                k.Window.Source.Channel == ch.Id && k.Window.Source.Generation == generation && k.Window.Source.Epoch == videoEpoch;

            string[] SnapshotVideos(int videoEpoch)
            {
                lock (_groupGate)
                    return _groups.Where(p => SameRun(p.Key, videoEpoch) && !p.Key.Video.IsCancellationRequested &&
                        !p.Value.Stream.VideoRevoked && string.Equals(p.Key.Window.Executable, exe, StringComparison.OrdinalIgnoreCase))
                        .Select(p => p.Key.Window.Source.Binding).Distinct(StringComparer.Ordinal).ToArray();
            }

            void FinishVideos(int videoEpoch, IReadOnlySet<string> kept)
            {
                lock (_groupGate)
                    foreach (var (key, group) in _groups)
                        if (SameRun(key, videoEpoch) && !kept.Contains(key.Window.Source.Binding))
                            group.Stream.VideoRevoked = true;
                // Stop outside the group lock: cancellation may drain the last reader.
                foreach (var pipe in _pipes.Values)
                    if (pipe.Continuous && pipe.Origin is { } source && source.Channel == ch.Id &&
                        source.Generation == generation && source.Epoch == videoEpoch && !kept.Contains(source.Binding))
                        pipe.Stop();
            }

            McpCallFrame? command = action is "restore" or "close" || windowRef.Length > 0
                ? new McpCallFrame
                {
                    Op = "window_v2_action",
                    ProcessExe = exe,
                    Button = action switch { "restore" => "restore", "close" => "close", _ => "foreground" },
                    Key = windowRef,
                }
                : null;

            var reply = await server.ActivateWindowAsync(generation, epoch, session.Id, exe,
                () => !lifetime.IsCancellationRequested && !sharing.Token.IsCancellationRequested, Retire, lifetime, command, SnapshotVideos, FinishVideos).ConfigureAwait(false);
            if (!reply.Ok) return Err(string.IsNullOrEmpty(reply.Error) ? "窗口激活失败" : reply.Error);
            return command is not null
                ? Ok(JsonSerializer.Deserialize<JsonElement>(reply.Data))
                : Ok(new { channelId = ch.Id, processExe = exe, status = reply.Data });
        }
        finally { _inputGate.Release(); }
    }
}
