using Yomori.Services;

namespace Yomori.UseCases.Skydive;

// Factories only. Textures, audio and commands stay on the native media path.
internal sealed record SkyMediaPort(
    Func<CodexTarget, CancellationToken, Task<List<CodexWindow>>> List,
    Func<CodexWindow, CancellationToken, bool, bool, Task<WindowGpuCapture>> Capture,
    Func<CancellationToken, Task<CodexAppServerClient>> Connect,
    Func<CodexAppServerClient, CodexAccount, CancellationToken, Task<SkydiveBackend>> Open,
    Func<SkydiveLive.Drive?, SkydiveBackend, SkydiveEngine, Action, Func<CancellationToken, Task>,
        Action<string>, CancellationToken, Task> Run);

internal sealed partial class CodexSessionCoordinator
{
    private readonly SkyMediaPort _media;
    internal CodexSessionCoordinator(SkyMediaPort media) => _media = media;

    internal Task<List<CodexWindow>> ListAsync(CodexTarget target, CancellationToken token) =>
        Task.Run(() => _media.List(target, token), token);

    internal Task<CodexAppServerClient> ConnectAsync(CancellationToken token) => _media.Connect(token);

    internal async Task<CodexAccount> RequireWorkspaceAsync(CancellationToken token)
    {
        using var client = await _media.Connect(token);
        token.ThrowIfCancellationRequested();
        var account = await client.AccountAsync(token) ?? throw new CodexFailure("请先在设置 → Skydive 登录。", CodexIssue.Account);
        account.RequireWorkspace();
        return account;
    }

    internal async Task CheckMediaAsync(CodexAppServerClient client, CodexAccount account, SkydiveEngine engine,
        Action validate, Action<string> status, CancellationToken token)
    {
        validate();
        using var backend = await _media.Open(client, account, token);
        validate();
        await _media.Run(null, backend, engine, validate, ct => client.RequireAccountAsync(account, ct),
            text => { validate(); status(text); }, token);
    }
}
