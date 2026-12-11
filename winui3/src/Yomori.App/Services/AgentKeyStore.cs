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
        string path, string password, string slug, string targetAccount, bool isLocal, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(password))
        {
            error = "密码为空，不能用于代理认证";
            return false;
        }

        string? tmp = null;
        var moved = false;
        try
        {
            // 裸用户名可能和计算机名相同，显式指定本机才能解析到本地账户。
            var accountName = targetAccount.Trim();
            var account = isLocal && !accountName.Contains('\\') && !accountName.Contains('@')
                ? new NTAccount(Environment.MachineName, accountName)
                : new NTAccount(accountName);
            var targetSid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var key = DeriveKey(password, slug);
            tmp = path + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
            File.WriteAllText(tmp, key, new UTF8Encoding(false));

            if (!ApplyAcl(tmp, targetSid, out error))
            {
                return false;
            }

            if (!VerifyAcl(tmp, targetSid, out error))
            {
                return false;
            }

            if (!MoveFileEx(tmp, path, MoveFileReplaceExisting))
            {
                error = $"替换 agent.key 失败：Win32 错误 {Marshal.GetLastWin32Error()}";
                return false;
            }

            moved = true;
            return true;
        }
        catch (IdentityNotMappedException)
        {
            error = $"无法解析通道账户「{targetAccount}」的 SID";
            return false;
        }
        catch (Exception ex)
        {
            error = $"写入 agent.key 失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
        finally
        {
            if (!moved && tmp is not null)
            {
                TryDelete(tmp);
            }
        }
    }

    private static bool ApplyAcl(string path, SecurityIdentifier targetSid, out string error)
    {
        error = "";
        try
        {
            var security = new FileSecurity();
            // 切断继承且不复制父目录 ACE。父目录 BUILTIN\Users 有 Write，
            // 继承过来就等于把 key 暴露给所有本地用户。
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(AdministratorsSid),
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                targetSid,
                FileSystemRights.Read,
                AccessControlType.Allow));

            new FileInfo(path).SetAccessControl(security);
            return true;
        }
        catch (Exception ex)
        {
            error = $"设置 agent.key 权限失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    private static bool VerifyAcl(string path, SecurityIdentifier targetSid, out string error)
    {
        error = "";
        try
        {
            var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            var rules = security.GetAccessRules(true, false, typeof(SecurityIdentifier));
            var admins = new SecurityIdentifier(AdministratorsSid);
            var users = new SecurityIdentifier(UsersSid);

            var hasAdmins = false;
            var hasTarget = false;
            var usersAllowed = false;

            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow) continue;
                if (rule.IdentityReference.Equals(admins)) hasAdmins = true;
                if (rule.IdentityReference.Equals(targetSid)) hasTarget = true;
                if (rule.IdentityReference.Equals(users)) usersAllowed = true;
            }

            if (!hasAdmins) { error = "agent.key 缺少 Administrators 完全控制"; return false; }
            if (!hasTarget) { error = $"agent.key 缺少目标账户 {targetSid.Value} 的读取权限"; return false; }
            if (usersAllowed) { error = "agent.key 意外授予 BUILTIN\\Users 权限"; return false; }

            return true;
        }
        catch (Exception ex)
        {
            error = $"回读 agent.key 权限失败：{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>代理启动时读 key。空文件、格式错误、长度不对都视为未配置。</summary>
    public static string? ReadKey(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            if (text.Length == 0) return null;
            var bytes = Convert.FromBase64String(text);
            return bytes.Length == 32 ? text : null;
        }
        catch
        {
            return null;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 清理失败不覆盖原错误 */ }
    }
}
