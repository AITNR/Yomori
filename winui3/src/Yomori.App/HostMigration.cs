using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Yomori.Contracts;
using Yomori.Helpers;
using Yomori.Services;
using Yomori.Transport;

namespace Yomori;

internal static class HostMigration
{
    internal static async Task ReviewRollbackAsync(XamlRoot root, CancellationToken cancellationToken = default)
    {
        var session = App.Session;
        Guid target = session.WorkspaceId;
        Guid epoch = session.Current?.Position.Epoch ?? Guid.Empty;
        bool Stopped() => target != Guid.Empty && epoch != Guid.Empty && session.WorkspaceId == target &&
            !session.Connected && !session.AutoExited && !session.HasDrafts && !session.HasPending &&
            session.Current is { Active: null, Maintenance: true, ShutdownBatch: null } view &&
            view.Position.Epoch == epoch && view.Package?.Phase is not ("checking" or "downloading" or "uncertain");
        async Task Inform(string message) => await DialogHelper.ShowAsync(new ContentDialog
        {
            XamlRoot = root, Title = "离线核对与回退", Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "关闭"
        });
        if (!Stopped()) { await Inform("未确认同一次后台已安全退出。请先重新接入并正常停止后台。"); return; }
        var portable = await DialogHelper.PickOpenFileAsync(("已核验的原版 WinUI 绿色包", "*.zip"));
        if (portable == null || cancellationToken.IsCancellationRequested) return;
        var digest = new TextBox { Header = "可信发布记录中的 SHA-256", MaxLength = 64 };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "请使用独立发布记录中的摘要。此处只核验绿色包，不安装或运行包内程序。", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(digest);
        var check = new ContentDialog { XamlRoot = root, Title = "核验回退包", Content = panel,
            PrimaryButtonText = "检查", CloseButtonText = "取消", IsPrimaryButtonEnabled = false };
        digest.TextChanged += (_, _) => check.IsPrimaryButtonEnabled = digest.Text.Length == 64 && digest.Text.All(char.IsAsciiHexDigit);
        if (await DialogHelper.ShowAsync(check) != ContentDialogResult.Primary) return;
        var request = new MigrationRequest(LocalPipe.Build, "rollback-preview", Requested: target, ExitEpoch: epoch,
            PortableZip: portable, TrustedSha256: digest.Text);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!Stopped()) { await Inform("退出状态已改变，请重新核对。未继续交还执行权。"); return; }
            MigrationResult result;
            try { result = await InvokeAsync(request, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.host-migration.rollback.1dd3128b", handledRoute: true);
                return;
            }
            catch (Exception)
            {
                FailureLog.Write("frontend.rollback-review", localOnly: true);
                await Inform("未能确认回退结果。请保留新旧两份程序，重新打开当前程序核对冻结状态。请勿启动旧版。");
                return;
            }
            if (result.State is not ("rollback-preview" or "rollback-prepared"))
            {
                await Inform(result.Message);
                return;
            }
            var decision = await HostMigrationDialog.AskAsync(root, result);
            if (decision.Action == "cancel") return;
            request = request with { Action = decision.Action, Preview = result.Preview };
        }
    }

    internal static async Task<bool> MatchesAsync(Guid requested, CancellationToken cancellationToken = default)
    {
        try
        {
            if (requested == Guid.Empty || !await Task.Run(() => WorkspaceLaunchStore.Matches(requested), cancellationToken)) return false;
            var result = await InvokeAsync(new(LocalPipe.Build, "match", Requested: requested), cancellationToken);
            return result.State == "ready" && result.Target == requested;
        }
        catch (Exception)
        {
            if (!cancellationToken.IsCancellationRequested)
                FailureLog.Write("frontend.migration-match", localOnly: true);
            return false;
        } // A notification never enters discovery, recovery or provisioning.
    }

    internal static async Task<Guid?> ResolveAsync(XamlRoot root, Guid? requested = null, CancellationToken cancellationToken = default)
    {
        if (requested.HasValue) return await MatchesAsync(requested.Value, cancellationToken) ? requested : null;
        string? folder = null;
        MigrationQueueView? mapping = null;
        string? mappingLocation = null;
        MigrationRequest request = new(LocalPipe.Build, "inspect");
        while (!cancellationToken.IsCancellationRequested)
        {
            MigrationResult result;
            try { result = await InvokeAsync(request, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.normal.host-migration.resolve.c20dc925", handledRoute: true);
                return null;
            }
            catch (Exception)
            {
                FailureLog.Write("frontend.migration-resolve", localOnly: true);
                result = new(LocalPipe.Build, "error", "无法核实配套后台或读取切换结果。请检查整套程序后重试。重试会先读取已有记录。");
            }
            if (cancellationToken.IsCancellationRequested) return null;
            if (result.State == "ready") return result.Target is Guid id && id != Guid.Empty ? id : null;
            if (request.Action == "map" && result.State == "map" && result.Preview == request.Preview)
            {
                mapping = result.Queue;
                mappingLocation = result.Sources?.SingleOrDefault()?.Location;
                if (mapping?.Source != request.Choice) return null;
            }
            if (mapping != null && (request.Action == "map" && result.State == "map" ||
                request.Action == "preview-map" && result.State is "map-review" or "error"))
            {
                if (result.State == "map-review" && result.Preview != null && request.Queue != null)
                {
                    var confirmation = await HostMigrationDialog.ConfirmQueueAsync(root, mapping, request.Queue, result);
                    if (cancellationToken.IsCancellationRequested || confirmation == ContentDialogResult.None) return null;
                    if (confirmation == ContentDialogResult.Primary)
                    {
                        request = request with { Action = "select", QueueProof = result.Preview };
                        mapping = null;
                        continue;
                    }
                }
                var edit = await HostMigrationDialog.EditQueueAsync(root, mappingLocation, mapping, request.Queue,
                    result.State == "error" ? result.Message : null);
                if (cancellationToken.IsCancellationRequested || edit.Cancel) return null;
                if (edit.Plan == null)
                {
                    mapping = null;
                    request = new(LocalPipe.Build, "inspect", folder);
                }
                else request = request with { Action = "preview-map", Queue = edit.Plan };
                continue;
            }
            mapping = null;
            var decision = await HostMigrationDialog.AskAsync(root, result);
            if (cancellationToken.IsCancellationRequested || decision.Action == "cancel") return null;
            if (decision.Action == "folder")
            {
                var selected = await DialogHelper.PickFolderAsync();
                if (selected != null) folder = selected;
                request = new(LocalPipe.Build, "inspect", folder);
                continue;
            }
            if (decision.Action == "inspect") folder = null;
            request = new(LocalPipe.Build, decision.Action, folder, decision.Choice,
                decision.Action == "inspect" ? null : result.Preview);
            if (decision.Action == "select" && result.Sources?.SingleOrDefault(s => s.Choice == decision.Choice)?.NeedsMapping == true)
                request = request with { Action = "map" };
        }
        return null;
    }

    private static async Task<MigrationResult> InvokeAsync(MigrationRequest request, CancellationToken token)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "server");
        string image = Path.Combine(directory, "Yomori.Host.exe");
        for (DirectoryInfo? dir = new(directory); dir != null; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException();
        if (File.GetAttributes(image).HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException();
        using var pinned = File.OpenRead(image);
        if (FileVersionInfo.GetVersionInfo(image).ProductVersion != LocalPipe.Build) throw new InvalidDataException();
        string nonce = Guid.NewGuid().ToString("N");
        await using var pipe = LocalPipe.Listen("Yomori.Migration." + nonce);
        var launch = new ProcessStartInfo(image)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false), ArgumentList = { "--migration" }
        };
        launch.Environment.Remove("YOMORI_WORKSPACE_MCP_TOKEN");
        launch.Environment.Remove("YOMORI_WORKSPACE_MCP_PORT");
        using var worker = Process.Start(launch) ?? throw new IOException();
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(token);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        await worker.StandardInput.WriteLineAsync(nonce.AsMemory(), handshake.Token);
        worker.StandardInput.Close();
        await pipe.WaitForConnectionAsync(handshake.Token);
        if (LocalPipe.Verify(pipe, image) != worker.Id || worker.HasExited) throw new UnauthorizedAccessException();
        await LocalPipe.WriteAsync(pipe, request, handshake.Token);
        // Large encrypted archives can outlive the launch timeout. A lost response only
        // allows inspection of the journal. Never resend a write after an unknown outcome.
        using var response = CancellationTokenSource.CreateLinkedTokenSource(token);
        response.CancelAfter(request.Action == "match" ? TimeSpan.FromSeconds(12) : TimeSpan.FromMinutes(15));
        var result = await LocalPipe.ReadAsync<MigrationResult>(pipe, response.Token);
        await worker.WaitForExitAsync(response.Token);
        if (worker.ExitCode != 0 || result.Build != LocalPipe.Build) throw new InvalidDataException();
        return result;
    }
}
