// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 编排随包 RDP Wrapper 的首次启用、已有部署的 INI 更新与注册表还原。
/// </summary>
public static class RdpUnlockService
{
    /// <summary>INI 更新（<c>RDPWInst -w</c>）的等待上限，计划书 6.2 给的初值是 120 秒。</summary>
    private static readonly TimeSpan IniTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// 程序自己下载 INI 的超时预算。
    /// </summary>
    /// <remarks>
    /// 上游那份 rdpwrap.ini 现在约 577KB。默认的 20 秒留给它，在走代理的链路上会不够
    /// （20 秒要下完 = 至少 29KB/s，慢速节点达不到）—— 而这条下载恰恰是「代理慢」时最该成功的一条。
    /// </remarks>
    private static readonly TimeSpan IniDownloadTimeout = TimeSpan.FromSeconds(180);

    /// <summary>
    /// 上游社区维护版 rdpwrap.ini 的固定地址。
    /// </summary>
    /// <remarks>
    /// <para>与 <c>RDPWInst.exe -w</c> 内部写死的 <c>DEFAULT_URL</c> 是同一个地址
    /// （见 <c>sebaxakerhtc/rdpwrap</c> 的 <c>src-installer/RDPWInst.dpr</c>：<c>GitINIFile</c> 的
    /// <c>const DEFAULT_URL</c>）。用同一个源，才能保证「我们自己下到的」与「工具会下到的」一致。</para>
    /// <para>为什么不再指望 <c>-w</c>：它走 WinInet 的 <c>INTERNET_OPEN_TYPE_PRECONFIG</c>，
    /// 只认系统代理，<b>不认本程序设置里的自定义代理</b>（代码注释与 2026-10-26 真机记录都印证了）。
    /// 而用户设置里的代理恰恰是这台机器唯一能上 GitHub 的路 —— 所以这一步要由程序自己发请求，
    /// 走 <see cref="UpdateService.DownloadAsync"/>，与「检查更新」共用同一套代理语义。</para>
    /// </remarks>
    public const string IniDownloadUrl =
        "https://raw.githubusercontent.com/sebaxakerhtc/rdpwrap.ini/master/rdpwrap.ini";

    /// <summary>操作锁的等待时间：连点两次时第二次直接告诉用户"正在跑"，不要排长队。</summary>
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    private const int TotalSteps = 10;

