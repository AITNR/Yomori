// -*- coding: utf-8 -*-
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Yomori.Models;

namespace Yomori.Services;

// Kept inside the Host. No path, tool choice or installation record comes from the caller.
internal sealed record RdpBundledUninstallTarget(string Generation, string InstallationId, string DllSha256,
    string ManifestSha256, string InstallDirectory, string ImagePath, RdpServiceState ServiceState, uint ServiceProcessId);

/// <summary>卸载请求。</summary>
public sealed class RdpUninstallRequest
{
    internal RdpBundledUninstallTarget? ExpectedBundledTarget { get; init; }

    /// <summary>用户同意从上游获取用于旧版部署的卸载器。</summary>
    public bool AllowDownload { get; init; }

    /// <summary>
    /// 允许使用与当前安装版本不一致的卸载器。默认 false ——
    /// 计划书 6.1 要求「最新版卸载器与旧安装兼容性不明时停止并提示，不盲目混配」。
    /// </summary>
    public bool AllowMismatchedUninstaller { get; init; }

    /// <summary>本轮重新下载卸载器时使用的 GitHub 加速设置快照。默认关闭，保持原有直连行为。</summary>
    public RdpAccelerationSettings Acceleration { get; init; } = RdpAccelerationSettings.Disabled;
}

