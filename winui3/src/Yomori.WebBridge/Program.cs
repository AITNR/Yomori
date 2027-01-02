using System.Diagnostics;
using Yomori.Lan;
using Yomori.Transport;
using Yomori.WebBridge;

if (!TryRead(args, out var parentPid, out var lanPipe, out var error))
{
    Console.Error.WriteLine(error);
    return 2;
}
try
{
    await using var control = await LanControl.ConnectAsync(lanPipe, parentPid);
    var workspace = control.Options.Workspace;
    var serverDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "server"));
    var webImage = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "web", "Yomori.Web.exe"));
    if (!Directory.Exists(serverDirectory) || !File.Exists(webImage)) throw new FileNotFoundException("Web 或 Host 目录不存在。");
    var bridge = new BridgeServer(workspace, serverDirectory, control, webImage);
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(control.Stopping);
    if (!await bridge.IsHostReadyAsync(control.Options.Epoch, stop.Token))
    {
        await control.ReadyAsync("当前工作区未授权远程 Web 访问，请空闲后重新启动独立后端并授权。");
        return 6;
    }
    await using var observation = await ObservationComposition.TryCreateAsync(control, serverDirectory, stop.Token,
#if YOMORI_WEB_OBSERVATION_VERIFIED
        true,
#if YOMORI_WEB_INPUT_VERIFIED
        true
#else
        false
#endif
#else
        false, false
#endif
    );
    Process child;
    try { child = StartWeb(webImage, workspace, serverDirectory, WebBridgePipe.Name(workspace, serverDirectory), control.Options, observation != null); }
    catch (Exception ex) when (ex is UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
    {
        await control.ReadyAsync("无法以当前账户的普通权限启动 Web，请检查程序目录和 Windows 用户账户控制设置。");
        return 6;
    }
    using var web = child;
    var observationListener = observation?.RunAsync(web, stop.Token);
    if (observation != null) bridge.BindMedia(observation);
    var listener = bridge.RunAsync(web, stop.Token);
    try
    {
        var ready = bridge.WebReady.WaitAsync(TimeSpan.FromSeconds(15));
        var first = await Task.WhenAny(ready, listener, web.WaitForExitAsync(stop.Token)).ConfigureAwait(false);
        if (first != ready || !ready.IsCompletedSuccessfully)
        {
            await control.ReadyAsync("Web 进程未完成监听确认，局域网访问未启动。");
            return 6;
        }
        await bridge.WebReady.WaitAsync(TimeSpan.FromSeconds(1));
        await control.ReadyAsync(null);
        await Task.WhenAny(listener, web.WaitForExitAsync(stop.Token)).ConfigureAwait(false);
    }
    finally
    {
        stop.Cancel();
        if (!web.HasExited)
        {
            try { web.CloseMainWindow(); } catch { }
            try { await web.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
            catch { try { web.Kill(entireProcessTree: true); } catch { } }
        }
        try { await listener.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        if (observationListener != null) await observationListener.ConfigureAwait(false);
    }
    return 0;
}
catch (Exception)
{
    Console.Error.WriteLine("webbridge_failed");
    return 5;
}

static Process StartWeb(string webImage, Guid workspace, string serverDirectory, string bridgePipe, LanEndpointOptions options,
    bool observation)
{
    var start = new ProcessStartInfo(webImage)
    { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(webImage)! };
    start.ArgumentList.Add("--workspace"); start.ArgumentList.Add(workspace.ToString("N"));
    start.ArgumentList.Add("--epoch"); start.ArgumentList.Add(options.Epoch.ToString("N"));
    start.ArgumentList.Add("--server"); start.ArgumentList.Add(Path.GetFullPath(serverDirectory));
    start.ArgumentList.Add("--bridge-pipe"); start.ArgumentList.Add(bridgePipe);
    start.ArgumentList.Add("--bridge-pid"); start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    start.ArgumentList.Add("--address"); start.ArgumentList.Add(options.Address);
    start.ArgumentList.Add("--port"); start.ArgumentList.Add(options.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
    start.ArgumentList.Add("--prefix"); start.ArgumentList.Add(options.PrefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
    start.ArgumentList.Add("--adapter"); start.ArgumentList.Add(options.AdapterId);
    start.ArgumentList.Add("--network"); start.ArgumentList.Add(options.NetworkId.ToString("N"));
    start.ArgumentList.Add("--certificate"); start.ArgumentList.Add(options.CertificateSha256);
    if (observation) start.ArgumentList.Add(ObservationComposition.StartupHint);
    return WebLauncher.Start(start);
}

static bool TryRead(string[] args, out int parent, out string lanPipe, out string error)
{
    parent = 0; lanPipe = string.Empty; error = "webbridge_arguments_invalid";
    if (args.Length != 4) return false;
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 0; i < args.Length; i += 2)
    {
        if (!args[i].StartsWith("--", StringComparison.Ordinal) || !values.TryAdd(args[i], args[i + 1])) return false;
    }
    if (!values.TryGetValue("--parent", out var raw) || !int.TryParse(raw, out parent) || parent <= 0 ||
        !values.TryGetValue("--lan-control", out var lanPipeValue)) return false;
    lanPipe = lanPipeValue;
    if (!lanPipe.StartsWith("Yomori.Lan.", StringComparison.Ordinal) || lanPipe.Length != "Yomori.Lan.".Length + 64 ||
        !lanPipe["Yomori.Lan.".Length..].All(char.IsAsciiHexDigit)) { error = "webbridge_control_invalid"; return false; }
    return true;
}