    /// <summary>
    /// 「指定 INI」的立即写入入口：把用户粘贴的补丁段按段名合并进本机 rdpwrap.ini。
    /// </summary>
    /// <remarks>
    /// <para>与 <see cref="UnlockAsync"/> 分开：这是设置页上的独立动作，不建解锁事务、不装组件。
    /// 返回 <see cref="RdpOperationResult"/> 是为了复用界面那套「结果条 + 步骤 + 最终检测」渲染。</para>
    /// <para><b>重启门槛</b>：只有提交文本里的段名与本机 termsrv.dll 构建号一致时才重启
    /// TermService。重启会断开当前所有远程桌面会话，版本都没对上就不要动服务（2026-11-07 定）。</para>
    /// <para>刻意不开事务账本：这一动只改一个纯文本文件，备份单独落到
    /// <see cref="RdpTransactionStore.RootDir"/> 下的专用目录，不污染解锁事务的状态机。</para>
    /// </remarks>
    public static Task<RdpOperationResult> ApplyManualIniAsync(
        string submittedText,
        IProgress<RdpProgressInfo>? progress,
        CancellationToken cancellationToken,
        RdpUnlockSnapshot? expectedTarget = null)
    {
        var correlation = Guid.NewGuid().ToString("N")[..12];
        cancellationToken.ThrowIfCancellationRequested();
        var current = RdpReadOnlyDetector.Detect();
        if (expectedTarget is not null && !current.MatchesIniTarget(expectedTarget))
        {
            FailureLog.Write("rdp-unlock.manual-ini-target-changed", correlation: correlation, level: FailureLog.Level.Warning);
            return Task.FromResult(IniTargetChanged(current));
        }

        if (RdpBundledWrapper.IsManagedPath(current.ServiceDllPath))
        {
            return UnlockAsync(new RdpUnlockRequest
                {
                    ManualIniText = submittedText,
                    UpdateIni = false,
                    ExpectedIniTarget = expectedTarget,
                },
                new UpdateNetworkSettings("system", ""), progress, cancellationToken);
        }

        if (current.WrapperState != RdpWrapperState.Installed)
        {
            FailureLog.Write("rdp-unlock.manual-ini-wrapper-unavailable", correlation: correlation, level: FailureLog.Level.Warning);
            return Task.FromResult(Fail(new List<RdpStepRecord>(), "请先启用随包 RDP Wrapper。", "", current));
        }

        if (!RdpOperationLock.TryAcquire(LockTimeout, out var lease, out var reason, correlation))
        {
            return Task.FromResult(RdpOperationResult.Fail("无法开始：" + reason));
        }

        using (lease)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(ApplyManualIni(submittedText, progress, expectedTarget ?? current, correlation));
        }
    }

    private static RdpOperationResult ApplyManualIni(
        string submittedText,
        IProgress<RdpProgressInfo>? progress,
        RdpUnlockSnapshot expectedTarget,
        string correlation)
    {
        const int total = 4;
        void Step(int n, string text) => progress?.Report(new RdpProgressInfo(n, total, text));

        var steps = new List<RdpStepRecord>();

        Step(1, "读取本机状态");
        var before = RdpReadOnlyDetector.Detect();
        if (!before.MatchesIniTarget(expectedTarget))
        {
            FailureLog.Write("rdp-unlock.manual-ini-target-changed", correlation: correlation, level: FailureLog.Level.Warning);
            return IniTargetChanged(before);
        }

        var version = before.TermsrvVersion;
        var iniPath = before.IniPath;

        var submission = RdpIniMerge.ValidateSubmitted(submittedText, version);
        if (!submission.Ok)
        {
            FailureLog.Write("rdp-unlock.manual-ini-invalid-submission", correlation: correlation, level: FailureLog.Level.Warning);
            Add(steps, "ini-validate", "校验配置文本", RdpStepOutcome.Fail, submission.Message);
            return Fail(steps, "没有写入：", submission.Message, before);
        }

        if (iniPath.Length == 0)
        {
            FailureLog.Write("rdp-unlock.manual-ini-path-unavailable", correlation: correlation);
            Add(steps, "ini-path", "定位 INI 文件", RdpStepOutcome.Fail, "检测没给出 rdpwrap.ini 路径。");
            return Fail(steps, "没有写入：", "找不到 rdpwrap.ini 的位置，请先安装解锁组件或点「指定安装包」。", before);
        }

        Step(2, "合并配置段");
        string existing;
        try
        {
            existing = ReadOptionalIni(iniPath);
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-unlock.manual-ini-read-existing", ex, correlation);
            Add(steps, "ini-read", "读取现有 INI", RdpStepOutcome.Fail, $"{ex.GetType().Name}: {ex.Message}");
            return Fail(steps, "没有写入：", $"读不了现有的 rdpwrap.ini：{ex.GetType().Name}: {ex.Message}", before);
        }

        var merge = RdpIniMerge.Merge(existing, submittedText);
        if (!merge.Ok)
        {
            FailureLog.Write("rdp-unlock.manual-ini-invalid-merge", correlation: correlation);
            Add(steps, "ini-merge", "合并配置段", RdpStepOutcome.Fail, merge.Message);
            return Fail(steps, "没有写入：", merge.Message, before);
        }

        var (backupOk, backupMessage) = BackupManualIni(iniPath, correlation);
        if (!backupOk)
        {
            Add(steps, "ini-backup", "备份原 INI", RdpStepOutcome.Fail, backupMessage);
            return Fail(steps, "没有写入：", backupMessage, before);
        }

        var writeDetail = $"{RdpIniMerge.DescribeSections(submission.SectionNames)}："
            + $"替换 {merge.ReplacedSections} 段、追加 {merge.AddedSections} 段；{backupMessage}";

        // rdpwrap.ini 被 TermService 进程里的 rdpwrap.dll 持有句柄：服务在跑的时候
        // File.Replace / File.Copy 都抛「正由另一进程使用」，提权也解决不了（2026-11-07 真机）。
        // 版本对得上时走「停服务 → 写 → 起服务」，把覆写放进服务停摆的空档；
        // 这同时就是让新配置生效所必需的重启，不额外多停一次。
        var restarted = false;
        var restartNote = "";
        Exception? writeError = null;
        string? writeBlockedReason = null;

        if (submission.VersionMatches)
        {
            Step(3, "停服务 → 写 INI → 起服务");
            var (restart, workError, workInvoked) = RdpServiceControl.RestartWithWork(
                RdpServiceControl.TermServiceName,
                () => WriteIniAtomically(iniPath, merge.MergedText, correlation));
            restarted = restart.CoreOk;
            restartNote = restart.Message;
            writeError = workError;

            // 宿主没停下来 → 覆写窗口压根没打开，work 没跑。WorkError 为 null 不代表写过。
            if (!workInvoked && writeError is null)
            {
                FailureLog.Write("rdp-unlock.manual-ini-write-not-invoked", correlation: correlation);
                writeBlockedReason = "TermService 没能停下来，覆写窗口没有打开，INI 未改动。";
            }

            if (!restart.CoreOk)
                FailureLog.Write("rdp-unlock.manual-ini-restart-failed", correlation: correlation, code: workInvoked ? 1 : 0);

            Add(steps, "service", "重启远程桌面服务",
                restart.CoreOk ? RdpStepOutcome.Ok : RdpStepOutcome.Fail, restart.Message);

            if (restart.CoreOk && !restart.DependentsOk)
            {
                FailureLog.Write("rdp-unlock.manual-ini-dependents-failed", correlation: correlation, level: FailureLog.Level.Warning);
                Add(steps, "service-deps", "依赖服务恢复", RdpStepOutcome.Warn,
                    "依赖服务未能恢复；设备/驱动器重定向可能失效，重启电脑可恢复。");
            }
        }
        else
        {
            // 版本读不到：用户要求「是正确版本号再重启」，所以不动服务，只尝试就地写。
            Step(3, "写入 INI（不重启服务）");
            try
            {
                WriteIniAtomically(iniPath, merge.MergedText, correlation);
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.rdp-unlock-service.apply-manual-ini.50191d58", handledRoute: true);
                writeError = ex;
            }

            Add(steps, "service", "跳过服务重启", RdpStepOutcome.Skipped,
                "本机 termsrv.dll 版本未知，没有重启服务；配置需自行重启服务才生效。");
        }

        if (writeError is not null || writeBlockedReason is not null)
        {
            var reason = writeError is not null
                ? $"{writeError.GetType().Name}: {writeError.Message}"
                : writeBlockedReason!;
            Add(steps, "ini-write", "写入 INI 配置", RdpStepOutcome.Fail, reason);

            // 别再把占用误说成权限：用户已经以管理员运行，那句提示只会把人带偏。
            var hint = writeError is not null && IsSharingViolation(writeError)
                ? "rdpwrap.ini 仍被其它进程占用（常见：RDPConf、安全软件实时扫描，或服务没完全停下）。"
                  + "关掉相关程序后重试；这与管理员权限无关。"
                : writeBlockedReason is not null
                    ? "请检查 TermService 状态后重试。"
                    : "详情见「查看诊断」里的完整错误。";

            var serviceNote = submission.VersionMatches
                ? (restarted ? "服务已恢复运行。" : "服务未能恢复，请立即检查 TermService 状态。")
                : "服务未改动。";

            return Fail(steps, "写入失败：",
                $"{reason}。{hint} 原文件已备份，未被改动；{serviceNote}", before);
        }

        Add(steps, "ini-write", "写入 INI 配置", RdpStepOutcome.Ok, writeDetail);
        FailureLog.Write("rdp-unlock.manual-ini-written", correlation: correlation, level: FailureLog.Level.Info);

        Step(4, "复核检测结果");
        var final = RdpReadOnlyDetector.Detect();
        var summary = submission.VersionMatches
            ? (restarted
                ? $"已把 {submission.SectionNames.Count} 个段合并进 rdpwrap.ini，并重启 TermService 使其生效。"
                : $"已把 {submission.SectionNames.Count} 个段合并进 rdpwrap.ini，但服务重启失败，请手动检查 TermService。")
            : $"已把 {submission.SectionNames.Count} 个段合并进 rdpwrap.ini；本机版本号未知，未重启服务，请手动重启使其生效。";

        return new RdpOperationResult
        {
            Success = submission.VersionMatches ? restarted : true,
            Summary = summary,
            Detail = writeDetail + (restartNote.Length > 0 ? Environment.NewLine + restartNote : ""),
            Steps = new List<RdpStepRecord>(steps),
            Final = final,
        };
    }

    /// <summary>
    /// 原子写入 rdpwrap.ini：先写同目录临时文件，再替换目标。
    /// 被占用时短暂重试，最后降级成覆盖复制；无论哪条路失败都清掉临时文件。
    /// </summary>
    private static void WriteIniAtomically(string iniPath, string content, string correlation)
    {
        string? temp = null;
        var stage = "rdp-unlock.manual-ini-prepare";
        try
        {
            var dir = Path.GetDirectoryName(iniPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            stage = "rdp-unlock.manual-ini-stage";
            temp = iniPath + ".yomori.tmp";
            File.WriteAllText(temp, content);

            IOException? last = null;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    stage = "rdp-unlock.manual-ini-replace";
                    if (File.Exists(iniPath))
                    {
                        File.Replace(temp, iniPath, null);
                    }
                    else
                    {
                        File.Move(temp, iniPath);
                    }

                    temp = null;
                    return;
                }
                catch (IOException ex) when (IsSharingViolation(ex))
                {
                    FailureLog.Write("rdp-unlock.manual-ini-replace-retry", ex, correlation,
                        code: ex.HResult & 0xFFFF, level: FailureLog.Level.Warning, observations: attempt + 1);
                    last = ex;
                    Thread.Sleep(200);
                }
            }

            // ReplaceFileW 要求能删除/重命名目标；占用方只放了读共享时也过不去。
            // 覆盖复制只要写句柄，条件更松，作为最后一条路再试一次。
            stage = "rdp-unlock.manual-ini-copy-fallback";
            try
            {
                File.Copy(temp, iniPath, overwrite: true);
                FailureLog.Write("rdp-unlock.manual-ini-copy-recovered", correlation: correlation, level: FailureLog.Level.Info);
            }
            catch (Exception error) when (last is not null)
            {
                FailureLog.Write(stage, error, correlation);
                stage = "rdp-unlock.manual-ini-replace-exhausted";
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(last);
            }
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, correlation);
            throw;
        }
        finally
        {
            if (temp is not null) TryDeleteFile(temp, correlation);
        }
    }

    /// <summary>Win32 32=共享冲突、33=锁冲突。IOException.HResult 低 16 位就是原始 Win32 码。</summary>
    private static bool IsSharingViolation(Exception ex) =>
        ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>写之前把原 INI 单独备份一份；备份不成功就停手，不带着无回滚的修改往前走。</summary>
    private static (bool Ok, string Message) BackupManualIni(string iniPath, string correlation)
    {
        try
        {
            File.GetAttributes(iniPath);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-unlock-service.backup-manual-ini.af26a2ea", handledRoute: true);
            return (true, "本机原本没有 rdpwrap.ini，无需备份");
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-unlock.manual-ini-inspect-backup-source", error, correlation);
            return (false, $"读取原 INI 状态失败（{error.GetType().Name}: {error.Message}），已停手没有改盘。");
        }

        try
        {
            var id = "ini-manual-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var dir = RdpTransactionStore.DirectoryFor(id);
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, RdpTransactionStore.IniBackupFileName);
            File.Copy(iniPath, target, overwrite: true);
            return (true, $"原文件已备份到 {target}");
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-unlock.manual-ini-backup", ex, correlation);
            return (false, $"备份原 INI 失败（{ex.GetType().Name}: {ex.Message}），已停手没有改盘。");
        }
    }

    /// <summary>
    /// 解锁流程。
    /// </summary>
    /// <param name="network">下载与查发布用的代理设置。</param>
    public static async Task<RdpOperationResult> UnlockAsync(
        RdpUnlockRequest request,
        UpdateNetworkSettings network,
        IProgress<RdpProgressInfo>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var steps = new List<RdpStepRecord>();
        var acceleration = request.Acceleration;

        // 加速是否生效、走了哪条源，要在步骤里留痕 —— 排障时先看这一行
        if (acceleration.Enabled)
        {
            Add(steps, "acceleration", "下载加速", RdpStepOutcome.Ok,
                "已启用 GitHub 加速前缀；候选按「自定义前缀 → 内置候选 → 官方直连」轮换，"
                + "发布解析与下载请求均不附 GitHub 访问令牌。");
        }

        // ---- 互斥锁：三个修改动作共享 ----
        if (!RdpOperationLock.TryAcquire(LockTimeout, out var lease, out var lockReason))
        {
            return Fail(steps, "无法开始：", lockReason, blocker: RdpOperationBlocker.OperationLock);
        }

        using (lease)
        {
            // ---- 1. 只读预检 ----
            Report(progress, 1, "本机只读预检");
            var before = RdpReadOnlyDetector.Detect();
            var expectedTarget = request.ExpectedIniTarget;
            if (expectedTarget is not null && !before.MatchesIniTarget(expectedTarget))
            {
                return IniTargetChanged(before);
            }

            // 半截事务：既不能当成功，也不能直接覆盖（计划书 5.2）。
            // 但"上次装成功了只是没退出"这种半截不能把用户卡死 —— 现状已是目标状态就自动结案。
            if (!before.IsElevated)
            {
                return Fail(steps, "需要管理员权限：", "请以管理员身份重启 Yomori。", before);
            }

            var stale = RdpTransactionStore.ResolveStale(before);
            if (stale.Blocked)
            {
                return Fail(steps, "上一次操作没有收尾，先处理它：", stale.Message, before,
                    blocker: RdpOperationBlocker.PendingRecovery);
            }

            if (stale.Message.Length > 0)
            {
                Add(steps, "stale", "收尾未完成事务", RdpStepOutcome.Warn, stale.Message);
                before = RdpReadOnlyDetector.Detect();
                if (expectedTarget is not null && !before.MatchesIniTarget(expectedTarget))
                {
                    return IniTargetChanged(before);
                }
            }

            Add(steps, "precheck", "只读预检", before.AllPass ? RdpStepOutcome.Ok : RdpStepOutcome.Warn,
                $"Wrapper={RdpProbeText.WrapperLabel(before.WrapperState)}，"
                + $"Service={RdpProbeText.ServiceLabel(before.ServiceState)}，"
                + $"Listener={RdpProbeText.ListenerLabel(before.ListenerState)}，"
                + $"Support={RdpProbeText.SupportLabel(before.SupportState)}"
                + (before.SessionCount > 0 ? $"；{before.SessionCount} 个会话" : ""));

            // ---- 1b. Wrapper 状态门禁 ----
            // 只有明确「未安装」才部署，明确「已安装」才复用。
            // ThirdParty / Unknown 一律停在诊断：
            // 前者会覆盖别人的接管，后者是把「读不出来」当成「没装」。
            if (before.WrapperState == RdpWrapperState.ThirdParty)
            {
                return Fail(steps, "本机的远程桌面服务已被别的组件接管，本次没有做任何修改：",
                    $"ServiceDll 指向 {before.ServiceDllPath}（既不是原版 termsrv.dll，也不是 rdpwrap.dll）。"
                    + "Yomori 不会自动覆盖别人的接管。请先确认那个组件是什么、由谁装的；"
                    + "确认要换成 RDP Wrapper 之后，手工卸掉它再回来点「解锁 RDP」。", before);
            }

            if (before.WrapperState == RdpWrapperState.Unknown)
            {
                return Fail(steps, "读不到远程桌面服务的接管状态，本次没有做任何修改：",
                    "无法确认本机是否已经装了解锁组件，因此既不敢安装也不敢跳过。"
                    + "请以管理员身份重新点「重新检测」；若仍读不到，点「查看诊断」把结果发出来 ——"
                    + "常见原因是 TermService\\Parameters 被策略限制，或该键被安全软件拦读。", before);
            }

            if (before.WrapperState == RdpWrapperState.NotInstalled)
            {
                return await InstallBundledAsync(before, request, network, steps, progress, cancellationToken, lease?.DiagnosticId)
                    .ConfigureAwait(false);
            }

            if (RdpBundledWrapper.IsManagedPath(before.ServiceDllPath))
            {
                return await RefreshBundledIniAsync(before, request, network, steps, progress, cancellationToken, lease?.DiagnosticId)
                    .ConfigureAwait(false);
            }

            // ---- 建事务 + 安装前快照 ----
            Report(progress, 4, "创建安装前快照");
            RdpTransactionManifest manifest;

            try
            {
                manifest = RdpTransactionStore.Begin(RdpTransactionKind.Unlock, lease?.DiagnosticId);
            }
            catch (Exception ex)
            {
                if (FailureLog.HandledRouteTraceEnabled)
                    FailureLog.Write("catch-route.forwarded.rdp-unlock-service.unlock-async.c018e73b", handledRoute: true);
                // 计划书 §0：备份失败不得开始系统变更
                return Fail(steps, "无法创建事务账本，未做任何修改：",
                    $"{ex.GetType().Name}: {ex.Message}（{RdpTransactionStore.RootDir}）", before,
                    blocker: RdpOperationBlocker.RecoveryStorage);
            }

            // 备份目录权限：做不到「只有 SYSTEM 与 Administrators 可写」就不动系统
            // （2026-10-26 检查记录 P2：原实现把收紧结果丢掉，照常改系统）
            if (!manifest.BackupAclVerified)
            {
                RdpTransactionStore.Finish(manifest, RdpTransactionStatus.Failed, "备份目录权限未能收紧");
                return Fail(steps, "备份目录的权限没能收紧，未做任何修改：",
                    $"无法确认 {RdpTransactionStore.DirectoryFor(manifest.Id)} 只有管理员与 SYSTEM 可写，"
                    + "所以不开始修改系统 —— 备份是恢复的唯一依据，它不能放在别人能改的位置。"
                    + "请确认 %ProgramData%\\Yomori 的权限没被放宽，或以管理员身份重试。", before, manifest.Id,
                    blocker: RdpOperationBlocker.RecoveryStorage);
            }

            // 注册表基线：白名单里每个值的现状。原值不存在也是一个状态
            foreach (var (keyPath, name) in RdpRegistryService.Whitelist)
            {
                RdpRegistryValueState state;
                try
                {
                    state = RdpRegistryService.Read(keyPath, name, RdpTransactionStore.TransactionCorrelation(manifest.Id));
                }
                catch (Exception ex)
                {
                    if (FailureLog.HandledRouteTraceEnabled)
                        FailureLog.Write("catch-route.forwarded.rdp-unlock-service.unlock-async.abb5f9a1", handledRoute: true);
                    Add(steps, "snapshot", "注册表快照", RdpStepOutcome.Fail, $"{keyPath}\\{name}：{ex.Message}");
                    RdpTransactionStore.Finish(manifest, RdpTransactionStatus.Failed, "注册表快照读取失败");
                    return Fail(steps, "读取注册表失败，未做任何修改：", $"{keyPath}\\{name}：{ex.Message}", before, manifest.Id);
                }

                manifest.Registry.Add(new RdpRegistryDelta
                {
                    Before = state,
                    After = state,
                });
            }

            // INI 备份：安装前的那份（可能根本不存在 —— 那就记录"不存在"）
            var iniPath = before.IniPath;
            if (File.Exists(iniPath))
            {
                manifest.IniSourcePath = iniPath;
                manifest.IniBackup = RdpTransactionStore.BackupIni(manifest.Id, iniPath);
            }

            RdpTransactionStore.AppendStep(manifest,
                $"快照完成：{manifest.Registry.Count} 个键值，INI{(manifest.IniBackup.Length > 0 ? "已备份" : "不存在")}");

            Add(steps, "snapshot", "安装前快照", RdpStepOutcome.Ok,
                $"事务 {manifest.Id}；{manifest.Registry.Count} 个键值；"
                + (manifest.IniBackup.Length > 0 ? "INI 已备份" : "INI 尚不存在"));

            var installDir = before.InstallDirectory;
            Report(progress, 5, "复用已安装的组件");

            // ---- 6. 注册表事务 ----
            Report(progress, 6, "应用注册表变更");
            var registry = ApplyRegistry(manifest);

            // 「无需修改」也算通过，但**不算改动** —— 后面决定要不要重启服务靠这个区分
            var registryChanged = manifest.Registry.Any(d => !RdpRegistryService.Matches(d.Before, d.After));

            Add(steps, "registry", "注册表变更", registry.Ok ? RdpStepOutcome.Ok : RdpStepOutcome.Fail, registry.Message);

            // 账本写不进去：「系统已动过、但没留下恢复证据」。这时候再补偿就是**没有依据地**改系统，
            // 所以直接停手，并把话说到底（2026-10-26 检查记录 P0）。
            if (registry.LedgerError.Length > 0)
            {
                return Fail(steps, "系统已经改过，但事务账本写不进磁盘，已停止且未自动回滚：",
                    $"{registry.LedgerError}（{RdpTransactionStore.DirectoryFor(manifest.Id)}）。"
                    + "记账失败意味着无法可靠执行逆序补偿，所以这次没有自动恢复。"
                    + "请先检查磁盘空间与 %ProgramData% 权限，再把「查看诊断」的结果发出来核对当前状态。",
                    before, manifest.Id, blocker: RdpOperationBlocker.RecoveryStorage);
            }

            if (!registry.Ok)
            {
                var compensated = Compensate(manifest, steps);
                return Fail(steps, "注册表变更失败：", registry.Message, before, manifest.Id, compensated);
            }

            // ---- 7. 备份 INI + Update INI ----
            var iniUpdated = false;
            var iniFailure = "";
            // INI 拿不到的两种原因必须分开说：网络断了 / 社区还没适配当前版本。
            // 以前汇总里写「通常是上不了 GitHub 或这个系统版本还没被社区覆盖」，
            // 用户看完仍不知道自己属于哪一种（2026-11-07 反馈）。
            var iniNotAdapted = false;

            var iniPathNow = before.IniPath;
            var termsrvVersion = before.TermsrvVersion;

            if (!request.UpdateIni)
            {
                Report(progress, 7, "跳过 INI 更新");
                Add(steps, "ini", "更新 INI", RdpStepOutcome.Skipped, "本轮请求没有要求更新 INI。");
            }
            else if (!RdpIniUpdatePolicy.NeedsOnlineUpdate(before.IniState))
            {
                Report(progress, 7, "INI 已覆盖当前版本");
                Add(steps, "ini", "更新 INI", RdpStepOutcome.Skipped,
                    $"rdpwrap.ini 已含 [{termsrvVersion}] 段，无需在线更新。");
            }
            else
            {
                Report(progress, 7, "更新 INI");
                var acquired = await AcquireIniAsync(
                    manifest, installDir, iniPathNow, termsrvVersion,
                    request.ManualIniText, network, acceleration, steps, cancellationToken)
                    .ConfigureAwait(false);

                if (acquired.Unknown)
                {
                    // 结果不明：不能当成普通「注意」继续往下重启服务。
                    // 工具可能还在写 INI，重启后的检测与实际落盘时序会对不上（检查记录 P1）。
                    Add(steps, "ini", "更新 INI", RdpStepOutcome.Fail, acquired.Message);
                    RdpTransactionStore.AppendStep(manifest, "结论：INI 更新结果不明，事务保持未完成");
                    RdpTransactionStore.Save(manifest);

                    return Fail(steps, "INI 更新结果不明，流程停在这里：",
                        acquired.Message + "　没有强制结束它，事务保持「未完成」。"
                        + "等它自行结束后点「重新检测」；在此之前不要再点解锁或卸载。", before, manifest.Id);
                }

                if (acquired.Ok)
                {
                    iniUpdated = acquired.Changed;
                }
                else
                {
                    // 失败后必须再回读一次：取 INI 失败时我们已经尝试把好的那份换回来了
                    // （本轮备份 / 历史事务备份）。换回来的那份如果确实覆盖当前构建，
                    // 这一项就是**可用**的 —— 不能因为「-w 失败」就报成「INI 没能更新」，
                    // 否则界面会劝用户去手工找文件，而他机器上已经是对的了。
                    var afterIni = RdpReadOnlyDetector.Detect();

                    if (!RdpIniUpdatePolicy.NeedsOnlineUpdate(afterIni.IniState))
                    {
                        // 文件确实被换过 → 后面该重启服务
                        iniUpdated = true;

                        Add(steps, "ini", "更新 INI", RdpStepOutcome.Warn,
                            $"{acquired.Message}；已回读确认含 [{termsrvVersion}] 段。");
                    }
                    else
                    {
                        // 不再因为取不到 INI 就把整轮判死并回滚：组件已经装好了，
                        // 回滚等于让用户从头再下一遍、再装一遍（2026-10-26 真机就是这个后果，
                        // 还顺带弹了个 CnC 的错）。
                        // 取不到 INI 是「网络问题」或「没有适配」，两种都不是回滚能解决的，
                        // 交给最后的内置检测如实说 Support 未覆盖。原因分类往上带，
                        // 让汇总条只说一种，不再把两种揉成「通常是 A 或 B」。
                        iniFailure = acquired.Message + IniManualHint(installDir);
                        iniNotAdapted = acquired.NotAdapted;
                        Add(steps, "ini", "更新 INI", RdpStepOutcome.Warn, iniFailure);
                    }
                }
            }

            // ---- 8. 显式重启 TermService ----
            // 只有本轮**真的改过**注册表或 INI 才需要重启：什么都没改还去停一次服务，
            // 除了打断远程会话、清掉监听以外没有任何作用。
            if (request.RestartService && !registryChanged && !iniUpdated)
            {
                Report(progress, 8, "跳过服务重启");
                Add(steps, "service", "重启远程桌面服务", RdpStepOutcome.Skipped,
                    "本轮注册表与 INI 都没有变化，无需重启服务。");
            }
            else if (request.RestartService)
            {
                Report(progress, 8, "重启远程桌面服务");

                // 先落盘再动手：万一停到一半崩溃，账本里要已经写着「动过它」
                manifest.ServiceTouched = true;

                // 这条写不下去就不动服务：停启服务是有破坏性的动作（打断远程会话），
                // 事后必须能在账本里查到「谁停过它」（2026-10-26 检查记录 P0）
                if (!RdpTransactionStore.TrySaveCritical(manifest, out var serviceLedgerError))
                {
                    return Fail(steps, "事务账本写不进磁盘，已停止，没有动远程桌面服务：",
                        $"{serviceLedgerError}（{RdpTransactionStore.DirectoryFor(manifest.Id)}）。"
                        + "请检查磁盘空间与 %ProgramData% 权限后重试。", before, manifest.Id,
                        blocker: RdpOperationBlocker.RecoveryStorage);
                }

                var restart = RdpServiceControl.Restart(RdpServiceControl.TermServiceName);
                foreach (var service in restart.Touched)
                {
                    if (!manifest.ServicesTouched.Contains(service))
                    {
                        manifest.ServicesTouched.Add(service);
                    }
                }

                var restartOk = restart.CoreOk;
                var restartMessage = restart.Message;

                RdpTransactionStore.AppendStep(manifest, "重启服务：" + restartMessage);
                Add(steps, "service", "重启远程桌面服务", restartOk ? RdpStepOutcome.Ok : RdpStepOutcome.Fail, restartMessage);

                // 宿主起来了但依赖服务没起来：不算失败，但必须说出来（设备重定向会失效）
                if (restartOk && !restart.DependentsOk)
                {
                    Add(steps, "service-dependents", "依赖服务恢复", RdpStepOutcome.Warn,
                        "依赖服务未能恢复；设备/驱动器重定向可能失效，重启电脑可恢复。");
                }

                if (!restartOk)
                {
                    var compensated = Compensate(manifest, steps);
                    return Fail(steps, "重启远程桌面服务失败：", restartMessage, before, manifest.Id, compensated);
                }
            }
            else
            {
                Report(progress, 8, "跳过服务重启");
                Add(steps, "service", "重启远程桌面服务", RdpStepOutcome.Skipped, "本轮请求没有要求重启服务。");
            }

            // ---- 9. 内置检测收敛 ----
            Report(progress, 9, "内置检测");
            var final = RdpReadOnlyDetector.Detect();
            var finalOk = final.AllPass;
            Add(steps, "verify", "内置检测", finalOk ? RdpStepOutcome.Ok : RdpStepOutcome.Fail,
                $"Wrapper={RdpProbeText.WrapperLabel(final.WrapperState)}，"
                + $"Service={RdpProbeText.ServiceLabel(final.ServiceState)}，"
                + $"Listener={RdpProbeText.ListenerLabel(final.ListenerState)}，"
                + $"Support={RdpProbeText.SupportLabel(final.SupportState)}");

            // 监听器没起来是"还没生效"而不是"装坏了"：这类情况最常见的原因是
            // 系统刚更新过 termsrv.dll，正在跑的是旧映像，必须重启才能让钩子挂上。
            // 所以单独给一条明确、可执行的建议，别让用户去猜。
            var needsReboot = !finalOk
                              && final.WrapperState == RdpWrapperState.Installed
                              && final.ListenerState != RdpListenerState.Listening;

            if (needsReboot)
            {
                Add(steps, "reboot", "需要重启电脑", RdpStepOutcome.Warn,
                    "组件已安装，但还没有 RDP-Tcp 监听；请重启电脑后点「重新检测」。");
            }

            var nothingChanged = before.WrapperState == RdpWrapperState.Installed
                                 && !registryChanged && !iniUpdated;

            var summary = finalOk
                ? nothingChanged
                    ? "本机已经处于解锁状态，本轮没有需要改动的地方（注册表与 INI 都无需更新），服务也没有重启。"
                    : "成功，可以前往「设置 → 账户 → 其他用户」里添加新用户。添加完成后，在 Yomori 通道管理中保存该账户。"
                : iniFailure.Length > 0
                    ? iniNotAdapted
                        ? "没有适配：rdpwrap.ini 里没有当前系统版本的段。组件已装好，但远程桌面暂不可用；"
                          + "需等社区补上该版本，拿到配置段后点「指定 INI」粘贴即可，不需要重装。"
                        : "网络问题：rdpwrap.ini 下载失败。组件已装好，但 INI 没能更新，远程桌面暂不可用；"
                          + "检查网络或代理设置后重试，也可点「指定 INI」粘贴配置文本，不需要重装。"
                    : needsReboot
                        ? "解锁组件已安装，但远程桌面监听（RDP-Tcp）还没出现，所以现在还不能远程登录。"
                          + "请重启电脑，开机后再点「重新检测」——系统刚更新过时这一条尤其常见。"
                        : final.SupportState == RdpSupportState.NotSupported
                            ? "没有适配：本机 rdpwrap.ini 不含当前系统版本的段，远程桌面暂不可用。"
                              + "需等社区补上该版本，或点「指定 INI」粘贴配置段。详情见「查看诊断」。"
                            : "解锁流程已执行，但内置检测没有全部通过。逐项结果见下方诊断。";

            RdpTransactionStore.Finish(
                manifest,
                finalOk ? RdpTransactionStatus.Completed : RdpTransactionStatus.Failed,
                finalOk ? "" : RdpUnlockDiagnostics.FormatSummaryLine(final));

            Report(progress, 10, "完成");

            return new RdpOperationResult
            {
                Success = finalOk,
                Summary = summary,
                Detail = RdpUnlockDiagnostics.FormatDetail(final),
                Steps = steps,
                Final = final,
                TransactionId = manifest.Id,
            };
        }
    }

    private static async Task<RdpOperationResult> InstallBundledAsync(
        RdpUnlockSnapshot before,
        RdpUnlockRequest request,
        UpdateNetworkSettings network,
        List<RdpStepRecord> steps,
        IProgress<RdpProgressInfo>? progress,
        CancellationToken token, string? diagnosticId)
    {
        RdpTransactionManifest? transaction = null;
        try
        {
            if (!request.RestartService)
            {
                return Fail(steps, "启用随包组件需要重启远程桌面服务。", "", before);
            }

            Report(progress, 2, "校验随包 RDP Wrapper");
            var integrity = RdpSystemIntegrity.Check();
            if (integrity.IsStripped || before.TermsrvVersion.Length == 0
                || before.ServiceState is not (RdpServiceState.Running or RdpServiceState.Stopped))
            {
                return Fail(steps, "本机远程桌面组件无法启用：", string.Join("；", integrity.Reasons.Append(
                    $"termsrv.dll={before.TermsrvVersion}，服务={RdpProbeText.ServiceLabel(before.ServiceState)}")), before);
            }

            var original = RdpBundledWrapper.ReadNativeServiceDll();
            var policy = RdpRegistryService.ReadPolicyValue();
            if (policy.Kind != RdpRegistryKind.NotFound
                && (policy.Kind != RdpRegistryKind.Dword || policy.NumberValue != 0))
            {
                throw new InvalidOperationException("本机策略限制远程桌面连接。请先核对管理员下发的远程桌面策略。");
            }

            var package = RdpBundledWrapper.ReadPackage();
            Add(steps, "package", "校验随包组件", RdpStepOutcome.Ok, $"来源提交 {package.SourceSha}，SHA-256 {package.DllSha256}");

            transaction = RdpTransactionStore.Begin(RdpTransactionKind.Unlock, diagnosticId);
            if (!transaction.BackupAclVerified)
            {
                throw new IOException("无法保护 RDP 事务目录。");
            }

            Report(progress, 3, "检查当前 Windows 的 INI 配置");
            var ini = await AcquireBundledIniAsync(before, package.Ini, request, network, transaction, token)
                .ConfigureAwait(false);
            if (ini.Text.Length == 0)
            {
                Add(steps, "ini-required", "等待兼容的 INI", RdpStepOutcome.Fail, ini.Message);
                RdpTransactionStore.Finish(transaction, RdpTransactionStatus.Failed, ini.Message);
                return Fail(steps, "无法启用随包组件：", ini.Message, before, transaction.Id);
            }

            Add(steps, "ini", "检查当前 Windows 的 INI 配置", RdpStepOutcome.Ok, ini.Message);
            token.ThrowIfCancellationRequested();
            var current = RdpReadOnlyDetector.Detect();
            if (current.WrapperState != RdpWrapperState.NotInstalled || current.TermsrvVersion != before.TermsrvVersion
                || current.ServiceState != before.ServiceState || current.SessionCount != before.SessionCount
                || !RdpRegistryService.Matches(RdpBundledWrapper.ReadNativeServiceDll(), original))
            {
                throw new InvalidOperationException("INI 准备期间，本机服务、系统版本或会话发生变化，请重新确认后重试。");
            }

            var (dependents, dependentError) = RdpServiceControl.QueryRunningDependents(RdpServiceControl.TermServiceName);
            if (dependentError.Length > 0)
            {
                throw new InvalidOperationException(dependentError);
            }

            Report(progress, 4, "保存服务与注册表快照");
            foreach (var (key, name) in RdpRegistryService.Whitelist)
            {
                if (string.Equals(key, RdpRegistryService.PolicyKeyPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = RdpRegistryService.Read(key, name);
                transaction.Registry.Add(new RdpRegistryDelta { Before = value, After = value });
            }

            transaction.BundledServiceDllBefore = original;
            transaction.BundledDllSha256 = package.DllSha256;
            transaction.BundledServiceWasRunning = current.ServiceState == RdpServiceState.Running;
            transaction.ServicesTouched.AddRange(dependents);
            SaveBundledTransaction(transaction);

            Report(progress, 5, "部署随包组件");
            var deployed = RdpBundledWrapper.Stage(transaction, package, ini.Text);
            token.ThrowIfCancellationRequested();
            transaction.ServiceTouched = true;
            if (!RdpTransactionStore.TrySaveCritical(transaction, out var ledgerError))
            {
                transaction.ServiceTouched = false;
                throw new IOException(ledgerError);
            }

            Report(progress, 8, "应用配置并重启远程桌面服务");
            var (restart, error, invoked) = RdpServiceControl.RestartWithWork(RdpServiceControl.TermServiceName, () =>
            {
                var registry = ApplyRegistry(transaction);
                if (!registry.Ok || registry.LedgerError.Length > 0)
                {
                    throw new IOException(registry.Message + " " + registry.LedgerError);
                }

                RdpBundledWrapper.Activate(transaction);
            });
            Add(steps, "service", "重启远程桌面服务", restart.CoreOk && invoked && error is null
                ? RdpStepOutcome.Ok : RdpStepOutcome.Fail, restart.Message);
            if (!invoked || error is not null || !restart.CoreOk || !restart.DependentsOk)
            {
                throw new IOException(error?.Message ?? restart.Message);
            }

            Report(progress, 9, "回读 RDP 状态");
            var final = RdpReadOnlyDetector.Detect();
            if (!final.AllPass || !string.Equals(final.ServiceDllPath, deployed, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(RdpUnlockDiagnostics.FormatSummaryLine(final));
            }

            RdpBundledWrapper.VerifyLoadedDll(deployed);
            Add(steps, "verify", "检查服务加载", RdpStepOutcome.Ok, deployed);
            RecordBundledDeployment(steps, transaction, final, package.DllSha256);

            transaction.InstalledByUs = true;
            SaveBundledTransaction(transaction);
            RdpTransactionStore.Finish(transaction, RdpTransactionStatus.Completed);
            Report(progress, 10, "完成");
            return new RdpOperationResult
            {
                Success = true,
                Summary = "已启用随包 RDP Wrapper。请使用目标账户重新连接并验证远程桌面。",
                Detail = RdpUnlockDiagnostics.FormatDetail(final),
                Steps = steps,
                Final = final,
                TransactionId = transaction.Id,
            };
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested || ex is not OperationCanceledException)
                FailureLog.Write("rdp-service.operation-failed", ex, correlation: diagnosticId,
                    level: FailureLog.Level.Warning, localOnly: true);
            var restored = false;
            if (transaction is not null)
            {
                if (transaction.BundledServiceDllBefore is not null)
                {
                    var result = RdpBundledWrapper.Restore(transaction);
                    restored = result.Ok;
                    Add(steps, "restore", "恢复远程桌面服务", restored ? RdpStepOutcome.Ok : RdpStepOutcome.Fail, result.Message);
                }

                var status = restored ? RdpTransactionStatus.Compensated : transaction.ServiceTouched
                    ? RdpTransactionStatus.CompensationFailed : RdpTransactionStatus.Failed;
                RdpTransactionStore.Finish(transaction, status, ex.Message);
            }

            Add(steps, "bundled-install", "启用随包 RDP Wrapper", RdpStepOutcome.Fail, ex.Message);
            return Fail(steps, "启用未完成：", ex.Message, RdpReadOnlyDetector.Detect(), transaction?.Id ?? "", restored);
        }
    }

    private static async Task<(string Text, string Message)> AcquireBundledIniAsync(
        RdpUnlockSnapshot before, string bundledIni, RdpUnlockRequest request, UpdateNetworkSettings network,
        RdpTransactionManifest transaction, CancellationToken token)
    {
        var version = before.TermsrvVersion;
        bool Covers(string value) => value.Contains("[Main]", StringComparison.Ordinal)
            && value.Contains("[PatchCodes]", StringComparison.Ordinal)
            && RdpReadOnlyDetector.AnalyzeIni(value, version, is64BitProcess: true).StrictSectionMatch;

        var correlation = RdpTransactionStore.TransactionCorrelation(transaction.Id);
        var existing = ReadText(before.IniPath, correlation);
        if (request.ManualIniText.Length > 0)
        {
            var validation = RdpIniMerge.ValidateSubmitted(request.ManualIniText, version);
            if (!validation.Ok)
            {
                FailureLog.Write("rdp-unlock.bundled-ini-invalid-submission", correlation: correlation, level: FailureLog.Level.Warning);
                return ("", validation.Message);
            }

            var merge = RdpIniMerge.Merge(existing.Length > 0 ? existing : bundledIni, request.ManualIniText);
            if (merge.Ok && Covers(merge.MergedText)) return (merge.MergedText, $"提交的配置已覆盖 [{version}]。");

            FailureLog.Write("rdp-unlock.bundled-ini-invalid-merge", correlation: correlation, level: FailureLog.Level.Warning);
            return ("", $"请提交覆盖 [{version}] 的完整 INI 或对应配置段。{merge.Message}");
        }

        if (Covers(existing)) return (existing, $"使用本机已有的 [{version}] 配置。");
        if (Covers(bundledIni)) return (bundledIni, $"使用随包的 [{version}] 配置。");
        if (!request.UpdateIni)
        {
            FailureLog.Write("rdp-unlock.bundled-ini-no-matching-section", correlation: correlation, level: FailureLog.Level.Warning);
            return ("", $"本机和随包 INI 均缺少 [{version}] 配置。");
        }

        var staging = Path.Combine(RdpTransactionStore.DirectoryFor(transaction.Id), "candidate.ini");
        var (ok, message, notAdapted) = await DownloadIniAsync(transaction, staging, version, network, RdpAccelerationSettings.Disabled, token)
            .ConfigureAwait(false);
        var text = ok ? ReadText(staging, correlation, reportMissing: true) : "";
        TryDeleteFile(staging, correlation);
        if (Covers(text)) return (text, $"已同步 [{version}] 配置。{message}");

        if (ok) FailureLog.Write("rdp-unlock.bundled-ini-candidate-rejected", correlation: correlation, level: FailureLog.Level.Warning);
        return ok || notAdapted
            ? ("", $"在线 INI 缺少适用于本机的 [{version}] 配置。请补充匹配版本的 INI。")
            : ("", $"本机和随包 INI 均缺少 [{version}]，在线同步失败。{message}");
    }

    private static async Task<RdpOperationResult> RefreshBundledIniAsync(
        RdpUnlockSnapshot before, RdpUnlockRequest request, UpdateNetworkSettings network,
        List<RdpStepRecord> steps, IProgress<RdpProgressInfo>? progress, CancellationToken token, string? diagnosticId)
    {
        RdpTransactionManifest? transaction = null;
        try
        {
            var installation = RdpBundledWrapper.FindInstallation(before.ServiceDllPath);
            var dll = RdpBundledWrapper.VerifyInstalledDll(installation);
            Add(steps, "package", "检查已部署组件", RdpStepOutcome.Ok, $"{dll}，SHA-256 {installation.BundledDllSha256}");

            if (before.AllPass && request.ManualIniText.Length == 0)
            {
                RdpBundledWrapper.VerifyLoadedDll(dll);
                return BundledIniResult(before, "现有配置已覆盖当前 Windows 版本。请连接目标账户验证登录。", steps, "");
            }

            if (!request.RestartService)
            {
                return Fail(steps, "更新配置需要重启远程桌面服务。", "", before);
            }

            if (before.TermsrvVersion.Length == 0 || before.ServiceState is not (RdpServiceState.Running or RdpServiceState.Stopped))
            {
                return Fail(steps, "无法更新 INI：", "没有读到系统版本或稳定的远程桌面服务状态。", before);
            }

            transaction = RdpTransactionStore.Begin(RdpTransactionKind.BundledIniUpdate, diagnosticId);
            if (!transaction.BackupAclVerified)
            {
                throw new IOException("无法保护 INI 事务目录。");
            }

            Report(progress, 3, "校验当前 Windows 的 INI 配置");
            var ini = await AcquireBundledIniAsync(before, RdpBundledWrapper.ReadPackage().Ini, request, network, transaction, token)
                .ConfigureAwait(false);
            if (ini.Text.Length == 0)
            {
                Add(steps, "ini-required", "等待兼容的 INI", RdpStepOutcome.Fail, ini.Message);
                RdpTransactionStore.Finish(transaction, RdpTransactionStatus.Failed, ini.Message);
                return Fail(steps, "无法更新 INI：", ini.Message, before, transaction.Id);
            }

            token.ThrowIfCancellationRequested();
            var current = RdpReadOnlyDetector.Detect();
            if (!string.Equals(current.ServiceDllPath, dll, StringComparison.OrdinalIgnoreCase)
                || current.TermsrvVersion != before.TermsrvVersion || current.ServiceState != before.ServiceState
                || current.SessionCount != before.SessionCount)
            {
                throw new InvalidOperationException("INI 准备期间，本机服务、系统版本或会话发生变化。请重新确认后重试。");
            }

            var (dependents, dependentError) = RdpServiceControl.QueryRunningDependents(RdpServiceControl.TermServiceName);
            if (dependentError.Length > 0)
            {
                throw new IOException(dependentError);
            }

            transaction.IniSourcePath = current.IniPath;
            if (File.Exists(current.IniPath))
            {
                transaction.IniBackup = RdpTransactionStore.BackupIni(transaction.Id, current.IniPath);
                if (transaction.IniBackup.Length == 0)
                {
                    throw new IOException("无法备份当前 INI。");
                }
            }

            transaction.BundledInstallationId = installation.Id;
            transaction.BundledServiceDllBefore = installation.BundledServiceDllBefore;
            transaction.BundledServiceWasRunning = current.ServiceState == RdpServiceState.Running;
            transaction.BundledIniAfterSha256 = RdpBundledWrapper.HashIni(ini.Text);
            transaction.ServicesTouched.AddRange(dependents);
            transaction.ServiceTouched = true;
            if (!RdpTransactionStore.TrySaveCritical(transaction, out var ledgerError))
            {
                transaction.ServiceTouched = false;
                throw new IOException(ledgerError);
            }

            Report(progress, 8, "应用 INI 并重启远程桌面服务");
            var (restart, error, invoked) = RdpServiceControl.RestartWithWork(RdpServiceControl.TermServiceName,
                () => RdpBundledWrapper.WriteIni(transaction, ini.Text));
            var final = RdpReadOnlyDetector.Detect();
            if (!invoked || error is not null || !restart.CoreOk || !restart.DependentsOk || !final.AllPass
                || !string.Equals(final.ServiceDllPath, dll, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException(error?.Message ?? $"{restart.Message}；{RdpUnlockDiagnostics.FormatSummaryLine(final)}");
            }

            RdpBundledWrapper.VerifyLoadedDll(dll);

            Add(steps, "ini", "已应用 INI", RdpStepOutcome.Ok, ini.Message);
            RecordBundledDeployment(steps, transaction, final, installation.BundledDllSha256);
            RdpTransactionStore.Finish(transaction, RdpTransactionStatus.Completed);
            Report(progress, 10, "完成");
            return BundledIniResult(final, "已应用 INI 并恢复远程桌面监听。请重新连接验证。", steps, transaction.Id);
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested || ex is not OperationCanceledException)
                FailureLog.Write("rdp-service.config-update-failed", ex, correlation: diagnosticId,
                    level: FailureLog.Level.Warning, localOnly: true);
            var restored = false;
            if (transaction is { ServiceTouched: true })
            {
                var result = RdpBundledWrapper.RestoreIni(transaction);
                restored = result.Ok;
                Add(steps, "restore-ini", "恢复原 INI", restored ? RdpStepOutcome.Ok : RdpStepOutcome.Fail, result.Message);
            }

            if (transaction is not null)
            {
                var status = restored ? RdpTransactionStatus.Compensated : transaction.ServiceTouched
                    ? RdpTransactionStatus.CompensationFailed : RdpTransactionStatus.Failed;
                RdpTransactionStore.Finish(transaction, status, ex.Message);
            }

            Add(steps, "bundled-install", "更新随包 RDP Wrapper 配置", RdpStepOutcome.Fail, ex.Message);
            return Fail(steps, "配置更新未完成：", ex.Message, RdpReadOnlyDetector.Detect(), transaction?.Id ?? "", restored);
        }
    }

    private static void RecordBundledDeployment(List<RdpStepRecord> steps, RdpTransactionManifest transaction,
        RdpUnlockSnapshot snapshot, string dllSha256)
    {
        var iniSha256 = RdpTransactionStore.Sha256File(snapshot.IniPath);
        var detail = $"Yomori {UpdateService.CurrentVersion}，termsrv.dll {snapshot.TermsrvVersion}，"
            + $"组件 SHA-256 {dllSha256}，落盘 INI SHA-256 {(iniSha256.Length > 0 ? iniSha256 : "无法读取")}。";
        Add(steps, "deployment-files", "记录部署文件版本", iniSha256.Length > 0 ? RdpStepOutcome.Ok : RdpStepOutcome.Warn, detail);
        RdpTransactionStore.AppendStep(transaction, detail);
    }

    private static RdpOperationResult BundledIniResult(RdpUnlockSnapshot final, string summary,
        List<RdpStepRecord> steps, string transactionId) => new()
    {
        Success = true,
        Summary = summary,
        Detail = RdpUnlockDiagnostics.FormatDetail(final),
        Steps = steps,
        Final = final,
        TransactionId = transactionId,
    };

    private static void SaveBundledTransaction(RdpTransactionManifest transaction)
    {
        if (!RdpTransactionStore.TrySaveCritical(transaction, out var error))
        {
            throw new IOException("无法保存 RDP Wrapper 事务：" + error);
        }
    }

    /// <summary>独立还原注册表。</summary>
    /// <remarks>
    /// 这是**只恢复注册表**，不等于卸载组件：不动 INI、不动组成员、不删账户与凭据。
    /// 也不顺手卸载 Wrapper —— 若恢复范围里含服务接管键且 Wrapper 仍在加载，先拦住，
    /// 否则会得到一个"服务指向原版 dll 但 Wrapper 还挂着"的畸形状态。
    /// </remarks>
    public static Task<RdpOperationResult> RestoreRegistryAsync(
        string? transactionId,
        IProgress<RdpProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        // 整段是阻塞调用（注册表读写 + SCM 停启，最长两轮 45 秒等待），必须离开 UI 线程。
        // 写成 async 却不 await 只会把阻塞留在调用线程上（编译器 CS1998 就是在提示这个）。
        Task.Run(() => RestoreRegistryCore(transactionId, progress, cancellationToken), cancellationToken);

    private static RdpOperationResult RestoreRegistryCore(
        string? transactionId,
        IProgress<RdpProgressInfo>? progress,
        CancellationToken cancellationToken)
    {
        var steps = new List<RdpStepRecord>();

        if (!RdpOperationLock.TryAcquire(LockTimeout, out var lease, out var lockReason))
        {
            return Fail(steps, "无法开始：", lockReason);
        }

        using (lease)
        {
            var id = transactionId;

            if (string.IsNullOrWhiteSpace(id))
            {
                var catalog = RdpTransactionStore.ReadCatalog();
                var baseline = catalog.FirstBaseline;
                if (baseline is null)
                {
                    return Fail(steps, "没有可用的注册表备份：",
                        catalog.Failed == 0 ? "未找到含注册表快照的基线。"
                            : $"备份账本读取不完整，未找到可读的基线。诊断编号 {catalog.Correlation}。");
                }

                id = baseline.Id;
            }

            var manifest = RdpTransactionStore.Load(id!);
            if (manifest is null)
            {
                return Fail(steps, "找不到这份备份：", $"事务 {id} 的账本不存在或已损坏。");
            }

            if (manifest.Registry.Count == 0)
            {
                return Fail(steps, "这份备份里没有注册表快照：", $"事务 {manifest.Id}。");
            }

            var before = RdpReadOnlyDetector.Detect();

            // Wrapper 还在加载时，涉及服务接管键的恢复会撕裂系统。本轮白名单里没有服务接管键，
            // 但这条判断留着 —— 以后扩白名单时它会拦住"先还原再卸载"的错误顺序。
            if (before.WrapperState == RdpWrapperState.Installed && ManifestTouchesServiceDll(manifest))
            {
                return Fail(steps, "请先卸载 RDP 解锁：",
                    "这份备份包含服务接管键，而 Wrapper 仍在加载。先「卸载 RDP 解锁」，再还原注册表。", before);
            }

            Report(progress, 1, "检查备份与冲突");
            RdpTransactionManifest restoreTx;

            try
            {
                restoreTx = RdpTransactionStore.Begin(RdpTransactionKind.RegistryRestore, lease?.DiagnosticId);
            }
            catch (Exception ex)
            {
                FailureLog.Write("rdp-service.restore-journal", ex, level: FailureLog.Level.Warning, localOnly: true);
                // 不记账就不恢复：否则"已恢复但查不到记录"，之后的一致性检查全部失真
                return Fail(steps, "无法创建事务账本，未做任何修改：",
                    $"{ex.GetType().Name}: {ex.Message}", before);
            }

            // 同解锁流程：做不到「备份只有管理员能写」就不开始改系统（检查记录 P2）
            if (!restoreTx.BackupAclVerified)
            {
                RdpTransactionStore.Finish(restoreTx, RdpTransactionStatus.Failed, "备份目录权限未能收紧");
                return Fail(steps, "备份目录的权限没能收紧，未做任何修改：",
                    $"无法确认 {RdpTransactionStore.DirectoryFor(restoreTx.Id)} 只有管理员与 SYSTEM 可写。"
                    + "请确认 %ProgramData%\\Yomori 的权限没被放宽，或以管理员身份重试。",
                    before, restoreTx.Id);
            }

            var correlation = RdpTransactionStore.TransactionCorrelation(restoreTx.Id);
            var written = 0;
            var restored = 0;
            var conflicts = 0;

            foreach (var delta in manifest.Registry)
            {
                cancellationToken.ThrowIfCancellationRequested();

                RdpRegistryValueState current;
                try
                {
                    current = RdpRegistryService.Read(delta.Before.KeyPath, delta.Before.Name, correlation);
                }
                catch (Exception ex)
                {
                    FailureLog.Write("rdp-service.restore-read", ex, level: FailureLog.Level.Warning, localOnly: true);
                    Add(steps, "read", "读取当前值", RdpStepOutcome.Fail,
                        $"{delta.Label}：{ex.GetType().Name}: {ex.Message}");
                    continue;
                }

                if (!RdpRegistryService.HasConflict(delta.Before, current))
                {
                    Add(steps, "skip", delta.Before.Name, RdpStepOutcome.Skipped, "已是备份中的值");
                    continue;
                }

                // 冲突：备份的原值、本轮目标值、当前值三者不同 —— 说明期间有人改过第三值
                if (!RdpRegistryService.Matches(delta.After, current)
                    && !RdpRegistryService.Matches(delta.Before, current))
                {
                    conflicts++;
                    Add(steps, "conflict", delta.Before.Name, RdpStepOutcome.Warn,
                        $"原值 {delta.Before.ToDisplay()}，当前 {current.ToDisplay()}；已被第三方改动，未覆盖");
                    restoreTx.Registry.Add(new RdpRegistryDelta
                    {
                        Before = current,
                        After = delta.Before,
                        Conflict = true,
                        Note = "已存在第三方改动，未覆盖",
                    });
                    continue;
                }

                var (writeOk, writeError) = RdpRegistryService.Write(delta.Before, correlation);
                if (!writeOk)
                {
                    Add(steps, "write", delta.Before.Name, RdpStepOutcome.Fail, writeError);
                    restoreTx.Registry.Add(new RdpRegistryDelta
                    {
                        Before = current, After = delta.Before, Note = "写入失败：" + writeError,
                    });
                    continue;
                }

                written++;
                var entry = new RdpRegistryDelta
                {
                    Before = current,
                    After = delta.Before,
                    Applied = true,
                };
                restoreTx.Registry.Add(entry);

                try
                {
                    var readBack = RdpRegistryService.Read(delta.Before.KeyPath, delta.Before.Name, correlation);
                    entry.Verified = RdpRegistryService.Matches(delta.Before, readBack);
                    entry.ReadBack = readBack.ToDisplay();
                    if (entry.Verified) restored++;
                    else FailureLog.Write("rdp-registry.restore-readback-mismatch", correlation: correlation);
                    Add(steps, "restore", delta.Before.Name, entry.Verified ? RdpStepOutcome.Ok : RdpStepOutcome.Fail,
                        entry.Verified ? $"已恢复为 {delta.Before.ToDisplay()}"
                            : $"回读不符：期望 {delta.Before.ToDisplay()}，实际 {entry.ReadBack}");
                }
                catch (Exception error)
                {
                    FailureLog.Write("rdp-registry.restore-readback", error, correlation);
                    entry.Note = "写入成功，回读失败。";
                    Add(steps, "readback", delta.Before.Name, RdpStepOutcome.Fail,
                        $"已写入，但无法确认实际值。诊断编号 {correlation}。");
                }

                // 每写一项就落盘：崩溃后要能看出「恢复到哪一个值了」
                if (!RdpTransactionStore.TrySaveCritical(restoreTx, out var restoreLedgerError))
                {
                    return Fail(steps, "系统已经改过，但事务账本写不进磁盘，已停止：",
                        $"{restoreLedgerError}（{RdpTransactionStore.DirectoryFor(restoreTx.Id)}）。"
                        + "请检查磁盘空间与 %ProgramData% 权限后重新点「还原注册表」。",
                        before, restoreTx.Id);
                }
            }

            RdpTransactionStore.AppendStep(restoreTx, $"从 {manifest.Id} 写入 {written} 个值，确认恢复 {restored} 个，冲突 {conflicts} 个");

            // 需要服务重新加载时提示并按受控流程重启（计划书 5.3 第 5 条）
            var serviceOk = true;
            if (written > 0)
            {
                Report(progress, 2, "重启远程桌面服务");
                var restart = RdpServiceControl.Restart(RdpServiceControl.TermServiceName);
                serviceOk = restart.CoreOk;

                // 重启失败是**失败**，不是「注意」：注册表改完了但服务没重新加载，
                // 用户看到的仍然是旧行为，界面却显示绿色完成（2026-10-26 检查记录 P0）。
                Add(steps, "service", "重启远程桌面服务",
                    serviceOk ? RdpStepOutcome.Ok : RdpStepOutcome.Fail,
                    serviceOk ? restart.Message : restart.Message + "　改动要等服务重新启动后才生效。");

                if (serviceOk && !restart.DependentsOk)
                {
                    Add(steps, "service-dependents", "依赖服务恢复", RdpStepOutcome.Warn,
                        "依赖服务未能恢复；设备/驱动器重定向可能失效，重启电脑可恢复。");
                }
            }

            var final = RdpReadOnlyDetector.Detect();
            var stepFailed = steps.Exists(s => s.Outcome == RdpStepOutcome.Fail);

            // 成功条件不能只看「有没有红」，还要看结果本身：没覆盖掉的冲突、
            // 没重启成功的服务，都是「部分恢复」，不是成功（2026-10-26 检查记录 P0）。
            var success = !stepFailed && conflicts == 0 && serviceOk;

            var problems = new List<string>();
            if (conflicts > 0)
            {
                problems.Add($"{conflicts} 项因第三方改动未覆盖（原值未恢复）");
            }

            if (!serviceOk)
            {
                problems.Add("TermService 重启失败，改动尚未生效");
            }

            if (stepFailed)
            {
                problems.Add("有读取、写入或回读失败项，详见步骤");
            }

            Add(steps, "result", "恢复结果",
                success ? RdpStepOutcome.Ok : RdpStepOutcome.Fail,
                success
                    ? $"已恢复 {restored} 项，没有遗留项。"
                    : $"部分恢复：已恢复 {restored} 项；{string.Join("；", problems)}。");

            RdpTransactionStore.Finish(
                restoreTx,
                success ? RdpTransactionStatus.Completed : RdpTransactionStatus.Failed,
                success ? "" : "部分恢复：" + string.Join("；", problems));

            var summary = !success
                ? $"注册表还原未完成，已确认恢复 {restored} 项。{string.Join("；", problems)}。事务 {restoreTx.Id}。"
                : restored == 0 ? "可核对的注册表值均已与备份一致。"
                    : $"已确认恢复 {restored} 项注册表值。事务 {restoreTx.Id}。";

            return new RdpOperationResult
            {
                Success = success,
                Summary = summary,
                Detail = RdpUnlockDiagnostics.FormatDetail(final),
                Steps = steps,
                Final = final,
                TransactionId = restoreTx.Id,
            };
        }
    }

    // ==================== 内部步骤 ====================

    /// <summary>
    /// 逐项应用注册表变更，**每一项都先落盘再写系统、写完立刻落盘回读结果**。
    /// </summary>
    /// <remarks>
    /// 为什么不是「全部写完后统一保存」：进程在「值已写入、账本还没更新」之间崩溃时，
    /// 磁盘上的账本仍然写着 <c>After == Before</c>，恢复端就完全看不出这个值被改过
    /// （2026-10-26 检查记录 P1）。
    /// </remarks>
    private static RegistryApplyOutcome ApplyRegistry(RdpTransactionManifest manifest)
    {
        var notes = new List<string>();
        var allOk = true;

        // 策略键里的远程桌面开关只报告不写：把值写进 Policies 等于替管理员下策略。
        // 但 fSingleSessionPerUser 是例外，理由见下面的逐项处理。
        var policy = RdpRegistryService.ReadPolicyValue();
        if (policy.Kind != RdpRegistryKind.NotFound)
        {
            notes.Add($"策略键里的远程桌面开关已存在（{policy.ToDisplay()}），未改动。");
        }

        foreach (var delta in manifest.Registry)
        {
            var name = delta.Before.Name;
            var isPolicyKey = delta.Before.KeyPath.StartsWith(
                RdpRegistryService.PolicyKeyPath, StringComparison.OrdinalIgnoreCase);

            // ---------------- 目标值 ----------------
            //
            // fDenyTSConnections → 0（允许远程桌面），只在非策略键上写。
            // fSingleSessionPerUser → 1（同账户单会话）。
            //   本机键：一律写 1。
            //   策略键：**只在它已经有值时才写** —— 有值就说明有东西（RDP Wrapper 的安装脚本、
            //   或域策略）在用 0 覆盖本机键，不把它改成 1 就等于没改。不存在时不去"创建"策略，
            //   否则就成了替管理员下策略。
            int? targetValue = null;

            if (name.Equals("fDenyTSConnections", StringComparison.OrdinalIgnoreCase))
            {
                if (isPolicyKey)
                {
                    continue;
                }

                targetValue = 0;
            }
            else if (name.Equals("fSingleSessionPerUser", StringComparison.OrdinalIgnoreCase))
            {
                if (isPolicyKey && delta.Before.Kind == RdpRegistryKind.NotFound)
                {
                    notes.Add("策略键里没有 fSingleSessionPerUser，未新建（本机键写入即生效）。");
                    continue;
                }

                targetValue = 1;
            }
            else
            {
                continue;
            }

            var target = new RdpRegistryValueState
            {
                KeyPath = delta.Before.KeyPath,
                Name = delta.Before.Name,
                Kind = RdpRegistryKind.Dword,
                NumberValue = targetValue.Value,
            };

            delta.After = target;

            if (RdpRegistryService.Matches(delta.Before, target))
            {
                notes.Add($"{delta.Label} 已是 DWORD {targetValue.Value}，无需修改。");
                delta.Applied = true;
                delta.Verified = true;
                continue;
            }

            // ⚠️ 写入**之前**先把目标值落盘（2026-10-26 检查记录 P1）：
            // 只有 Before 的账本在崩溃后无法判断「这个值到底写没写过」，
            // 所谓「逆序补偿」也就失去了依据。
            if (!RdpTransactionStore.TrySaveCritical(manifest, out var ledgerErrorBeforeWrite))
            {
                return new RegistryApplyOutcome(
                    false, $"{delta.Label} 未写入：账本写不进磁盘", ledgerErrorBeforeWrite);
            }

            var correlation = RdpTransactionStore.TransactionCorrelation(manifest.Id);
            var (ok, error) = RdpRegistryService.Write(target, correlation);
            if (!ok)
            {
                allOk = false;
                delta.Note = "写入失败：" + error;
                notes.Add($"{delta.Label} 写入失败：{error}");
                continue;
            }

            delta.Applied = true;
            try
            {
                var readBack = RdpRegistryService.Read(target.KeyPath, target.Name, correlation);
                delta.Verified = RdpRegistryService.Matches(target, readBack);
                delta.ReadBack = readBack.ToDisplay();
            }
            catch (Exception readError)
            {
                delta.Note = "写入成功，回读失败。";
                FailureLog.Write("rdp-registry.apply-readback", readError, correlation);
                RdpTransactionStore.TrySaveCritical(manifest, out var readbackLedgerError);
                return new RegistryApplyOutcome(false, $"{delta.Label} 已写入，但无法回读。诊断编号 {correlation}。",
                    readbackLedgerError);
            }

            // 写入后立刻落盘「已应用 / 是否验证 / 回读到的值」
            if (!RdpTransactionStore.TrySaveCritical(manifest, out var ledgerErrorAfterWrite))
            {
                return new RegistryApplyOutcome(
                    false,
                    $"{delta.Label} 已写入（回读 {(delta.Verified ? "相符" : "不符")}），但账本写不进磁盘",
                    ledgerErrorAfterWrite);
            }

            if (!delta.Verified)
            {
                allOk = false;
                FailureLog.Write("rdp-registry.apply-readback-mismatch", correlation: correlation);
                notes.Add($"{delta.Label} 回读不符：{delta.ReadBack}");
                continue;
            }

            notes.Add($"{delta.Before.Name} 已改为 DWORD {targetValue.Value}（原 {delta.Before.ToDisplay()}）" +
                      (isPolicyKey ? "（策略键：若该值由域策略下发，会在下次策略刷新时被改回）" : string.Empty) + "。");
        }

        // 「无需修改」的项也要把 After 落到盘上：账本要能解释本轮到底想改什么
        if (!RdpTransactionStore.TrySaveCritical(manifest, out var ledgerErrorAtEnd))
        {
            return new RegistryApplyOutcome(allOk, string.Join("；", notes), ledgerErrorAtEnd);
        }

        return new RegistryApplyOutcome(allOk, string.Join("；", notes), "");
    }

    /// <summary>注册表应用结果。<see cref="LedgerError"/> 非空表示账本写不进去，调用方必须停手。</summary>
    private readonly record struct RegistryApplyOutcome(bool Ok, string Message, string LedgerError);

    /// <summary>
    /// 取一份能覆盖当前构建的 INI：用户提交的补丁段 → 程序走设置里的代理自己下载 → <c>RDPWInst.exe -w</c>。
    /// </summary>
    /// <remarks>
    /// <para><b>为什么中间那条是新增的</b>：<c>-w</c> 用 RDPWInst 自己的 WinInet，只认系统代理，
    /// 不认本程序设置里的自定义代理。用户把代理配在 Yomori 里、系统代理空着的时候，
    /// 前面几步（查发布、下安装器）都能走通，唯独 INI 这一步必然失败 ——
    /// 表现就是「组件装好了，但远程桌面还是用不了」。2026-10-29 按用户要求补上这条路。</para>
    /// <para>第一路从「选本地 ini 文件」改成了「粘贴补丁段文本」（2026-11-07）：文本按段名合并进
    /// 本机 rdpwrap.ini，不整份替换。安装器会无条件覆盖 ini，所以这里再合并一次兜底。</para>
    /// <para>顺序也变了：先自己下。<c>-w</c> 只作回退 —— 它在系统代理可用、本程序代理没配的机器上仍有效，
    /// 而且它还会顺带用内置样本兜底（虽然那份样本往往不含当前构建，回读校验会识破）。</para>
    /// <para>三条路都失败也不让整轮失败：组件已经装好了，回滚只会让人从头再来一遍。
    /// 所以调用方把失败降成「注意」，交给最后的内置检测说清「Support 未覆盖」。</para>
    /// </remarks>
    private static async Task<IniAcquisition> AcquireIniAsync(
        RdpTransactionManifest manifest,
        string installDir,
        string iniPath,
        string version,
        string manualIniText,
        UpdateNetworkSettings network,
        RdpAccelerationSettings acceleration,
        List<RdpStepRecord> steps,
        CancellationToken cancellationToken)
    {
        if (iniPath.Length == 0)
        {
            return new IniAcquisition(false, "找不到 rdpwrap.ini 的位置：安装目录未知。", false, false);
        }

        var failures = new List<string>();

        // ---- 1. 界面粘贴的补丁段 ----
        if (manualIniText.Length > 0)
        {
            var (ok, message) = ApplyIniTextToPath(manifest, iniPath, manualIniText, version);
            if (ok)
            {
                Add(steps, "ini-manual", "合并提交配置", RdpStepOutcome.Ok, message);
                return new IniAcquisition(true, message, true, false);
            }

            failures.Add("提交的 INI 配置不可用：" + message);
            Add(steps, "ini-manual", "合并提交配置", RdpStepOutcome.Warn, message);
        }

        // ---- 2. 程序自己下载（走设置里的代理，与「检查更新」同一套语义）----
        var online = await DownloadIniAsync(manifest, iniPath, version, network, acceleration, cancellationToken)
            .ConfigureAwait(false);

        if (online.Ok)
        {
            return new IniAcquisition(true, online.Message, true, false);
        }

        failures.Add(online.Message);
        Add(steps, "ini-online", "在线下载 INI", RdpStepOutcome.Warn, online.Message);
        var notAdapted = online.NotAdapted;

        // ---- 3. 回退给 RDPWInst -w ----
        // 先看工具在不在：上游 Release 安装器不带 RDPWInst.exe，
        // 在这种机器上这条路根本不存在，直接说清楚，别让用户等一个必然的失败。
        if (!File.Exists(Path.Combine(installDir, "RDPWInst.exe")))
        {
            failures.Add("安装目录里没有 RDPWInst.exe —— 上游的 Release 安装器不带这个控制台工具，"
                         + "所以在这里没法用工具在线更新 INI（CnC 的「Update ini」按钮同样会报 not found）。");
            return new IniAcquisition(false, string.Join("；", failures), false, false, notAdapted);
        }

        var update = await UpdateIniAsync(manifest, installDir, version, steps, cancellationToken)
            .ConfigureAwait(false);
        if (update.Ok)
        {
            return new IniAcquisition(true, update.Message, true, false, notAdapted);
        }

        failures.Add(update.Message);
        return new IniAcquisition(false, string.Join("；", failures), false, update.Unknown,
            notAdapted || update.NotAdapted);
    }

    /// <summary>
    /// 按加速设置轮换 INI 来源，取一份能覆盖当前构建的配置并写入。
    /// </summary>
    /// <remarks>
    /// <para>启用加速时首选 jsDelivr CDN（上游 INI 的纯文本镜像），其后是 raw 的反代候选，
    /// 官方直连恒为最后一项；未启用时只走官方 raw，保持原有行为。</para>
    /// <para>落盘前先下到事务目录里，写成 <c>.download</c> 后缀 —— 半截的 INI 被替换上去会让
    /// TermService 加载失败，比没有更糟；<see cref="WriteIni"/> 内部还会再做一次原子替换。</para>
    /// <para>校验只做内容判据：得像 INI（<c>[Main]</c> / <c>Updated=</c>），且含 <c>[当前构建号]</c> 段。
    /// 上游这份文件没有签名与摘要可比，INI 又是滚动更新的，所以<b>不设固定哈希</b>（D3）。
    /// 这话要如实写进步骤说明，不能让它看起来像「验过发布者」。</para>
    /// </remarks>
    private static async Task<(bool Ok, string Message, bool NotAdapted)> DownloadIniAsync(
        RdpTransactionManifest manifest,
        string iniPath,
        string version,
        UpdateNetworkSettings network,
        RdpAccelerationSettings acceleration,
        CancellationToken cancellationToken)
    {
        var stagingPath = Path.Combine(
            RdpTransactionStore.DirectoryFor(manifest.Id),
            "rdpwrap.ini" + RdpToolDownloader.PartialExtension);

        var correlation = RdpTransactionStore.TransactionCorrelation(manifest.Id) ?? Guid.NewGuid().ToString("N")[..12];
        var attempt = 0;
        var failures = new List<string>();
        // 只要有一条路径真的下到了像 INI 的内容、却没有当前构建号的段，
        // 就是「社区还没适配」，与网络通不通无关。
        var notAdapted = false;

        try
        {
            foreach (var candidate in RdpAcceleration.IniCandidates(IniDownloadUrl, acceleration))
            {
                cancellationToken.ThrowIfCancellationRequested();
                attempt++;
                TryDeleteFile(stagingPath, correlation);
                var sourceKind = candidate.Accelerated ? 2 : candidate.Url == RdpAcceleration.IniCdnUrl ? 1 : 3;
                FailureLog.Write("rdp-unlock.ini-source-attempt", correlation: correlation, code: sourceKind, observations: attempt,
                    level: FailureLog.Level.Info);

                var (downloaded, message) = await UpdateService
                    .DownloadAsync(
                        candidate.Url,
                        stagingPath,
                        network,
                        progress: null,
                        cancellationToken,
                        IniDownloadTimeout,
                        correlation: correlation)
                    .ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                if (!downloaded)
                {
                    FailureLog.Write("rdp-unlock.ini-source-download-failed", correlation: correlation, observations: attempt,
                        level: FailureLog.Level.Warning);
                    failures.Add($"[{candidate.Source}] {message}");
                    continue;
                }

                string text;
                long bytes;
                try
                {
                    using var candidateFile = new FileStream(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    bytes = candidateFile.Length;
                    using var reader = new StreamReader(candidateFile);
                    text = reader.ReadToEnd();
                }
                catch (Exception error)
                {
                    FailureLog.Write("rdp-unlock.ini-source-read-failed", error, correlation, observations: attempt,
                        level: FailureLog.Level.Warning);
                    failures.Add($"[{candidate.Source}] 下载文件无法读取：{error.GetType().Name}: {error.Message}");
                    continue;
                }

                if (bytes == 0)
                {
                    FailureLog.Write("rdp-unlock.ini-source-empty", correlation: correlation, observations: attempt,
                        level: FailureLog.Level.Warning);
                    failures.Add($"[{candidate.Source}] 得到的是空文件");
                    continue;
                }

                // 先自己判一次再交给 WriteIni：反代塞了网页、或给了不含当前版本的旧 INI 时，
                // 不能让脏内容进入原子替换流程。
                if (!text.Contains("[Main]", StringComparison.Ordinal)
                    || !text.Contains("Updated=", StringComparison.Ordinal))
                {
                    FailureLog.Write("rdp-unlock.ini-source-invalid-format", correlation: correlation, observations: attempt,
                        level: FailureLog.Level.Warning);
                    failures.Add($"[{candidate.Source}] 响应缺少 [Main] 或 Updated=，格式不符合 INI 要求");
                    continue;
                }

                if (!IniCovers(text, version))
                {
                    notAdapted = true;
                    FailureLog.Write("rdp-unlock.ini-source-no-matching-section", correlation: correlation, observations: attempt,
                        level: FailureLog.Level.Warning);
                    failures.Add($"[{candidate.Source}] INI 缺少 [{version}] 配置段");
                    continue;
                }

                var (written, writeMessage) = WriteIni(manifest, iniPath, text, version);
                if (!written)
                {
                    FailureLog.Write("rdp-unlock.ini-source-write-failed", correlation: correlation, observations: attempt,
                        level: FailureLog.Level.Warning);
                    failures.Add($"[{candidate.Source}] {writeMessage}");
                    continue;
                }

                var updated = ReadIniUpdated(iniPath, correlation);
                FailureLog.Write("rdp-unlock.ini-source-applied", correlation: correlation, observations: attempt,
                    level: FailureLog.Level.Info);

                return (true, $"已从 {candidate.Source} 下载 INI 并写入（{bytes} 字节，"
                              + $"{IniSectionCount(text)} 个段"
                              + (updated.Length > 0 ? $"，Updated={updated}" : "")
                              + "；来源为社区维护的纯文本配置，无签名与摘要可比对）", false);
            }
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested)
        {
            FailureLog.Write("rdp-unlock.ini-download-cancelled", error, correlation, observations: attempt,
                level: FailureLog.Level.Info);
            return (false, "在线下载 rdpwrap.ini 被取消。", false);
        }
        catch (Exception ex)
        {
            FailureLog.Write("rdp-unlock.ini-download-failed", ex, correlation, observations: attempt);
            return (false, $"在线下载 rdpwrap.ini 失败：{ex.GetType().Name}: {ex.Message}", false);
        }
        finally
        {
            // 下载用的临时文件不该留在事务目录里：它看起来像一份 INI 备份，会误导后面的「历史备份」排查
            TryDeleteFile(stagingPath, correlation);
        }

        FailureLog.Write("rdp-unlock.ini-sources-exhausted", correlation: correlation, observations: attempt,
            level: FailureLog.Level.Warning);
        var reason = failures.Count > 0 ? string.Join("；", failures) : "没有可用的 INI 来源";
        return (false, notAdapted ? reason : "在线下载 rdpwrap.ini 失败：" + reason, notAdapted);
    }

    private static void TryDeleteFile(string path, string? correlation)
    {
        try { File.Delete(path); }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-unlock-service.try-delete-file.64accc17", handledRoute: true);
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-unlock.delete-ini-temporary", error, correlation, level: FailureLog.Level.Warning);
        }
    }

    /// <summary>
    /// 取 INI 的结果。<see cref="Unknown"/> 为真表示工具结果不明（超时且进程可能还在写文件），
    /// 调用方必须停手，而不是当成普通「注意」继续重启服务。
    /// <see cref="NotAdapted"/> 表示至少有一条路径**下到了内容**，但里面没有当前构建号的段 ——
    /// 也就是社区还没适配，跟网络能不能通无关；汇总条据此只说一种原因。
    /// </summary>
    private readonly record struct IniAcquisition(
        bool Ok, string Message, bool Changed, bool Unknown, bool NotAdapted = false);

    /// <summary>
    /// 把界面粘贴的补丁段按段名合并进本机 rdpwrap.ini（先备份，再校验，最后原子替换）。
    /// </summary>
    /// <remarks>
    /// 不整份替换：提交文本通常只有 <c>[版本]</c> 与 <c>[版本-SLInit]</c> 两段，
    /// 直接覆盖会把 <c>[Main]</c> / <c>Updated=</c> / <c>[PatchCodes]</c> 一起抹掉。
    /// </remarks>
    private static (bool Ok, string Message) ApplyIniTextToPath(
        RdpTransactionManifest manifest,
        string iniPath,
        string submittedText,
        string version)
    {
        var correlation = RdpTransactionStore.TransactionCorrelation(manifest.Id);
        var stage = "rdp-unlock.read-ini-for-merge";
        try
        {
            var existing = ReadOptionalIni(iniPath);
            stage = "rdp-unlock.merge-ini";
            var merge = RdpIniMerge.Merge(existing, submittedText);
            if (!merge.Ok)
            {
                FailureLog.Write("rdp-unlock.ini-merge-rejected", correlation: correlation);
                return (false, merge.Message);
            }

            return WriteIni(manifest, iniPath, merge.MergedText, version);
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation);
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 校验并写入 INI。写之前先把现有文件备份进事务目录 —— 计划书 5.4 要求可回滚。
    /// </summary>
    private static (bool Ok, string Message) WriteIni(
        RdpTransactionManifest manifest,
        string iniPath,
        string content,
        string version)
    {
        var correlation = RdpTransactionStore.TransactionCorrelation(manifest.Id);
        string? temp = null;
        var stage = "rdp-unlock.prepare-ini";
        try
        {
            if (version.Length > 0 && !content.Contains($"[{version}]", StringComparison.Ordinal))
            {
                FailureLog.Write("rdp-unlock.ini-section-missing-before-write", correlation: correlation);
                return (false, $"这份 INI 里没有 [{version}] 段，换上去也不会生效。");
            }

            stage = "rdp-unlock.backup-ini-before-write";
            if (manifest.IniBackup.Length == 0 && File.Exists(iniPath))
            {
                manifest.IniSourcePath = iniPath;
                manifest.IniBackup = RdpTransactionStore.BackupIni(manifest.Id, iniPath);
            }

            stage = "rdp-unlock.prepare-ini-directory";
            var dir = Path.GetDirectoryName(iniPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            // 先写临时文件再替换：半截的 INI 会让服务加载失败，比没有更糟
            stage = "rdp-unlock.stage-ini";
            temp = iniPath + ".yomori.tmp";
            File.WriteAllText(temp, content);

            stage = "rdp-unlock.publish-ini";
            if (File.Exists(iniPath))
            {
                File.Replace(temp, iniPath, null);
            }
            else
            {
                File.Move(temp, iniPath);
            }
            temp = null;

            stage = "rdp-unlock.summarize-ini-write";
            var updated = "";
            foreach (var line in content.Split('\n'))
            {
                if (line.StartsWith("Updated=", StringComparison.OrdinalIgnoreCase))
                {
                    updated = line.Substring(8).Trim();
                    break;
                }
            }

            return (true, $"已覆盖 {iniPath}（{content.Length} 字符"
                          + (updated.Length > 0 ? $"，Updated={updated}" : "") + "）");
        }
        catch (Exception ex)
        {
            FailureLog.Write(stage, ex, correlation);
            return (false, $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (temp is not null) TryDeleteFile(temp, correlation);
        }
    }

    /// <summary>
    /// 跑 <c>RDPWInst.exe -w</c> 更新 INI。
    /// </summary>
    /// <remarks>
    /// ⚠️ <c>-w</c> 的语义是「**去 GitHub 下载最新 INI**」，不是「按当前构建号重写本地文件」。
    /// 2026-10-26 实测输出：
    /// <code>
    /// [*] Checking for updates...
    /// [*] Current update date: 2026.10.03
    /// [-] Failed to download latest INI from GitHub.
    /// </code>
    /// 退出码 5。它走 RDPWInst 自己的 WinInet（<c>InternetOpen</c> 用
    /// <c>INTERNET_OPEN_TYPE_PRECONFIG</c>），只认**系统代理**，不认本程序设置里的自定义代理 ——
    /// 所以它现在只是回退路径，主路径是 <see cref="DownloadIniAsync"/>（那条走
    /// <see cref="UpdateService"/> 的代理语义）。在受限网络下这一步失败只说明
    /// 「系统代理这条路也上不了 GitHub」，不说明本机 INI 有问题。
    /// 因此调用方只在「本地 INI 确实不覆盖当前版本」时才该跑它。
    /// </remarks>
    private static async Task<(bool Ok, string Message, bool Unknown, bool NotAdapted)> UpdateIniAsync(
        RdpTransactionManifest manifest,
        string installDir,
        string version,
        List<RdpStepRecord> steps,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(installDir))
        {
            return (false, "不知道安装目录，无法定位 RDPWInst.exe", false, false);
        }

        var tool = Path.Combine(installDir, "RDPWInst.exe");
        if (!File.Exists(tool))
        {
            return (false, $"安装目录里没有 RDPWInst.exe：{installDir}", false, false);
        }

        // 更新前的 INI 再备份一次：安装器可能已经动过它
        var iniPath = Path.Combine(installDir, "rdpwrap.ini");
        if (manifest.IniBackup.Length == 0 && File.Exists(iniPath))
        {
            manifest.IniSourcePath = iniPath;
            manifest.IniBackup = RdpTransactionStore.BackupIni(manifest.Id, iniPath);
        }

        var correlation = RdpTransactionStore.TransactionCorrelation(manifest.Id);
        var run = await RdpToolRunner
            .RunAsync(tool, RdpToolRunner.UpdateIniArguments, IniTimeout, cancellationToken, correlation,
                process => RdpTransactionStore.RecordToolProcess(manifest, process))
            .ConfigureAwait(false);
        RdpTransactionStore.AppendStep(manifest, $"INI 更新{run.ExitSummary}。{run.OutputTail}");

        if (run.DescribeIncompleteWait(IniTimeout) is { } waitIssue)
        {
            // 超时不是「失败」，是「不知道」：工具可能还在写 INI。
            // 这时候再往下重启服务，最终检测读到的文件与实际落盘时序对不上（检查记录 P1）。
            var (toolRunning, toolDetail) = RdpToolRunner.DescribeRunning(run, "RDPWInst.exe", correlation);

            return (false,
                $"{waitIssue}，INI 更新结果未确认"
                + (toolRunning ? $"；它还在运行（{toolDetail}）" : toolDetail.Length == 0 ? "" : $"；{toolDetail}"),
                true, false);
        }

        if (run.ExitCode != 0)
        {
            return (false,
                $"-w 退出码 {run.ExitCode}（它只走系统代理，不认本程序设的代理；该步需联网访问 GitHub）",
                false, false);
        }

        // 成功退出不等于已更新：回读正文，确认它真的含当前构建的段。
        // ⚠️ `-w` 下载失败时会**静默回落到程序内置的那份 INI**，退出码仍是 0 ——
        // 2026-10-26 真机就是这样：界面显示「-w 已完成，Updated=2026-10-07」，
        // 而磁盘上那份只有 67 个段、全是 10.0.10240.x，当前构建根本没有。
        var text = ReadText(iniPath, correlation, reportMissing: true);

        if (!IniCovers(text, version))
        {
            var sections = IniSectionCount(text);
            FailureLog.Write("rdp-unlock.ini-coverage-missing", correlation: correlation, observations: sections);
            var restored = RestoreIniIfBetter(manifest, version);
            FailureLog.Write(restored ? "rdp-unlock.ini-backup-restored" : "rdp-unlock.ini-backup-unavailable",
                correlation: correlation, level: restored ? FailureLog.Level.Info : FailureLog.Level.Warning);

            return (false,
                $"-w 退出码 0，写入的 INI 只有 {sections} 个段、不含 [{version}] 段"
                + "（下载失败后回落的内置样本）"
                + (restored ? "；已换回安装前那份" : ""),
                false, true);
        }

        var updated = ReadIniUpdated(iniPath, correlation);
        Add(steps, "ini", "更新 INI", RdpStepOutcome.Ok,
            $"已写入含 [{version}] 段的 INI（{IniSectionCount(text)} 个段"
            + (updated.Length > 0 ? $"，Updated={updated}" : "") + "）");

        return (true, "", false, false);
    }

    private static string ReadIniUpdated(string iniPath, string? correlation)
    {
        try
        {
            foreach (var line in File.ReadLines(iniPath))
            {
                var text = line.Trim();
                if (text.StartsWith("Updated=", StringComparison.OrdinalIgnoreCase))
                {
                    return text.Substring("Updated=".Length).Trim();
                }
            }
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-unlock.read-ini-updated", error, correlation, level: FailureLog.Level.Warning);
        }

        return "";
    }

    /// <summary>
    /// 失败补偿（计划书 5.4）。范围比「还原注册表」大：它还会回滚 INI、恢复服务，
    /// 并在本轮自己装的 Wrapper 上执行一次经核实的卸载。
    /// </summary>
    private static bool Compensate(RdpTransactionManifest manifest, List<RdpStepRecord> steps)
    {
        var notes = new List<string>();
        var allOk = true;

        // 逆序补偿注册表
        for (var i = manifest.Registry.Count - 1; i >= 0; i--)
        {
            var delta = manifest.Registry[i];
            if (!delta.Applied)
            {
                continue;
            }

            var correlation = RdpTransactionStore.TransactionCorrelation(manifest.Id);
            var (ok, error) = RdpRegistryService.Write(delta.Before, correlation);
            var verified = false;
            if (ok)
            {
                try
                {
                    verified = RdpRegistryService.Matches(delta.Before,
                        RdpRegistryService.Read(delta.Before.KeyPath, delta.Before.Name, correlation));
                    if (!verified)
                    {
                        error = "回读结果与备份不符。";
                        FailureLog.Write("rdp-registry.compensate-readback-mismatch", correlation: correlation);
                    }
                }
                catch (Exception readError)
                {
                    FailureLog.Write("rdp-registry.compensate-readback", readError, correlation);
                    error = "补偿写入成功，回读失败。";
                }
            }

            if (!verified)
            {
                allOk = false;
                notes.Add($"注册表 {delta.Label} 补偿失败：{error}");
            }
        }

        // INI 回滚
        if (manifest.IniBackup.Length > 0)
        {
            var (iniOk, iniMessage) = RdpTransactionStore.RestoreIni(manifest);
            if (!iniOk)
            {
                allOk = false;
                notes.Add("INI 回滚失败：" + iniMessage);
            }
        }

        // 服务：**只有真的动过才恢复**。失败发生在「更新 INI」这种更早的步骤时，
        // TermService 一直好好地跑着，停它一次既没必要也有破坏性（会打断远程会话）。
        if (manifest.ServiceTouched)
        {
            // 依赖服务的恢复在 Restart 内部按「本来在跑」的清单处理
            var service = RdpServiceControl.Restart(RdpServiceControl.TermServiceName);
            if (!service.CoreOk)
            {
                allOk = false;
                notes.Add("服务恢复：" + service.Message);
            }
        }
        else
        {
            notes.Add("本轮没有动过远程桌面服务，跳过重启");
        }

        var summary = notes.Count == 0 ? "无需要补偿的项" : string.Join("；", notes);
        Add(steps, "compensate", "失败补偿", allOk ? RdpStepOutcome.Ok : RdpStepOutcome.Warn, summary);

        RdpTransactionStore.AppendStep(manifest, "补偿：" + summary);

        // 补偿跑过 ≠ 补偿成功：没证明系统回到安装前状态就记 CompensationFailed，
        // 界面上必须是「需要人工处理」而不是「已补偿」（2026-10-26 检查记录 P1）
        RdpTransactionStore.Finish(
            manifest,
            allOk ? RdpTransactionStatus.Compensated : RdpTransactionStatus.CompensationFailed,
            allOk ? summary : summary + "　补偿未完成：系统可能仍处于接管状态，请按诊断人工处理。");

        return allOk;
    }

    private static string ReadOptionalIni(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-unlock-service.read-optional-ini.0ddf2b19", handledRoute: true);
            return "";
        }
    }

    /// <summary>读文本文件；读不出来返回空串。</summary>
    private static string ReadText(string path, string? correlation = null, bool reportMissing = false)
    {
        try
        {
            return string.IsNullOrWhiteSpace(path) ? "" : File.ReadAllText(path);
        }
        catch (Exception error) when (!reportMissing && error is (FileNotFoundException or DirectoryNotFoundException))
        {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-unlock-service.read-text.a867da6c", handledRoute: true);
            return "";
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-unlock.read-ini-text", error, correlation, level: FailureLog.Level.Warning);
            return "";
        }
    }

    /// <summary>这份 INI 正文有没有当前构建号对应的段。</summary>
    /// <remarks>
    /// 判据只用「段名存在」：一份不含 <c>[10.0.26100.9549]</c> 的 INI 换上去，
    /// 无论 Updated 写得多新都不会生效。
    /// </remarks>
    private static bool IniCovers(string text, string version) =>
        text.Length > 0 && (version.Length == 0 || text.Contains($"[{version}]", StringComparison.Ordinal));

    /// <summary>数一下 INI 有多少个 section —— 用来识别「内置样本文件」（几十个段）与全量文件（上千个段）。</summary>
    private static int IniSectionCount(string text) =>
        text.Length == 0 ? 0 : text.Split('\n').Count(line => line.TrimStart().StartsWith("[", StringComparison.Ordinal));

    /// <summary>把备份换回来；成功返回 true。供 <c>-w</c> 分支复用。</summary>
    private static bool RestoreIniIfBetter(RdpTransactionManifest manifest, string version)
    {
        if (manifest.IniBackup.Length == 0)
        {
            return false;
        }

        var backup = RdpTransactionStore.ReadIniBackup(manifest);
        if (!IniCovers(backup, version))
        {
            return false;
        }

        return RdpTransactionStore.RestoreIni(manifest).Ok;
    }

    private static bool ManifestTouchesServiceDll(RdpTransactionManifest manifest)
    {
        foreach (var delta in manifest.Registry)
        {
            if (delta.Before.KeyPath.Contains(@"\Services\TermService", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// INI 在线更新失败时给出的手工出口。
    /// </summary>
    /// <remarks>
    /// <c>-w</c> 走的是 RDPWInst 自己的 WinInet 下载，不认本程序的代理设置；
    /// 国内网络下它经常直接失败（退出码 5）。这时让用户去 issues 里复制当前版本的补丁段，
    /// 用「指定 INI」粘贴进来 —— 比让用户去猜「为什么更新不了」有用。
    /// </remarks>
    private static string IniManualHint(string installDir) =>
        "；拿到能覆盖本机版本的配置段后点「指定 INI」粘贴即可"
        + (installDir.Length == 0 ? "" : $"（本机 INI 在 {Path.Combine(installDir, "rdpwrap.ini")}）");

    private static void Add(List<RdpStepRecord> steps, string key, string title, RdpStepOutcome outcome, string detail) =>
        steps.Add(new RdpStepRecord { Key = key, Title = title, Outcome = outcome, Detail = detail });

    private static void Report(IProgress<RdpProgressInfo>? progress, int step, string text) =>
        progress?.Report(new RdpProgressInfo(step, TotalSteps, text));

    private static RdpOperationResult IniTargetChanged(RdpUnlockSnapshot snapshot) => new()
    {
        Summary = "远程桌面服务配置或系统版本已变化。请按当前状态重新打开 INI 配置窗口。",
        Final = snapshot,
    };

    private static RdpOperationResult Fail(
        List<RdpStepRecord> steps,
        string summaryPrefix,
        string reason,
        RdpUnlockSnapshot? snapshot = null,
        string transactionId = "",
        bool compensated = false,
        RdpOperationBlocker blocker = RdpOperationBlocker.None)
    {
        var summary = summaryPrefix + reason;
        if (compensated)
        {
            summary += "（已按事务补偿，详见诊断）";
        }

        return new RdpOperationResult
        {
            Success = false,
            Summary = summary,
            Detail = snapshot is null ? "" : RdpUnlockDiagnostics.FormatDetail(snapshot),
            Steps = new List<RdpStepRecord>(steps),
            Final = snapshot,
            TransactionId = transactionId,
            Blocker = blocker,
        };
    }
}
