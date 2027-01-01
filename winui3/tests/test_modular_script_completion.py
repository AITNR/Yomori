"""P8 §14.10. Inspect source only, without running the queue or the agent.

These checks follow the current explicit branches and event forwarders. They
do not resolve arbitrary callees, conditional compilation or concurrent exits.
"""

from pathlib import Path
import re
import unittest
from unittest.mock import patch


WINUI = Path(__file__).resolve().parents[1]
SCRIPT = WINUI / "src/Yomori.App/Services/ScriptRunner.cs"
AGENT = WINUI / "agent-rs/src"

# Leave Rust lifetimes alone. Keep a placeholder for literal arguments so
# removing a string cannot join the tokens on either side into a new call.
_TOKEN = re.compile(
    r'//[^\n]*|/\*|r(#+)".*?"\1|@"(?:""|[^"])*"|'
    r"""\$?"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])'""", re.S)


def masked(path):
    text = path.read_text(encoding="utf-8-sig")
    result = []
    pos = 0
    while token := _TOKEN.search(text, pos):
        result.append(text[pos:token.start()])
        result.append(" " if token[0].startswith("/") else '""')
        pos = token.end()
        if token[0] == "/*":
            # Rust block comments nest, C# block comments do not.
            depth = 1
            for delimiter in re.finditer(r"/\*|\*/", text[pos:]):
                if delimiter[0] == "*/":
                    depth -= 1
                elif path.suffix == ".rs":
                    depth += 1
                if not depth:
                    pos += delimiter.end()
                    break
            else:
                raise AssertionError(f"Unclosed comment in {path.name}")
    return "".join(result) + text[pos:]


def split_block(code, header):
    """Return the prefix, body and suffix of the specified braced construct."""
    before, found, rest = code.partition(header + "{")
    if not found:
        raise AssertionError(f"Missing block {header}")
    depth = 1
    for brace in re.finditer(r"[{}]", rest):
        depth += 1 if brace[0] == "{" else -1
        if not depth:
            return before, rest[:brace.start()], rest[brace.end():]
    raise AssertionError(f"Unclosed block {header}")


def method(code, name):
    decl = (rf"\b(?:fn|(?:private|internal|public)\s+[\w<>?. ]+)\s+{name}\s*"
            r"\([^;{}]*\)\s*(?:->\s*\w+\s*)?(?=\{)")
    matches = list(re.finditer(decl, code))
    if len(matches) != 1:
        raise AssertionError(f"Expected one declaration of {name}, found {len(matches)}")
    body = split_block(code[matches[0].end():], "")[1]
    return "".join(body.split())


def local_decl(name):
    return (rf"\b(?:RunOutcome|void|bool|string|int|long|double|"
            rf"Task(?:<[^>]+>)?|ValueTask(?:<[^>]+>)?)\s*"
            rf"{name}\s*\([^;{{}}]*\)\s*(?=\{{)")


def local_function(code, name):
    matches = list(re.finditer(local_decl(name), code))
    if len(matches) != 1:
        raise AssertionError(f"Expected one local function {name}, found {len(matches)}")
    _, body, _ = split_block(code[matches[0].end():], "")
    return "".join(body.split())


def without_local_function(code, name):
    match = re.search(local_decl(name), code)
    if not match:
        raise AssertionError(f"Missing local function {name}")
    _, _, suffix = split_block(code[match.end():], "")
    return code[:match.start()] + suffix


# Include bypasses of the normal raisers, e.g. a second InvokeSafely or a
# direct TaskCompleted?.Invoke. Only count calls on the selected path.
_CALLS = (r"(?:MarkTaskError|RecordTaskIssue|RaiseTaskCompleted|RaiseFinished)\("
          r"|InvokeSafely(?:<[^>]+>)?\((?:this\.)?(?:TaskError|TaskCompleted|Finished),"
          r"|\b(?:TaskError|TaskCompleted|Finished)(?:\??\.Invoke)?\(")


def trace(code, *milestones):
    return re.findall("|".join([_CALLS, *map(re.escape, milestones)]), code)


def before_statement(body, statement):
    """Find a direct unconditional statement, excluding nested alternatives."""
    for match in re.finditer(r"(?:^|(?<=[;}]))" + re.escape(statement), body):
        prefix = body[:match.start()]
        if prefix.count("{") == prefix.count("}"):
            return prefix
    raise AssertionError(f"Missing top-level {statement}")


def completions(body):
    return re.findall(r"step\.Completion=new\([^;]*\);", body)


def after_top_level_return(body):
    depth = 0
    for pos, char in enumerate(body):
        if char == "{":
            depth += 1
        elif char == "}":
            depth -= 1
        elif depth == 0 and body.startswith("return", pos) and (
                pos == 0 or not (body[pos - 1].isalnum() or body[pos - 1] == "_")):
            end = body.find(";", pos)
            if end == -1:
                raise AssertionError("Top-level return without semicolon")
            return body[end + 1:]
    raise AssertionError("Missing top-level return")


