using System.IO.Pipes;
using System.Security.Principal;
using Yomori.Transport;
using Yomori.WebBridge;

namespace Yomori.Web;

internal sealed class BridgeClient(Guid workspace, string pipeName, int bridgePid) : IDisposable
{
    private LocalPipe.WebBridgePeer? _bridge;
    private LocalPipe.WebBridgePeer Bridge => _bridge ?? throw new UnauthorizedAccessException("bridge-not-verified");

    public async Task VerifyStartupAsync(string serverDirectory, Guid epoch)
    {
        // This checks our process token even when Web was started manually.
        LocalPipe.RequireOrdinaryWebProcess();
        var server = Path.GetFullPath("../server", AppContext.BaseDirectory);
        if (!string.Equals(Path.GetFullPath(serverDirectory), server, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(server) || pipeName != WebBridgePipe.Name(workspace, server) || _bridge != null)
            throw new UnauthorizedAccessException("bridge-endpoint");
        _bridge = new(bridgePid, Path.GetFullPath("../webbridge/Yomori.WebBridge.exe", AppContext.BaseDirectory));
        var response = await CallAsync(new(Guid.NewGuid(), "status", Epoch: epoch), CancellationToken.None);
        if (response.Status != "ready") throw new UnauthorizedAccessException("bridge-not-ready");
    }

    public Task WaitForExitAsync(CancellationToken ct) => Bridge.WaitForExitAsync(ct);
    public void Dispose() => _bridge?.Dispose();

    public async Task<BridgeResponse> CallAsync(BridgeRequest request, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(2500, deadline.Token).ConfigureAwait(false);
        Bridge.Verify(pipe);
        await LocalPipe.WriteAsync(pipe, new BridgeHello(workspace, WebBridgePipe.Version, LocalPipe.Build), deadline.Token).ConfigureAwait(false);
        var hello = await LocalPipe.ReadAsync<BridgeHello>(pipe, deadline.Token).ConfigureAwait(false);
        if (hello.Workspace != workspace || hello.Version != WebBridgePipe.Version || hello.Build != LocalPipe.Build)
            throw new InvalidDataException("WebBridge 版本不匹配。");
        await LocalPipe.WriteAsync(pipe, request, deadline.Token).ConfigureAwait(false);
        var response = await LocalPipe.ReadAsync<BridgeResponse>(pipe, deadline.Token).ConfigureAwait(false);
        if (response.Id != request.Id) throw new InvalidDataException("WebBridge 响应与请求不匹配。");
        return response;
    }
}
