// -*- coding: utf-8 -*-
// 代理连接密钥的派生、下发与读取（docs/agent-protocol.md 第 4 章）。
//
// 安全要点：
//   1. 文件里只放 base64 的 32 字节 HMAC key，不放密码原文；
//   2. ACL 采用「切断继承 + 显式白名单」，**不能**用 BUILTIN\Users 显式 Deny ——
//      通道账户本身也是 Users 组成员，Deny 优先于 Allow，会把自己一起挡住；
//   3. 覆盖写用临时文件 + MoveFileEx(REPLACE_EXISTING)，不能先删后写，
//      否则代理可能在文件不存在的瞬间启动并放弃连接。

using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Yomori.Services;

public static class AgentKeyStore
{
    public const string SaltPrefix = "yomori-agent-v1";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string UsersSid = "S-1-5-32-545";
    private const int MoveFileReplaceExisting = 0x1;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool MoveFileEx(string existing, string target, int flags);

    public static byte[] DeriveKeyBytes(string password, string slug)
    {
        var salt = Encoding.UTF8.GetBytes(SaltPrefix + slug);
        return HMACSHA256.HashData(Encoding.UTF8.GetBytes(password), salt);
    }

    public static string DeriveKey(string password, string slug) =>
        Convert.ToBase64String(DeriveKeyBytes(password, slug));

    public static byte[] ComputeMac(string keyBase64, byte[] nonce, byte[] agentNonce)
    {
        var key = Convert.FromBase64String(keyBase64);
        var joined = new byte[nonce.Length + agentNonce.Length];
        Buffer.BlockCopy(nonce, 0, joined, 0, nonce.Length);
        Buffer.BlockCopy(agentNonce, 0, joined, nonce.Length, agentNonce.Length);
        return HMACSHA256.HashData(key, joined);
    }

    public static bool FixedTimeEquals(byte[] left, byte[] right) =>
        CryptographicOperations.FixedTimeEquals(left, right);

    /// <summary>
    /// 原子写入密钥并设置 ACL。失败时返回结果与原因，不抛异常 —— 部署流程要能把原因显示到界面。
    /// </summary>
    public static bool WriteKey(
        string path, string password, string slug, string targetAccount, bool isLocal, out string error,
        string? correlation = null)
    {
        var attempt = Guid.NewGuid().ToString("N");
        var id = correlation ?? attempt;
        error = "";
        if (string.IsNullOrEmpty(password))
        {
            FailureLog.Write("agent-key.empty-password", correlation: id);
            error = "密码为空，不能用于代理认证";
            return false;
        }

        string? tmp = null;
        var moved = false;
        var stage = "agent-key.resolve-account";
        try
        {
            // 裸用户名可能和计算机名相同，显式指定本机才能解析到本地账户。
            var accountName = targetAccount.Trim();
            var account = isLocal && !accountName.Contains('\\') && !accountName.Contains('@')
                ? new NTAccount(Environment.MachineName, accountName)
                : new NTAccount(accountName);
            var targetSid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));

            stage = "agent-key.create-directory";
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            stage = "agent-key.derive";
            var key = DeriveKey(password, slug);

            stage = "agent-key.create-private-temporary";
            var pendingPath = $"{path}.{attempt}.tmp";
            // Set the same ACL that the final key uses before writing any key material.
            using (var stream = new FileInfo(pendingPath).Create(FileMode.CreateNew, FileSystemRights.Write,
                FileShare.None, 4096, FileOptions.None, CreateKeySecurity(targetSid)))
            {
                tmp = pendingPath;
                stage = "agent-key.write-temporary";
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(key);
            }

            stage = "agent-key.read-permissions";
            if (!VerifyAcl(tmp, targetSid, id, out error))
            {
                return false;
            }

            stage = "agent-key.replace";
            if (!MoveFileEx(tmp, path, MoveFileReplaceExisting))
            {
                var native = Marshal.GetLastPInvokeError();
                FailureLog.Write(stage, correlation: id, code: native);
                error = $"替换 agent.key 失败：Win32 错误 {native}";
                return false;
            }

