// -*- coding: utf-8 -*-
using System;
using System.Diagnostics;
using System.Threading;
using Yomori.Models;

namespace Yomori.Services;

/// <summary>
/// 「解锁 / 卸载 / 还原注册表」三个修改动作共用的互斥锁（计划书 3.1、10）。
/// </summary>
/// <remarks>
/// <para>两层锁各有分工：</para>
/// <list type="bullet">
/// <item><b>进程内</b> <see cref="SemaphoreSlim"/>：挡连点。三个按钮都可能被连点，
/// 而每次操作都要停服务、改注册表，撞在一起就是两个流程同时改一台机器。</item>
/// <item><b>跨进程</b> 命名信号量：挡「主控端开着、用户又双击了一次 exe」或多账户各开一份的情形。
/// 跨进程锁必须放在进程内锁**之后**获取，否则两个进程互等时先拿到的那一方可能被饿死。</item>
/// </list>
/// <para>为什么失败要返回理由而不只是 false：界面需要说清「另一个操作正在跑」还是
/// 「上一次事务没收尾」，这两种情况的处理完全不同。</para>
/// </remarks>
public static class RdpOperationLock
{
    private static readonly SemaphoreSlim InProcess = new(1, 1);

    /// <summary>计划书要求三个修改动作共享的一把锁。带 <c>Global\</c> 前缀以覆盖所有会话。</summary>
    private const string GlobalName = @"Global\Yomori.RdpUnlock.Operation";
    private const string LocalName = @"Local\Yomori.RdpUnlock.Operation";

    /// <summary>当前是否有修改操作在跑（只反映本进程）。</summary>
    public static bool IsBusy => InProcess.CurrentCount == 0;

    /// <summary>
    /// 尝试进入临界区。成功时返回的租约 Dispose 即释放；失败时 <paramref name="reason"/> 说明原因。
    /// </summary>
    /// <remarks>
    /// ⚠️ 跨进程这一层必须用 <see cref="Semaphore"/> 而不是命名 <c>Mutex</c>：
    /// Mutex 是**线程亲和**的，ReleaseMutex 只能由 WaitOne 的那个线程调用。
    /// 而整个解锁流程跨了很多 await —— 续体落在哪个线程由线程池决定，几乎必然换线程，
    /// 那时 ReleaseMutex 会抛 ApplicationException("未同步的代码块")，
    /// 而且是在 using 的 Dispose 里抛，异常会盖掉真正的结果。
    /// 信号量没有线程亲和，可以在任何线程 Release。
    /// <para>命名对象在最后一个句柄关闭后销毁。如果持锁进程退出时还有其他进程持有句柄，
    /// 后者仍需按等待超时处理并关闭自己的句柄。</para>
    /// </remarks>
    public static bool TryAcquire(TimeSpan timeout, out RdpOperationLease? lease, out string reason, string? correlation = null) =>
        TryAcquireCore(InProcess, name => new Semaphore(1, 1, name), timeout, out lease, out reason,
            correlation ?? Guid.NewGuid().ToString("N")[..8]);

    internal static bool TryAcquireCore(SemaphoreSlim inProcess, Func<string, Semaphore> open, TimeSpan timeout,
        out RdpOperationLease? lease, out string reason, string correlation)
    {
        lease = null;
        reason = "";
        var clock = Stopwatch.StartNew();
        var stage = "rdp-operation-lock.wait-in-process";
        var processHeld = false;
        var permitHeld = false;
        Semaphore? semaphore = null;

        try
        {
            processHeld = inProcess.Wait(timeout);
            if (!processHeld)
            {
                FailureLog.Write("rdp-operation-lock.in-process-timeout", correlation: correlation,
                    level: FailureLog.Level.Warning, elapsedMs: clock.ElapsedMilliseconds);
                return Fail("已有另一个 RDP 维护操作正在进行", correlation, out reason);
            }

            var name = GlobalName;
            semaphore = OpenSemaphore(open, name, "rdp-operation-lock.open-global", correlation);
            if (semaphore is null)
            {
                name = LocalName;
                semaphore = OpenSemaphore(open, name, "rdp-operation-lock.open-local", correlation);
            }

            if (semaphore is null)
            {
                return Fail("无法获取跨进程 RDP 维护锁", correlation, out reason);
            }

            stage = "rdp-operation-lock.wait-named";
            permitHeld = semaphore.WaitOne(timeout);
            if (!permitHeld)
            {
                FailureLog.Write(name == GlobalName ? "rdp-operation-lock.global-timeout" : "rdp-operation-lock.local-timeout",
                    correlation: correlation, level: FailureLog.Level.Warning, elapsedMs: clock.ElapsedMilliseconds);
                return Fail("另一个 Yomori 进程正在进行 RDP 维护", correlation, out reason);
            }

            stage = "rdp-operation-lock.create-lease";
            var acquired = semaphore;
            var result = new RdpOperationLease(name, () => Release(acquired, true, inProcess, true, correlation))
            {
                DiagnosticId = correlation,
            };
            FailureLog.Write(name == GlobalName ? "rdp-operation-lock.global-acquired" : "rdp-operation-lock.local-acquired",
                correlation: correlation, level: name == GlobalName ? FailureLog.Level.Info : FailureLog.Level.Warning,
                elapsedMs: clock.ElapsedMilliseconds);
            lease = result;
            return true;
        }
        catch (Exception error)
        {
            FailureLog.Write(stage, error, correlation, elapsedMs: clock.ElapsedMilliseconds);
            return Fail("获取 RDP 维护锁失败", correlation, out reason);
        }
        finally
        {
            if (lease is null) Release(semaphore, permitHeld, inProcess, processHeld, correlation);
        }
    }

    private static bool Fail(string message, string correlation, out string reason)
    {
        reason = $"{message}。诊断编号 {correlation}。";
        return false;
    }

    private static Semaphore? OpenSemaphore(Func<string, Semaphore> open, string name, string operation, string correlation)
    {
        try { return open(name); }
        catch (Exception error)
        {
            FailureLog.Write(operation, error, correlation,
                level: name == GlobalName ? FailureLog.Level.Warning : FailureLog.Level.Error);
            return null;
        }
    }

    private static void Release(Semaphore? semaphore, bool permitHeld, SemaphoreSlim inProcess, bool processHeld, string correlation)
    {
        if (semaphore is not null)
        {
            if (permitHeld)
            {
                try { semaphore.Release(); }
                catch (Exception error) { FailureLog.Write("rdp-operation-lock.release-named", error, correlation); }
            }

            try { semaphore.Dispose(); }
            catch (Exception error) { FailureLog.Write("rdp-operation-lock.close-named", error, correlation); }
        }

        if (!processHeld) return;
        try { inProcess.Release(); }
        catch (Exception error) { FailureLog.Write("rdp-operation-lock.release-in-process", error, correlation); }
    }
}
