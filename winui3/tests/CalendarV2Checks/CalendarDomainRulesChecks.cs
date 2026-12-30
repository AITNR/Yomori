using System;
using System.Collections.Generic;
using System.Linq;
using Yomori.Domain.Calendar;

internal static class CalendarDomainRulesChecks
{
    public static void Run(Action<bool, string> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        void Check(bool condition, string name) => check(condition, name);

        var epoch = new DateTimeOffset(2026, 12, 28, 0, 0, 0, TimeSpan.Zero);
        CalendarTimeSnapshot Snap(
            DateTime wall,
            long elapsedMilliseconds,
            string timeZoneId = "Asia/Shanghai",
            int offsetMinutes = 480) =>
            new(epoch.AddMilliseconds(elapsedMilliseconds), wall, timeZoneId,
                TimeSpan.FromMinutes(offsetMinutes));
        DateTime Wall(
            int year, int month, int day, int hour, int minute,
            int second = 0, int millisecond = 0) =>
            new(year, month, day, hour, minute, second, millisecond, DateTimeKind.Unspecified);

        Check(CalendarTimeRules.TryParseMinute("00:00", out var firstMinute) && firstMinute == 0,
            "分钟解析接受 00:00");
        Check(CalendarTimeRules.TryParseMinute(" 23:59 ", out var lastMinute) && lastMinute == 1439,
            "分钟解析裁剪空白并接受 23:59");
        foreach (var invalid in new string?[] { null, "", " ", "24:00", "23:60", "7:05", "08:05:00", "abc" })
        {
            Check(!CalendarTimeRules.TryParseMinute(invalid, out var minute) && minute == -1,
                "分钟解析拒绝非法值：" + (invalid ?? "<null>"));
        }

        var day = new DateOnly(2026, 12, 28);
        Check(CalendarTimeRules.DayKey(day) == "2026-12-28", "day key 使用固定 ISO 日期");
        Check(CalendarTimeRules.TryParseDayKey(" 2026-12-28 ", out var parsedDay) && parsedDay == day,
            "day key 解析接受合法日期并裁剪空白");
        Check(!CalendarTimeRules.TryParseDayKey("2026-2-8", out _),
            "day key 解析拒绝非固定宽度日期");
        Check(CalendarTimeRules.SlotKey(day, " slot-a ") == "2026-12-28|slot-a",
            "slot key 稳定组合 day 与裁剪后的时段 ID");

        var baseWall = Wall(2026, 12, 28, 8, 0, 0);
        var baseline = Snap(baseWall, 0);
        Check(CalendarTimeRules.ClassifyTick(
                baseline, Snap(baseWall.AddSeconds(45), 45_000)) == CalendarTickKind.Normal,
            "恰好 45 秒间隔仍为正常 tick");
        Check(CalendarTimeRules.ClassifyTick(
                baseline, Snap(baseWall.AddMilliseconds(45_001), 45_001)) == CalendarTickKind.SleepGap,
            "超过 45 秒间隔识别为睡眠恢复");
        Check(CalendarTimeRules.ClassifyTick(
                baseline, Snap(baseWall.AddSeconds(15), 10_000)) == CalendarTickKind.Normal,
            "恰好 5 秒墙钟偏差仍在跳变容差内");
        Check(CalendarTimeRules.ClassifyTick(
                baseline, Snap(baseWall.AddMilliseconds(15_001), 10_000)) == CalendarTickKind.ClockJump,
            "超过 5 秒墙钟偏差识别为时间跳变");
        Check(CalendarTimeRules.ClassifyTick(
                baseline, Snap(baseWall.AddSeconds(15), 15_000, "UTC", 480)) ==
            CalendarTickKind.TimeZoneOrOffsetChanged,
            "时区 ID 变化优先识别为时区变化");
        Check(CalendarTimeRules.ClassifyTick(
                baseline, Snap(baseWall.AddSeconds(15), 15_000, "Asia/Shanghai", 540)) ==
            CalendarTickKind.TimeZoneOrOffsetChanged,
            "同一时区的 UTC 偏移变化识别为偏移变化");
        Check(CalendarTimeRules.ClassifyTick(
                baseline, Snap(baseWall.AddSeconds(-1), -1_000)) == CalendarTickKind.ClockJump,
            "时间回退识别为时间跳变");

        CalendarOccurrenceKind Occurrence(
            DateTime previousWall,
            DateTime currentWall,
            DateTime occurrenceWall,
            long elapsedMilliseconds) =>
            CalendarTimeRules.ClassifyOccurrence(
                Snap(previousWall, 0), Snap(currentWall, elapsedMilliseconds), occurrenceWall);

        var slotAtEight = Wall(2026, 12, 28, 8, 0, 0);
        var previousBeforeEight = Wall(2026, 12, 28, 7, 59, 55);
        Check(Occurrence(previousBeforeEight, Wall(2026, 12, 28, 8, 0, 20), slotAtEight, 25_000) ==
            CalendarOccurrenceKind.Due,
            "恰好 20 秒启动窗口内到期");
        Check(Occurrence(previousBeforeEight, Wall(2026, 12, 28, 8, 0, 19, 999), slotAtEight, 24_999) ==
            CalendarOccurrenceKind.Due,
            "20 秒窗口内提前 1 毫秒仍到期");
        Check(Occurrence(previousBeforeEight, Wall(2026, 12, 28, 8, 0, 20, 1), slotAtEight, 25_001) ==
            CalendarOccurrenceKind.Missed,
            "超过 20 秒启动窗口标记为错过");
        Check(Occurrence(previousBeforeEight, Wall(2026, 12, 28, 8, 1, 5), slotAtEight, 70_000) ==
            CalendarOccurrenceKind.Missed,
            "跨分钟后的原时段不补跑");
        Check(Occurrence(Wall(2026, 12, 28, 8, 0, 40), Wall(2026, 12, 28, 8, 1, 5),
                Wall(2026, 12, 28, 8, 0, 50), 25_000) == CalendarOccurrenceKind.Missed,
            "上一墙钟 08:00:40 到当前 08:01:05 的正常 tick 延迟 15 秒，计划 08:00:50 因跨分钟标记为错过");
        Check(Occurrence(Wall(2026, 12, 28, 8, 0, 55), Wall(2026, 12, 28, 8, 1, 10),
                Wall(2026, 12, 28, 8, 1, 0), 15_000) == CalendarOccurrenceKind.Due,
            "正常 tick 跨分钟后仍可识别新时段的 20 秒窗口");
        Check(Occurrence(Wall(2026, 12, 28, 8, 0, 0), Wall(2026, 12, 28, 8, 0, 10),
                slotAtEight, 10_000) == CalendarOccurrenceKind.Ignore,
            "不晚于基线墙钟的 occurrence 被忽略");
        Check(Occurrence(Wall(2026, 12, 28, 8, 0, 0), Wall(2026, 12, 28, 8, 0, 10),
                Wall(2026, 12, 28, 8, 0, 20), 10_000) == CalendarOccurrenceKind.Ignore,
            "晚于当前墙钟的 occurrence 被忽略");
        Check(Occurrence(Wall(2026, 12, 28, 23, 59, 50), Wall(2026, 12, 29, 0, 0, 5),
                Wall(2026, 12, 29, 0, 0, 0), 15_000) == CalendarOccurrenceKind.Due,
            "前一日 23:59:50 到次日 00:00:05 延迟 15 秒，跨分钟且在 20 秒窗口内到期");
        Check(Occurrence(Wall(2026, 12, 28, 23, 59, 50), Wall(2026, 12, 29, 0, 0, 20),
                Wall(2026, 12, 29, 0, 0, 0), 30_000) == CalendarOccurrenceKind.Due,
            "跨日午夜恰好 20 秒启动窗口内到期");
        Check(Occurrence(Wall(2026, 12, 28, 23, 59, 50), Wall(2026, 12, 29, 0, 0, 20, 1),
                Wall(2026, 12, 29, 0, 0, 0), 30_001) == CalendarOccurrenceKind.Missed,
            "跨日午夜超过 20 秒启动窗口标记为错过");
        Check(CalendarTimeRules.ClassifyOccurrence(
                Snap(Wall(2026, 12, 28, 7, 59, 20), 0),
                Snap(Wall(2026, 12, 28, 8, 0, 10), 50_000), slotAtEight) ==
            CalendarOccurrenceKind.Missed,
            "睡眠恢复即使落在 20 秒内也不补跑");
        Check(CalendarTimeRules.ClassifyOccurrence(
                Snap(Wall(2026, 12, 28, 7, 59, 50), 0),
                Snap(Wall(2026, 12, 28, 8, 0, 10), 5_000), slotAtEight) ==
            CalendarOccurrenceKind.Missed,
            "时间跳变即使落在 20 秒内也不补跑");

        var runDay = new DateOnly(2026, 12, 28);
        CalendarRunClaim Claim(string slotId, string channelId, string token, DateOnly? claimDay = null) =>
            new(claimDay ?? runDay, slotId, channelId, token);

        var existing = Claim("slot-a", "Remote", "old-token");
        Check(!CalendarRunRules.IsOccupied(new[] { existing },
                Claim("slot-a", "Remote", "next-token", runDay.AddDays(1))),
            "不同日期的同 slot/通路不占用");
        Check(!CalendarRunRules.IsOccupied(new[] { existing }, Claim("slot-a", "", "local-token")),
            "同日不同通道不占用");
        Check(!CalendarRunRules.IsOccupied(new[] { existing }, Claim("slot-b", "Remote", "other-slot")),
            "同日不同时段不占用");
        Check(CalendarRunRules.IsOccupied(new[] { existing }, Claim(" SLOT-A ", " remote ", "other-token")),
            "同日同时段同通道按稳定身份占用");
        Check(CalendarRunRules.IsOccupied(
                new[] { Claim("*", "Remote", "slot-wild") }, Claim("slot-b", "Other", "new-token")),
            "时段通配阻断同日任意通道");
        Check(CalendarRunRules.IsOccupied(
                new[] { Claim("slot-a", "*", "channel-wild") }, Claim("slot-b", "Remote", "new-token")),
            "通道通配阻断同日任意时段");
        Check(CalendarRunRules.IsOccupied(
                new[] { existing }, Claim("*", "Remote", "candidate-wild")),
            "候选记录带通配时阻断同日占用");
        Check(!CalendarRunRules.IsOccupied(
                new[] { Claim("*", "*", "other-day", runDay.AddDays(1)) },
                Claim("slot-a", "Remote", "new-token")),
            "通配占用只阻断同一日期");
        Check(CalendarRunRules.IsOccupied(Array.Empty<CalendarRunClaim>(),
                Claim(" ", "Remote", "ignored-token")),
            "公开 IsOccupied 拒绝缺少 SlotId 的候选");
        Check(CalendarRunRules.IsOccupied(Array.Empty<CalendarRunClaim>(),
                Claim("slot-a", "Remote", " ")),
            "公开 IsOccupied 拒绝缺少 Token 的候选");

        var invalidExistingClaims = new (CalendarRunClaim[] Runs, string Label)[]
        {
            (new CalendarRunClaim[] { null! }, "null existing run"),
            (new[] { Claim(" ", "Remote", "slot-missing-token") }, "空 SlotId"),
            (new[] { Claim("slot-a", "Remote", " ") }, "空 Token"),
        };
        foreach (var invalidExisting in invalidExistingClaims)
        {
            Check(CalendarRunRules.IsOccupied(
                    invalidExisting.Runs,
                    Claim("slot-b", "Remote", "next-token")),
                "IsOccupied 对无效历史占用 fail-closed：" + invalidExisting.Label);
            var rejectedPlan = CalendarRunRules.PlanClaims(
                invalidExisting.Runs,
                new[] { Claim("slot-b", "Remote", "next-token") });
            Check(rejectedPlan.Count == 1 && !rejectedPlan[0].Accepted &&
                rejectedPlan[0].Rejection == CalendarRunClaimRejection.Occupied,
                "PlanClaims 对无效历史占用 fail-closed：" + invalidExisting.Label);
        }

        var missingSlotPlan = CalendarRunRules.PlanClaims(
            Array.Empty<CalendarRunClaim>(),
            new[] { Claim(" ", "Remote", "missing-slot-token") });
        Check(missingSlotPlan.Count == 1 && !missingSlotPlan[0].Accepted &&
            missingSlotPlan[0].Rejection == CalendarRunClaimRejection.MissingSlot,
            "PlanClaims 拒绝缺少 SlotId 的候选");
        var missingTokenPlan = CalendarRunRules.PlanClaims(
            Array.Empty<CalendarRunClaim>(),
            new[] { Claim("slot-a", "Remote", " ") });
        Check(missingTokenPlan.Count == 1 && !missingTokenPlan[0].Accepted &&
            missingTokenPlan[0].Rejection == CalendarRunClaimRejection.MissingToken,
            "PlanClaims 拒绝缺少 Token 的候选");

        var wildcardAutomatic = CalendarRunRules.PlanClaims(
            new[] { Claim("*", "Remote", "wild-token") },
            new[] { Claim("slot-b", "Other", "auto-new") });
        Check(wildcardAutomatic.Count == 1 && !wildcardAutomatic[0].Accepted &&
            wildcardAutomatic[0].Rejection == CalendarRunClaimRejection.Occupied,
            "合法通配历史记录继续阻断自动占用");

        var automatic = CalendarRunRules.PlanClaims(
            new[] { existing }, new[] { Claim("slot-a", "Remote", "auto-new") });
        Check(automatic.Count == 1 && !automatic[0].Accepted &&
            automatic[0].Rejection == CalendarRunClaimRejection.Occupied,
            "自动调度拒绝已占用时段");

        var concurrentClaims = CalendarRunRules.PlanClaims(
            Array.Empty<CalendarRunClaim>(),
            new[] { Claim("slot-a", "Remote", "token-1"), Claim("slot-a", "Remote", "token-2") });
        Check(concurrentClaims.Count == 2 && concurrentClaims[0].Accepted &&
            !concurrentClaims[1].Accepted &&
            concurrentClaims[1].Rejection == CalendarRunClaimRejection.Occupied,
            "同一批次两个并发占用只有首个成功");

        var manual = CalendarRunRules.PlanClaims(
            new[] { existing }, new[] { Claim("SLOT-A", "remote", "manual-new-token") },
            allowHistoricalRepeat: true);
        Check(manual.Count == 1 && manual[0].Accepted,
            "手动重跑使用新 Token 可重复登记历史占用");
        var manualTokenReuse = CalendarRunRules.PlanClaims(
            new[] { existing }, new[] { Claim("slot-a", "Remote", "old-token") },
            allowHistoricalRepeat: true);
        Check(!manualTokenReuse[0].Accepted &&
            manualTokenReuse[0].Rejection == CalendarRunClaimRejection.DuplicateToken,
            "手动重跑不能复用历史 Token");
        var manualDuplicate = CalendarRunRules.PlanClaims(
            new[] { existing },
            new[] { Claim("slot-a", "Remote", "manual-1"), Claim("slot-a", "Remote", "manual-2") },
            allowHistoricalRepeat: true);
        Check(manualDuplicate[0].Accepted && !manualDuplicate[1].Accepted &&
            manualDuplicate[1].Rejection == CalendarRunClaimRejection.DuplicateInRequest,
            "手动重跑同一请求中的重复时段仍只接受一次");
        var manualCaseDuplicate = CalendarRunRules.PlanClaims(
            new[] { existing },
            new[]
            {
                Claim("slot-a", "Remote", "manual-case-1"),
                Claim(" SLOT-A ", " remote ", "manual-case-2"),
            },
            allowHistoricalRepeat: true);
        Check(manualCaseDuplicate[0].Accepted && !manualCaseDuplicate[1].Accepted &&
            manualCaseDuplicate[1].Rejection == CalendarRunClaimRejection.DuplicateInRequest,
            "手动重复请求按 Slot 与通道大小写不敏感去重");
        var duplicateToken = CalendarRunRules.PlanClaims(
            Array.Empty<CalendarRunClaim>(),
            new[] { Claim("slot-a", "Remote", "same-token"), Claim("slot-b", "Remote", "same-token") });
        Check(duplicateToken[0].Accepted && !duplicateToken[1].Accepted &&
            duplicateToken[1].Rejection == CalendarRunClaimRejection.DuplicateToken,
            "不同占用记录不能共享同一 Token");

        var planInput = new List<CalendarRunClaim>
        {
            Claim("slot-a", "Remote", "readonly-token"),
        };
        var readonlyPlan = CalendarRunRules.PlanClaims(
            Array.Empty<CalendarRunClaim>(), planInput);
        planInput.Clear();
        var planList = readonlyPlan as IList<CalendarRunClaimDecision>;
        var planMutationRejected = false;
        if (planList is not null)
        {
            try
            {
                planList[0] = new CalendarRunClaimDecision(
                    Claim("slot-b", "Remote", "replacement-token"),
                    false, CalendarRunClaimRejection.Occupied);
            }
            catch (NotSupportedException)
            {
                planMutationRejected = true;
            }
        }
        Check(readonlyPlan is not CalendarRunClaimDecision[] &&
            planList is { IsReadOnly: true } && planMutationRejected &&
            planInput.Count == 0 && readonlyPlan.Count == 1 &&
            readonlyPlan[0].Claim.Token == "readonly-token",
            "PlanClaims 返回只读集合，不能强转或通过别名修改");

        var initialBinding = new CalendarRunBatchState(null, "claimed");
        var firstBinding = CalendarRunRules.DecideBatchBinding(
            initialBinding, " batch-a ", " dispatched ");
        Check(firstBinding.Accepted && firstBinding.Changed && firstBinding.ShouldWrite &&
            firstBinding.State.BatchId == "batch-a" && firstBinding.State.Status == "dispatched",
            "首次非空批次绑定并规范化状态");
        var sameBinding = CalendarRunRules.DecideBatchBinding(
            firstBinding.State, "batch-a", "dispatched");
        Check(sameBinding.Accepted && !sameBinding.Changed && !sameBinding.ShouldWrite,
            "相同批次和状态无变化时不写");
        var emptyAfterBinding = CalendarRunRules.DecideBatchBinding(
            firstBinding.State, " ", "dispatch_failed");
        Check(!emptyAfterBinding.Accepted && !emptyAfterBinding.Changed &&
            emptyAfterBinding.Rejection == CalendarBatchBindingRejection.EmptyBatchAfterBinding &&
            emptyAfterBinding.State == firstBinding.State,
            "首次绑定后的空批次回写被拒绝且状态不变");
        var otherBatch = CalendarRunRules.DecideBatchBinding(
            firstBinding.State, "batch-b", "dispatch_failed");
        Check(!otherBatch.Accepted && !otherBatch.Changed &&
            otherBatch.Rejection == CalendarBatchBindingRejection.BoundToDifferentBatch &&
            otherBatch.State == firstBinding.State,
            "首次绑定后的异批次回写被拒绝且状态不变");

        var raceState = initialBinding;
        var bindingWinners = 0;
        foreach (var batch in new[] { "batch-a", "batch-b" })
        {
            var result = CalendarRunRules.DecideBatchBinding(raceState, batch, "dispatched");
            if (result.Accepted && result.Changed) bindingWinners++;
            raceState = result.State;
        }
        Check(bindingWinners == 1 && raceState.BatchId == "batch-a" &&
            raceState.Status == "dispatched",
            "并发首次绑定顺序提交后只有一个批次成功");

        var dispatchFailed = new CalendarRunBatchState("batch-a", "dispatch_failed");
        var lateDispatched = CalendarRunRules.DecideBatchBinding(
            dispatchFailed, "batch-a", "dispatched");
        Check(!lateDispatched.Accepted && !lateDispatched.Changed &&
            lateDispatched.Rejection == CalendarBatchBindingRejection.DispatchFailurePreserved &&
            lateDispatched.State == dispatchFailed,
            "dispatch_failed 保留且不被迟到状态覆盖");
        var repeatedFailure = CalendarRunRules.DecideBatchBinding(
            dispatchFailed, "batch-a", " dispatch_failed ");
        Check(!repeatedFailure.Accepted && !repeatedFailure.Changed,
            "dispatch_failed 重复回写被拒绝且不写");
        var firstFailure = CalendarRunRules.DecideBatchBinding(
            firstBinding.State, "batch-a", "dispatch_failed");
        Check(firstFailure.Accepted && firstFailure.Changed &&
            firstFailure.State.Status == "dispatch_failed",
            "已绑定批次可首次记录 dispatch_failed");

        CalendarChannelCandidate Channel(
            string id, string target, int port = 0, bool local = false) =>
            new(id, target, port, local);

        var duplicateTarget = CalendarChannelConflictRules.Evaluate(
            new[] { Channel("a", "Target/A", 5001), Channel("b", "target/a", 5002) }, 0, 10);
        Check(duplicateTarget.Decisions[0].Accepted &&
            !duplicateTarget.Decisions[1].Accepted &&
            duplicateTarget.Decisions[1].Conflict == CalendarChannelConflictKind.DuplicateTarget &&
            duplicateTarget.Decisions[1].BlockingChannelId == "a",
            "目标会话重复拒绝后项并记录占用通道");

        var duplicatePort = CalendarChannelConflictRules.Evaluate(
            new[] { Channel("a", "target-a", 5001), Channel("b", "target-b", 5001) }, 0, 10);
        Check(duplicatePort.Decisions[0].Accepted &&
            !duplicatePort.Decisions[1].Accepted &&
            duplicatePort.Decisions[1].Conflict == CalendarChannelConflictKind.DuplicateAgentPort &&
            duplicatePort.Decisions[1].BlockingChannelId == "a",
            "远程代理端口重复拒绝后项并记录占用通道");

        var portRejectKeepsTarget = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("a", "target-a", 5001),
                Channel("b", "target-b", 5001),
                Channel("c", "target-b", 5002),
            }, 0, 10);
        Check(portRejectKeepsTarget.Decisions[2].Accepted &&
            portRejectKeepsTarget.RemoteCapacityUsed == 2 &&
            portRejectKeepsTarget.RemoteCapacityRemaining == 8,
            "端口冲突拒绝项不消耗目标会话或远程并发额度");

        var targetRejectKeepsPort = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("a", "target-a", 5001),
                Channel("b", "target-a", 5002),
                Channel("c", "target-b", 5002),
            }, 0, 10);
        Check(targetRejectKeepsPort.Decisions[2].Accepted &&
            targetRejectKeepsPort.RemoteCapacityUsed == 2,
            "目标冲突拒绝项不消耗代理端口或远程并发额度");

        var localNoCapacity = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("local", "local/user", 0, true),
                Channel("remote-1", "target-1", 5001),
                Channel("remote-2", "target-2", 5002),
            }, 0, 1);
        Check(localNoCapacity.Decisions[0].Accepted &&
            localNoCapacity.Decisions[1].Accepted &&
            !localNoCapacity.Decisions[2].Accepted &&
            localNoCapacity.Decisions[2].Conflict == CalendarChannelConflictKind.RemoteConcurrencyLimit &&
            localNoCapacity.RemoteCapacityUsed == 1 &&
            localNoCapacity.RemoteCapacityRemaining == 0,
            "本地项不消耗远程并发额度，远程上限按实际远程项计算");

        var localDoesNotUsePort = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("local", "local/user", 5001, true),
                Channel("remote-1", "target-1", 5001),
            }, 0, 1);
        Check(localDoesNotUsePort.Decisions[0].Accepted &&
            localDoesNotUsePort.Decisions[1].Accepted,
            "本地项不占用远程代理端口");

        var remoteLimitRejectKeepsTarget = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("remote-1", "target-1", 5001),
                Channel("remote-2", "target-2", 5002),
                Channel("local", "target-2", 0, true),
            }, 0, 1);
        Check(remoteLimitRejectKeepsTarget.Decisions[0].Accepted &&
            remoteLimitRejectKeepsTarget.Decisions[1].Conflict ==
            CalendarChannelConflictKind.RemoteConcurrencyLimit &&
            remoteLimitRejectKeepsTarget.Decisions[2].Accepted,
            "远程并发拒绝项不消耗目标额度，后续本地项仍可使用同一目标");

        var remoteAtLimit = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("local", "local/user", 0, true),
                Channel("remote-1", "target-1", 5001),
            }, 2, 2);
        Check(remoteAtLimit.Decisions[0].Accepted &&
            remoteAtLimit.Decisions[1].Conflict == CalendarChannelConflictKind.RemoteConcurrencyLimit &&
            remoteAtLimit.RemoteCapacityUsed == 0 &&
            remoteAtLimit.RemoteCapacityRemaining == 0,
            "已有远程会话达到上限时本地项仍可接受");

        var invalidCandidates = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("empty-target", "", 5001),
                Channel("blank-target", "   ", 5002),
                Channel("", "reusable-channel-target", 5003),
                Channel("   ", "reusable-channel-target", 5004),
                Channel("wildcard", "*", 5001),
                Channel("zero-port", "reusable-target", 0),
                Channel("negative-port", "reusable-target", -1),
                Channel("oversize-port", "reusable-target", 65536),
                Channel("", "local-invalid", 0, true),
                Channel("valid-after-invalid-a", "reusable-target", 5001),
                Channel("valid-after-invalid-b", "reusable-channel-target", 5002),
            }, 0, 10);
        Check(invalidCandidates.Decisions.Take(9).All(decision =>
                !decision.Accepted &&
                decision.Conflict == CalendarChannelConflictKind.InvalidCandidate &&
                decision.BlockingChannelId is null) &&
            invalidCandidates.Decisions[9].Accepted &&
            invalidCandidates.Decisions[10].Accepted &&
            invalidCandidates.RemoteCapacityUsed == 2 &&
            invalidCandidates.RemoteCapacityRemaining == 8,
            "空目标、空通道、通配目标和非法远程端口均拒绝且不占用资源或误伤后续候选");

        var boundaryPorts = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("port-min", "target-port-min", 1),
                Channel("port-max", "target-port-max", 65535),
            }, 0, 10);
        Check(boundaryPorts.Decisions[0].Accepted &&
            boundaryPorts.Decisions[1].Accepted &&
            boundaryPorts.RemoteCapacityUsed == 2,
            "有效远程 TCP 端口边界 1 与 65535 被接受");

        var wildcardCandidate = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("wildcard", "*", 5001),
                Channel("valid-a", "target-valid-a", 5001),
                Channel("valid-b", "target-valid-b", 5002),
            }, 0, 10);
        Check(!wildcardCandidate.Decisions[0].Accepted &&
            wildcardCandidate.Decisions[0].Conflict ==
            CalendarChannelConflictKind.InvalidCandidate &&
            wildcardCandidate.Decisions[1].Accepted &&
            wildcardCandidate.Decisions[2].Accepted &&
            wildcardCandidate.RemoteCapacityUsed == 2,
            "通配目标候选被拒绝且不阻断独立合法候选");

        var remoteLimitThenSamePort = CalendarChannelConflictRules.Evaluate(
            new[]
            {
                Channel("remote-1", "target-1", 5001),
                Channel("remote-limit", "target-2", 5002),
                Channel("remote-same-port", "target-3", 5002),
                Channel("local-same-target", "target-2", 5002, true),
            }, 0, 1);
        Check(remoteLimitThenSamePort.Decisions[0].Accepted &&
            remoteLimitThenSamePort.Decisions[1].Conflict ==
            CalendarChannelConflictKind.RemoteConcurrencyLimit &&
            remoteLimitThenSamePort.Decisions[2].Conflict ==
            CalendarChannelConflictKind.RemoteConcurrencyLimit &&
            remoteLimitThenSamePort.Decisions[2].BlockingChannelId is null &&
            remoteLimitThenSamePort.Decisions[3].Accepted &&
            remoteLimitThenSamePort.RemoteCapacityUsed == 1 &&
            remoteLimitThenSamePort.RemoteCapacityRemaining == 0,
            "远程并发拒绝项不登记目标或端口，同端口后续候选不报端口冲突");

        var conflictInput = new List<CalendarChannelCandidate>
        {
            Channel("readonly-a", "target-readonly", 5001),
        };
        var readonlyConflict = CalendarChannelConflictRules.Evaluate(conflictInput, 0, 10);
        conflictInput.Clear();
        var conflictList =
            readonlyConflict.Decisions as IList<CalendarChannelConflictDecision>;
        var conflictMutationRejected = false;
        if (conflictList is not null)
        {
            try
            {
                conflictList[0] = new CalendarChannelConflictDecision(
                    Channel("replacement", "target-replacement", 5002),
                    false, CalendarChannelConflictKind.InvalidCandidate, null);
            }
            catch (NotSupportedException)
            {
                conflictMutationRejected = true;
            }
        }
        Check(readonlyConflict.Decisions is not CalendarChannelConflictDecision[] &&
            conflictList is { IsReadOnly: true } && conflictMutationRejected &&
            conflictInput.Count == 0 && readonlyConflict.Decisions.Count == 1 &&
            readonlyConflict.Decisions[0].Candidate.ChannelId == "readonly-a",
            "冲突结果集合只读，不能强转或通过输入列表别名修改");
    }
}
