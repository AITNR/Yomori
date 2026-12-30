using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Yomori.Models;
using Yomori.Services;
using Yomori.UseCases.Scheduling;

namespace Yomori.ViewModels;

public sealed partial class MainViewModel
{
    private void AddDailyScopes(ExecutionPlan plan, ChannelLaunchPolicy policy = ChannelLaunchPolicy.OnlineOnly,
        IReadOnlyDictionary<string, CalendarLaunchContext>? contexts = null)
    {
        Runs.AppendScheduled(plan, (entry, session) =>
        {
            if (contexts is null) return true;
            if (!contexts.TryGetValue(entry.Channel.Id, out var context))
            {
                FailureLog.Write("calendar.context-missing", correlation: _runBatch.Id,
                    level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
                FinishScopeStartup(session, "缺少日历派发占用", _runBatch.Id, commandId: null);
                return false;
            }
            if (BindCalendarSession(session, context, _runBatch.Id)) return true;
            FailureLog.Write("calendar.session-binding-rejected", correlation: _runBatch.Id,
                level: FailureLog.Level.Warning, localOnly: true, coalesce: true);
            FinishScopeStartup(session, "日历会话归属已变化", _runBatch.Id, commandId: null);
            return false;
        }, remote => _ = RunChannelsAsync(remote, policy: policy, contexts: contexts));
    }
}
