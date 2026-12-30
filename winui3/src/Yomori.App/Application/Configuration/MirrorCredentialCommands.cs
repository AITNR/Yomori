using Yomori.Services;

namespace Yomori.UseCases.Configuration;

internal enum CredentialResult { Empty, Saved, Cleared, Failed }

// 已保存的凭据不离开存储适配器。异常也可能携带输入值，只记录固定操作名。
internal sealed class MirrorCredentialCommands(Func<bool> configured, Func<string, bool> save, Func<bool> clear)
{
    internal bool? Configured()
    {
        try { return configured(); }
        catch (Exception)
        {
            FailureLog.Write("mirror-credential.read", level: FailureLog.Level.Warning);
            return null;
        }
    }

    internal CredentialResult Save(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return CredentialResult.Empty;
        try { return save(value) ? CredentialResult.Saved : CredentialResult.Failed; }
        catch (Exception)
        {
            FailureLog.Write("mirror-credential.save", level: FailureLog.Level.Warning);
            return CredentialResult.Failed;
        }
    }

    internal CredentialResult Clear()
    {
        try { return clear() ? CredentialResult.Cleared : CredentialResult.Failed; }
        catch (Exception)
        {
            FailureLog.Write("mirror-credential.clear", level: FailureLog.Level.Warning);
            return CredentialResult.Failed;
        }
    }
}