            moved = true;
            FailureLog.Write("agent-key.written", correlation: id, level: FailureLog.Level.Info);
            return true;
        }
        catch (IdentityNotMappedException ex)
        {
            FailureLog.Write(stage, ex, id);
            error = $"无法解析通道账户「{targetAccount}」的 SID";
            return false;
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, id);
            error = $"写入 agent.key 失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
        finally
        {
            if (!moved && tmp is not null)
            {
                TryDelete(tmp, id);
            }
        }
    }

    internal static FileSecurity CreateKeySecurity(SecurityIdentifier targetSid)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(AdministratorsSid),
            FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(targetSid, FileSystemRights.Read, AccessControlType.Allow));
        return security;
    }

    internal static bool VerifyAcl(string path, SecurityIdentifier targetSid, string correlation, out string error)
    {
        error = "";
        try
        {
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier));
            var admins = new SecurityIdentifier(AdministratorsSid);
            var users = new SecurityIdentifier(UsersSid);

            var adminRights = (FileSystemRights)0;
            var targetRights = (FileSystemRights)0;
            var unexpectedAllow = false;

            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (rule.IdentityReference.Equals(admins)) adminRights |= rule.FileSystemRights;
                if (rule.IdentityReference.Equals(targetSid)) targetRights |= rule.FileSystemRights;
                if (rule.IdentityReference.Equals(users) ||
                    (!rule.IdentityReference.Equals(admins) && !rule.IdentityReference.Equals(targetSid))) unexpectedAllow = true;
            }

            var issue = (!security.AreAccessRulesProtected, (adminRights & FileSystemRights.FullControl) == FileSystemRights.FullControl,
                (targetRights & FileSystemRights.Read) == FileSystemRights.Read, unexpectedAllow) switch
            {
                (true, _, _, _) => ("agent-key.acl-inherited", "agent.key 未切断继承权限"),
                (_, false, _, _) => ("agent-key.acl-admin-missing", "agent.key 缺少 Administrators 完全控制"),
                (_, _, false, _) => ("agent-key.acl-target-missing", "agent.key 缺少目标账户的读取权限"),
                (_, _, _, true) => ("agent-key.acl-unexpected-access", "agent.key 意外授予其他账户或组权限"),
                _ => (null, string.Empty),
            };
            if (issue.Item1 is not { } operation) return true;
            FailureLog.Write(operation, correlation: correlation);
            error = issue.Item2;
            return false;
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-key.read-permissions", ex, correlation);
            error = $"回读 agent.key 权限失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>代理启动时读 key。空文件、格式错误、长度不对都视为未配置。</summary>
    public static string? ReadKey(string path, string? correlation = null)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length > 4096)
            {
                FailureLog.Write("agent-key.read-oversize", correlation: correlation);
                return null;
            }
            using var reader = new StreamReader(file);
            var text = reader.ReadToEnd().Trim();
            if (text.Length == 0)
            {
                FailureLog.Write("agent-key.read-empty", correlation: correlation);
                return null;
            }
            Span<byte> key = stackalloc byte[32];
            if (Convert.TryFromBase64String(text, key, out var decoded) && decoded == key.Length) return text;
            FailureLog.Write("agent-key.read-invalid", correlation: correlation);
            return null;
        }
        catch (FileNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-key-store.read-key.2f5aa53d", handledRoute: true);
            return null;
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.agent-key-store.read-key.50a3075f", handledRoute: true);
            return null;
        }
        catch (Exception ex)
        {
            FailureLog.Write("agent-key.read", ex, correlation);
            return null;
        }
    }

    private static void TryDelete(string path, string correlation)
    {
        try { File.Delete(path); }
        catch (Exception ex) { FailureLog.Write("agent-key.delete-temporary", ex, correlation); }
    }
}