/// <summary>
/// 「卸载 RDP 解锁」（计划书 §6.1）。
/// </summary>
/// <remarks>
/// <para>与「还原注册表」的分界线：卸载只调用官方卸载器、验证接管是否解除；
/// 它**不**还原注册表值、不删 Windows 用户、不删通道凭据、不动组成员。
/// 卸载完成后会明确提示"注册表快照仍保留，需要时点还原注册表"。</para>
/// <para>验证判据刻意不用"3389 有没有监听"：专业版卸载后原生 RDP 照样监听 3389，
/// 家庭版卸载后没有监听器也是正常的（计划书 6.1 第 5 条）。
/// 唯一可靠的判据是 ServiceDll 是否还指向 rdpwrap.dll。</para>
/// </remarks>
public static class RdpUninstallService
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);
    private const int TotalSteps = 6;

    internal static RdpBundledUninstallTarget InspectBundledTarget(RdpUnlockSnapshot snapshot,
        string? ownTransaction = null)
    {
        if (!snapshot.IsElevated || snapshot.WrapperState != RdpWrapperState.Installed ||
            snapshot.ServiceState is not (RdpServiceState.Running or RdpServiceState.Stopped) ||
            string.IsNullOrWhiteSpace(snapshot.ImagePath) || !Version.TryParse(snapshot.TermsrvVersion, out var version) ||
            version.Revision < 0 || !RdpBundledWrapper.IsManagedPath(snapshot.ServiceDllPath) ||
            RdpSystemIntegrity.Check() is { IsStripped: true } or { HasUnreadableSignal: true })
            throw new InvalidOperationException();

        // A paired UI may confirm one installation only. Stale recovery could silently
        // change another installation under that confirmation, so defer it to repair.
        var catalog = RdpTransactionStore.ReadCatalog();
        if (catalog.EnumerationError != null || catalog.Failed != 0 || catalog.Items.Any(i =>
            i.Id != ownTransaction && i.Status is RdpTransactionStatus.Running or RdpTransactionStatus.CompensationFailed))
            throw new InvalidOperationException();

        var installation = RdpBundledWrapper.FindInstallation(snapshot.ServiceDllPath);
        if (installation is not { InstalledByUs: true, BackupAclVerified: true, LedgerIncomplete: false,
                Status: RdpTransactionStatus.Completed, FinishedAt: not null, ServiceTouched: true } ||
            installation.Registry.Count == 0 || installation.Registry.Any(delta =>
                !RdpRegistryService.IsAllowed(delta.Before.KeyPath, delta.Before.Name) ||
                delta.Before.KeyPath != delta.After.KeyPath || delta.Before.Name != delta.After.Name) ||
            !string.Equals(RdpBundledWrapper.ReadPackage().DllSha256, installation.BundledDllSha256,
                StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();
        var dll = RdpBundledWrapper.VerifyInstalledDll(installation);
        if (File.GetAttributes(dll).HasFlag(FileAttributes.ReparsePoint) ||
            File.Exists(snapshot.IniPath) && File.GetAttributes(snapshot.IniPath).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException();

        var manifest = Path.Combine(RdpTransactionStore.DirectoryFor(installation.Id), RdpTransactionStore.ManifestFileName);
        var digest = RdpTransactionStore.Sha256File(manifest);
        if (digest.Length != 64) throw new InvalidOperationException();
        return new(snapshot.TermsrvVersion + ":" + installation.Id, installation.Id,
            installation.BundledDllSha256, digest, snapshot.InstallDirectory, snapshot.ImagePath,
            snapshot.ServiceState, snapshot.ServiceProcessId);
    }

    public static Task<RdpOperationResult> UninstallAsync(
        RdpUninstallRequest request,
        UpdateNetworkSettings network,
        IProgress<RdpProgressInfo>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => UninstallCoreAsync(request, network, progress, cancellationToken), cancellationToken);

    private static async Task<RdpOperationResult> UninstallCoreAsync(
        RdpUninstallRequest request,
        UpdateNetworkSettings network,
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
            // ---- 1. 只读检测：到底有没有东西可卸 ----
            Report(progress, 1, "检查当前安装状态");
            var before = RdpReadOnlyDetector.Detect();
            if (!before.IsElevated)
            {
                return Fail(steps, "卸载需要管理员权限。", "", before);
            }

            // Revalidate inside the system-wide lease, before recovery, backups or tool lookup.
            // Only the bundled restore path is reachable here, even after replacement.
            if (request.ExpectedBundledTarget is { } expected)
            {
                try
                {
                    if (request.AllowDownload || request.AllowMismatchedUninstaller || InspectBundledTarget(before) != expected)
                        return Fail(steps, "安装或系统版本已变化，请重新检测。", "", before);
                }
                catch
                {
                    FailureLog.Write("rdp-uninstall.bundled-precheck", localOnly: true);
                    return Fail(steps, "无法核实随包组件或事务记录。", "", before);
                }
                return UninstallBundled(before, steps, progress, cancellationToken, lease?.DiagnosticId, expected);
            }

            // 半截事务：能结案就结案（原因见 RdpUnlockService.ResolveStaleTransactions）
            var stale = RdpTransactionStore.ResolveStale(before);
            if (stale.Blocked)
            {
                return Fail(steps, "上一次操作没有收尾，先处理它：", stale.Message, before);
            }

            if (stale.Message.Length > 0)
            {
                before = RdpReadOnlyDetector.Detect();
                steps.Add(new RdpStepRecord
                {
                    Key = "stale", Title = "收尾上一次未完成的事务",
                    Outcome = RdpStepOutcome.Warn, Detail = stale.Message,
                });
            }

            if (before.WrapperState == RdpWrapperState.ThirdParty)
            {
                steps.Add(new RdpStepRecord
                {
                    Key = "precheck",
                    Title = "检查当前安装状态",
                    Outcome = RdpStepOutcome.Fail,
                    Detail = $"ServiceDll 指向 {before.ServiceDllPath}：远程桌面服务由第三方组件接管，不是 RDP Wrapper。",
                });

                return Fail(steps, "本机的远程桌面服务由第三方组件接管，本功能不处理：",
                    "卸载只针对 RDP Wrapper（ServiceDll 指向 rdpwrap.dll）。"
                    + "现在 ServiceDll 指向别的东西，Yomori 不会去卸别人的组件。请先确认那是谁装的。",
                    before);
            }

            if (before.WrapperState == RdpWrapperState.Unknown)
            {
                steps.Add(new RdpStepRecord
                {
                    Key = "precheck",
                    Title = "检查当前安装状态",
                    Outcome = RdpStepOutcome.Fail,
                    Detail = "读不到 ServiceDll，无法判断是否装了 RDP Wrapper。",
                });

                // 「读不出来」不等于「没装」：把它当成无需卸载会让用户以为已经干净了
                return Fail(steps, "读不到远程桌面服务的接管状态，无法判断要不要卸载：",
                    "请以管理员身份重新点「重新检测」；仍读不到时点「查看诊断」把结果发出来。", before);
            }

            if (before.WrapperState == RdpWrapperState.NotInstalled)
            {
                steps.Add(new RdpStepRecord
                {
                    Key = "precheck",
                    Title = "检查当前安装状态",
                    Outcome = RdpStepOutcome.Skipped,
                    Detail = $"Wrapper={RdpProbeText.WrapperLabel(before.WrapperState)}，本机没有可卸载的解锁组件。",
                });

                return new RdpOperationResult
                {
                    Success = true,
                    Summary = "未安装 RDP 解锁组件，无需卸载。其它远程桌面设置没有被改动。",
                    Detail = RdpUnlockDiagnostics.FormatDetail(before),
                    Steps = steps,
                    Final = before,
                };
            }

            if (RdpBundledWrapper.IsManagedPath(before.ServiceDllPath))
            {
                return UninstallBundled(before, steps, progress, cancellationToken, lease?.DiagnosticId);
            }

            steps.Add(new RdpStepRecord
            {
                Key = "precheck",
                Title = "检查当前安装状态",
                Outcome = RdpStepOutcome.Ok,
                Detail = $"ServiceDll={before.ServiceDllPath}；TermService={RdpProbeText.ServiceLabel(before.ServiceState)}",
            });

            // ---- 2. 事务 + 卸载前快照 ----
            Report(progress, 2, "创建卸载前快照");
            RdpTransactionManifest manifest;

            try
            {
                manifest = RdpTransactionStore.Begin(RdpTransactionKind.Uninstall, lease?.DiagnosticId);
            }
            catch (Exception ex)
            {
                FailureLog.Write("rdp-service.uninstall-journal", ex, level: FailureLog.Level.Warning, localOnly: true);
                return Fail(steps, "无法创建事务账本，未做任何修改：",
                    $"{ex.GetType().Name}: {ex.Message}", before);
            }

            // 备份目录权限不做到达标就不动系统（与解锁流程同一条门槛，检查记录 P2）
            if (!manifest.BackupAclVerified)
            {
                RdpTransactionStore.Finish(manifest, RdpTransactionStatus.Failed, "备份目录权限未能收紧");
                return Fail(steps, "备份目录的权限没能收紧，未做任何修改：",
                    $"无法确认 {RdpTransactionStore.DirectoryFor(manifest.Id)} 只有管理员与 SYSTEM 可写。"
                    + "请确认 %ProgramData%\\Yomori 的权限没被放宽，或以管理员身份重试。",
                    before, manifest.Id);
            }

            var correlation = RdpTransactionStore.TransactionCorrelation(manifest.Id);
            var snapshotFailures = 0;
            foreach (var (keyPath, name) in RdpRegistryService.Whitelist)
            {
                try
                {
                    var state = RdpRegistryService.Read(keyPath, name, correlation);
                    manifest.Registry.Add(new RdpRegistryDelta { Before = state, After = state });
                }
                catch (Exception error)
                {
                    snapshotFailures++;
                    FailureLog.Write("rdp-uninstall.read-registry-snapshot", error, correlation, level: FailureLog.Level.Warning);
                }
            }

            if (File.Exists(before.IniPath))
            {
                manifest.IniSourcePath = before.IniPath;
                manifest.IniBackup = RdpTransactionStore.BackupIni(manifest.Id, before.IniPath);
            }

            RdpTransactionStore.AppendStep(manifest,
                $"卸载前快照：ServiceDll={before.ServiceDllPath}，{manifest.Registry.Count} 个键值，{snapshotFailures} 项未能读取");
            if (snapshotFailures > 0)
            {
                steps.Add(new RdpStepRecord
                {
                    Key = "snapshot-partial",
                    Title = "卸载前快照不完整",
                    Outcome = RdpStepOutcome.Warn,
                    Detail = $"{snapshotFailures} 项注册表值未能读取。诊断编号 {correlation}。",
                });
            }

            steps.Add(new RdpStepRecord
            {
                Key = "snapshot",
                Title = "创建卸载前快照",
                Outcome = RdpStepOutcome.Ok,
                Detail = $"事务 {manifest.Id}；记录 ServiceDll 与 {manifest.Registry.Count} 个键值"
                         + (manifest.IniBackup.Length > 0 ? "、INI 备份" : ""),
            });

            // ---- 3. 找卸载器 ----
            Report(progress, 3, "定位配套卸载器");
            var lookup = await FindUninstallerAsync(request, network, before.InstallDirectory, cancellationToken, correlation)
                .ConfigureAwait(false);

            if (lookup.Tool is null)
            {
                RdpTransactionStore.Finish(manifest, RdpTransactionStatus.Failed, lookup.Error);
                return Fail(steps, "拿不到可用的卸载器：", lookup.Error, before, manifest.Id);
            }

            var tool = lookup.Tool;
            manifest.UninstallerPath = tool.LocalPath;
            manifest.UninstallerSha256 = tool.Sha256;
            manifest.ReleaseId = lookup.ReleaseId;
            manifest.ReleaseTag = lookup.ReleaseTag;

            steps.Add(new RdpStepRecord
            {
                Key = "tool",
                Title = "定位配套卸载器",
                Outcome = lookup.FromRecord ? RdpStepOutcome.Ok : RdpStepOutcome.Warn,
                Detail = lookup.Detail,
            });

            // ---- 4. 运行卸载器 ----
            Report(progress, 4, "运行官方卸载器");
            var verify = RdpToolDownloader.VerifyExisting(tool.LocalPath, tool.Sha256, tool.SizeBytes, correlation);
            if (!verify.Ok)
            {
                RdpTransactionStore.Finish(manifest, RdpTransactionStatus.Failed, "卸载器二次核对失败：" + verify.Message);
                return Fail(steps, "卸载器在下载后被改动过，已停止：", verify.Message, before, manifest.Id);
            }

            // ⚠️ 必须带 -u：无参运行是交互式菜单，会一直挂着不退出（与安装器同一个坑）
            var run = await RdpToolRunner
                .RunAsync(tool.LocalPath, RdpToolRunner.UninstallArguments, ToolTimeout, cancellationToken, correlation,
                    process => RdpTransactionStore.RecordToolProcess(manifest, process))
                .ConfigureAwait(false);

            RdpTransactionStore.AppendStep(
                manifest, $"卸载器（{RdpToolRunner.UninstallArguments}）{run.ExitSummary}。{run.OutputTail}");
            var waitIssue = run.DescribeIncompleteWait(ToolTimeout);

            // 退出码只作参考，最终认 ServiceDll；而且只有**明确回到未安装**才算卸掉了
            // （2026-10-26 检查记录 P1：Unknown / ThirdParty 都不等于「接管已解除」）
            var after = RdpReadOnlyDetector.Detect(correlation ?? Guid.NewGuid().ToString("N")[..12]);
            var uninstalledNow = after.WrapperState == RdpWrapperState.NotInstalled;
            FailureLog.Write(uninstalledNow ? "rdp-uninstall.verify-restored" : "rdp-uninstall.verify-unconfirmed",
                correlation: correlation, code: (int)after.WrapperState,
                level: uninstalledNow ? FailureLog.Level.Info : FailureLog.Level.Warning);

            if (waitIssue is not null && !uninstalledNow)
            {
                // 不杀进程、不补偿、事务保持未完成，交给下次识别（计划书 6.2）
                var (toolRunning, toolDetail) = RdpToolRunner.DescribeRunning(run, "卸载器", correlation);

                steps.Add(new RdpStepRecord
                {
                    Key = "run",
                    Title = "运行官方卸载器",
                    Outcome = RdpStepOutcome.Fail,
                    Detail = $"{waitIssue}。ServiceDll 仍为 {after.ServiceDllPath}。"
                             + (toolRunning ? $"它还在运行（{toolDetail}），结果不明。" : toolDetail),
                });

                return Fail(steps, "卸载器执行结果未确认。",
                    "没有强制结束卸载器。请等它自行结束后重新检测；在此之前不要再点解锁或卸载。",
                    before, manifest.Id);
            }

            steps.Add(new RdpStepRecord
            {
                Key = "run",
                Title = "运行官方卸载器",
                Outcome = uninstalledNow
                    ? (waitIssue is null ? RdpStepOutcome.Ok : RdpStepOutcome.Warn)
                    : RdpStepOutcome.Warn,
                Detail = waitIssue is null ? run.ExitSummary
                    : $"{waitIssue}。ServiceDll 已回到 {after.ServiceDllPath}，按状态判定为已卸载。",
            });

            // ---- 5. 回读：只看 ServiceDll ----
            Report(progress, 5, "验证接管已解除");
            var uninstalled = after.WrapperState == RdpWrapperState.NotInstalled;

            // 专业版卸载后原生 RDP 仍在监听 3389，这不算失败；家庭版没有监听器也是正常的
            var listenerNote = !after.Tcp3389QuerySucceeded ? "未能查询 3389 监听状态"
                : after.Tcp3389Listening ? "3389 仍在监听（专业版属正常）" : "3389 无监听（家庭版属正常）";

            steps.Add(new RdpStepRecord
            {
                Key = "verify",
                Title = "验证接管已解除",
                Outcome = uninstalled ? RdpStepOutcome.Ok : RdpStepOutcome.Fail,
                Detail = uninstalled
                    ? $"ServiceDll 已回到 {after.ServiceDllPath}；{listenerNote}。"
                    : $"ServiceDll 为 {after.ServiceDllPath}"
                      + $"（{RdpProbeText.WrapperLabel(after.WrapperState)}），不能判定接管已解除。",
            });

            if (!uninstalled)
            {
                // 「读不出来」和「第三方接管」都不能算卸载成功：它们只是「不是 rdpwrap.dll」
                var reason = after.WrapperState switch
                {
                    RdpWrapperState.ThirdParty =>
                        $"卸载器跑完了，但 ServiceDll 现在指向 {after.ServiceDllPath} —— 那是另一个组件接管，不是回到原版。"
                        + "这不算卸载成功：Yomori 只负责卸 RDP Wrapper，接管方是别人得由别人处理。",
                    RdpWrapperState.Unknown =>
                        "读不到 ServiceDll，无法证明接管已解除（也不等于还装着）。"
                        + "请以管理员身份点「重新检测」；仍读不到时把「查看诊断」的结果发出来。",
                    _ =>
                        "ServiceDll 仍指向 rdpwrap.dll。常见原因：文件被占用（有远程会话正在用）、"
                        + "或安全软件拦截了卸载器。注销所有远程会话后重试；必要时重启再试。",
                };

                RdpTransactionStore.Finish(
                    manifest,
                    RdpTransactionStatus.Failed,
                    "卸载后 Wrapper 状态为 " + after.WrapperState);
                return Fail(steps, "卸载没有生效：", reason, after, manifest.Id);
            }

            // ---- 6. 收尾 ----
            Report(progress, 6, "完成");

            // 目录里可能还剩东西：卸载那一刻正在运行的程序（最典型是 RDP_CnC.exe）删不掉，
            // 会留在原地。用户看到那个 exe 会以为「还装着」，双击后又报各种错 —— 说清楚。
            var leftover = LeftoverFiles(after.InstallDirectory, correlation);
            if (leftover is null)
            {
                steps.Add(new RdpStepRecord
                {
                    Key = "leftover-unknown", Title = "未能检查目录残留", Outcome = RdpStepOutcome.Warn,
                    Detail = $"无法枚举安装目录。诊断编号 {correlation}。",
                });
            }
            else if (leftover.Length > 0)
            {
                steps.Add(new RdpStepRecord
                {
                    Key = "leftover",
                    Title = "目录残留",
                    Outcome = RdpStepOutcome.Warn,
                    Detail = $"{after.InstallDirectory} 里还剩：{leftover}（卸载当时被占用）；重启后可直接删除。",
                });
            }

            var handMade = !WasInstalledByUs();
            if (handMade)
            {
                steps.Add(new RdpStepRecord
                {
                    Key = "legacy",
                    Title = "遗留安装说明",
                    Outcome = RdpStepOutcome.Warn,
                    Detail = "本机组件不是 Yomori 安装的，没有安装前基线；本次只做官方卸载与现状验证。",
                });
            }

            RdpTransactionStore.Finish(manifest, RdpTransactionStatus.Completed, "");

            return new RdpOperationResult
            {
                Success = true,
                Summary = "已卸载 RDP 解锁组件；账户、通道配置与凭据都保留。"
                          + "要恢复解锁前的注册表请点「还原注册表」。",
                Detail = RdpUnlockDiagnostics.FormatDetail(after),
                Steps = steps,
                Final = after,
                TransactionId = manifest.Id,
            };
        }
    }

    private static RdpOperationResult UninstallBundled(RdpUnlockSnapshot before, List<RdpStepRecord> steps,
        IProgress<RdpProgressInfo>? progress, CancellationToken token, string? diagnosticId,
        RdpBundledUninstallTarget? expected = null)
    {
        RdpTransactionManifest? transaction = null;
        var restoreStarted = false;
        try
        {
            token.ThrowIfCancellationRequested();
            // Keep the confirmed baseline immutable while it is copied into the rollback journal.
            using var baseline = expected == null ? null : File.OpenRead(Path.Combine(
                RdpTransactionStore.DirectoryFor(expected.InstallationId), RdpTransactionStore.ManifestFileName));
            var installation = RdpBundledWrapper.FindInstallation(before.ServiceDllPath);
            transaction = RdpTransactionStore.Begin(RdpTransactionKind.Uninstall, diagnosticId);
            if (!transaction.BackupAclVerified)
            {
                throw new IOException("无法保护卸载事务目录。");
            }

            if (File.Exists(before.IniPath))
            {
                transaction.IniSourcePath = before.IniPath;
                transaction.IniBackup = RdpTransactionStore.BackupIni(transaction.Id, before.IniPath);
                if (transaction.IniBackup.Length == 0)
                {
                    throw new IOException("备份当前 INI 失败。");
                }
            }

            token.ThrowIfCancellationRequested();
            transaction.BundledInstallationId = installation.Id;
            transaction.BundledServiceDllBefore = installation.BundledServiceDllBefore;
            transaction.BundledDllSha256 = installation.BundledDllSha256;
            transaction.BundledServiceWasRunning = installation.BundledServiceWasRunning;
            transaction.Registry = installation.Registry;
            transaction.ServicesTouched = installation.ServicesTouched;
            transaction.ServiceTouched = true;
            if (!RdpTransactionStore.TrySaveCritical(transaction, out var ledgerError))
            {
                throw new IOException(ledgerError);
            }

            Report(progress, 3, "还原原有远程桌面服务");
            if (expected != null && InspectBundledTarget(RdpReadOnlyDetector.Detect(), transaction.Id) != expected)
                throw new InvalidOperationException("系统版本或卸载目标在备份期间发生变化。");
            restoreStarted = true;
            var restored = RdpBundledWrapper.Restore(transaction);
            var final = RdpReadOnlyDetector.Detect();
            var ok = restored.Ok && final.WrapperState == RdpWrapperState.NotInstalled;
            RdpTransactionStore.AppendStep(transaction, restored.Message);
            if (ok)
            {
                RdpTransactionStore.Finish(transaction, RdpTransactionStatus.Completed);
            }
            else
            {
                var reason = restored.Ok ? "服务还原后，组件状态未通过回读核对。" : restored.Message;
                FailureLog.Write("rdp-uninstall.bundled-restore-unconfirmed",
                    correlation: RdpTransactionStore.TransactionCorrelation(transaction.Id), code: (int)final.WrapperState);
                RdpTransactionStore.Finish(transaction, RdpTransactionStatus.CompensationFailed, reason);
            }

            return new RdpOperationResult
            {
                Success = ok,
                Summary = restored.Ok && !ok ? "已尝试恢复远程桌面服务，卸载状态尚未确认。" : restored.Message,
                Detail = RdpUnlockDiagnostics.FormatDetail(final),
                Steps = steps,
                Final = final,
                TransactionId = transaction.Id,
            };
        }
        catch (Exception ex)
        {
            var correlation = RdpTransactionStore.TransactionCorrelation(transaction?.Id);
            FailureLog.Write("rdp-uninstall.bundled", ex, correlation,
                level: ex is OperationCanceledException && token.IsCancellationRequested ? FailureLog.Level.Info : FailureLog.Level.Error);
            if (transaction is not null)
            {
                RdpTransactionStore.Finish(transaction,
                    restoreStarted ? RdpTransactionStatus.CompensationFailed : RdpTransactionStatus.Failed, ex.Message);
            }

            return Fail(steps, "卸载随包 RDP Wrapper 失败：", ex.Message, before, transaction?.Id ?? "");
        }
    }

    /// <summary>返回目录残留名称。目录不存在或已空返回空串，读取失败返回 null。</summary>
    private static string? LeftoverFiles(string installDir, string? correlation)
    {
        try
        {
            if (installDir.Length == 0)
            {
                return "";
            }

            var names = Directory.GetFileSystemEntries(installDir)
                .Select(Path.GetFileName)
                .Where(name => !string.IsNullOrEmpty(name))
                .ToArray();

            return names.Length == 0 ? "" : string.Join("、", names);
        }
        catch (DirectoryNotFoundException) {
            if (FailureLog.HandledRouteTraceEnabled)
                FailureLog.Write("catch-route.normal.rdp-uninstall-service.leftover-files.a3bcb49b", handledRoute: true);
            return "";
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-uninstall.list-leftovers", error, correlation, level: FailureLog.Level.Warning);
            return null;
        }
    }

    private readonly record struct UninstallerLookup(
        RdpDownloadedTool? Tool,
        bool FromRecord,
        string Detail,
        string Error,
        long ReleaseId,
        string ReleaseTag);

    /// <summary>
    /// 找卸载器，优先级：本项目记录的那一份 → staging 目录里已有的 → 重新下载（需人工确认）。
    /// </summary>
    private static async Task<UninstallerLookup> FindUninstallerAsync(
        RdpUninstallRequest request,
        UpdateNetworkSettings network,
        string installDirectory,
        CancellationToken cancellationToken,
        string? correlation)
    {
        // 先取「本项目记录的安装版本」：判断本地工具与已装组件是否配套全靠它
        var recorded = FindRecordedUnlockRelease();
        var recordedTag = recorded.Tag;
        var recordedReleaseId = recorded.Id;

        // 0) 安装目录里的控制台工具 —— 最优解：它就是官方 install.bat 用的那个 RDPWInst.exe，
        //    跑起来没有任何窗口，不需要下载，也与当前已装版本天然同源。
        var localTool = FindLocalConsoleTool(installDirectory);
        if (localTool is not null)
        {
            // 2026-10-26 检查记录 P2：本地工具原先无条件当成「与记录匹配」。
            // 手工装过、目录残留或工具被替换时，这条标签就是假的 ——
            // 文件哈希只能证明「当前文件没被改」，证不出「它与已装组件配套」。
            return new UninstallerLookup(
                localTool,
                FromRecord: recorded.Found,
                Detail: recorded.Found
                    ? $"使用安装目录里的 RDPWInst.exe（与已装发布 {recordedTag} 配套，无窗口）"
                    : "使用安装目录里的 RDPWInst.exe（无窗口）；本机没有安装事务记录，无法证明它与已装组件同版本。",
                Error: "",
                ReleaseId: recorded.Id,
                ReleaseTag: recordedTag);
        }

        // 1) 账本里记录过的（与当初安装用的同一份发布，天然版本匹配）
        foreach (var info in RdpTransactionStore.List())
        {
            if (info.Kind != RdpTransactionKind.Unlock)
            {
                continue;
            }

            var manifest = RdpTransactionStore.Load(info.Id);
            if (manifest is null)
            {
                continue;
            }

            if (manifest.UninstallerPath.Length == 0 || !File.Exists(manifest.UninstallerPath))
            {
                continue;
            }

            var tool = new RdpDownloadedTool
            {
                Asset = new RdpAsset { Name = Path.GetFileName(manifest.UninstallerPath) },
                LocalPath = manifest.UninstallerPath,
                Sha256 = manifest.UninstallerSha256,
                SizeBytes = new FileInfo(manifest.UninstallerPath).Length,
            };

            return new UninstallerLookup(
                tool,
                FromRecord: true,
                Detail: $"使用本项目记录的配套卸载器（发布 {manifest.ReleaseTag}）：{manifest.UninstallerPath}",
                Error: "",
                ReleaseId: manifest.ReleaseId,
                ReleaseTag: manifest.ReleaseTag);
        }

        // 2) staging 目录里已经下过的那一份
        var staged = FindStagedUninstaller(recordedReleaseId);
        if (staged is not null)
        {
            return new UninstallerLookup(
                staged,
                FromRecord: false,
                Detail: $"使用已下载的卸载器：{staged.LocalPath}",
                Error: "",
                ReleaseId: recordedReleaseId,
                ReleaseTag: recordedTag);
        }

        // 3) 只能重新下载
        if (!request.AllowDownload)
        {
            FailureLog.Write("rdp-uninstall.tool-download-not-authorized", correlation: correlation, level: FailureLog.Level.Info);
            return new UninstallerLookup(null, false, "",
                "本机没有可用的卸载器，需要重新下载。请确认是否允许下载。",
                0, recordedTag);
        }

        var (release, resolveError) = await RdpReleaseResolver
            .ResolveLatestAsync(network, cancellationToken, forceRefresh: true,
                acceleration: request.Acceleration, correlation: correlation)
            .ConfigureAwait(false);

        if (release is null)
        {
            return new UninstallerLookup(null, false, "", resolveError, 0, recordedTag);
        }

        // 版本混配检查：记录过安装版本、而最新版换了 tag → 不盲目混配
        if (recordedTag.Length > 0
            && !string.Equals(recordedTag, release.Tag, StringComparison.OrdinalIgnoreCase)
            && !request.AllowMismatchedUninstaller)
        {
            FailureLog.Write("rdp-uninstall.tool-release-mismatch", correlation: correlation);
            return new UninstallerLookup(null, false, "",
                $"本机安装的是 {recordedTag}，而官方最新是 {release.Tag}。"
                + "两者兼容性不明，按计划书不混配。请先用同一版本重装后再卸载，"
                + "或到发布页自行确认：" + RdpReleaseResolver.ReleasesPageUrl,
                release.Id, recordedTag);
        }

        if (!release.TrySelect(out _, out var uninstallerAsset, out var selectError))
        {
            FailureLog.Write("rdp-uninstall.tool-asset-missing", correlation: correlation);
            return new UninstallerLookup(null, false, "", selectError, release.Id, release.Tag);
        }

        var (downloaded, downloadError) = await RdpToolDownloader
            .DownloadAsync(uninstallerAsset, release.Tag, release.Id, network,
                progress: null, cancellationToken, request.Acceleration, correlation)
            .ConfigureAwait(false);

        if (downloaded is null)
        {
            return new UninstallerLookup(null, false, "", downloadError, release.Id, release.Tag);
        }

        return new UninstallerLookup(
            downloaded,
            FromRecord: false,
            Detail: $"已下载本次所需卸载器（发布 {release.Tag}）：{downloaded.LocalPath}",
            Error: "",
            ReleaseId: release.Id,
            ReleaseTag: release.Tag);
    }

    /// <summary>
    /// 本机是否已经有可用的卸载器 —— 界面据此决定要不要弹「关闭杀软」的下载确认。
    /// </summary>
    /// <remarks>
    /// 有本地卸载器却不弹确认、没有才弹，这条顺序是计划书 6.1 第 3 条：
    /// 只在"缺失卸载器需要重新下载"时才需要那道门禁。
    /// </remarks>
    public static bool HasLocalUninstaller(out string detail)
    {
        var snapshot = RdpReadOnlyDetector.Detect();
        if (RdpBundledWrapper.IsManagedPath(snapshot.ServiceDllPath))
        {
            detail = "通过本机事务还原 Windows 远程桌面服务";
            return true;
        }

        foreach (var info in RdpTransactionStore.List())
        {
            if (info.Kind != RdpTransactionKind.Unlock)
            {
                continue;
            }

            var manifest = RdpTransactionStore.Load(info.Id);
            if (manifest is null || manifest.UninstallerPath.Length == 0)
            {
                continue;
            }

            if (File.Exists(manifest.UninstallerPath))
            {
                detail = $"账本记录的卸载器：{manifest.UninstallerPath}（发布 {manifest.ReleaseTag}）";
                return true;
            }
        }

        var staged = FindStagedUninstaller(0);
        if (staged is not null)
        {
            detail = $"已下载的卸载器：{staged.LocalPath}";
            return true;
        }

        detail = "本机没有卸载器，需要从官方 Releases 重新下载";
        return false;
    }

    /// <summary>
    /// 本项目记录的安装发布：最近一次带 release tag 的解锁事务。
    /// </summary>
    /// <remarks>
    /// 用途只有一个 —— 给「卸载器与已装组件是否配套」提供可查的证据。
    /// 没有记录就如实说「无法证明」，不要用「本地工具天然同源」这句话糊过去。
    /// </remarks>
    private static (long Id, string Tag, bool Found) FindRecordedUnlockRelease()
    {
        foreach (var info in RdpTransactionStore.List())
        {
            if (info.Kind != RdpTransactionKind.Unlock)
            {
                continue;
            }

            var manifest = RdpTransactionStore.Load(info.Id);
            if (manifest is null || manifest.ReleaseTag.Length == 0)
            {
                continue;
            }

            return (manifest.ReleaseId, manifest.ReleaseTag, true);
        }

        return (0, "", false);
    }

    /// <summary>
    /// 安装目录里的控制台卸载工具（<c>RDPWInst.exe</c>）。没有就返回 null。
    /// </summary>
    /// <remarks>
    /// 它和那个 2.5MB 的图形"安装器/卸载器"是同一套工具链里的控制台版，
    /// 官方 <c>uninstall.bat</c> 就是 <c>RDPWInst.exe -u</c>。用它卸载不会有任何窗口。
    /// </remarks>
    private static RdpDownloadedTool? FindLocalConsoleTool(string? installDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(installDirectory))
            {
                return null;
            }

            var path = Path.Combine(installDirectory, "RDPWInst.exe");
            if (!File.Exists(path))
            {
                return null;
            }

            return new RdpDownloadedTool
            {
                Asset = new RdpAsset { Name = "RDPWInst.exe" },
                LocalPath = path,
                Sha256 = RdpTransactionStore.Sha256File(path),
                SizeBytes = new FileInfo(path).Length,
            };
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-uninstall.find-local-console-tool", error, level: FailureLog.Level.Warning);
            return null;
        }
    }

    private static RdpDownloadedTool? FindStagedUninstaller(long preferredReleaseId)
    {
        try
        {
            var root = RdpTransactionStore.ToolsDir;
            if (!Directory.Exists(root))
            {
                return null;
            }

            var candidates = new List<string>();

            foreach (var directory in Directory.GetDirectories(root))
            {
                foreach (var file in Directory.GetFiles(directory, "*.exe"))
                {
                    if (RdpReleaseInfo.IsUninstallerName(Path.GetFileName(file)))
                    {
                        candidates.Add(file);
                    }
                }
            }

            if (candidates.Count == 0)
            {
                return null;
            }

            // 优先取与记录版本一致的那一份
            string chosen;
            if (preferredReleaseId > 0)
            {
                var preferred = Path.Combine(root, preferredReleaseId.ToString());
                chosen = candidates.Find(c => c.StartsWith(preferred, StringComparison.OrdinalIgnoreCase)) ?? candidates[0];
            }
            else
            {
                chosen = candidates[0];
            }

            return new RdpDownloadedTool
            {
                Asset = new RdpAsset { Name = Path.GetFileName(chosen) },
                LocalPath = chosen,
                Sha256 = RdpTransactionStore.Sha256File(chosen),
                SizeBytes = new FileInfo(chosen).Length,
            };
        }
        catch (Exception error)
        {
            FailureLog.Write("rdp-uninstall.find-staged-tool", error, level: FailureLog.Level.Warning);
            return null;
        }
    }

    /// <summary>本机这份组件是不是 Yomori 装的（有 Unlock 事务且标记了 InstalledByUs）。</summary>
    private static bool WasInstalledByUs()
    {
        foreach (var info in RdpTransactionStore.List())
        {
            if (info.Kind != RdpTransactionKind.Unlock)
            {
                continue;
            }

            var manifest = RdpTransactionStore.Load(info.Id);
            if (manifest is { InstalledByUs: true, BundledServiceDllBefore: null })
            {
                return true;
            }
        }

        return false;
    }

    private static void Report(IProgress<RdpProgressInfo>? progress, int step, string text) =>
        progress?.Report(new RdpProgressInfo(step, TotalSteps, text));

    private static RdpOperationResult Fail(
        List<RdpStepRecord> steps,
        string summaryPrefix,
        string reason,
        RdpUnlockSnapshot? snapshot = null,
        string transactionId = "")
    {
        return new RdpOperationResult
        {
            Success = false,
            Summary = summaryPrefix + reason,
            Detail = snapshot is null ? "" : RdpUnlockDiagnostics.FormatDetail(snapshot),
            Steps = new List<RdpStepRecord>(steps),
            Final = snapshot,
            TransactionId = transactionId,
        };
    }
}