class LocalCompletion(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.code = masked(SCRIPT)
        cls.steps = masked(SCRIPT.parent / "Scripting/ScriptTaskStepService.cs")
        cls.timeout = masked(SCRIPT.parent / "Scripting/ScriptTaskTimeout.cs")
        cls.core = method(cls.code, "RunOneTaskCore")
        cls.raw = re.sub(r"\s+", " ", SCRIPT.read_text(encoding="utf-8-sig"))
        cls.before, cls.failure, cls.after = split_block(
            method(cls.code, "RunCore"), "if(outcome==RunOutcome.CleanupUnconfirmed)")

    def test_no_publication_before_failure_or_in_finally(self):
        # An empty queue returns immediately. A thrown task only reports its
        # own exception when Resolve did NOT choose CleanupUnconfirmed.
        entry, _, work = split_block(self.before, "if(total==0)")
        work, exception, released = split_block(work, "if(outcome!=RunOutcome.CleanupUnconfirmed)")
        self.assertEqual(trace(exception, "step.Completion="), ["MarkTaskError(", "step.Completion="])
        released, manual, common = split_block(
            released, "if(_stopRequested&&outcome==RunOutcome.CleanupUnconfirmed)")
        self.assertIn("CleanupForStop)", manual)
        self.assertNotIn("return", released + manual + common)
        final = split_block(self.after, "finally")[1]
        for stop in (False, True):
            with self.subTest(manual_stop=stop):
                path = entry + work + released + (manual if stop else "") + common
                self.assertEqual(trace(path + final), [])

    def test_zero_task_finishes_once_without_queue_or_finally_publication(self):
        entry, zero, _ = split_block(self.before, "if(total==0)")
        final = split_block(self.after, "finally")[1]
        self.assertEqual(trace(entry + zero + final), ["RaiseFinished("])
        self.assertEqual(zero.count("RaiseFinished(EndReason.Completed);"), 1)
        self.assertTrue(zero.endswith("return;"))
        self.assertNotIn("RaiseTaskCompleted(", zero)

    def test_cleanup_reports_one_error_then_completes_before_queue_end(self):
        failed = self.failure
        for statement in ("MarkTaskError(message,task.DisplayName);", "_stats.AddRecord(",
                          "RaiseTaskCompleted(", "RaiseFinished(EndReason.CleanupUnconfirmed);", "return;"):
            before_statement(failed, statement)
        self.assertIn("SessionFinishOverride=SessionFinishModes.Keep;", failed)
        self.assertIn("_stopCancellation.Cancel();", failed)
        keep = failed.index("SessionFinishOverride=SessionFinishModes.Keep;")
        cancel = failed.index("_stopCancellation.Cancel();")
        self.assertEqual(failed.count("SessionFinishOverride="), 1)
        self.assertLess(keep, cancel)
        self.assertLess(cancel, failed.index("MarkTaskError("))
        self.assertEqual(trace(failed, "SessionFinishOverride=SessionFinishModes.Keep;",
                               "_stopCancellation.Cancel();", "_stats.AddRecord(", "SaveAbnormalReport(",
                               "SaveStatsQuietly(", "return", "break;", "continue;"), [
            "SessionFinishOverride=SessionFinishModes.Keep;", "_stopCancellation.Cancel();",
            "MarkTaskError(", "_stats.AddRecord(", "RaiseTaskCompleted(",
            "SaveAbnormalReport(", "SaveStatsQuietly(", "RaiseFinished(", "return",
        ])

    def test_timeout_reports_its_own_error_before_cleanup_failure(self):
        timeout = split_block(self.core, "if(timeoutSeconds>0&&elapsed>=timeoutSeconds)")[1]
        self.assertEqual(trace(method(self.code, "HandleTimeout")), [])
        self.assertEqual(trace(method(self.timeout, "HandleTimeout")), [])
        before_statement(timeout, "MarkTaskError(timeoutMessage,name);")
        before_statement(timeout, "returntimeoutOutcome;")
        self.assertEqual(trace(timeout, "HandleTimeout(", "step.Completion=", "return"), [
            "HandleTimeout(", "MarkTaskError(", "step.Completion=", "return",
        ])
        # Two different errors, but just one completion and one queue end.
        self.assertEqual(trace(timeout + self.failure), [
            "MarkTaskError(", "MarkTaskError(", "RaiseTaskCompleted(", "RaiseFinished(",
        ])

    def test_failure_producers_and_report_writers_do_not_send_events(self):
        for name in ("RunWaitTask", "RunOneTask", "RunSubtasksAsync", "Resolve",
                     "CloseGamesAfterScriptExit", "CleanupForStop", "SaveAbnormalReport",
                     "SaveStatsQuietly", "StopAllExternalLogTails"):
            with self.subTest(method=name):
                self.assertEqual(trace(method(self.code, name)), [])
        self.assertEqual(trace(method(self.steps, "RunWaitTask")), [])
        exit_cleanup = masked(SCRIPT.parent / "Scripting/ScriptTaskExitCleanup.cs")
        self.assertEqual(trace(method(exit_cleanup, "CloseGamesAfterScriptExit")), [])
        subtask = masked(SCRIPT.parent / "Scripting/ScriptSubtaskService.cs")
        for name in ("StartWorker", "JoinWorker", "RunSubtasksAsync", "StartSubtask", "StopSubtaskProcess", "DisposeSubtaskProcess"):
            self.assertEqual(trace(method(subtask, name)), [])

    def test_confirm_and_monitor_failures_leave_publication_to_queue(self):
        # Immediate launch rejections have their own completion before the
        # script starts. On a running script, distinct launch/monitor errors
        # can precede cleanup failure. Follow each return, not a global count.
        before, waiting, script = split_block(self.core, "if(TaskKinds.IsWait(task.TaskKind))")
        self.assertEqual(trace(waiting), [])
        launch, found, active = script.partition("started();")
        self.assertTrue(found)
        for section in (before, launch):
            *rejections, remaining = section.split("returnRunOutcome.Continue;")
            for rejection in rejections:
                self.assertEqual(trace(rejection), ["MarkTaskError(", "RaiseTaskCompleted("])
            self.assertEqual(trace(remaining), [])
        self.assertEqual(trace(split_block(active, "RunOutcomeFinishUnconfirmed()")[1]), [])
        for helper in ("FinishUnconfirmed", "FinishLaunchFailure", "FinishWithLog"):
            active = without_local_function(active, helper)
        # There is an earlier monitorOkWindow guard that only probes a window.
        # Advance past each branch before looking for the next failure site.
        for guard, exit_call, expected in (
            ("!confirmed&&!_stopRequested&&step.Cleanup.Failureisnull", None,
             ["MarkTaskError("]),
            ("!complete", "returnFinishLaunchFailure(", ["returnFinishLaunchFailure("]),
            ("monitorOkWindow", "returnFinishLaunchFailure(", ["returnFinishLaunchFailure("]),
            ("trackOkAp&&exitCode!=0", "returnFinishWithLog(",
             ["MarkTaskError(", "returnFinishWithLog("]),
            ("timeoutSeconds>0&&elapsed>=timeoutSeconds", "returntimeoutOutcome;",
             ["MarkTaskError(", "returntimeoutOutcome;"]),
        ):
            with self.subTest(guard=guard):
                left, error, active = split_block(active, f"if({guard})")
                self.assertEqual(trace(left), [])
                self.assertEqual(trace(error, exit_call) if exit_call else trace(error), expected)
        self.assertEqual(trace(active), [])

    def test_launch_failure_helper_reports_once_and_routes_cleanup_and_completion(self):
        launch_failure = local_function(self.core, "FinishLaunchFailure")
        with_log = local_function(self.core, "FinishWithLog")
        unconfirmed = local_function(self.core, "FinishUnconfirmed")

        self.assertEqual(trace(launch_failure), ["MarkTaskError("])
        self.assertEqual(launch_failure.count("MarkTaskError("), 1)
        self.assertEqual(trace(launch_failure, "step.Cleanup.Record(", "step.Cleanup.Check(",
                               "return", "FinishWithLog(", "FinishUnconfirmed("), [
            "MarkTaskError(", "step.Cleanup.Record(", "step.Cleanup.Check(",
            "return", "FinishWithLog(", "FinishUnconfirmed(",
        ])
        for helper in (launch_failure, with_log, unconfirmed):
            with self.subTest(helper=helper[:20]):
                self.assertEqual(after_top_level_return(helper), "")
        for completion in (with_log, unconfirmed):
            with self.subTest(completion=completion[:20]):
                self.assertEqual(trace(launch_failure + completion, "return"),
                                 ["MarkTaskError(", "return", "return"])
        self.assertIn("if(!evidenceComplete)step.Cleanup.Record(newCleanupResult(false,",
                      launch_failure)
        self.assertIn("elseif(!_stopRequested)step.Cleanup.Check(", launch_failure)
        self.assertEqual(
            launch_failure.count(
                "returnstep.Cleanup.Failureisnull?FinishWithLog(failure,abnormal:true):FinishUnconfirmed();"
            ),
            1,
        )
        self.assertEqual(re.findall(r"\bFinishWithLog\(", launch_failure), ["FinishWithLog("])
        self.assertEqual(re.findall(r"\bFinishUnconfirmed\(", launch_failure),
                         ["FinishUnconfirmed("])

        self.assertEqual(trace(with_log + unconfirmed), [])
        self.assertEqual(completions(with_log),
                         ['step.Completion=new(elapsedDone,status,abnormal,status);'])
        self.assertIn("returnRunOutcome.Continue;", with_log)
        self.assertEqual(completions(unconfirmed),
                         ['step.Completion=new((int)stopwatch.Elapsed.TotalSeconds,null,true);'])
        self.assertIn("returnRunOutcome.CleanupUnconfirmed;", unconfirmed)

        executable = self.core
        for helper in ("FinishUnconfirmed", "FinishLaunchFailure", "FinishWithLog"):
            executable = without_local_function(executable, helper)
        call = "returnFinishLaunchFailure(failure,complete);"
        self.assertEqual(executable.count(call), 2)
        _, incomplete, after_incomplete = split_block(executable, "if(!complete)")
        self.assertIn(call, incomplete)
        _, unverified_window, _ = split_block(after_incomplete, "if(monitorOkWindow)")
        self.assertIn(call, unverified_window)
        self.assertEqual(trace(incomplete + unverified_window), [])

        self.assertEqual(trace(incomplete + launch_failure + unconfirmed), ["MarkTaskError("])
        for completion in (with_log, unconfirmed):
            self.assertEqual(trace(unverified_window + launch_failure + completion),
                             ["MarkTaskError("])

    def test_launch_confirmation_and_finish_task_event_budget(self):
        launch = masked(SCRIPT.parent / "Scripting/ScriptLaunchConfirmation.cs")
        confirm = method(launch, "ConfirmLaunchSuccess")
        relay = method(launch, "TryConfirmRelayLaunch")
        self.assertEqual(method(self.code, "ConfirmLaunchSuccess"),
            "returnScriptLaunchConfirmation.ConfirmLaunchSuccess(task,process,name,stopwatch,monitorSpec,"
            "windowDiagnostics,()=>_stopRequested||cleanup.Failureisnotnull,"
            "()=>WaitIfPaused(cleanup),milliseconds=>WaitPoll(milliseconds),PollTrackedProcess,"
            "force=>scope.Observe(force),IsMonitorPresent,ProcessNamesForTask,Log,MarkTaskError);")
        finish_task = method(self.steps, "RunFinishTask")
        self.assertEqual(method(self.code, "RunFinishTask"),
                         "returnScriptTaskStepService.RunFinishTask(task,index,total,_runsInRemoteSession,"
                         "action=>SessionFinishOverride=action,Log,RaiseTaskCompleted);")

        self.assertEqual(trace(relay), [])
        self.assertNotIn("step.Completion", relay)

        self.assertEqual(trace(confirm), ["MarkTaskError("])
        self.assertEqual(confirm.count("MarkTaskError("), 1)
        self.assertNotIn("step.Completion", confirm)
        before_exit, exit_block, after_exit = split_block(confirm, "if(exitCodeisnotnull)")
        self.assertEqual(trace(before_exit), [])
        self.assertEqual(trace(after_exit), [])
        self.assertEqual(trace(exit_block), ["MarkTaskError("])
        mark = exit_block.index("MarkTaskError(")
        self.assertLess(exit_block.index("TryConfirmRelayLaunch("), mark)
        self.assertLess(exit_block.index("if(interrupted())returnfalse;"), mark)
        self.assertEqual(exit_block.count("returntrue;"), 2)
        self.assertLess(exit_block.rindex("returntrue;"), mark)

        self.assertEqual(trace(finish_task), ["RaiseTaskCompleted("])
        self.assertEqual(finish_task.count("RaiseTaskCompleted("), 1)
        self.assertIn('RaiseTaskCompleted(name,index,total,0,"",abnormal:false);', finish_task)
        self.assertNotIn("RaiseFinished(", finish_task)
        self.assertNotIn("MarkTaskError(", finish_task)
        self.assertNotIn("step.Completion", finish_task)
        _, finish_dispatch, _ = split_block(self.core, "if(TaskKinds.IsFinish(task.TaskKind))")
        self.assertEqual(finish_dispatch, "returnRunFinishTask(task,index,total);")

    def test_completion_arguments_are_exact(self):
        self.assertEqual(completions(method(self.code, "RunCore")),
                         ['step.Completion=new(0,"",true);'])
        self.assertEqual(completions(method(self.steps, "RunWaitTask")), [
            'step.Completion=new(0,"",false);',
            'step.Completion=new(0,"",false);',
            'step.Completion=new(elapsed,null,true,StatsWaitMode:string.Empty);',
            'step.Completion=new(elapsed,null,false,"",string.Empty);',
            'step.Completion=new(elapsed,"",false,"",string.Empty);',
        ])
        self.assertEqual(completions(self.core), [
            'step.Completion=new((int)stopwatch.Elapsed.TotalSeconds,null,true);',
            'step.Completion=new((int)stopwatch.Elapsed.TotalSeconds,null,false,"");',
            'step.Completion=new(failedElapsed,"",true,"");',
            'step.Completion=new(0,"",false,"");',
            'step.Completion=new(elapsedDone,status,abnormal,status);',
            'step.Completion=new((int)stopwatch.Elapsed.TotalSeconds,null,false,"");',
            'step.Completion=new(elapsed,"",true,"");',
        ])
        for statement, count in (
            ('step.Completion = new(elapsedDone, status, abnormal, status);', 1),
            ('step.Completion = new((int)stopwatch.Elapsed.TotalSeconds, null, true);', 1),
            ('step.Completion = new((int)stopwatch.Elapsed.TotalSeconds, null, false, "已停止");', 2),
            ('step.Completion = new(failedElapsed, "启动失败或提前退出", true, "启动失败或提前退出");', 1),
            ('step.Completion = new(0, "已启动（启动后不等待）", false, "启动后不等待");', 1),
            ('step.Completion = new(elapsed, $"超时处理：{TimeoutActions.Label(task.TimeoutAction)}", true, "超时处理");', 1),
            ('step.Completion = new(elapsed, null, true, StatsWaitMode: string.Empty);', 1),
            ('step.Completion = new(elapsed, null, false, "已停止", string.Empty);', 1),
            ('step.Completion = new(elapsed, "等待完成", false, "等待完成", string.Empty);', 1),
            ('step.Completion = new(0, "已在连接前等待", false);', 1),
            ('step.Completion = new(0, "未设置等待时长", false);', 1),
            ('step.Completion = new(0, "执行异常", true);', 1),
        ):
            with self.subTest(statement=statement):
                steps_raw = re.sub(r"\s+", " ", (SCRIPT.parent / "Scripting/ScriptTaskStepService.cs").read_text("utf-8-sig"))
                self.assertEqual(self.raw.count(statement) + steps_raw.count(statement), count)

    def test_manual_stop_uses_its_own_queue_finish(self):
        # StopAll only stops scheduling. A user stop can additionally run
        # queue cleanup and report its failure, without completing a task again.
        ordinary, stopped, _ = split_block(self.after, "if(stopped)")
        self.assertEqual(trace(ordinary, "if(done.Statusisnotnull)", "index++;"),
                         ["if(done.Statusisnotnull)", "RaiseTaskCompleted(", "index++;"])
        before, manual, after = split_block(stopped, "if(_stopRequested)")
        check, failed, rest = split_block(manual, "if(!stopCleanup.Confirmed)")
        self.assertEqual(trace(failed, "SessionFinishOverride=SessionFinishModes.Keep;", "return"),
                         ["SessionFinishOverride=SessionFinishModes.Keep;", "MarkTaskError("])
        for mode, path, expected in (
            ("StopAll", "", []),
            ("manual", check + rest, ["CleanupForStop("]),
            ("manual with leftovers", manual, ["CleanupForStop(", "MarkTaskError("]),
        ):
            with self.subTest(mode=mode):
                self.assertEqual(trace(before + path + after, "CleanupForStop(", "SaveStatsQuietly(", "return"),
                                 expected + ["SaveStatsQuietly(", "RaiseFinished(", "return"])

    def test_finished_is_single_and_follows_task_completion(self):
        ordinary, _, tail = split_block(self.after, "if(stopped)")
        normal_tail, failed_tail, _ = split_block(tail, "catch(Exceptionex)")
        self.assertEqual(trace(ordinary + normal_tail, "if(done.Statusisnotnull)", "index++;",
                               "SaveAbnormalReport(", "SaveStatsQuietly("), [
            "if(done.Statusisnotnull)", "RaiseTaskCompleted(", "index++;",
            "SaveAbnormalReport(", "SaveStatsQuietly(", "RaiseFinished(",
        ])
        self.assertEqual(trace(failed_tail, "SaveAbnormalReport(", "SaveStatsQuietly("), [
            "MarkTaskError(", "SaveAbnormalReport(", "SaveStatsQuietly(", "RaiseFinished(",
        ])

    def test_forwarders_do_not_publish_twice(self):
        mark = method(self.code, "MarkTaskError")
        self.assertEqual(trace(mark), ["RecordTaskIssue("])
        self.assertIn("notifyError:true", mark)
        issue = method(self.code, "RecordTaskIssue")
        self.assertEqual(trace(issue, "TaskErrorCount++", "if(notifyError)"), [
            "TaskErrorCount++", "if(notifyError)", "InvokeSafely(TaskError,",
        ])
        for event in ("TaskCompleted", "Finished"):
            with self.subTest(event=event):
                self.assertEqual(trace(method(self.code, "Raise" + event)),
                                 [f"InvokeSafely({event},"])


class RemoteCompletion(unittest.TestCase):
    WTS = r"\b(?:logoff|drain_before_logoff|disconnect)\("

    @classmethod
    def setUpClass(cls):
        cls.raw_runner = (AGENT / "runner.rs").read_text(encoding="utf-8-sig")
        code = masked(AGENT / "runner.rs")
        # The log reader also has a finish method.
        owner = re.search(r"\bimpl\s+Runner\s*(?=\{)", code)
        if not owner:
            raise AssertionError("Missing impl Runner")
        cls.runner = split_block(code[owner.end():], "")[1]
        cls.session = masked(AGENT / "session.rs")

    def test_stall_failure_reports_before_returning_to_queue(self):
        task = method(self.runner, "run_one_task")
        stall = split_block(task, "ifoutcome==RunOutcome::StallClaimed")[1]
        common, failed, _ = split_block(stall, "ifresult.is_err()")
        path = common + before_statement(failed, "returnRunOutcome::CleanupUnconfirmed;")
        self.assertEqual(re.findall(
            r"self\.(?:mark_task_error|stats\.add_stall|raise_task_completed|finish)\("
            r"|\*self\.blocked|return", path), [
            "self.mark_task_error(", "self.stats.add_stall(", "self.raise_task_completed(",
            "*self.blocked",
        ])
        self.assertNotRegex(path, self.WTS)

    def test_keep_is_the_effective_write_when_finish_is_called(self):
        queue = method(self.runner, "run_inner")
        prefix, failed, _ = split_block(queue, "ifmatches!(outcome,RunOutcome::CleanupUnconfirmed|RunOutcome::ReplayFailed|RunOutcome::WorkspaceCleanupFailed)")
        _, called, common = prefix.partition("letoutcome=self.run_one_task(")
        self.assertTrue(called)
        path = before_statement(failed, 'returnself.finish(false,message);')
        write = "self.state.lock().unwrap().session_finish=finish_mode::KEEP;"
        # An earlier configured mode may have been overwritten. Inspect all
        # code between the unconditional KEEP and the actual return instead.
        before, found, after = path.rpartition(write)
        self.assertTrue(found and (not before or before.endswith((";", "}"))))
        self.assertEqual(before.count("{"), before.count("}"))
        self.assertEqual(path.count("session_finish="), 1)
        self.assertNotRegex(after, r"session_finish\b|finish_mode::(?:LOGOFF|DISCONNECT)")
        self.assertNotRegex(common + path, self.WTS)
        self.assertNotRegex(common + path, r"return|self\.finish\(|schedule_shutdown\(|index\+=|break;|continue;")

    def test_summary_carries_the_same_mode_to_session(self):
        finish = method(self.runner, "finish")
        capture = "letsession_finish=self.state.lock().unwrap().session_finish;"
        self.assertIn(capture, finish)
        after_capture = finish.split(capture, 1)[1]
        self.assertNotRegex(after_capture, r"self\.state\.lock\(\)|session_finish=")
        self.assertEqual(finish.count("session_finish="), 1)
        self.assertEqual(re.findall(r"let(?:mut)?session_finish\b", finish), ["letsession_finish"])
        self.assertRegex(finish, r"RunSummary\{[^{}]*,session_finish,?\}$")
        self.assertNotIn("return", finish)

        run = method(self.runner, "run")
        start = method(self.session, "start_command")
        self.assertIn("letsummary=self.run_inner(tasks);", run)
        self.assertTrue(run.endswith("summary"))
        self.assertIn("letsummary=runner.run(specs);", start)
        self.assertEqual(start.count("finish_session("), 1)
        self.assertIn("finish_session(&shared_for_task,&summary,&id);", start)
        before_run, called, after_run = start.partition("letsummary=runner.run(specs);")
        self.assertTrue(called)
        self.assertNotIn("finish_session(", before_run)
        self.assertIn("finish_session(&shared_for_task,&summary,&id);", after_run)
        for body in (run, start):
            self.assertEqual(body.count("summary="), 1)
            self.assertEqual(re.findall(r"let(?:mut)?summary\b", body), ["letsummary"])
            self.assertNotIn("session_finish=", body)
        self.assertNotRegex(finish + run + start, self.WTS)

    def test_each_run_inner_path_calls_finish_once_and_finish_publishes_once(self):
        queue = method(self.runner, "run_inner")
        _, zero, _ = split_block(queue, "iftotal==0")
        _, cleanup, after_cleanup = split_block(queue, "ifmatches!(outcome,RunOutcome::CleanupUnconfirmed|RunOutcome::ReplayFailed|RunOutcome::WorkspaceCleanupFailed)")
        _, stopped, after_stopped = split_block(after_cleanup, "ifstopped")

        self.assertEqual(zero.count("self.finish("), 1)
        self.assertNotIn("self.append_event(", zero)
        self.assertNotIn("push_event(", zero)
        self.assertEqual(cleanup.count("self.finish("), 1)
        self.assertEqual(stopped.count("self.finish("), 1)
        self.assertEqual(after_stopped.count("self.finish("), 1)
        self.assertEqual(queue.count("self.finish("), 4)
        self.assertEqual(queue.count("self.append_event("), 0)
        self.assertEqual(queue.count("push_event("), 0)

        finish = method(self.runner, "finish")
        self.assertEqual(finish.count("push_event("), 1)
        self.assertEqual(len(re.findall(r'push_event\(\s*state,\s*"finished"', self.raw_runner)), 1)
        self.assertEqual(len(re.findall(r'append_event\(\s*"finished"', self.raw_runner)), 0)

    def test_finish_task_emits_one_completion_without_raising_finished(self):
        body = method(self.runner, "run_finish_task")
        # The finish-task helper only registers the selected mode and reports
        # its own completion. run_inner owns the single finish()/"finished"
        # event, so calling finish() or writing events here would either end
        # the run early or double-count the completion budget.
        self.assertNotRegex(body, r"\bfinish\(")
        self.assertEqual(
            re.findall(r"self\.raise_task_completed\(", body),
            ["self.raise_task_completed("])
        self.assertNotRegex(
            body,
            r"self\.(?:append_event|mark_task_error|raise_status|raise_progress|"
            r"raise_task_started|raise_elapsed|report_subtask|push_status|finish)\("
            r"|\b(?:push_event|append_event)\(")
        self.assertEqual(body.count("session_finish="), 1)
        self.assertTrue(body.endswith("RunOutcome::Continue"))

    def test_keep_reaches_default_without_logging_off(self):
        session = method(self.session, "finish_session")
        prefix, arms, _ = split_block(session, "matchsummary.session_finish")
        self.assertNotRegex(prefix, r"let(?:mut)?summary\b|session_finish=")
        self.assertNotIn("finish_mode::KEEP", prefix + arms)
        # Only the two explicit modes may perform a WTS action. Also reject
        # a new KEEP arm or an alternative pattern that routes KEEP to LOGOFF.
        for mode, action in (("DISCONNECT", "disconnect"), ("LOGOFF", "logoff")):
            previous, explicit, arms = split_block(arms, f"task::finish_mode::{mode}=>")
            self.assertIn(previous, ("", ","))
            self.assertIn(f"wts::{action}()", explicit)
        previous, default, _ = split_block(arms, "_=>")
        self.assertIn(previous, ("", ","))
        self.assertNotRegex(prefix + before_statement(default, "return;"), self.WTS)


class CaptureCompletion(unittest.TestCase):
    """P10: completion/log handoff keeps screenshots bound to raw rule errors."""

    @classmethod
    def setUpClass(cls):
        cls.code = masked(SCRIPT)
        cls.raw_script = SCRIPT.read_text(encoding="utf-8-sig")
        cls.raw_runner = (AGENT / "runner.rs").read_text(encoding="utf-8-sig")
        cls.session = masked(AGENT / "session.rs")
        owner = re.search(r"\bimpl\s+Runner\s*(?=\{)", masked(AGENT / "runner.rs"))
        if not owner:
            raise AssertionError("Missing impl Runner")
        cls.runner = split_block(masked(AGENT / "runner.rs")[owner.end():], "")[1]

    def ordered(self, body, *steps):
        compact = "".join(body.split())
        cursor = 0
        for step in steps:
            token = "".join(step.split())
            position = compact.find(token, cursor)
            if position < 0:
                raise AssertionError(f"Missing or out of order: {step}")
            cursor = position + len(token)

    def rust_method(self, name):
        match = re.search(rf"\bfn\s+{name}\b", self.runner)
        if not match:
            raise AssertionError(f"Missing Rust method {name}")
        body = split_block(self.runner[match.end():], "")[1]
        return "".join(body.split())

    def assert_rule_capture_handoff(self):
        read = method(self.code, "ReadExternalLog")
        self.ordered(
            read,
            "state.Tail.RawErrorCaptureId is { Length: > 0 } rawCaptureId",
            "RequestLogErrorScreenshot(state, rawCaptureId);",
            "foreach (var line in lines) EmitExternalLogLine(state.Task, line);",
            "EmitExternalLogLine(state.Task, tick);",
        )
        self.assertEqual(read.count("RequestLogErrorScreenshot("), 1)
        for forbidden in (
            "AnalysisErrors", "AnalysisModel", "TaskLogModel", "CanCaptureError",
            "captureModelErrors", "_analyzeModelErrors", "fromModel",
        ):
            self.assertNotIn(forbidden, read)
        self.assertNotRegex(read, r"(?<!Raw)ErrorCaptureId")

        request = method(self.code, "RequestLogErrorScreenshot")
        self.assertNotIn("fromModel", request)
        self.ordered(
            request,
            "state.ScreenshotProcess is null || _stopRequested",
            "ExternalLogFilter.StartsScreenshotErrorGroup(state.LastLogErrorAt, now)",
            "Interlocked.CompareExchange(ref _logErrorShotBusy, 1, 0)",
            "started - shotAt < 2000",
            "started - now >= 2000",
            "_currentProcesses.Contains(process)",
            "process.Poll() is not null",
            "CaptureTaskScreenshot(",
        )
        self.assertIn('"raw_log_error"', self.raw_script)
        self.assertNotIn("model_log_error", self.raw_script)
        self.assertNotIn("fromModel", self.raw_script)
        self.assertNotIn("_captureModelErrors", self.raw_script)
        self.assertIn("bool enableLogErrorScreenshot = false, bool captureModelErrors = false",
                      self.raw_script)

    def assert_agent_capture_handoff(self):
        start = self.rust_method("start_log_tail")
        self.assertIn("detect_raw_errors:self.config.log_error_screenshot_enabled(),", start)
        self.assertNotIn("enable_model_log_error_screenshot", start)

        pump = self.rust_method("pump_logs")
        self.assertNotIn("line.fresh", pump)
        self.assertNotIn("capture_tail", pump)
        self.ordered(
            pump,
            "line.raw_error && entry.screenshot_pid.is_some()",
            "raw_errors.push((entry.token, entry.task.clone(), id.clone()));",
            "batch.push((entry.task.clone(), line, raw_capture_id));",
            "for (token, name, capture_id) in raw_errors",
            "self.queue_log_error_shot(token, name, capture_id);",
        )

        frame = self.rust_method("send_log_frame")
        self.assertIn("capture_tail:0,", frame)
        self.assertNotIn("capture_tail,", frame)
        self.assertNotIn("capture_tail", self.rust_method("send_external_log_line"))

        self.assertNotIn("Frame::CaptureLogError", self.raw_runner)
        self.assertIn("Frame::CaptureLogError", self.session)
        self.ordered(
            self.rust_method("request_log_error_shot"),
            "self.config.log_error_screenshot_enabled()",
            "self.queue_log_error_shot(token, name, capture_id);",
        )

    def test_rule_capture_handoff_survives_model_misses_and_old_switch(self):
        self.assert_rule_capture_handoff()
        self.assert_agent_capture_handoff()

    def assert_mutation_rejected(self, attribute, old, new, check):
        original = getattr(CaptureCompletion, attribute)
        self.assertEqual(original.count(old), 1, old)
        changed = original.replace(old, new)
        self.assertNotEqual(original, changed)
        with self.subTest(attribute=attribute, old=old[:24]):
            with patch.object(CaptureCompletion, attribute, changed):
                with self.assertRaises(AssertionError):
                    check()

    def test_capture_handoff_reverse_mutations_are_rejected(self):
        self.assert_mutation_rejected(
            "code",
            "RequestLogErrorScreenshot(state, rawCaptureId);",
            "if (line.AnalysisErrors.Count != 0) "
            "RequestLogErrorScreenshot(state, Guid.NewGuid().ToString(\"N\")[..12], fromModel: true);",
            self.assert_rule_capture_handoff,
        )
        self.assert_mutation_rejected(
            "code",
            "RequestLogErrorScreenshot(state, rawCaptureId);",
            "if (line.CanCaptureError) RequestLogErrorScreenshot(state, rawCaptureId);",
            self.assert_rule_capture_handoff,
        )
        self.assert_mutation_rejected(
            "runner",
            "detect_raw_errors: self.config.log_error_screenshot_enabled(),",
            "detect_raw_errors: self.config.enable_log_error_screenshot && "
            "!self.config.enable_model_log_error_screenshot,",
            self.assert_agent_capture_handoff,
        )
        self.assert_mutation_rejected(
            "runner",
            "batch.push((entry.task.clone(), line, raw_capture_id));",
            "let capture_tail = if line.fresh && !line.raw_error { entry.token } else { 0 }; "
            "batch.push((entry.task.clone(), line, raw_capture_id));",
            self.assert_agent_capture_handoff,
        )
        self.assert_mutation_rejected(
            "runner",
            "capture_tail: 0,",
            "capture_tail: entry.token,",
            self.assert_agent_capture_handoff,
        )


if __name__ == "__main__":
    unittest.main()
