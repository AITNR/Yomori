"""P9 source contracts and executable state models at calendar boundaries.

CalendarV2Checks exercises the C# store and preparation services. The offline
Python gate mirrors store locking, preflight cancellation, and first-binding
state transitions, while source checks keep those models aligned with the
production C# callers without starting WinUI or compiling locally.
"""
import asyncio
from collections import deque
from concurrent.futures import ThreadPoolExecutor
import gc
import json
from pathlib import Path
import re
import tempfile
import threading
import time
import unittest
import uuid
import weakref

if __package__:
    from . import verify_tasks_script_settings as cs
else:
    import verify_tasks_script_settings as cs


def flow(source, method, *steps):
    code = cs.method_code(source, method)
    cs.require_in_order(code, *steps, where=method)
    return code


_STORE_LOCKS = {}
_STORE_LOCKS_GUARD = threading.Lock()
_STORE_WRITES = {}


def _store_key(path):
    return str(Path(path).resolve())


def _store_lock(path):
    key = _store_key(path)
    with _STORE_LOCKS_GUARD:
        return _STORE_LOCKS.setdefault(key, threading.RLock())


def _store_writes(path):
    with _STORE_LOCKS_GUARD:
        return _STORE_WRITES.get(_store_key(path), 0)


def _calendar_run(day, slot, channel, token, status="claimed", batch=None):
    return {
        "day": day,
        "slot_id": slot,
        "channel_id": channel,
        "token": token,
        "batch_id": batch,
        "status": status,
    }


def _calendar_occupied(runs, candidate):
    for existing in runs:
        if existing["day"] != candidate["day"]:
            continue
        if (existing["slot_id"] == "*" or existing["channel_id"] == "*" or
                candidate["slot_id"] == "*" or candidate["channel_id"] == "*"):
            return True
        if (existing["slot_id"].casefold() == candidate["slot_id"].casefold() and
                existing["channel_id"].casefold() == candidate["channel_id"].casefold()):
            return True
    return False


class CalendarStoreBehavior:
    """Executable mirror of CalendarStore's locked JSON state transitions."""

    def __init__(self, path):
        self.path = Path(path)
        self.lock = _store_lock(self.path)
        self.write_failures = 0
        if not self.path.exists():
            with self.lock:
                if not self.path.exists():
                    self._write_locked({"revision": 0, "runs": []})

    def _read_locked(self):
        return json.loads(self.path.read_text(encoding="utf-8"))

    def _write_locked(self, data):
        self.path.parent.mkdir(parents=True, exist_ok=True)
        temporary = self.path.with_name(self.path.name + "." + uuid.uuid4().hex + ".tmp")
        temporary.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
        deadline = time.monotonic() + 2
        while True:
            try:
                temporary.replace(self.path)
                break
            except PermissionError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(0.005)
        key = _store_key(self.path)
        with _STORE_LOCKS_GUARD:
            _STORE_WRITES[key] = _STORE_WRITES.get(key, 0) + 1

    def read(self):
        with self.lock:
            return self._read_locked()

    @staticmethod
    def normalize(run):
        normalized = {
            "day": str(run.get("day") or "").strip(),
            "slot_id": str(run.get("slot_id") or "").strip(),
            "channel_id": str(run.get("channel_id") or "").strip(),
            "token": str(run.get("token") or "").strip() or uuid.uuid4().hex,
            "batch_id": str(run.get("batch_id") or "").strip() or None,
            "status": str(run.get("status") or "").strip(),
        }
        if not re.fullmatch(r"\d{4}-\d{2}-\d{2}", normalized["day"]):
            raise ValueError("invalid day")
        if not normalized["slot_id"]:
            raise ValueError("empty slot")
        return normalized

    def try_claim_many(self, runs, expected_revision, allow_historical_repeat=False):
        pending = []
        for request in runs:
            if request is None:
                continue
            pending.append((request, self.normalize(request)))
        if not pending:
            return []
        with self.lock:
            data = self._read_locked()
            if data["revision"] != expected_revision:
                return []
            claimed_tokens = {run["token"] for run in data["runs"]}
            claimed_keys = set()
            claimed = []
            for request, candidate in pending:
                if candidate["token"] in claimed_tokens:
                    continue
                claimed_tokens.add(candidate["token"])
                if allow_historical_repeat:
                    key = (candidate["day"].casefold(), candidate["slot_id"].casefold(),
                           candidate["channel_id"].casefold())
                    if key in claimed_keys:
                        continue
                    claimed_keys.add(key)
                elif _calendar_occupied(data["runs"], candidate):
                    continue
                data["runs"].append(candidate)
                request["token"] = candidate["token"]
                claimed.append(request)
            if claimed:
                self._write_locked(data)
            return claimed

    def note_batch(self, token, batch_id, status, preserve_dispatch_failure=False):
        with self.lock:
            data = self._read_locked()
            matches = [run for run in data["runs"]
                       if run["token"] == (token or "").strip()]
            if not matches:
                raise ValueError("missing token")
            if len(matches) > 1:
                raise ValueError("duplicate token")
            run = matches[0]
            incoming = str(batch_id or "").strip() or None
            bound = str(run.get("batch_id") or "").strip() or None
            next_status = str(status or "").strip()
            if bound is not None and (incoming is None or bound != incoming):
                return False
            if preserve_dispatch_failure and run["status"] == "dispatch_failed":
                return False
            changed = False
            if bound is None and incoming is not None:
                run["batch_id"] = incoming
                changed = True
            if run["status"] != next_status:
                run["status"] = next_status
                changed = True
            if not changed:
                return True
            if self.write_failures > 0:
                self.write_failures -= 1
                raise OSError("in-memory store write failed")
            self._write_locked(data)
            return True


class _GenerationToken:
    def __init__(self):
        self.cancelled = False
        self.changed = asyncio.Event()

    def cancel(self):
        self.cancelled = True
        self.changed.set()


class CalendarPreflightBehavior:
    """Executable gate/cancellation state machine matching the calendar drain loop."""

    def __init__(self):
        self.generation = 1
        self.token = _GenerationToken()
        self.gate = asyncio.Lock()
        self.pending = deque()
        self.claims = []
        self.logs = []
        self.drained = False

    def advance(self):
        previous = self.token
        self.generation += 1
        self.token = _GenerationToken()
        previous.cancel()
        self.pending.clear()

    def record_callback(self, generation, text):
        if generation != self.generation:
            return False
        self.logs.append((generation, text))
        return True

    @staticmethod
    async def _wait_preflight(probe, token):
        probe_wait = asyncio.create_task(probe.wait())
        cancel_wait = asyncio.create_task(token.changed.wait())
        try:
            await asyncio.wait({probe_wait, cancel_wait}, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for task in (probe_wait, cancel_wait):
                if not task.done():
                    task.cancel()
            await asyncio.gather(probe_wait, cancel_wait, return_exceptions=True)

    async def start_slot(self, item, token, probe, entered=None, still_current=None):
        async with self.gate:
            current = still_current or (lambda: True)
            if token.cancelled or not current():
                return "stale"
            if entered is not None:
                entered.set()
            await self._wait_preflight(probe, token)
            if token.cancelled or not current():
                return "stale"
            if item["minute_now"]() != item["expected_minute"]:
                return "minute-mismatch"
            self.claims.append((item["day"], item["slot_id"]))
            return "claimed"

    async def drain(self):
        while True:
            item = None
            while self.pending:
                candidate = self.pending.popleft()
                if candidate["generation"] != self.generation:
                    continue
                item = candidate
                break
            if item is None:
                self.drained = True
                return
            token = self.token
            result = await self.start_slot(
                item, token, item["probe"], item.get("entered"),
                lambda generation=item["generation"]: generation == self.generation)
            if item["generation"] != self.generation:
                continue
            self.record_callback(item["generation"], f"{item['slot_id']}:{result}")


class CalendarContextBehavior:
    def __init__(self):
        self.batch_id = ""
        self.session_id = ""
        self.command_id = ""

    def bind_batch(self, batch_id):
        normalized = str(batch_id or "").strip()
        if not normalized:
            return False
        if not self.batch_id:
            self.batch_id = normalized
            return True
        return self.batch_id == normalized

    def try_bind_session(self, session_id):
        normalized = str(session_id or "").strip()
        if not normalized:
            return False
        if not self.session_id:
            self.session_id = normalized
            return True
        return self.session_id == normalized

    def try_bind_command(self, command_id):
        normalized = str(command_id or "").strip()
        if not normalized:
            return False
        if not self.command_id:
            self.command_id = normalized
            return True
        return self.command_id == normalized


class CalendarSessionBehavior:
    def __init__(self, instance_id, channel_id):
        self.instance_id = instance_id
        self.channel_id = channel_id


class CalendarLaunchContextBehavior:
    def __init__(self, batch_id, session_id, token, day, slot_id, revision, execution_scope):
        self.batch_id = str(batch_id or "").strip()
        self.session_id = str(session_id or "").strip()
        self.token = token
        self.day = day
        self.slot_id = slot_id
        self.revision = revision
        self.execution_scope = execution_scope


class CalendarDispatchAttemptBehavior:
    def __init__(self, session, binding):
        self._session = weakref.ref(session)
        self.binding = dict(binding)

    def is_for(self, session):
        return self._session() is session

    def get_session(self):
        return self._session()


class CalendarDispatchBindingBehavior:
    def __init__(self):
        self.by_session = weakref.WeakKeyDictionary()
        self.attempts_by_session = weakref.WeakKeyDictionary()
        self.attempts = []

    def _prune(self):
        live = []
        for reference in self.attempts:
            attempt = reference()
            if (attempt is not None and (owner := attempt.get_session()) is not None and
                    self.attempts_by_session.get(owner) is attempt):
                live.append(reference)
        self.attempts = live

    def _find_by_token(self, token):
        self._prune()
        found = None
        for reference in self.attempts:
            attempt = reference()
            if attempt is None or attempt.binding["token"] != token:
                continue
            if found is not None and found is not attempt:
                return None
            found = attempt
        return found

    def live_attempt_count(self):
        self._prune()
        return len(self.attempts)

    def bind(self, session, binding):
        existing = self.by_session.get(session)
        if existing is not None:
            return existing == binding
        self.by_session[session] = dict(binding)
        return True

    def record_attempt(self, session, binding):
        existing = self.attempts_by_session.get(session)
        if existing is not None:
            return existing.binding == binding
        if self._find_by_token(binding["token"]) is not None:
            return False
        attempt = CalendarDispatchAttemptBehavior(session, binding)
        self.attempts_by_session[session] = attempt
        self.attempts.append(weakref.ref(attempt))
        return True

    def attempt_for(self, session, batch_id, channel_id, token):
        self._prune()
        attempt = self.attempts_by_session.get(session)
        if attempt is None:
            attempt = self._find_by_token(token)
        if attempt is None:
            return None
        binding = attempt.binding
        if binding["token"] != token:
            return None
        if binding["batch_id"] != batch_id or binding["channel_id"].casefold() != channel_id.casefold():
            return None
        session_attempt = self.attempts_by_session.get(session)
        if session_attempt is not None and session_attempt is not attempt:
            return None
        bound = self.by_session.get(session)
        if bound is not None and bound != binding:
            return None
        return attempt

    @staticmethod
    def attempt_for_session(attempt, session):
        return attempt.is_for(session)

    def release(self, session):
        self.by_session.pop(session, None)
        self.attempts_by_session.pop(session, None)
        self._prune()

    def release_batch(self, batch_id):
        for reference in list(self.attempts):
            attempt = reference()
            if attempt is None or attempt.binding["batch_id"] != batch_id:
                continue
            session = attempt.get_session()
            if session is None:
                continue
            if self.attempts_by_session.get(session) is attempt:
                self.attempts_by_session.pop(session, None)
            binding = self.by_session.get(session)
            if binding is not None and binding["batch_id"] == batch_id:
                self.by_session.pop(session, None)
        self._prune()

    def clear(self):
        self.by_session.clear()
        self.attempts_by_session.clear()
        self.attempts.clear()

    def resolve(self, session, batch_id, channel_id, session_id=""):
        binding = self.by_session.get(session)
        if binding is None:
            return None
        if session_id and binding["session_id"] != session_id:
            return None
        if binding["batch_id"] != batch_id or binding["channel_id"].casefold() != channel_id.casefold():
            return None
        return dict(binding)

    def owned_by(self, session, context, batch_id):
        normalized_batch = str(batch_id or "").strip()
        if (not normalized_batch or context.batch_id != normalized_batch or
                context.session_id != session.instance_id):
            return False
        binding = self.resolve(session, normalized_batch, session.channel_id,
                               session.instance_id)
        if binding is None:
            return False
        return (
            binding["token"] == context.token and
            binding["day"] == context.day and
            str(binding["slot_id"]).strip().casefold() ==
            str(context.slot_id or "").strip().casefold() and
            binding["revision"] == context.revision and
            binding["execution_scope"] == context.execution_scope)


class CalendarDispatchConvergenceBehavior:
    """Executable mirror of startup attempt evidence, convergence and retry evidence."""

    def __init__(self, store, bindings, batch_id, current_sessions=None):
        self.store = store
        self.bindings = bindings
        self.batch_id = str(batch_id or "").strip()
        self.current_sessions = current_sessions
        self.pending = set()
        self.retry_evidence = set()

    def mark_pending(self, session):
        self.pending.add(session)
        return session

    def start_dispatch(self, session, binding, bind=True):
        if not self.bindings.record_attempt(session, binding):
            return False
        if bind and not self.bindings.bind(session, binding):
            return False
        self.mark_pending(session)
        return True

    def _attempt_matches(self, session, context, batch_id, attempt):
        binding = attempt.binding
        return (
            context.batch_id == batch_id and
            binding["batch_id"] == batch_id and
            binding["channel_id"].casefold() == session.channel_id.casefold() and
            (not self.bindings.attempt_for_session(attempt, session) or
             binding["session_id"] == session.instance_id) and
            binding["token"] == context.token.strip() and
            binding["day"] == context.day and
            binding["slot_id"].strip().casefold() == context.slot_id.strip().casefold() and
            binding["revision"] == context.revision and
            binding["execution_scope"] == context.execution_scope)

    def _session_current(self, session, attempt):
        if self.current_sessions is None:
            return True
        current = self.current_sessions.get(session.channel_id.casefold())
        if current is not session:
            return False
        if self.bindings.attempt_for_session(attempt, session):
            return True
        return all(not self.bindings.attempt_for_session(attempt, candidate)
                   for candidate in self.current_sessions.values())

    @staticmethod
    def _run_matches(run, session, context, batch_id):
        return (
            run["token"] == context.token.strip() and
            run["batch_id"] == batch_id and
            run["channel_id"].casefold() == session.channel_id.casefold() and
            run["day"] == context.day and
            run["slot_id"].strip().casefold() == context.slot_id.strip().casefold())

    def _settled(self, session, context, batch_id):
        runs = [run for run in self.store.read()["runs"]
                if run["token"] == context.token.strip()]
        return (len(runs) == 1 and
                self._run_matches(runs[0], session, context, batch_id) and
                runs[0]["status"] == "dispatch_failed")

    def converge(self, session, context, batch_id):
        normalized_batch = str(batch_id or "").strip()
        if (not normalized_batch or self.batch_id != normalized_batch or
                context.batch_id != normalized_batch or
                session not in self.pending):
            return False
        attempt = self.bindings.attempt_for(
            session, normalized_batch, session.channel_id, context.token.strip())
        if (attempt is None or
                not self._attempt_matches(session, context, normalized_batch, attempt) or
                not self._session_current(session, attempt)):
            return False
        try:
            runs = [run for run in self.store.read()["runs"]
                    if run["token"] == context.token.strip()]
            if len(runs) != 1:
                return False
            run = runs[0]
            if not self._run_matches(run, session, context, normalized_batch):
                return False
            if run["status"] == "dispatch_failed":
                self.retry_evidence.discard(context.token.strip())
                return True
            if run["status"] != "dispatched":
                return False
            if self.store.note_batch(context.token, normalized_batch, "dispatch_failed",
                                     preserve_dispatch_failure=True):
                self.retry_evidence.discard(context.token.strip())
                return True
            if self._settled(session, context, normalized_batch):
                self.retry_evidence.discard(context.token.strip())
                return True
            self.retry_evidence.add(context.token.strip())
            return False
        except OSError:
            self.retry_evidence.add(context.token.strip())
            return False


class CalendarDispatchConvergenceFlow:
    """Executable mirror of RunChannels binding-failure -> converge -> FinishScopeStartup/retry."""

    def __init__(self, store, bindings, batch_id, current_sessions=None):
        self.convergence = CalendarDispatchConvergenceBehavior(
            store, bindings, batch_id, current_sessions)
        self.retry_queue = set()
        self.events = []
        self.settlement_count = 0
        self.finished = set()

    def start_dispatch(self, session, binding, bind=True):
        return self.convergence.start_dispatch(session, binding, bind=bind)

    def finish_startup(self, session):
        self.events.append("finish-startup")
        if session not in self.convergence.pending:
            self.events.append("try-complete-ignored")
            return False
        self.convergence.pending.remove(session)
        self.finished.add(session)
        self.settlement_count += 1
        self.events.append("try-complete")
        return True

    def binding_failed(self, session, context, batch_id):
        self.events.append("binding-failed")
        if self.convergence.converge(session, context, batch_id):
            self.events.append("converged")
            self.finish_startup(session)
            return True
        if context.token.strip() in self.convergence.retry_evidence:
            self.retry_queue.add(context.token.strip())
            self.events.append("pending-retained")
            return False
        self.events.append("rejected")
        self.finish_startup(session)
        return False

    def retry(self, session, context, batch_id):
        token = context.token.strip()
        if token not in self.retry_queue:
            return False
        if not self.convergence.converge(session, context, batch_id):
            self.events.append("retry-pending")
            return False
        self.retry_queue.discard(token)
        self.events.append("retry-converged")
        self.finish_startup(session)
        return True


class CalendarConvergenceLifetimeBehavior:
    def __init__(self, batch_id):
        self.batch_id = batch_id
        self.cancelled = False
        self.changed = asyncio.Event()
        self.pending = {}
        self.running = {}

    def cancel(self):
        self.cancelled = True
        self.pending.clear()
        self.running.clear()
        self.changed.set()


class CalendarConvergenceRetryBehavior:
    """Executable mirror of bounded retry, cancellation, and deferred re-arm."""

    def __init__(self, converge, finish_startup, delays=(0.005, 0.005)):
        self.converge = converge
        self.finish_startup = finish_startup
        self.delays = delays
        self.lifetime = None
        self.evidence = set()
        self.running = {}
        self.tasks = []
        self.reports = []

    def start_batch(self, batch_id):
        if self.lifetime is not None:
            self.cancel()
        self.lifetime = CalendarConvergenceLifetimeBehavior(batch_id)
        self.evidence.clear()
        self.running.clear()
        return self.lifetime

    def remember(self, token):
        self.evidence.add(token)

    def _start(self, lifetime, request):
        token = request["token"]
        if (lifetime is None or lifetime.cancelled or self.lifetime is not lifetime or
                token in lifetime.running or token in self.running):
            return None
        run = {
            "lifetime": lifetime,
            "token": token,
            "request": request,
            "cancelled": False,
            "changed": asyncio.Event(),
        }
        lifetime.running[token] = run
        self.running[token] = run
        task = asyncio.create_task(self._run(run))
        self.tasks.append(task)
        return task

    def queue(self, session, context, batch_id, status):
        token = str(context["token"]).strip()
        if token not in self.evidence or self.lifetime is None:
            return None
        if self.lifetime.batch_id != batch_id or self.lifetime.cancelled:
            return None
        request = {
            "token": token,
            "session": session,
            "context": context,
            "batch_id": batch_id,
            "status": status,
            "active": lambda: context["active"]() and self.lifetime is not None and
            self.lifetime.batch_id == batch_id,
        }
        self.lifetime.pending[token] = request
        self.evidence.discard(token)
        return self._start(self.lifetime, request)

    @staticmethod
    async def _wait(run, delay):
        sleep = asyncio.create_task(asyncio.sleep(delay))
        lifetime = asyncio.create_task(run["lifetime"].changed.wait())
        canceled = asyncio.create_task(run["changed"].wait())
        try:
            await asyncio.wait({sleep, lifetime, canceled}, return_when=asyncio.FIRST_COMPLETED)
        finally:
            for task in (sleep, lifetime, canceled):
                if not task.done():
                    task.cancel()
            await asyncio.gather(sleep, lifetime, canceled, return_exceptions=True)

    async def _run(self, run):
        lifetime = run["lifetime"]
        request = run["request"]
        token = run["token"]
        attempted = 0
        confirmed = False
        converged = False
        cancelled = False
        failure = None
        try:
            for delay in self.delays:
                await self._wait(run, delay)
                if run["cancelled"] or lifetime.cancelled:
                    cancelled = True
                    return
                attempted += 1
                if self.lifetime is not lifetime or not request["active"]():
                    return
                try:
                    confirmed = bool(self.converge(run))
                except Exception as error:
                    failure = error
                    break
                if not confirmed:
                    continue
                if run["cancelled"] or lifetime.cancelled or self.lifetime is not lifetime or \
                        not request["active"]():
                    return
                try:
                    self.finish_startup(run)
                    converged = True
                except Exception as error:
                    failure = error
                return
        finally:
            if self.running.get(token) is run:
                self.running.pop(token, None)
            if lifetime.running.get(token) is run:
                lifetime.running.pop(token, None)
            if converged:
                if self.lifetime is lifetime:
                    self.evidence.discard(token)
                lifetime.pending.pop(token, None)
            elif (not cancelled and not run["cancelled"] and
                    not lifetime.cancelled and self.lifetime is lifetime and
                    request["active"]()):
                if token not in lifetime.pending:
                    lifetime.pending[token] = request
                self.evidence.discard(token)
                self.reports.append(("deferred", token, attempted,
                                     type(failure).__name__ if failure else None))
            else:
                if lifetime.pending.get(token) is request:
                    lifetime.pending.pop(token, None)
                if self.lifetime is lifetime and token not in lifetime.pending:
                    self.evidence.discard(token)

    def rearm(self):
        lifetime = self.lifetime
        starts = []
        if lifetime is None or lifetime.cancelled:
            return starts
        for token, request in list(lifetime.pending.items()):
            if not request["active"]():
                lifetime.pending.pop(token, None)
                self.evidence.discard(token)
                continue
            task = self._start(lifetime, request)
            if task is not None:
                starts.append(task)
        return starts

    def cancel(self, batch_id=None):
        lifetime = self.lifetime
        if lifetime is None or (batch_id is not None and lifetime.batch_id != batch_id):
            return False
        runs = list(lifetime.running.values()) + list(self.running.values())
        lifetime.cancel()
        self.evidence.clear()
        self.running.clear()
        for run in runs:
            if not run["cancelled"]:
                run["cancelled"] = True
                run["changed"].set()
        return True

    async def drain(self):
        while self.tasks:
            pending = [task for task in self.tasks if not task.done()]
            if not pending:
                self.tasks.clear()
                return
            await asyncio.gather(*pending)


class CalendarLifecycleTests(unittest.TestCase):
    runs = cs.read_text(cs.APP / 'Application/Runs/RunSessionOwner.cs')
    @classmethod
    def setUpClass(cls):
        vm = cs.APP / "ViewModels"
        cls.clock = cs.read_text(vm / "MainViewModel.CalendarClock.cs")
        cls.scheduler = cs.read_text(cs.APP / 'Application/Scheduling/CalendarScheduler.cs')
        cls.dispatch = cs.read_text(cs.APP / 'Application/Scheduling/CalendarDispatch.cs')
        cls.calendar_effects = cs.read_text(vm / 'MainViewModel.CalendarEffects.cs')
        cls.preparation = cs.read_text(cs.APP / "Services" / "CalendarChannelPreparation.cs")
        cls.daily = cs.read_text(vm / "MainViewModel.DailyOrchestration.cs")
        cls.connect = cs.read_text(vm / "MainViewModel.CalendarAutoConnect.cs")
        cls.connect += cs.read_text(cs.APP / 'Models/CalendarLaunchContext.cs')
        cls.host = cs.read_text(vm / "MainViewModel.cs")
        cls.store = cs.read_text(cs.APP / "Services" / "CalendarStore.cs")
        cls.binding = cs.read_text(cs.APP / "Models" / "CalendarDispatchBinding.cs")
        cls.coordinator = cs.read_text(cs.APP / "Services" / "CalendarCoordinator.cs")
        cls.run_rules = cs.read_text(Path(__file__).resolve().parents[1] / "src/Yomori.Core/Domain/Calendar/CalendarRunRules.cs")
        cls.bindings = cs.read_text(cs.APP / "Services" / "CalendarDispatchBindings.cs")

    def test_resume_and_time_change_report_misses_without_enqueuing_them(self):
        flow(self.clock, "OnCalendarPowerModeChanged",
             "PowerModes.Suspend", "_calendarPowerSuspended = true;",
             "PowerModes.Resume", "HandleCalendarClockJump(DateTimeOffset.Now,")
        flow(self.clock, "HandleCalendarSystemTimeChanged",
             "TimeZoneInfo.ClearCachedData();", "HandleCalendarClockJump(DateTimeOffset.Now,")
        jump = flow(self.clock, "HandleCalendarClockJump",
                    "nowWall > _scheduler.BaselineWall", "CollectMissedCalendarSlots(_scheduler.BaselineWall, nowWall, missed)",
                    "ResetCalendarBaseline(now);", "_scheduler.MarkMissed(item.Key)",
                    "AnnounceMissedCalendarSlots(missed, reason)")
        flow(self.clock, "HandleCalendarClockJump",
             "_calendarPowerSuspended = false;", "_scheduler.AdvanceCalendarGeneration();")
        flow(self.scheduler, 'AdvanceCalendarGeneration', '_calendarPending.Clear();', 'previous.Cancel();')
        for body in (jump, cs.method_code(self.clock, "CollectMissedCalendarSlots"),
                     cs.method_code(self.clock, "AnnounceMissedCalendarSlots")):
            self.assertNotRegex(body, r"_calendarPending\.Enqueue|StartCalendar(?:Dispatch|SlotAsync)\(")

    def assert_clock_coordinator_routes(self, clock, coordinator):
        tick = flow(clock, "EvaluateCalendarClock",
                    "if (_calendarPowerSuspended) return;",
                    "var current = new CalendarTimeSnapshot(", "_scheduler.Advance(current, EnsureCalendarSlots)",
                    "if (tick != CalendarTickKind.Normal)", "HandleCalendarClockJump(now, reason); return;",
                    "missedSlots.Select(item => new MissedCalendarSlot(item.Key, item.MissedLabel))",
                    "_scheduler.DrainAsync(")
        self.assertNotIn('_calendarPending', tick)
        advance = flow(self.scheduler, 'Advance', 'var previous = _baseline;',
                       'CalendarSchedule.Advance(previous, current, resolve, ref _handledDay, _handled, _announced)',
                       'if (tick != CalendarTickKind.Normal) return', '_baseline = current;',
                       'if (current.Instant <= previous.Instant)', 'foreach (var item in due)',
                       '_calendarPending.Enqueue(new PendingCalendarSlot(item.Day, item.SlotId, item.DisplayTime, Generation))')
        self.assertEqual(advance.count('_calendarPending.Enqueue('), 1)
        schedule = cs.read_text(cs.APP / 'Application/Scheduling/CalendarSchedule.cs')
        flow(schedule, 'Advance', 'CalendarTimeRules.ClassifyTick(previous, current);',
             'current.Instant <= previous.Instant', 'handled.Clear();', 'announced.Clear();',
             'CalendarCoordinator.ScanNormalTick(previous, current, resolve, handled)')
        core = flow(coordinator, "ScanNormalTick",
                    "CalendarTimeRules.ClassifyTick(previous, current) != CalendarTickKind.Normal",
                    "current.Instant <= previous.Instant", "ReadTimedSlots(day, resolve)",
                    "CalendarTimeRules.ClassifyOccurrence(previous, current, slot.Wall)",
                    "if (kind == CalendarOccurrenceKind.Ignore || !handled.Add(slot.Key)) continue;",
                    "if (kind == CalendarOccurrenceKind.Due) due.Add(slot);",
                    "else if (kind == CalendarOccurrenceKind.Missed) missed.Add(slot);")
        self.assertEqual(core.count("due.Add("), 1)
        flow(coordinator, "ReadTimedSlots",
             "slot is null || string.IsNullOrWhiteSpace(slot.Id)", "queue is { Enabled: true }",
             "entry is { Enabled: true }", "CalendarTimeRules.TryParseMinute(slot.Time, out var minute)", "yield return new(")
        flow(clock, "CollectMissedCalendarSlots",
             "_scheduler.Missed(windowStart, windowEnd, EnsureCalendarSlots, CalendarSlotFullyRun)")
        flow(clock, "AnnounceStartupMissedCalendarSlots",
             "_scheduler.EarlierToday(nowWall, EnsureCalendarSlots, CalendarSlotFullyRun)", "AnnounceMissedCalendarSlots(")
        self.assertIn('CalendarCoordinator.ScanMissedWindow(start, end, resolve, ran, _handled)', self.scheduler)
        self.assertIn('CalendarCoordinator.ScanEarlierToday(wall, resolve, ran, _handled)', self.scheduler)
        flow(coordinator, "ScanMissedWindow", "CalendarMissedScanMaxDays", "endDay.AddDays(",
             "if (slot.Wall <= windowStart || slot.Wall > windowEnd) continue;",
             "if (fullyRun(day, slot.Slot) || !handled.Add(slot.Key)) continue;", "missed.Add(slot);")
        flow(coordinator, "ScanEarlierToday",
             "if (slot.Wall >= nowWall || fullyRun(day, slot.Slot) || !handled.Add(slot.Key)) continue;",
             "missed.Add(slot);")
        self.assertNotRegex(coordinator, r"_calendarPending\.Enqueue|StartCalendar(?:Dispatch|SlotAsync)\(")

    def test_tick_admits_only_new_slots_in_the_current_start_window(self):
        self.assert_clock_coordinator_routes(self.clock, self.coordinator)
        for before, after in (
            ("CalendarTimeRules.ClassifyOccurrence(previous, current, slot.Wall)", "CalendarOccurrenceKind.Due"),
            ("if (kind == CalendarOccurrenceKind.Ignore || !handled.Add(slot.Key)) continue;", ""),
            ("slot.Wall <= windowStart || slot.Wall > windowEnd", "slot.Wall < windowStart"),
            ("slot.Wall >= nowWall || fullyRun(day, slot.Slot) || !handled.Add(slot.Key)", "slot.Wall > nowWall"),
        ):
            changed = self.coordinator.replace(before, after, 1)
            self.assertNotEqual(self.coordinator, changed)
            with self.subTest(mutation=before), self.assertRaises(AssertionError):
                self.assert_clock_coordinator_routes(self.clock, changed)
        check_root = cs.APP.parents[1] / "tests/CalendarV2Checks"
        fixture = cs.read_text(check_root / "CalendarClockCoordinatorChecks.cs")
        entry = cs.read_text(check_root / "Program.cs")
        self.assertIn("CalendarClockCoordinatorChecks.Run(Check);", entry)
        for marker in ("CalendarCoordinator.ScanNormalTick(", "CalendarCoordinator.ScanMissedWindow(",
                       "CalendarCoordinator.ScanEarlierToday("):
            self.assertIn(marker, fixture)

    def test_reload_invalidates_waiting_slots_on_read_failure_and_success(self):
        flow(self.clock, "ReloadCalendarClock",
             "catch (Exception error)", "_calendarModeActive = false;",
             "_scheduler.AdvanceCalendarGeneration();", "return;",
             "_calendarPlanRevision = document.Revision;", "_calendarModeActive = document.CalendarMode;",
             "_scheduler.AdvanceCalendarGeneration(reload: true);", "ResetCalendarBaseline(DateTimeOffset.Now);")
        self.assert_drain()

    def assert_drain(self):
        flow(self.clock, 'EvaluateCalendarClock', '_scheduler.DrainAsync(action => RunOnUiThreadAsync(action),',
             '() => CalendarModeActive', 'StartCalendarSlotAsync(day, slotId, _calendarPlanRevision,',
             'channelId: null, automatic: true,', 'stillCurrent: stillCurrent, cancellationToken: token)', 'AppendLog')
        flow(self.scheduler, 'DrainAsync', 'if (_dispatching ||', '_dispatching = true;', 'while (true)',
             'await onOwner(', 'var candidate = _calendarPending.Dequeue();',
             'if (candidate.Generation != Generation || !active()) continue;', 'pending = candidate;',
             'var token = Token;', 'dispatch = start(candidate.Day, candidate.SlotId,',
             '() => candidate.Generation == Generation && active(), token);', 'drained = true;',
             'if (pending is not { } item || dispatch is null) continue;', 'await dispatch;',
             'if (item.Generation != Generation || !active()) return;', 'log($"[日历定时] {item.DisplayTime}',
             'finally', '_dispatching = false;', 'if (drained && active() && _calendarPending.Count > 0)',
             '_ = DrainAsync(onOwner, active, start, log);')

    def test_automatic_minute_check_is_repeated_after_async_preflight(self):
        self.assertIn("bool automatic = false", cs.method_signature(self.dispatch, "StartCalendarSlotAsync"))
        self.assertIn("CancellationToken cancellationToken = default",
                      cs.method_signature(self.dispatch, "StartCalendarSlotAsync"))
        flow(self.dispatch, "StartCalendarSlotAsync",
             "Interlocked.CompareExchange(ref _calendarStartGate, 1, 0)",
             "var generation = _scheduler.Generation;",
             "var generationToken = cancellationToken.CanBeCanceled ? cancellationToken : _scheduler.Token;",
             "if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken)) return",
             "policy = ChannelLaunchPolicy.OnlineOnly;", "ValidateCalendarStart(",
             "if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken)) return",
             "using var sharing = Runs.BeforeChannelWork(targets.Select(target => target.Original));",
             "await Task.WhenAll(targets.Select(target => sharing.Allows(target.ChannelId)",
             "? CheckCalendarTargetAsync(target, policy, generation, stillCurrent, generationToken)",
             ": Task.FromResult(target with { Ready = false, Error = CodexObservationGuard.BusyReason })))",
             "if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken)) return",
             "CompleteCalendarStart(day, normalizedSlotId, expectedRevision, channelId, automatic,",
             "finally", "Volatile.Write(ref _calendarStartGate, 0);")
        flow(self.dispatch, "CompleteCalendarStart",
             "doc = CalendarPlans.Read();",
             "ValidateCalendarStart(doc, day, slotId, expectedRevision, automatic, effects.Now,",
             "if (validation is not null) return validation;", "CalendarCoordinator.TryClaimMany(")
        flow(self.coordinator, "ValidateCalendarStart",
             "if (day != DailyCalendar.Today(now, TimeZoneInfo.Local)) return",
             "if (doc.Revision != expectedRevision) return", "if (slot.Time is null) { if (automatic) return",
             "if (automatic) { var localNow = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local);",
             "if (localNow.Hour * 60 + localNow.Minute != minuteOfDay) return")

    def test_stale_generation_cancels_preflight_and_releases_the_start_gate(self):
        start = flow(self.dispatch, "StartCalendarSlotAsync",
                     "Interlocked.CompareExchange(ref _calendarStartGate, 1, 0)",
                     "var generation = _scheduler.Generation;",
                     "var generationToken = cancellationToken.CanBeCanceled ? cancellationToken : _scheduler.Token;",
                     "if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken)) return CalendarStartStaleMessage;",
                     "var checks = targets.Length == 0", "await Task.WhenAll(",
                     "if (!CalendarPreflightCurrent(generation, stillCurrent, generationToken)) return CalendarStartStaleMessage;",
                     "await effects.OnOwner(() =>",
                     "if (generation != _scheduler.Generation || "
                     "generationToken.IsCancellationRequested || !ControlCurrent() || "
                     "(stillCurrent is not null && !stillCurrent()))",
                     "catch (OperationCanceledException) when ( "
                     "!CalendarPreflightCurrent(generation, stillCurrent, generationToken))",
                     "catch (Exception error)", "finally", "Volatile.Write(ref _calendarStartGate, 0);")
        self.assertLess(start.index("catch (OperationCanceledException)"),
                        start.index("catch (Exception error)"))

        flow(self.dispatch, "CheckCalendarTargetAsync",
             "await CalendarChannelPreparation.PreflightAsync(policy,",
             "() => EnsureCalendarPreflightCurrent(generation, stillCurrent, cancellationToken),",
             "var result = await effects.CheckAgent(check.Target);",
             "new CalendarChannelPreparation.AgentObservation(result.Ready,",
             "() => effects.CheckRdp(check.Channel),",
             "cancellationToken);", "return error is null ?",
             "catch (OperationCanceledException) when ( "
             "!CalendarPreflightCurrent(generation, stillCurrent, cancellationToken))")
        check = flow(self.preparation, "PreflightAsync",
                     "ensureCurrent();", "await checkAgent().WaitAsync(cancellationToken);",
                     "ensureCurrent();", "if (!result.Ready) return",
                     "if (policy == ChannelLaunchPolicy.CalendarConnect)",
                     "await checkRdp().WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);",
                     "ensureCurrent();",
                     "if (!readiness.CredentialSaved || (readiness.IsLocal && (!readiness.UserExists || !readiness.RemoteDesktopEnabled))) return",
                     "return null;")
        self.assertEqual(check.count("ensureCurrent();"), 3)
        self.assertEqual(check.count("checkAgent()"), 1)
        self.assertEqual(check.count("checkRdp()"), 1)

        advance = flow(self.scheduler, "AdvanceCalendarGeneration",
                       "Interlocked.Increment(ref _calendarGeneration);",
                       "Interlocked.Exchange(ref _calendarPreflightGeneration, new CancellationTokenSource());",
                       "_calendarPending.Clear();", "previous.Cancel();")
        self.assertIn('Generation => Interlocked.Read(ref _calendarGeneration)', self.scheduler)
        self.assertIn('Token => Volatile.Read(ref _calendarPreflightGeneration).Token', self.scheduler)
        for fragment in ('Task.Run(() =>', 'ChannelReadinessProbe.CheckReadiness(channel.Host, channel.User, channel.CredentialSaved, channel.BridgePath)',
                         'new CalendarChannelPreparation.RdpObservation(readiness.CredentialSaved,', 'CheckChannelAgentAsync(target)'):
            self.assertIn(fragment, cs.collapse_ws(self.calendar_effects))
        self.assertIn(
            "private bool CalendarPreflightCurrent(long generation, Func<bool>? stillCurrent, "
            "CancellationToken cancellationToken) => "
            "!effects.ConfigurationTransitionPending && generation == _scheduler.Generation && "
            "!cancellationToken.IsCancellationRequested && "
            "(stillCurrent is null || stillCurrent());",
            cs.collapse_ws(self.dispatch))
        for method in ('ReloadCalendarClock', 'OnCalendarPowerModeChanged', 'HandleCalendarClockJump'):
            self.assertIn('_scheduler.AdvanceCalendarGeneration();', cs.method_code(self.clock, method), method)
        self.assert_drain()

    def test_cross_minute_and_new_queue_are_not_blocked_by_stale_results(self):
        self.assertIn('ICalendarEffects.Now => DateTimeOffset.Now', self.calendar_effects)
        flow(self.dispatch, "CompleteCalendarStart",
             "doc = CalendarPlans.Read();", "ValidateCalendarStart(doc, day, slotId, expectedRevision, automatic,",
             "effects.Now,", "if (!currentRequest()", "CalendarCoordinator.TryClaimMany(")
        drain = cs.method_code(self.scheduler, 'DrainAsync')
        self.assert_drain()
        self.assertNotIn("catch (OperationCanceledException) { break; }", drain)
        self.assertIn("catch (OperationCanceledException) when ( "
                      "!CalendarPreflightCurrent(generation, stillCurrent, generationToken))",
                      cs.method_code(self.dispatch, "StartCalendarSlotAsync"))

    def test_dispatch_binding_carries_token_by_batch_and_session_identity(self):
        signature = cs.collapse_ws(cs.method_signature(self.binding, "CalendarDispatchBinding"))
        for field in ("BatchId", "SessionId", "ChannelId", "Token", "Day", "SlotId", "Revision", "ExecutionScope"):
            self.assertIn(field, signature)
        flow(self.binding, "TryCreate",
             "normalizedBatch.Length == 0 || normalizedSession.Length == 0 ||",
             "normalizedToken.Length == 0 || normalizedSlot.Length == 0 || revision < 0",
             "DailyCalendar.Key(day)", "normalizedSlot", "revision", "executionScope")
        binding_text = cs.collapse_ws(self.binding)
        self.assertIn("MatchesBatch(string batchId, string sessionId) => string.Equals(BatchId, "
                      "(batchId ?? string.Empty).Trim(), StringComparison.Ordinal) && "
                      "string.Equals(SessionId, (sessionId ?? string.Empty).Trim(), StringComparison.Ordinal)",
                      binding_text)
        self.assertIn("Matches(string batchId, string channelId, string sessionId) => "
                      "MatchesBatch(batchId, sessionId) && string.Equals(ChannelId, "
                      "(channelId ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase)",
                      binding_text)

        flow(self.bindings, "TryBind",
             "lock (_sync)", "_bySession.TryGetValue(session, out var existing)",
             "return existing == binding;", "_bySession.Add(session, binding);")
        resolve = cs.collapse_ws(self.bindings)
        self.assertIn("lock (_sync)", resolve)
        self.assertIn("if (!_bySession.TryGetValue(session, out var found)) { binding = null; return false; }",
                      resolve)
        self.assertIn("var matchesSession = string.IsNullOrWhiteSpace(sessionId) || "
                      "string.Equals(found.SessionId, sessionId.Trim(), StringComparison.Ordinal);",
                      resolve)
        self.assertIn("string.Equals(found.SessionId, sessionId.Trim(), StringComparison.Ordinal)", resolve)
        self.assertIn("if (matchesSession && found.Matches(batchId, channelId, found.SessionId)) "
                      "{ binding = found; return true; }",
                      resolve)
        self.assertIn("ConditionalWeakTable<object, CalendarDispatchBinding>", self.bindings)
        self.assertIn("List<WeakReference<CalendarDispatchAttempt>> _attempts", self.bindings)
        self.assertNotIn("Dictionary<string, CalendarDispatchAttempt>", self.bindings)
        flow(self.bindings, "PruneAttemptsLocked",
             "!_attempts[index].TryGetTarget(out var attempt)",
             "!attempt.TryGetSession(out var session)",
             "!_attemptsBySession.TryGetValue(session, out var current)",
             "!ReferenceEquals(current, attempt)", "_attempts.RemoveAt(index)")
        self.assertEqual(cs.method_code(self.bindings, "TryGetAttempt").count("out var sessionAttempt"), 1)
        flow(self.bindings, "TryRecordAttempt",
             "lock (_sync)",
             "PruneAttemptsLocked();",
             "if (_attemptsBySession.TryGetValue(session, out var existing))",
             "return existing.Binding == binding;",
             "if (FindAttemptByTokenLocked(binding.Token) is not null) return false;",
             "var attempt = new CalendarDispatchAttempt(session, binding);",
             "_attemptsBySession.Add(session, attempt);",
             "_attempts.Add(new WeakReference<CalendarDispatchAttempt>(attempt));")
        flow(self.bindings, "TryGetAttempt",
             "lock (_sync)",
             "PruneAttemptsLocked();",
             "var found = _attemptsBySession.TryGetValue(session, out var sessionAttempt)",
             ": FindAttemptByTokenLocked(normalizedToken);",
             "if (found is null ||",
             "!string.Equals(found.Binding.Token, normalizedToken, StringComparison.Ordinal) ||",
             "if (_bySession.TryGetValue(session, out var bound) && bound != found.Binding)",
             "attempt = found;",
             "return true;")
        flow(self.bindings, "Release",
             "lock (_sync)",
             "_bySession.Remove(session);",
             "_attemptsBySession.Remove(session);",
             "PruneAttemptsLocked();")
        flow(self.bindings, "ReleaseBatch",
             "if (normalizedBatch.Length == 0) return;",
             "PruneAttemptsLocked();",
             "ReferenceEquals(currentAttempt, attempt)",
             "string.Equals(bound.BatchId, normalizedBatch, StringComparison.Ordinal)",
             "_bySession.Remove(session);",
             "PruneAttemptsLocked();")

        context = cs.collapse_ws(self.connect)
        for token in (
                "private string _sessionId = string.Empty;",
                "internal bool TryBindSession(string sessionId)",
                "Interlocked.CompareExchange(ref _sessionId, normalized, string.Empty);",
                "internal bool MatchesSession(string sessionId)",
                "if (!context.MatchesSession(session.InstanceId)) return \"会话归属已变化\";",
                "if (!context.TryBindSession(session.InstanceId)) return \"会话已变化，未继续连接\";",
                "calendar.connect-stale-session"):
            self.assertIn(token, context)
        flow(self.connect, "CalendarLaunchIssue",
             "!context.MatchesSession(session.InstanceId)", "会话归属已变化",
             "if (context.BatchId.Length > 0 && context.SessionId.Length == 0 &&",
             "!BindCalendarSession(session, context, context.BatchId))",
             "if (context.BatchId.Length > 0 && context.SessionId.Length > 0 &&",
             "!CalendarSessionOwnedBy(session, context, context.BatchId))",
             "日历会话归属已变化", "GetAgentTarget(channel) != context.Target")
        flow(self.connect, "NoteCalendarNotSent",
             "if (context.BatchId.Length == 0 || _runBatch.Id != context.BatchId)",
             "calendar.connect-stale-batch", "return;",
             "if (!context.TryBindSession(session.InstanceId))", "calendar.connect-stale-session",
             "if (!BindCalendarSession(session, context, context.BatchId))",
             "calendar.connect-stale-session",
             "if (!context.TryBindCommand(commandId) ||", "CalendarPlans.NoteBatch(")
        flow(self.dispatch, "CompleteCalendarStart",
             "attached.TryGetValue(plan, out var attachedSession)",
             "BindCalendarSession(attachedSession, bindingBatchId, run.Token,",
             "recordAttempt: true);")
        flow(self.dispatch, "BindCalendarSession",
             "session.InstanceId, session.ChannelId, token",
             "if (recordAttempt && !_calendarBindings.TryRecordAttempt(session, binding))",
             "_calendarBindings.TryBind(session, binding)")
        dispatch = cs.collapse_ws(self.dispatch)
        for token in (
                "normalizedBatch.Length == 0 || (context.BatchId.Length > 0 &&",
                "!string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal))) return false;",
                "if (!context.TryBindSession(session.InstanceId)) return false;",
                "var recordAttempt = context.SessionId.Length == 0;",
                "context.BatchId = normalizedBatch;",
                "return BindCalendarSession(session, normalizedBatch, context.Token,"):
            self.assertIn(token, dispatch)
        flow(self.dispatch, "CalendarSessionOwnedBy",
             "normalizedBatch.Length == 0 ||",
             "!string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal) ||",
             "!string.Equals(context.SessionId, session.InstanceId, StringComparison.Ordinal)",
             "_calendarBindings.TryResolve(session, normalizedBatch, session.ChannelId,",
             "string.Equals(binding.Token, context.Token, StringComparison.Ordinal)",
             "binding.Revision == context.Revision",
             "binding.ExecutionScope == context.ExecutionScope")
        flow(self.runs, 'AppendScheduled', 'RegisterAdditional(entry.Channel, entry.Tasks.Count, "daily")',
             'registered.Add((entry, run));', 'registered.Where(pair => bind(pair.Plan, pair.Session))',
             'if (remote.Count > 0 && ReferenceEquals(batch, _batch)) launch(remote);')
        flow(self.daily, 'AddDailyScopes', 'Runs.AppendScheduled(plan,',
             'if (BindCalendarSession(session, context, _runBatch.Id)) return true;',
             'FinishScopeStartup(session, "日历会话归属已变化", _runBatch.Id, commandId: null);',
             'return false;', '_ = RunChannelsAsync(remote, policy: policy, contexts: contexts)')

    def test_conflicting_queues_do_not_consume_capacity_or_receive_claims(self):
        flow(self.dispatch, "ApplyCalendarSlotConflicts",
             "_sessions.Count(session => session.IsRemote && !session.CompletionReported)",
             "new CalendarCoordinator.SlotConflictCandidate( plan.Ready, plan.Local, plan.TargetKey, plan.Channel?.AgentPort ?? 0, plan.ChannelName)",
             "CalendarCoordinator.EvaluateSlotConflicts(candidates, activeRemote, RdpNativeLimits.MaxSessions)",
             "if (blocked[index] is { } reason) plans[index].Blocked = reason;")
        flow(self.coordinator, "EvaluateSlotConflicts",
             "new CalendarChannelPreviewCandidate( plan.Ready, plan.Local, plan.TargetKey, plan.AgentPort, plan.ChannelName)",
             "CalendarChannelConflictRules.EvaluatePreview(candidates, activeRemote, maxRemote)",
             "var decision = decisions[index];", "blocked[index] = decision.Conflict switch",
             "CalendarChannelConflictKind.DuplicateTarget", "CalendarChannelConflictKind.DuplicateAgentPort",
             "CalendarChannelConflictKind.RemoteConcurrencyLimit")
        core = (Path(__file__).resolve().parents[1] / "src/Yomori.Core/Domain/Calendar/CalendarChannelConflictRules.cs").read_text(encoding="utf-8-sig")
        flow(core, "Evaluate", "Math.Max(0, maxRemoteSessions - Math.Max(0, activeRemoteSessions))",
             "if (!IsValidCandidate(candidate))", "continue;", "allocation.TryAllocate(candidate.ChannelId, candidate.TargetKey,")
        flow(core, "EvaluatePreview", "maxRemoteSessions - activeRemoteSessions", "if (!candidate.Ready)",
             "continue;", "allocation.TryAllocate(candidate.ChannelName,",
             "candidate.TargetKey.Length > 0 ? candidate.TargetKey : null",
             "!candidate.IsLocal && candidate.AgentPort > 0 ? candidate.AgentPort : null")
        flow(core, "TryAllocate", "_targetOwners.TryGetValue(targetKey,",
             "return (CalendarChannelConflictKind.DuplicateTarget,", "_portOwners.TryGetValue(port,",
             "return (CalendarChannelConflictKind.DuplicateAgentPort,", "RemoteRemaining <= 0",
             "return (CalendarChannelConflictKind.RemoteConcurrencyLimit,",
             "_targetOwners[targetKey] = owner;", "_portOwners[reservedPort] = owner;",
             "RemoteRemaining--;", "RemoteUsed++;")
        flow(self.dispatch, "ResolveCalendarSlot", "ApplyCalendarSlotConflicts(plans); return plans;")
        flow(self.dispatch, "CompleteCalendarStart",
             "var plans = ResolveCalendarSlot(doc, activeSlot, channelId, checkedTargets, policy);",
             "var ready = plans.Where(item => item.Ready).ToList();",
             "CalendarSchedule.Claim(ready, day, receiptSlot, effects.Now,",
             "plan => plan.ChannelId, plan => plan.TaskNames", "CalendarCoordinator.TryClaimMany(")
        flow(self.coordinator, "CreateCandidates<T>", "foreach (var plan in ready)",
             "ChannelId = channelId(plan)", "Token = Guid.NewGuid()")

    def test_only_accepted_tokens_reach_execution_and_connection_contexts(self):
        flow(self.coordinator, "MatchAccepted<T>",
             "foreach (var run in accepted)",
             "if (!acceptedByToken.TryAdd(run.Token, run)) acceptedByToken[run.Token] = null;",
             "foreach (var candidate in candidates)",
             "if (acceptedByToken.TryGetValue(candidate.Run.Token, out var acceptedRun) && "
             "ReferenceEquals(acceptedRun, candidate.Run))",
             "acceptedByToken.Remove(candidate.Run.Token);", "claims.Add((candidate.Plan, candidate.Run));",
             "return (claims, occupied);")
        schedule = cs.read_text(cs.APP / 'Application/Scheduling/CalendarSchedule.cs')
        flow(schedule, 'Claim<T>', 'CalendarCoordinator.CreateCandidates(', 'var accepted = tryClaim(candidates);',
             'return CalendarCoordinator.MatchAccepted(candidates, accepted, label);')
        flow(schedule, 'Dispatch', 'if (running) append();', 'else start();')
        flow(self.dispatch, 'CompleteCalendarStart', '(claims, occupied) = CalendarSchedule.Claim(',
             'plan => plan.ChannelName, candidates => CalendarCoordinator.TryClaimMany(',
             "if (claims.Count == 0) { return", "var claimedPlans = claims.Select(item => item.Plan).ToList();",
             "MaterializeCalendarPlan(claimedPlans)",
             "var contexts = claims.Where(item => !item.Plan.Local",
             "item => item.Plan.ChannelId, item => new CalendarLaunchContext(",
             'item.Run.Token, GetAgentTarget(item.Plan.Channel!)', 'CalendarSchedule.Dispatch(IsRunning,',
             '() => effects.StartScheduledBatch(execution, policy, contexts),', '() => effects.AddDailyScopes(execution, policy, contexts)')

    def test_handoff_excludes_prior_session_and_marks_unattached_claims_failed(self):
        flow(self.dispatch, "CalendarSessionHandedOff",
             "CalendarCoordinator.WasHandedOff(remote, previous, current,",
             "session => session.HasCommand, session => session.CompletionReported,",
             "session => session.LocalRunnerStarted, session => _runBatch.IsPending(session))")
        flow(self.coordinator, "WasHandedOff<TSession>",
             "if (current is null || ReferenceEquals(previous, current)) return false;",
             "if (remote)", "if (hasCommand(current)) return true;", "if (completionReported(current)) return false;",
             "return isPending(current);",
             "return localRunnerStarted(current) && (isPending(current) || completionReported(current));")
        flow(self.dispatch, "CompleteCalendarStart",
             'var beforeSessions = claimedPlans.ToDictionary(', 'StartScheduledBatch(', 'batchId = _runBatch.Id;',
             "beforeSessions.TryGetValue(plan.ChannelId,",
             "CalendarSessionHandedOff(!plan.Local, previous, current)) attached[plan] = current;",
             "foreach (var (plan, run) in claims)",
             "var handedOff = attached.TryGetValue(plan, out var attachedSession) && attachedSession is not null;",
             "BindCalendarSession(attachedSession, bindingBatchId, run.Token,",
             "NoteBatch(run.Token, handedOff ? batchId : string.Empty, "
             "handedOff ? CalendarRunDispatched : CalendarRunDispatchFailed,",
             "preserveDispatchFailure: true);",
             "if (handedOff && noted) {", "started.Add(plan);", "} else {", "failed.Add(plan);")
        self.assertNotIn("attached.ContainsKey", cs.method_code(self.dispatch, "CompleteCalendarStart"))

    def assert_connection_initiation_gate(self, preparation, connect):
        host = flow(connect, "BeginCalendarConnectionAsync",
                    "if (!BindCalendarSession(session, context, context.BatchId))",
                    "return await CalendarChannelPreparation.WithConnectionGateAsync(_calendarConnectionGate,",
                    "TimeSpan.FromSeconds(AgentOnlineTimeoutSeconds)",
                    "checkPlan => CalendarLaunchIssue(session, context, checkPlan: checkPlan)",
                    "() => _agentSessions.IsOnline(channel)",
                    "() => Task.Run(() => RdpSingleSessionPolicy.Read(commandId).Proven)",
                    "async (proven, elapsed, deadline) =>",
                    "if (UsesMstscaxMode)", "if (!proven) return policyIssue;",
                    "StartMstscaxChannel(", "if (IsEmbeddedMode)",
                    "if (!proven) return policyIssue;", "TryStartEmbeddedConnect(",
                    "while (IsRdpBusy)", "if (elapsed.Elapsed >= deadline) return",
                    "if (CalendarLaunchIssue(session, context) is { } beforeProbe) return beforeProbe;",
                    "RdpSessionService.TryGetReusableSession", "if (CalendarLaunchIssue(session, context) is { } afterProbe) return afterProbe;",
                    "if (!proven) return policyIssue;", "IsRdpBusy = true;", "StartChannelMstsc(",
                    "finally { IsRdpBusy = false; }", 'error => FailureLog.Write("calendar.connect-initiation", error, commandId)')
        self.assertEqual(host.count("WithConnectionGateAsync("), 1)
        self.assertNotIn("_calendarConnectionGate.WaitAsync", host)
        self.assertNotIn("_calendarConnectionGate.Release", host)
        gate = flow(preparation, "WithConnectionGateAsync",
                    "var elapsed = Stopwatch.StartNew();", "while (!await connectionGate.WaitAsync(250))",
                    "if (issue(false) is { } failure) return failure;",
                    'if (elapsed.Elapsed >= deadline) return "等待连接入口超时";',
                    "try", "if (issue(true) is { } failure) return failure;",
                    "if (online()) return null;",
                    "await readPolicyProven().WaitAsync(TimeSpan.FromSeconds(10));",
                    "if (issue(true) is { } afterPolicy) return afterPolicy;",
                    "if (online()) return null;", "return await initiate(proven, elapsed, deadline);",
                    "catch (Exception error)", "reportFailure(error);",
                    "finally { connectionGate.Release(); }")
        self.assertEqual(gate.count("connectionGate.Release()"), 1)
        self.assertEqual(gate.count("initiate("), 1)
        self.assertEqual(gate.count("readPolicyProven()"), 1)

    def test_connection_gate_real_host_initiation_is_single_and_rechecks_identity(self):
        self.assert_connection_initiation_gate(self.preparation, self.connect)
        for before, after in (
            ("if (issue(true) is { } afterPolicy) return afterPolicy;", ""),
            ("if (issue(false) is { } failure) return failure;", ""),
            ("finally { connectionGate.Release(); }", "finally { }"),
            ("return await initiate(proven, elapsed, deadline);", "return null;"),
        ):
            mutated = self.preparation.replace(before, after, 1)
            self.assertNotEqual(mutated, self.preparation)
            with self.assertRaises(AssertionError):
                self.assert_connection_initiation_gate(mutated, self.connect)
        mutated = self.connect.replace("if (!proven) return policyIssue;", "", 1)
        self.assertNotEqual(mutated, self.connect)
        with self.assertRaises(AssertionError):
            self.assert_connection_initiation_gate(self.preparation, mutated)

    def test_deferred_connection_rechecks_live_session_and_claim_identity(self):
        flow(self.connect, "BeginCalendarConnectionAsync", "TryStartEmbeddedConnect(",
             "() => CalendarLaunchIssue(session, context) is null")
        flow(self.host, "TryStartEmbeddedConnect",
             "var generation = ++conn.ConnectGeneration;", "await teardown.ConfigureAwait(false);", "Post(() =>",
             "generation == conn.ConnectGeneration && !conn.UserDisconnect && conn.Client is null && "
             "(stillCurrent is null || stillCurrent())) {",
             "TryStartEmbeddedConnect(key, host, targetUser, width, height, out _, stillCurrent);")
        flow(self.connect, "CalendarLaunchIssue",
             "session.StopBeforeCommand || _runAbortRequested || "
             "!_runBatch.IsPending(session) || _runBatch.Id != context.BatchId) return",
             "GetAgentTarget(channel) != context.Target", "if (!checkPlan) return null;",
             "CalendarCoordinator.CanContinueClaim(doc, context.Revision, context.Token,",
             "context.Day, context.SlotId, session.ChannelId, context.BatchId)")

    def assert_current_claim_contract(self, coordinator, connect):
        flow(connect, "CalendarLaunchIssue", "if (!checkPlan) return null;",
             "var doc = CalendarPlans.Read();",
             "if (!CalendarCoordinator.CanContinueClaim(doc, context.Revision, context.Token, context.Day, context.SlotId, session.ChannelId, context.BatchId))",
             'return "日历计划或派发占用已变化";')
        flow(coordinator, "CanContinueClaim",
             "doc.Revision != revision", "string.IsNullOrWhiteSpace(token)", "string.IsNullOrWhiteSpace(batchId)",
             "string.Equals(run.Token, token, StringComparison.Ordinal)).Take(2).ToArray();",
             "if (matching.Length != 1) return false;",
             "string.Equals(claim.Day, DailyCalendar.Key(day), StringComparison.Ordinal)",
             "string.Equals(claim.SlotId, slotId, StringComparison.OrdinalIgnoreCase)",
             "string.Equals(claim.ChannelId, channelId, StringComparison.OrdinalIgnoreCase)",
             "var bound = string.Equals(claim.BatchId, batchId, StringComparison.Ordinal);",
             '"claimed" => string.IsNullOrWhiteSpace(claim.BatchId) || bound,',
             '"dispatched" => bound,', "_ => false,")

    def test_connection_recheck_requires_unique_claim_and_current_batch(self):
        self.assert_current_claim_contract(self.coordinator, self.connect)
        for before, after in (
            ("if (matching.Length != 1) return false;", "if (matching.Length == 0) return false;"),
            ('"claimed" => string.IsNullOrWhiteSpace(claim.BatchId) || bound,', '"claimed" => true,'),
            ('"dispatched" => bound,', '"dispatched" => true,'),
        ):
            changed = self.coordinator.replace(before, after, 1)
            self.assertNotEqual(self.coordinator, changed)
            with self.subTest(mutation=before), self.assertRaises(AssertionError):
                self.assert_current_claim_contract(changed, self.connect)

    def test_online_wait_checks_ownership_before_accepting_late_online_signal(self):
        flow(self.host, "RunChannelCoreAsync",
             "CalendarChannelPreparation.PrepareAsync(", "() => CalendarLaunchIssue(session, calendar),",
             "() => WaitForAgentOnlineAsync(session, channel, tag, AgentOnlineTimeoutSeconds, "
             "() => CalendarLaunchIssue(session, calendar, checkPlan: false) is null)",
             "if (failure is not null)", "await FinishStartupOnUiAsync(", "return;",
             "else if (!_agentSessions.IsOnline(channel))", "if (policy != ChannelLaunchPolicy.Normal)",
             "await FinishStartupOnUiAsync(", "return;")
        flow(self.host, "WaitForAgentOnlineAsync",
             "RunHostActions.WaitForAgentOnlineAsync(tag, seconds,",
             "() => _agentSessions.IsOnline(channel), () => session.StopBeforeCommand, stillCurrent, AppendLog)")
        flow(cs.read_text(cs.APP / "Services/RunHostActions.cs"), "WaitForAgentOnlineAsync",
             "while (clock() < deadline)", "if (stillCurrent is not null && !stillCurrent()) return false;",
             "if (isOnline())", "await delay(",
             "return !stopBeforeCommand() && (stillCurrent is null || stillCurrent()) && isOnline();")

    def test_unsent_callback_uses_original_context_and_preserves_failure(self):
        flow(self.host, "RunChannelsAsync",
             "if (!ReferenceEquals(batch, _runBatch)) return;", "if (!batch.IsPending(session)) continue;",
             "if (contexts is not null) contexts.TryGetValue(entry.Channel.Id, out calendar);",
             "var calendarIssue = calendar is null",
             "policy == ChannelLaunchPolicy.CalendarConnect ? \"缺少日历派发占用\" : null",
             "!BindCalendarSession(session, calendar, batch.Id) ||",
             "!CalendarSessionOwnedBy(session, calendar, batch.Id)",
             "? \"日历会话归属已变化\"",
             "if (calendarIssue is not null)", "FinishScopeStartup(session, calendarIssue, batch.Id, commandId: null);",
             "continue;",
             "RunChannelAsync(session, entry.Tasks, policy, calendar)")
        flow(self.host, "RunChannelAsync",
             "batch.TryReserveLaunch(session, commandId)", "calendar.BatchId = batch.Id;",
             "BeforeChannelWork([targetChannel])", "if (sharing?.Blocked == true)",
             "await RunChannelCoreAsync(batch, session, tasks, commandId, policy, calendar, sharing!.Token);",
             "finally { if (calendar is not null && !calendar.MayHaveSent) "
             "NoteCalendarNotSent(calendar, session, commandId);")
        flow(self.connect, "NoteCalendarNotSent",
             "CalendarPlans.NoteBatch(context.Token, context.BatchId, CalendarRunDispatchFailed, preserveDispatchFailure: true)")

    def test_ambiguous_send_and_unknown_ack_do_not_clear_may_have_sent(self):
        core = flow(self.host, "RunChannelCoreAsync",
                    "var conditionalWriter = gateway as IConditionalCommandWriter;",
                    "var calendarGeneration = calendar is not null ? conditionalWriter?.CurrentGeneration : null;",
                    "if (calendar is not null && calendarGeneration is null)",
                    "await probe.ProbeTaskStallAsync(g)",
                    'calendar.MayHaveSent = true;', 'WriteRemoteCommand(session, command,',
                    'calendarGeneration ?? stallGeneration, TransportStillOwned,',
                    'stage => ObserveDispatchFact(session, DispatchFactKind.WriteFailed',
                    "if (!RunHostActions.ShouldAwaitCommandReceipt(sent, transportWritten)) { await RunOnUiThreadAsync(() => { "
                    "if (calendar is not null && _runBatch.IsPending(session) && "
                    "CalendarSessionOwnedBy(session, calendar, _runBatch.Id) && "
                    "string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)) { "
                    "calendar.SendFailed = true; calendar.MayHaveSent = false; } }, commandId, \"calendar-send-failed\");",
                    "await ConfirmCommandAcceptedAsync(", "if (acceptance.Result == CommandAcceptance.Rejected)",
                    "await RunOnUiThreadAsync(() => { if (calendar is not null && _runBatch.IsPending(session) && "
                    "CalendarSessionOwnedBy(session, calendar, _runBatch.Id) && "
                    "string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)) { "
                    "calendar.Rejected = true; calendar.MayHaveSent = false; } }, commandId, \"calendar-ack-rejected\");",
                    "DispatchFactKind.TimedOut")
        self.assertEqual(re.findall(r"calendar\.MayHaveSent\s*=\s*(\w+)", core), ["true", "false", "false"])
        transport = cs.collapse_ws(cs.read_text(cs.APP / 'Application/Runs/RemoteDispatch.cs'))
        self.assertIn('var sent = RunHostActions.AttemptCommandWrite( () => session.TryWriteCommand(command.Id, '
                      'onTransportWritten => generation is { } dispatchGeneration ? '
                      'gateway.WriteConditionalCommand(command, dispatchGeneration, onTransportWritten, out conditionalFailure) '
                      ': gateway.WriteCommand(command, onTransportWritten), out transportWritten, stillOwned)', transport)

    def test_clock_jump_power_and_stale_callbacks_invalidate_old_generation(self):
        flow(self.clock, "OnCalendarPowerModeChanged",
             "PowerModes.Suspend", "_calendarPowerSuspended = true;",
             "_scheduler.AdvanceCalendarGeneration();",
             "PowerModes.Resume", "HandleCalendarClockJump(DateTimeOffset.Now,")
        jump = flow(self.clock, "HandleCalendarClockJump",
                    "_calendarPowerSuspended = false;",
                    "_scheduler.AdvanceCalendarGeneration();",
                    "nowWall > _scheduler.BaselineWall",
                    "CollectMissedCalendarSlots(_scheduler.BaselineWall, nowWall, missed)",
                    "ResetCalendarBaseline(now);",
                    "foreach (var item in missed) _scheduler.MarkMissed(item.Key);",
                    "AnnounceMissedCalendarSlots(missed, reason)")
        self.assertNotRegex(jump, r"_calendarPending\.Enqueue|StartCalendar(?:Dispatch|SlotAsync)\(")
        flow(self.clock, "AnnounceMissedCalendarSlots",
             "if (!_dispatcher.HasThreadAccess)", "var copy = missed.ToArray();",
             "var generation = _scheduler.Generation;",
             "if (generation != _scheduler.Generation || !_calendarModeActive) return;",
             "AnnounceMissedCalendarSlots(copy, reason)")
        self.assert_drain()

    def test_store_keeps_claims_unique_and_binds_each_run_to_its_first_batch(self):
        self.assertIn("public bool NoteBatch(string token, string batchId, string status, "
                      "bool preserveDispatchFailure = false)", cs.method_signature(self.store, "NoteBatch"))
        flow(self.store, "TryClaimMany",
             "var candidate = run.Copy();", "candidate.Normalize();", "if (!TryParseDay(candidate.Day))",
             "if (candidate.SlotId.Length == 0)", "pending.Add((run, candidate));",
             "using var held = AcquireLock();", "var data = Read();",
             "if (data.Revision != expectedRevision) return new List<CalendarRun>();",
             "CalendarRunRules.PlanStoredClaims(data.Runs.Select(ToStoredRun).ToArray(),",
             "pending.Select(item => ToStoredRun(item.Candidate)).ToArray(), allowHistoricalRepeat)",
             "if (!decisions[index].Accepted) continue;", "var (request, candidate) = pending[index];",
             "data.Runs.Add(candidate);", "request.Token = candidate.Token;", "claimed.Add(request);")
        flow(self.run_rules, "PlanClaims", "PlanClaimsCore(existingRuns, candidates, allowHistoricalRepeat,",
             "reserveAttemptedTokens: false, IsValidClaim", "CalendarRunClaimRejection.MissingSlot",
             "CalendarRunClaimRejection.MissingToken", "ClaimsOverlap(existing.Day == candidate.Day,")
        flow(self.run_rules, "PlanStoredClaims", "PlanClaimsCore(existingRuns, candidates, allowHistoricalRepeat,",
             "reserveAttemptedTokens: true, static existing => existing is not null",
             "static _ => CalendarRunClaimRejection.None", "StoredClaimsOverlap")
        flow(self.run_rules, "PlanClaimsCore<T>",
             "var tokens = new HashSet<string?>(StringComparer.Ordinal);",
             "if (!validHistorical(existing))", "tokens.Add(token(existing));", "history.Add(existing);",
             "var requestKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);",
             "var invalid = validateCandidate(candidate);", "if (invalidExistingRun)",
             "if (reserveAttemptedTokens ? !tokens.Add(candidateToken) : tokens.Contains(candidateToken))",
             "CalendarRunClaimRejection.DuplicateToken", "if (allowHistoricalRepeat)",
             "if (requestKeys.Contains(key(candidate)))", "CalendarRunClaimRejection.DuplicateInRequest",
             "history.Any(existing => overlaps(existing, candidate))", "accepted.Any(existing => overlaps(existing, candidate))",
             "CalendarRunClaimRejection.Occupied", "tokens.Add(candidateToken);",
             "requestKeys.Add(key(candidate));", "accepted.Add(candidate);")
        self.assertIn("CalendarRunRules.IsStoredOccupied(existingRuns.Select(ToStoredRun), ToStoredRun(candidate));",
                      self.store)
        self.assertIn("ClaimsOverlap(string.Equals(existing.Day, candidate.Day, StringComparison.Ordinal),",
                      self.run_rules)
        self.assertIn("sameDay && (existingSlot == Wildcard || existingChannel == Wildcard ||",
                      self.run_rules)

    def test_store_first_binding_noop_and_duplicate_token_contracts(self):
        # Test the real host delegation as well as both policy points in the Core allocator.
        self.test_store_keeps_claims_unique_and_binds_each_run_to_its_first_batch()
        claim = flow(self.store, "TryClaimMany",
                     "using var held = AcquireLock();", "var data = Read();",
                     "if (data.Revision != expectedRevision) return new List<CalendarRun>();",
                     "CalendarRunRules.PlanStoredClaims(", "if (!decisions[index].Accepted) continue;",
                     "data.Runs.Add(candidate);", "request.Token = candidate.Token;",
                     "if (claimed.Count > 0) Write(data);", "return claimed;")
        self.assertLess(claim.index("using var held = AcquireLock();"), claim.index("Write(data);"))
        note = flow(self.store, "NoteBatch",
                    "using var held = AcquireLock();", "var data = Read();",
                    "var matches = data.Runs.Where(item =>",
                    "if (matches.Count == 0) throw new InvalidDataException",
                    "if (matches.Count > 1) throw new InvalidDataException",
                    "CalendarRunRules.DecideBatchBinding( new CalendarRunBatchState(run.BatchId, run.Status), batchId, status, preserveDispatchFailure)",
                    "if (!decision.Accepted) return false;", "if (!decision.ShouldWrite) return true;",
                    "run.BatchId = decision.State.BatchId;", "run.Status = decision.State.Status;",
                    "Write(data);", "return true;")
        self.assertLess(note.index("if (!decision.Accepted) return false;"), note.index("Write(data);"))
        self.assertLess(note.index("if (!decision.ShouldWrite) return true;"), note.index("Write(data);"))
        flow(self.run_rules, "DecideBatchBinding",
             "if (current.BatchId is not null)", "if (incomingBatch is null)",
             "CalendarBatchBindingRejection.EmptyBatchAfterBinding",
             "if (!string.Equals(current.BatchId, incomingBatch, StringComparison.Ordinal))",
             "CalendarBatchBindingRejection.BoundToDifferentBatch",
             "if (preserveDispatchFailure && current.IsDispatchFailed)",
             "CalendarBatchBindingRejection.DispatchFailurePreserved",
             "var nextBatch = current.BatchId ?? incomingBatch;",
             "var changed = !string.Equals(current.BatchId, nextBatch, StringComparison.Ordinal)",
             "return new CalendarBatchBindingDecision( next, true, changed, CalendarBatchBindingRejection.None);")

    def test_manual_rerun_gets_new_token_while_automatic_claims_keep_occupancy(self):
        flow(self.coordinator, "CreateCandidates<T>", 'Token = Guid.NewGuid().ToString("N")')
        flow(self.coordinator, "TryClaimMany<T>",
             "store.TryClaimMany(candidates.Select(item => item.Run).ToList(), expectedRevision, "
             "allowHistoricalRepeat: !automatic);")
        flow(self.dispatch, "CompleteCalendarStart",
             "CalendarSchedule.Claim(ready, day, receiptSlot, effects.Now,",
             "CalendarCoordinator.TryClaimMany(CalendarPlans, candidates, expectedRevision, automatic));")
        flow(self.dispatch, "CompleteCalendarStart",
             "var attached = new Dictionary<CalendarQueuePlan, RdpChannelSession>();",
             "if (attached.Count > 0 && batchId.Length == 0) batchId = _runBatch.Id;",
             "var started = new List<CalendarQueuePlan>();",
             "var failed = new List<CalendarQueuePlan>();",
             "var noted = false;",
             "noted = CalendarPlans.NoteBatch(run.Token, handedOff ? batchId : string.Empty,",
             "handedOff ? CalendarRunDispatched : CalendarRunDispatchFailed,",
             "preserveDispatchFailure: true);",
             "if (!noted) FailureLog.Write(\"calendar.link-batch-ignored\"",
             "if (handedOff && noted)", "started.Add(plan);",
             "AppendLog($\"[日历编排] 批次 {batchId}，令牌 {run.Token}，通道 {plan.ChannelId}"
             "（{plan.ChannelName}）。\");")

    def test_one_connection_context_binds_one_batch_and_one_command(self):
        context = cs.read_text(cs.APP / 'Models/CalendarLaunchContext.cs')
        for token in (
            "private string _batchId = string.Empty;",
            "private string _commandId = string.Empty;",
            "Interlocked.CompareExchange(ref _batchId, normalized, string.Empty);",
            "internal bool TryBindCommand(string commandId)",
            "var bound = Interlocked.CompareExchange(ref _commandId, normalized, string.Empty);",
            "return string.IsNullOrEmpty(bound) || string.Equals(bound, normalized, StringComparison.Ordinal);",
        ):
            self.assertIn(token, cs.collapse_ws(context))
        flow(self.connect, "CalendarLaunchIssue",
             "_runBatch.Id != context.BatchId) return StartupFailure.Cancelled;",
             "if (session.HasCommand && (context.CommandId.Length == 0 || "
             "!string.Equals(session.CommandId, context.CommandId, StringComparison.Ordinal))) "
             "return \"指令归属已变化\";",
             "CalendarCoordinator.CanContinueClaim(doc, context.Revision, context.Token")
        flow(self.connect, "BeginCalendarConnectionAsync",
             "if (context.BatchId.Length == 0 || _runBatch.Id != context.BatchId)",
             "if (!context.TryBindCommand(commandId)) return \"指令归属已变化，未继续连接\";",
             "if (!BindCalendarSession(session, context, context.BatchId))",
             "return \"日历会话绑定失败，未继续连接\";",
             "var channel = session.Channel!;")
        flow(self.connect, "NoteCalendarNotSent",
             "if (context.BatchId.Length == 0 || _runBatch.Id != context.BatchId)",
             "calendar.connect-stale-batch", "return;",
             "if (!context.TryBindSession(session.InstanceId))", "calendar.connect-stale-session",
             "if (!BindCalendarSession(session, context, context.BatchId))",
             "calendar.connect-stale-session",
             "if (!context.TryBindCommand(commandId) || "
             "(session.HasCommand && !string.Equals(session.CommandId, commandId, StringComparison.Ordinal)))",
             "calendar.connect-stale-command", "return;",
             "CalendarPlans.NoteBatch(context.Token, context.BatchId, CalendarRunDispatchFailed, "
             "preserveDispatchFailure: true)",
             "calendar.connect-stale-batch", "return;")

    def test_all_calendar_contexts_bind_and_verify_before_dispatch(self):
        channels = flow(self.host, "RunChannelsAsync",
                        "CalendarLaunchContext? calendar = null;",
                        "if (contexts is not null) contexts.TryGetValue(entry.Channel.Id, out calendar);",
                        "var calendarIssue = calendar is null",
                        "policy == ChannelLaunchPolicy.CalendarConnect ? \"缺少日历派发占用\" : null",
                        "(!BindCalendarSession(session, calendar, batch.Id) ||",
                        "!CalendarSessionOwnedBy(session, calendar, batch.Id))",
                        "? \"日历会话归属已变化\"",
                        "if (calendarIssue is not null)",
                        "FailureLog.Write(\"dispatch.calendar-session-binding-rejected\"",
                        "FinishScopeStartup(session, calendarIssue, batch.Id, commandId: null);",
                        "continue;",
                        "RunChannelAsync(session, entry.Tasks, policy, calendar)")
        self.assertNotIn("policy == ChannelLaunchPolicy.CalendarConnect && (contexts is null", channels)

    def test_only_calendar_connect_policy_may_start_automatic_connection(self):
        core = cs.method_code(self.host, "RunChannelCoreAsync")
        flow(self.host, "RunChannelCoreAsync",
             "Func<Task<StartupFailure?>> connect = policy == ChannelLaunchPolicy.CalendarConnect",
             "? () => BeginCalendarConnectionAsync(session, calendar, commandId)",
             ": () => Task.FromResult<StartupFailure?>(\"跳过：会话代理已离线\")",
             "var failure = await CalendarChannelPreparation.PrepareAsync(",
             "() => CalendarLaunchIssue(session, calendar),",
             "() => _agentSessions.IsOnline(channel),",
             "connect,")
        self.assertEqual(core.count("BeginCalendarConnectionAsync(session, calendar, commandId)"), 1)
        self.assertLess(core.index("policy == ChannelLaunchPolicy.CalendarConnect"),
                        core.index("BeginCalendarConnectionAsync(session, calendar, commandId)"))

    def test_calendar_command_bind_precedes_any_write_and_fails_closed(self):
        core = flow(self.host, "RunChannelCoreAsync",
                    "var dispatchIssue = calendar is null ? null : "
                    "CalendarLaunchIssue(session, calendar, requireOnline: true);",
                    "if (dispatchIssue is null && calendar is not null && !calendar.TryBindCommand(commandId)) "
                    "dispatchIssue = \"日历指令归属已变化\";",
                    "if (dispatchIssue is not null) { await FinishStartupOnUiAsync(session, dispatchIssue, commandId, "
                    "commandId: commandId); return; }",
                    'Runs.AuthorizeRemote(batch, session, command.Id)',
                    "ObserveDispatchFact(session, DispatchFactKind.WriteStarted, commandId: command.Id);",
                    "!ReferenceEquals(batch, _runBatch) || !batch.IsPending(session)",
                    "var lateIssue = calendar is null ? null : CalendarLaunchIssue(session, calendar, requireOnline: true);",
                    "if (session.StopBeforeCommand || lateIssue is not null)",
                    "if (calendar is not null) calendar.MayHaveSent = true;",
                    'WriteRemoteCommand(session, command,',
                    'calendarGeneration ?? stallGeneration, TransportStillOwned,')
        self.assertLess(core.index("!calendar.TryBindCommand(commandId)"),
                        core.index("calendar.MayHaveSent = true;"))
        self.assertNotIn("TryBindCommand", core[core.index("DispatchFactKind.WriteStarted"):])

    def test_post_send_ack_and_calendar_updates_require_ownership(self):
        core = flow(self.host, "RunChannelCoreAsync",
                    "if (!RunHostActions.ShouldAwaitCommandReceipt(sent, transportWritten)) { await RunOnUiThreadAsync(() => { "
                    "if (calendar is not null && _runBatch.IsPending(session) && "
                    "CalendarSessionOwnedBy(session, calendar, _runBatch.Id) && "
                    "string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)) { "
                    "calendar.SendFailed = true; calendar.MayHaveSent = false;",
                    "if (acceptance.Result == CommandAcceptance.Rejected)",
                    "await RunOnUiThreadAsync(() => { if (calendar is not null && _runBatch.IsPending(session) && "
                    "CalendarSessionOwnedBy(session, calendar, _runBatch.Id) && "
                    "string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)) { "
                    "calendar.Rejected = true; calendar.MayHaveSent = false;",
                    "await RunOnUiThreadAsync(() => { if (!_runBatch.IsPending(session)) return; "
                    "if (calendar is not null && (!CalendarSessionOwnedBy(session, calendar, _runBatch.Id) || "
                    "!string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)))",
                    "if (!session.ResetStatusIfOwned(command.Id))",
                    "session.Begin(command.Id, tasks.Count")
        self.assertGreaterEqual(core.count("CalendarSessionOwnedBy(session, calendar, _runBatch.Id)"), 3)
        self.assertGreaterEqual(
            core.count("string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)"), 3)
        callback = core[core.index("if (calendar is not null && (!CalendarSessionOwnedBy"):]
        self.assertLess(callback.index("CalendarSessionOwnedBy(session, calendar, _runBatch.Id)"),
                        callback.index("session.ResetStatusIfOwned(command.Id)"))
        self.assertLess(callback.index("string.Equals(calendar.CommandId, commandId, StringComparison.Ordinal)"),
                        callback.index("session.ResetStatusIfOwned(command.Id)"))

    def test_late_token_cannot_rebind_another_batch(self):
        flow(self.dispatch, "CalendarSessionOwnedBy",
             "normalizedBatch.Length == 0 ||",
             "!string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal) ||",
             "!string.Equals(context.SessionId, session.InstanceId, StringComparison.Ordinal)",
             "string.Equals(binding.Token, context.Token, StringComparison.Ordinal)",
             "string.Equals(binding.Day, DailyCalendar.Key(context.Day), StringComparison.Ordinal)",
             "string.Equals(binding.SlotId, context.SlotId.Trim(), StringComparison.OrdinalIgnoreCase)",
             "binding.Revision == context.Revision",
             "binding.ExecutionScope == context.ExecutionScope")
        packed = cs.collapse_ws(cs.mask_csharp(self.dispatch, keep_strings=True))
        cs.require_in_order(
            packed,
            "internal bool BindCalendarSession(RdpChannelSession session, CalendarLaunchContext context, string batchId)",
            "if (normalizedBatch.Length == 0 ||",
            "(context.BatchId.Length > 0 &&",
            "!string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal)))",
            "return false;",
            where="BindCalendarSession(context)")
        flow(self.dispatch, "CompleteCalendarStart",
             "handedOff = BindCalendarSession(attachedSession, bindingBatchId, run.Token, day, run.SlotId,",
             "expectedRevision, executionScope, recordAttempt: true);")

    def test_daily_scope_and_complete_start_bind_failures_are_not_dispatched(self):
        daily = flow(self.daily, "AddDailyScopes",
                     'if (contexts is null) return true;',
                     "if (!contexts.TryGetValue(entry.Channel.Id, out var context))",
                     "FinishScopeStartup(session, \"缺少日历派发占用\", _runBatch.Id, commandId: null);",
                     'return false;',
                     'if (BindCalendarSession(session, context, _runBatch.Id)) return true;',
                     "FailureLog.Write(\"calendar.session-binding-rejected\"",
                     "FinishScopeStartup(session, \"日历会话归属已变化\", _runBatch.Id, commandId: null);",
                     'return false;', '_ = RunChannelsAsync(remote, policy: policy, contexts: contexts)')
        flow(self.runs, 'AppendScheduled', 'registered.Where(pair => bind(pair.Plan, pair.Session))', 'launch(remote);')
        self.assertNotIn("BindCalendarSession(session, context, _runBatch.Id);", daily)
        flow(self.dispatch, "CompleteCalendarStart",
             "var handedOff = attached.TryGetValue(plan, out var attachedSession) && attachedSession is not null;",
             "if (handedOff && attachedSession is not null) handedOff = BindCalendarSession(attachedSession, "
             "bindingBatchId, run.Token, day, run.SlotId,",
             "expectedRevision, executionScope, recordAttempt: true);",
             "var noted = false;",
             "noted = CalendarPlans.NoteBatch(run.Token, handedOff ? batchId : string.Empty,",
             "handedOff ? CalendarRunDispatched : CalendarRunDispatchFailed,",
             "preserveDispatchFailure: true);",
             "if (handedOff && noted) {", "started.Add(plan);", "} else {", "failed.Add(plan);",
             "if (started.Any(item => !item.Local))",
             "notes.Add(\"等待启动回执：交给执行队列不等于代理已接收或任务已完成，请到「运行态势」核对回执和结果。\");")
        complete = cs.method_code(self.dispatch, "CompleteCalendarStart")
        self.assertIn(
            "handedOff = BindCalendarSession(attachedSession, bindingBatchId, run.Token, day, run.SlotId, "
            "expectedRevision, executionScope, recordAttempt: true);", complete)
        self.assertNotIn("_ = BindCalendarSession(attachedSession", complete)
        self.assertNotIn("attached.ContainsKey", complete)

    def test_automatic_start_keeps_legacy_daily_orchestration_duplicate_guard(self):
        migration = (Path(__file__).resolve().parents[1] / "src/Yomori.App/Services/LegacyQueueRetirement.cs").read_text(encoding="utf-8-sig")
        self.assertIn("CalendarImport.Preview(initial, historical.Tasks, legacyCalendar, scopes", migration)
        self.assertIn("RequireLosslessSource(oldV1, legacyCalendar)", migration)
        self.assertIn("!Equivalent(target, store.Read())", migration)
        core = (Path(__file__).resolve().parents[1] / "src/Yomori.Core/Domain/Calendar/CalendarRunRules.cs").read_text(encoding="utf-8-sig")
        self.assertIn('public const string Wildcard = "*";', core)
        self.assertIn('existingSlot == Wildcard || existingChannel == Wildcard', core)
        self.assertNotIn("effects.ReadLegacy()", self.dispatch)
        self.assertIn("TryClaimMany(CalendarPlans", self.dispatch)
        fixture = (Path(__file__).resolve().parents[1] / "tests/RunnerMemoryChecks/LegacyQueueRetirementChecks.cs").read_text(encoding="utf-8-sig")
        self.assertIn("PreserveV1OnlyHistory();", fixture)
        self.assertIn('migrated.ChannelId == "*" && migrated.SlotId == "*"', fixture)

    def test_run_channels_binding_failure_converges_only_owned_dispatch(self):
        flow(self.host, "RunChannelsAsync",
             "if (calendarIssue is not null)",
             "if (calendar is not null)",
             "if (!ConvergeCalendarDispatchFailure(session, calendar, batch.Id) &&",
             "HasCalendarConvergenceRetry(calendar))",
             "QueueCalendarDispatchConvergenceRetry(session, calendar, batch.Id, calendarIssue);",
             "continue;",
             "FinishScopeStartup(session, calendarIssue, batch.Id, commandId: null);")
        converged = flow(self.dispatch, "ConvergeCalendarDispatchFailure",
                         "var normalizedBatch = (batchId ?? string.Empty).Trim();",
                         "if (cancellationToken.IsCancellationRequested || _runAbortRequested || "
                         "session.StopBeforeCommand)",
                         "return false;",
                         "normalizedBatch.Length == 0 ||",
                         "!string.Equals(context.BatchId, normalizedBatch, StringComparison.Ordinal) ||",
                         "!string.Equals(_runBatch.Id, normalizedBatch, StringComparison.Ordinal) ||",
                         "!_runBatch.IsPending(session))",
                         "return false;",
                         "_calendarBindings.TryGetAttempt(session, normalizedBatch, session.ChannelId, context.Token,",
                         "out var attempt) || attempt is null ||",
                         "!CalendarDispatchAttemptMatches(session, context, normalizedBatch, attempt) ||",
                         "!CalendarDispatchSessionCurrent(session, attempt))",
                         "var runs = (CalendarPlans.Read().Runs ?? new List<CalendarRun>()).Where(",
                         "string.Equals(candidate.Token, context.Token.Trim(), StringComparison.Ordinal)).ToList();",
                         "if (runs.Count != 1) return false;",
                         "var run = runs[0];",
                         "if (!CalendarRunMatchesDispatch(run, session, context, normalizedBatch)) return false;",
                         "if (cancellationToken.IsCancellationRequested || _runAbortRequested || "
                         "session.StopBeforeCommand)",
                         "return false;",
                         "CalendarPlans.NoteBatch(context.Token, normalizedBatch, CalendarRunDispatchFailed,",
                         "preserveDispatchFailure: true)")
        self.assertNotIn("context.SessionId", converged)
        self.assertNotIn("context.TryBindSession", converged)
        self.assertNotIn("CalendarSessionOwnedBy", converged)
        self.assertLess(converged.index("_calendarBindings.TryGetAttempt("),
                        converged.index("CalendarPlans.Read()"))
        self.assertLess(converged.index("_calendarBindings.TryGetAttempt("),
                        converged.index("CalendarPlans.NoteBatch("))
        self.assertNotIn("NoteBatch(context.Token, normalizedBatch, CalendarRunDispatched", converged)
        flow(self.dispatch, "CalendarDispatchSettled",
             "string.Equals(candidate.Token, context.Token.Trim(), StringComparison.Ordinal)).Take(2).ToList();",
             "return matches.Count == 1 &&", "CalendarRunMatchesDispatch(matches[0], session, context, normalizedBatch)",
             "string.Equals(matches[0].Status, CalendarRunDispatchFailed, StringComparison.Ordinal)")
        flow(self.dispatch, "CalendarRunMatchesDispatch",
             "return string.Equals(run.Token, context.Token.Trim(), StringComparison.Ordinal) &&",
             "string.Equals(run.BatchId, normalizedBatch, StringComparison.Ordinal) &&",
             "string.Equals(run.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase) &&",
             "string.Equals(run.Day, DailyCalendar.Key(context.Day), StringComparison.Ordinal) &&",
             "string.Equals((run.SlotId ?? string.Empty).Trim(), context.SlotId.Trim(),",
             "StringComparison.OrdinalIgnoreCase);")
        flow(self.dispatch, "ConvergeCalendarDispatchFailure",
             "catch (Exception error)",
             "if (!cancellationToken.IsCancellationRequested && !_runAbortRequested && "
             "!session.StopBeforeCommand)",
             "RememberCalendarConvergenceRetry(context);",
             "return false;")
        flow(self.dispatch, "QueueCalendarDispatchConvergenceRetry",
             "var normalizedBatch = (batchId ?? string.Empty).Trim();",
             "var request = new CalendarConvergenceRetryRequest(session, context, normalizedBatch, status, token);",
             "lock (_calendarConvergenceSync)",
             "if (!_calendarConvergenceRetryEvidence.Contains(token) ||",
             "_runAbortRequested ||",
             "lifetime.Pending[token] = request;",
             "_calendarConvergenceRetryEvidence.Remove(token);",
             "if (!TryStartCalendarConvergenceRetryLocked(lifetime, request, out run))",
             "_ = RetryCalendarDispatchConvergenceAsync(run!, request);")
        flow(self.dispatch, "RetryCalendarDispatchConvergenceAsync",
             "var cancellationToken = run.Cancellation.Token;",
             "cancellationToken.ThrowIfCancellationRequested();",
             "await Task.Delay(delay, cancellationToken);",
             "if (!CalendarConvergenceRequestCurrent(run, request)) return;",
             "if (!ConvergeCalendarDispatchFailure(request.Session, request.Context, request.BatchId,",
             "cancellationToken))",
             "confirmed = true;",
             "if (!CalendarConvergenceRequestCurrent(run, request)) return;",
             "Runs.Fail(request.Session, request.Status, request.BatchId, commandId: null);",
             "converged = true;",
             "if (converged || attemptConverged) return;",
             "var deferred = false;",
             "var keepPending = !converged && !cancelled &&",
             "if (!lifetime.Pending.TryGetValue(token, out var existing) ||",
             "lifetime.Pending[token] = request;",
             "_calendarConvergenceRetryEvidence.Remove(token);",
             "deferred = true;",
             'FailureLog.Write("dispatch.calendar-convergence-retry-deferred"')
        retry = cs.method_code(self.dispatch, "RetryCalendarDispatchConvergenceAsync")
        self.assertNotIn("await FinishStartupOnUiAsync", retry)
        self.assertNotIn("await Task.Delay(delay);", retry)
        self.assertNotIn("if (!_calendarConvergenceRetryEvidence.Contains(token) ||", retry)
        self.assertIn("await Task.Delay(delay, cancellationToken);", retry)
        self.assertIn("_calendarConvergenceRetryEvidence.Remove(token);", retry)
        self.assertIn("lifetime.Pending[token] = request;", retry)

    def test_convergence_retry_lifecycle_has_unified_cancel_and_rearm_entries(self):
        flow(self.dispatch, "StartCalendarSlotAsync",
             "if (!generationToken.IsCancellationRequested) RetryPendingCalendarDispatchConvergence();")
        lifecycle = cs.read_text(cs.APP / 'Application/Runs/RunLifecycle.cs')
        flow(lifecycle, 'StopAll', 'batch.RequestAbort();', 'cancelCalendar();', 'observer.Stop(batch.Id, scriptOnly);')
        flow(self.runs, 'Stop', 'RunLifecycle.StopAll(', 'effects.CancelCalendar("dispatch.calendar-convergence-stop", batch.Id),')
        flow(self.runs, 'BeginBatch', 'effects.Reset();', '_observer.Release(_batch.Id);', '_batch = new RunBatch')
        self.assertIn('CancelCalendarDispatchConvergence("dispatch.calendar-convergence-reset", _runBatch.Id);', self.host)
        flow(lifecycle, 'CompletePart', 'batch.TryCompleteAndRetire(session, result, releaseCalendar,',
             'PublishAccepted(', 'batch.TryFinalizeAndRetire(cancelCalendar,')
        flow(self.runs, 'Complete', 'RunLifecycle.CompletePart(',
             '() => effects.ReleaseCalendar(session),',
             '() => effects.CancelCalendar("dispatch.calendar-convergence-complete", batch.Id))) return;')
        effects = cs.read_text(cs.APP / 'ViewModels/MainViewModel.RunEffects.cs')
        self.assertIn('=> ReleaseCalendarDispatchSession(session);', effects)
        self.assertIn('=> CancelCalendarDispatchConvergence(operation, batchId);', effects)
        batch = cs.read_text(cs.APP / "Services/RunBatch.cs")
        flow(batch, "TryCompleteAndRetire", "if (!TryComplete(session, result)) return false;",
              'RetireStep("run.release-calendar-session", releaseCalendar);',
             'RetireStep("run.observe-part-completion", observeCompletion);',
             'RetireStep("run.release-stall-preview", endStall);',
             'finally { RetireStep("run.release-endpoint-lease", releaseEndpointLease); }')
        flow(batch, "TryFinalizeAndRetire", "if (!TryFinalize()) return false;",
             'RetireStep("run.release-calendar-batch", cancelCalendar);',
             'RetireStep("run.release-batch-observation", releaseObservation);')
        flow(self.host, "DisposeAgentSessions",
             'CancelCalendarDispatchConvergence("dispatch.calendar-convergence-dispose", releaseAll: true);',
             "_agentSessions.Dispose();")
        flow(self.dispatch, "CancelCalendarDispatchConvergence",
             "var clearsActiveEvidence = normalizedBatch.Length > 0 &&",
             "_calendarConvergenceRetryEvidence.Clear();",
             "runs.AddRange(_calendarConvergenceRetryRuns.Values);",
             "_calendarConvergenceRetryRuns.Clear();",
             "lifetime?.Cancel();",
             "foreach (var run in cancelled) run.Cancel();",
             "_calendarBindings.Clear();",
             "_calendarBindings.ReleaseBatch(normalizedBatch);")
        flow(self.dispatch, "RetryPendingCalendarDispatchConvergence",
             "if (!effects.OnOwnerThread)",
             "Post(RetryPendingCalendarDispatchConvergence",
             "var lifetime = _calendarConvergenceLifetime;",
             "if (!_runBatch.IsPending(request.Session) ||",
             "request.Session.StopBeforeCommand)",
             "lifetime.Pending.Remove(request.Token);",
             "_calendarConvergenceRetryEvidence.Remove(request.Token);",
             "if (TryStartCalendarConvergenceRetryLocked(lifetime, request, out var run))",
             "starts.Add((run!, request));",
             "foreach (var (run, request) in starts)")
        flow(self.dispatch, "RetryCalendarDispatchConvergenceAsync",
             "var lifetime = run.Lifetime;",
             "var cancellationToken = run.Cancellation.Token;",
             "await Task.Delay(delay, cancellationToken);",
             "if (cancellationToken.IsCancellationRequested ||",
             "!CalendarConvergenceLifetimeCurrent(lifetime))",
             "ReferenceEquals(currentRun, run))",
             "_calendarConvergenceRetryRuns.Remove(token);",
             "var keepPending = !converged && !cancelled &&",
             "!cancellationToken.IsCancellationRequested &&",
             "!lifetime.Cancellation.IsCancellationRequested &&",
             "if (!lifetime.Pending.TryGetValue(token, out var existing) ||",
             "lifetime.Pending[token] = request;",
             "_calendarConvergenceRetryEvidence.Remove(token);",
             "deferred = true;",
             'FailureLog.Write("dispatch.calendar-convergence-retry-deferred"')

    def test_late_batch_cancel_and_late_finally_cannot_retire_new_evidence(self):
        code = flow(self.dispatch, "CancelCalendarDispatchConvergence",
                    "else if (normalizedBatch.Length > 0)",
                    "if (_calendarConvergenceLifetime is { } currentLifetime &&",
                    "string.Equals(currentLifetime.BatchId, normalizedBatch, StringComparison.Ordinal))",
                    "{ lifetime = currentLifetime; _calendarConvergenceLifetime = null;", "lifetime?.Cancel()")
        # The low-level call outside the lock consumes only the verified detached lifetime.
        branch = code.split("else if (normalizedBatch.Length > 0)", 1)[1]
        self.assertNotIn("lifetime = _calendarConvergenceLifetime;", branch)
        flow(self.dispatch, "RetryCalendarDispatchConvergenceAsync",
             "if (converged) { lifetime.Pending.Remove(token);",
             "if (ReferenceEquals(_calendarConvergenceLifetime, lifetime))",
             "_calendarConvergenceRetryEvidence.Remove(token);", "else if (keepPending)",
             "if (ReferenceEquals(_calendarConvergenceLifetime, lifetime) && !lifetime.Pending.ContainsKey(token))",
             "_calendarConvergenceRetryEvidence.Remove(token);")
        async def exercise():
            retry = CalendarConvergenceRetryBehavior(lambda _: False, self.fail, delays=(0.1,))
            old = retry.start_batch("old")
            retry.remember("same-token")
            task = retry.queue(None, {"token": "same-token", "active": lambda: True}, "old", "pending")
            self.assertIsNotNone(task)
            await asyncio.sleep(0)
            new = retry.start_batch("new")
            retry.remember("same-token")
            self.assertFalse(retry.cancel("old"))
            await asyncio.wait_for(task, timeout=1)
            self.assertTrue(old.cancelled)
            self.assertFalse(new.cancelled)
            self.assertEqual(retry.evidence, {"same-token"})

        asyncio.run(exercise())

    def test_convergence_retry_cancel_and_new_lifetime_do_not_cross_talk(self):
        async def run_flow():
            writes_seen = []
            finishes = []
            retry = CalendarConvergenceRetryBehavior(
                lambda run: (writes_seen.append(run["token"]), run["lifetime"].batch_id == "batch-b")[1],
                lambda run: finishes.append(run["token"]),
                delays=(0.05, 0.05))
            lifetime = retry.start_batch("batch-a")
            retry.remember("token-a")
            context = {
                "token": "token-a",
                "active": lambda: retry.lifetime is lifetime and not lifetime.cancelled,
            }
            old_task = retry.queue(None, context, "batch-a", "日历派发失败")
            self.assertIsNotNone(old_task)
            await asyncio.sleep(0)

            new = retry.start_batch("batch-b")
            self.assertTrue(lifetime.cancelled)
            self.assertFalse(new.cancelled)
            retry.remember("token-b")
            context_b = {
                "token": "token-b",
                "active": lambda: retry.lifetime is new and not new.cancelled,
            }
            new_task = retry.queue(None, context_b, "batch-b", "日历派发失败")
            self.assertIsNotNone(new_task)
            await asyncio.wait_for(asyncio.gather(old_task, new_task), timeout=0.2)
            self.assertEqual(writes_seen, ["token-b"])
            self.assertEqual(finishes, ["token-b"])
            self.assertFalse(new.cancelled)
            self.assertTrue(lifetime.cancelled)
            self.assertEqual(retry.evidence, set())
            self.assertEqual(retry.running, {})

        asyncio.run(run_flow())

    def test_converge_requires_bound_session_and_all_context_fields(self):
        converged = cs.method_code(self.dispatch, "ConvergeCalendarDispatchFailure")
        self.assertIn("!CalendarDispatchAttemptMatches(session, context, normalizedBatch, attempt)", converged)
        self.assertIn("!CalendarDispatchSessionCurrent(session, attempt)", converged)
        flow(self.dispatch, "CalendarDispatchAttemptMatches",
             "string.Equals(binding.BatchId, normalizedBatch, StringComparison.Ordinal) &&",
             "string.Equals(binding.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase) &&",
             "string.Equals(binding.Token, context.Token.Trim(), StringComparison.Ordinal) &&",
             "string.Equals(binding.Day, DailyCalendar.Key(context.Day), StringComparison.Ordinal) &&",
             "string.Equals(binding.SlotId, context.SlotId.Trim(), StringComparison.OrdinalIgnoreCase) &&",
             "binding.Revision == context.Revision &&",
             "binding.ExecutionScope == context.ExecutionScope;")
        flow(self.dispatch, "CalendarDispatchSessionCurrent",
             "var current = _sessions.FirstOrDefault(candidate =>",
             "string.Equals(candidate.ChannelId, session.ChannelId, StringComparison.OrdinalIgnoreCase));",
             "if (!ReferenceEquals(current, session)) return false;",
             "if (attempt.IsFor(session)) return true;",
             "return !_sessions.Any(candidate => attempt.IsFor(candidate));")
        self.assertLess(converged.index("!CalendarDispatchAttemptMatches(session, context, normalizedBatch, attempt)"),
                        converged.index("CalendarPlans.NoteBatch("))

    def test_non_normal_policy_never_enters_normal_auto_connect(self):
        core = flow(self.host, "RunChannelCoreAsync",
                    "else if (!_agentSessions.IsOnline(channel))",
                    "if (policy != ChannelLaunchPolicy.Normal)",
                    "await FinishStartupOnUiAsync(session, \"跳过：会话代理已离线\", commandId, commandId: commandId);",
                    "return;",
                    "session.SetStatusText(\"正在连接通道…\");",
                    "ConnectSurfaceNow(channel);",
                    "ConnectChannelSurfaceCore(channel);")
        self.assertLess(core.index("if (policy != ChannelLaunchPolicy.Normal)"),
                        core.index("ConnectSurfaceNow(channel);"))
        normal_branch = core[
            core.index("else if (!_agentSessions.IsOnline(channel))"):
            core.index("session.SetStatusText(\"正在连接通道…\")")]
        self.assertEqual(normal_branch.count("policy != ChannelLaunchPolicy.Normal"), 1)

    def test_rejected_ack_marks_calendar_before_finishing_startup(self):
        core = flow(self.host, "RunChannelCoreAsync",
                    "if (acceptance.Result == CommandAcceptance.Rejected)",
                    "calendar.Rejected = true;",
                    "calendar.MayHaveSent = false;",
                    "await FinishStartupOnUiAsync(session, \"代理拒收本批指令\", commandId, commandId: commandId);")
        self.assertLess(core.index("calendar.Rejected = true;"),
                        core.index("await FinishStartupOnUiAsync(session, \"代理拒收本批指令\""))


class CalendarStoreBehaviorTests(unittest.TestCase):
    def test_late_dispatched_cannot_overwrite_first_dispatch_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            store = CalendarStoreBehavior(path)
            token = "late-dispatch"
            store.try_claim_many([_calendar_run("2026-12-28", "slot-a", "Remote", token)], 0)
            self.assertTrue(store.note_batch(
                token, "batch-a", "dispatch_failed", preserve_dispatch_failure=True))
            before = path.read_bytes()
            writes = _store_writes(path)
            self.assertFalse(store.note_batch(
                token, "batch-a", "dispatched", preserve_dispatch_failure=True))
            self.assertEqual(store.read()["runs"][0]["status"], "dispatch_failed")
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(_store_writes(path), writes)

    def test_first_batch_binding_rejects_empty_and_foreign_batches(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            store = CalendarStoreBehavior(path)
            first = _calendar_run("2026-12-28", "slot-a", "Remote", "first")
            self.assertEqual(store.try_claim_many([first], 0)[0]["token"], "first")
            self.assertTrue(store.note_batch("first", " batch-a ", "dispatched"))
            self.assertEqual(store.read()["runs"][0]["batch_id"], "batch-a")

            before = path.read_bytes()
            writes = _store_writes(path)
            self.assertFalse(store.note_batch("first", "", "dispatch_failed"))
            self.assertFalse(store.note_batch("first", "batch-b", "dispatch_failed"))
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(_store_writes(path), writes)
            self.assertEqual(store.read()["runs"][0]["batch_id"], "batch-a")

            second = _calendar_run("2026-12-28", "slot-b", "Remote", "second")
            self.assertEqual(store.try_claim_many([second], 0)[0]["token"], "second")
            self.assertTrue(store.note_batch("second", "", "claimed"))
            self.assertIsNone(store.read()["runs"][1]["batch_id"])
            self.assertTrue(store.note_batch("second", "batch-2", "dispatched"))
            self.assertEqual(store.read()["runs"][1]["batch_id"], "batch-2")

    def test_no_change_does_not_write_disk_and_reopen_keeps_binding(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            store = CalendarStoreBehavior(path)
            store.try_claim_many(
                [_calendar_run("2026-12-28", "slot-a", "Remote", "noop")], 0)
            self.assertTrue(store.note_batch("noop", "batch-a", "dispatched"))
            before = path.read_bytes()
            writes = _store_writes(path)
            self.assertTrue(store.note_batch("noop", " batch-a ", "dispatched"))
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(_store_writes(path), writes)

            reopened = CalendarStoreBehavior(path)
            self.assertEqual(reopened.read()["runs"][0]["batch_id"], "batch-a")
            self.assertEqual(reopened.read()["runs"][0]["status"], "dispatched")
            self.assertTrue(reopened.note_batch("noop", "batch-a", "dispatch_failed"))
            self.assertEqual(_store_writes(path), writes + 1)

    def test_duplicate_tokens_are_rejected_within_request_and_existing_store(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            store = CalendarStoreBehavior(path)
            existing = _calendar_run("2026-12-28", "slot-a", "Remote", "shared")
            self.assertEqual(store.try_claim_many([existing], 0)[0]["token"], "shared")
            before = path.read_bytes()
            writes = _store_writes(path)

            reused = _calendar_run("2026-12-28", "slot-b", "Remote", "shared")
            self.assertEqual(store.try_claim_many([reused], 0), [])
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(_store_writes(path), writes)

            first = _calendar_run("2026-12-28", "slot-c", "Remote", "duplicate")
            second = _calendar_run("2026-12-28", "slot-d", "Remote", "duplicate")
            claimed = store.try_claim_many([first, second], 0)
            self.assertEqual([item["token"] for item in claimed], ["duplicate"])
            self.assertEqual(second["token"], "duplicate")
            self.assertNotIn("slot-d", [run["slot_id"] for run in store.read()["runs"]])

            data = store.read()
            data["runs"].append(dict(data["runs"][0]))
            path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
            with self.assertRaises(ValueError):
                CalendarStoreBehavior(path).note_batch("shared", "batch-a", "dispatched")
            self.assertEqual(
                CalendarStoreBehavior(path).try_claim_many(
                    [_calendar_run("2026-12-28", "slot-e", "Remote", "shared")], 0),
                [])

    def test_automatic_occupancy_and_manual_rerun_tokens_are_separate(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            store = CalendarStoreBehavior(path)
            old = _calendar_run("2026-12-28", "slot-a", "Remote", "old-run",
                                status="dispatch_failed")
            self.assertEqual(store.try_claim_many([old], 0)[0]["token"], "old-run")

            automatic = _calendar_run("2026-12-28", "slot-a", "Remote", "auto-blocked")
            self.assertEqual(store.try_claim_many([automatic], 0), [])

            manual = _calendar_run("2026-12-28", "slot-a", "Remote", "manual-new")
            claimed = store.try_claim_many([manual], 0, allow_historical_repeat=True)
            self.assertEqual([item["token"] for item in claimed], ["manual-new"])
            self.assertEqual(
                [(run["token"], run["status"]) for run in store.read()["runs"]],
                [("old-run", "dispatch_failed"), ("manual-new", "claimed")])

            duplicate_key = [
                _calendar_run("2026-12-28", "slot-a", "Remote", "manual-first"),
                _calendar_run("2026-12-28", "SLOT-A", "remote", "manual-second"),
            ]
            claimed = store.try_claim_many(duplicate_key, 0, allow_historical_repeat=True)
            self.assertEqual([item["token"] for item in claimed], ["manual-first"])
            self.assertEqual(
                store.try_claim_many(
                    [_calendar_run("2026-12-28", "slot-b", "Local", "old-run")],
                    0, allow_historical_repeat=True),
                [])

    def test_legacy_history_and_rejected_attempt_tokens_stay_compatible(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            store = CalendarStoreBehavior(path)
            data = store.read()
            data["runs"] = [
                _calendar_run("bad-date", "*", "*", "legacy-day"),
                _calendar_run("2026-12-29", "", "Remote", "legacy-slot"),
                _calendar_run("2026-12-28", "occupied", "Remote", "existing"),
            ]
            with store.lock:
                store._write_locked(data)
            self.assertTrue(_calendar_occupied(data["runs"], _calendar_run("bad-date", "any", "other", "new")))
            self.assertFalse(_calendar_occupied(data["runs"], _calendar_run("2026-12-29", "valid", "Remote", "new")))
            occupied = _calendar_run("2026-12-28", "OCCUPIED", "remote", "attempt-shared")
            retry = _calendar_run("2026-12-29", "valid", "Remote", "attempt-shared")
            good = _calendar_run("2026-12-29", "valid", "Remote", "good")
            result = store.try_claim_many([occupied, retry, good], 0)
            self.assertEqual(len(result), 1)
            self.assertIs(result[0], good)
            self.assertNotIn("attempt-shared", [run["token"] for run in store.read()["runs"]])

            manual = _calendar_run("2026-12-28", "occupied", "Remote", "manual")
            duplicate = _calendar_run("2026-12-28", "OCCUPIED", "remote", "manual-shared")
            retry_manual = _calendar_run("2026-12-28", "next", "Remote", "manual-shared")
            free = _calendar_run("2026-12-28", "next", "Remote", "free")
            result = store.try_claim_many([manual, duplicate, retry_manual, free], 0, allow_historical_repeat=True)
            self.assertEqual(len(result), 2)
            self.assertIs(result[0], manual)
            self.assertIs(result[1], free)
            self.assertNotIn("manual-shared", [run["token"] for run in store.read()["runs"]])

    def test_claim_and_first_batch_races_are_serialized(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            CalendarStoreBehavior(path)
            barrier = threading.Barrier(2)

            def claim(token):
                barrier.wait(timeout=5)
                return CalendarStoreBehavior(path).try_claim_many(
                    [_calendar_run("2026-12-28", "slot-a", "Remote", token)], 0)

            with ThreadPoolExecutor(max_workers=2) as executor:
                results = list(executor.map(claim, ["race-a", "race-b"]))
            winners = [result[0]["token"] for result in results if result]
            self.assertEqual(len(winners), 1)
            persisted = CalendarStoreBehavior(path).read()["runs"]
            self.assertEqual([run["token"] for run in persisted], winners)

            token = winners[0]
            barrier = threading.Barrier(2)

            def bind(batch_id):
                barrier.wait(timeout=5)
                return batch_id, CalendarStoreBehavior(path).note_batch(
                    token, batch_id, "dispatched")

            with ThreadPoolExecutor(max_workers=2) as executor:
                results = list(executor.map(bind, ["batch-a", "batch-b"]))
            accepted = [batch_id for batch_id, ok in results if ok]
            self.assertEqual(len(accepted), 1)
            self.assertEqual(CalendarStoreBehavior(path).read()["runs"][0]["batch_id"],
                             accepted[0])


class CalendarPreflightBehaviorTests(unittest.IsolatedAsyncioTestCase):
    async def test_old_preflight_exits_fast_and_releases_gate(self):
        model = CalendarPreflightBehavior()
        old_probe = asyncio.Event()
        entered = asyncio.Event()
        item = {
            "generation": model.generation,
            "day": "2026-12-28",
            "slot_id": "old",
            "minute_now": lambda: 0,
            "expected_minute": 0,
            "probe": old_probe,
        }
        old_task = asyncio.create_task(model.start_slot(
            item, model.token, old_probe, entered,
            lambda: item["generation"] == model.generation))
        await asyncio.wait_for(entered.wait(), 1)

        model.advance()
        self.assertEqual(await asyncio.wait_for(old_task, 1), "stale")
        self.assertFalse(old_probe.is_set())

        new_probe = asyncio.Event()
        new_probe.set()
        new_item = {
            "generation": model.generation,
            "day": "2026-12-28",
            "slot_id": "new",
            "minute_now": lambda: 0,
            "expected_minute": 0,
            "probe": new_probe,
        }
        self.assertEqual(await asyncio.wait_for(
            model.start_slot(new_item, model.token, new_probe), 1), "claimed")
        self.assertEqual(model.claims, [("2026-12-28", "new")])

    async def test_cross_minute_boundary_rechecks_after_preflight(self):
        model = CalendarPreflightBehavior()
        clock = {"minute": 59}
        probe = asyncio.Event()
        entered = asyncio.Event()
        item = {
            "generation": model.generation,
            "day": "2026-12-28",
            "slot_id": "boundary",
            "minute_now": lambda: clock["minute"],
            "expected_minute": 59,
            "probe": probe,
        }
        task = asyncio.create_task(model.start_slot(
            item, model.token, probe, entered, lambda: True))
        await asyncio.wait_for(entered.wait(), 1)
        clock["minute"] = 0
        probe.set()
        self.assertEqual(await asyncio.wait_for(task, 1), "minute-mismatch")
        self.assertEqual(model.claims, [])

        next_probe = asyncio.Event()
        next_probe.set()
        next_item = dict(item, slot_id="next", expected_minute=0, probe=next_probe)
        self.assertEqual(await asyncio.wait_for(
            model.start_slot(next_item, model.token, next_probe), 1), "claimed")
        self.assertEqual(model.claims, [("2026-12-28", "next")])

    async def test_old_callback_and_new_queue_are_not_blocked(self):
        model = CalendarPreflightBehavior()
        old_probe = asyncio.Event()
        old_entered = asyncio.Event()
        old_item = {
            "generation": model.generation,
            "day": "2026-12-28",
            "slot_id": "old",
            "minute_now": lambda: 0,
            "expected_minute": 0,
            "probe": old_probe,
            "entered": old_entered,
        }
        model.pending.append(old_item)
        drain = asyncio.create_task(model.drain())
        await asyncio.wait_for(old_entered.wait(), 1)

        model.advance()
        self.assertFalse(model.record_callback(1, "late"))
        new_probe = asyncio.Event()
        new_probe.set()
        model.pending.append({
            "generation": model.generation,
            "day": "2026-12-28",
            "slot_id": "new",
            "minute_now": lambda: 0,
            "expected_minute": 0,
            "probe": new_probe,
        })
        await asyncio.wait_for(drain, 1)

        self.assertFalse(old_probe.is_set())
        self.assertTrue(model.drained)
        self.assertEqual(model.claims, [("2026-12-28", "new")])
        self.assertEqual(model.logs, [(2, "new:claimed")])


class CalendarBindingBehaviorTests(unittest.TestCase):
    def test_context_batch_session_and_command_bind_once(self):
        context = CalendarContextBehavior()
        self.assertTrue(context.bind_batch("batch-a"))
        self.assertTrue(context.bind_batch(" batch-a "))
        self.assertFalse(context.bind_batch(""))
        self.assertFalse(context.bind_batch("batch-b"))
        self.assertEqual(context.batch_id, "batch-a")
        self.assertTrue(context.try_bind_session("session-a"))
        self.assertTrue(context.try_bind_session(" session-a "))
        self.assertFalse(context.try_bind_session("session-b"))
        self.assertTrue(context.try_bind_command("command-a"))
        self.assertFalse(context.try_bind_command("command-b"))
        self.assertEqual(context.session_id, "session-a")
        self.assertEqual(context.command_id, "command-a")

    def test_same_batch_and_channel_sessions_resolve_separate_tokens(self):
        bindings = CalendarDispatchBindingBehavior()
        old_session = CalendarSessionBehavior("session-old", "Remote")
        new_session = CalendarSessionBehavior("session-new", "Remote")
        old_binding = {
            "batch_id": "batch-a",
            "session_id": "session-old",
            "channel_id": "Remote",
            "token": "token-old",
        }
        new_binding = dict(old_binding, session_id="session-new", token="token-new")
        self.assertTrue(bindings.bind(old_session, old_binding))
        self.assertTrue(bindings.bind(new_session, new_binding))
        self.assertEqual(
            bindings.resolve(old_session, "batch-a", "remote", "session-old")["token"],
            "token-old")
        self.assertEqual(
            bindings.resolve(new_session, "batch-a", "remote", "session-new")["token"],
            "token-new")
        self.assertIsNone(bindings.resolve(old_session, "batch-a", "remote", "session-new"))
        self.assertFalse(bindings.bind(old_session, new_binding))
        self.assertEqual(
            bindings.resolve(old_session, "batch-a", "remote", "session-old")["token"],
            "token-old")


class CalendarDispatchConvergenceBehaviorTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.path = Path(self.temporary.name) / "daily_orchestration.v2.json"
        self.store = CalendarStoreBehavior(self.path)
        self.store.try_claim_many(
            [_calendar_run("2026-12-28", "slot-a", "Remote", "token-a")], 0)
        self.assertTrue(self.store.note_batch("token-a", "batch-a", "dispatched"))
        self.before = self.path.read_bytes()
        self.writes = _store_writes(self.path)

    def fresh_store(self, **run_overrides):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        path = Path(directory.name) / "daily_orchestration.v2.json"
        store = CalendarStoreBehavior(path)
        run = _calendar_run("2026-12-28", "slot-a", "Remote", "token-a", batch="batch-a")
        run.update(run_overrides)
        store.try_claim_many([run], 0)
        store.note_batch("token-a", "batch-a", "dispatched")
        return store, path, path.read_bytes(), _store_writes(path)

    @staticmethod
    def binding(**overrides):
        value = {
            "batch_id": "batch-a",
            "session_id": "S1",
            "channel_id": "Remote",
            "token": "token-a",
            "day": "2026-12-28",
            "slot_id": "slot-a",
            "revision": 4,
            "execution_scope": "date",
        }
        value.update(overrides)
        return value

    @staticmethod
    def context(**overrides):
        value = {
            "batch_id": "batch-a",
            "session_id": "S1",
            "token": "token-a",
            "day": "2026-12-28",
            "slot_id": "slot-a",
            "revision": 4,
            "execution_scope": "date",
        }
        value.update(overrides)
        return CalendarLaunchContextBehavior(**value)

    def assert_unchanged(self, store, path, before, writes):
        self.assertEqual(store.read()["runs"][0]["status"], "dispatched")
        self.assertEqual(path.read_bytes(), before)
        self.assertEqual(_store_writes(path), writes)

    def test_missing_binding_with_startup_attempt_converges_through_full_chain(self):
        bindings = CalendarDispatchBindingBehavior()
        session = CalendarSessionBehavior("S1", "Remote")
        flow = CalendarDispatchConvergenceFlow(
            self.store, bindings, "batch-a", {"remote": session})
        self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
        self.assertTrue(flow.binding_failed(session, self.context(), "batch-a"))
        self.assertEqual(self.store.read()["runs"][0]["status"], "dispatch_failed")
        self.assertEqual(_store_writes(self.path), self.writes + 1)
        self.assertEqual(flow.events, [
            "binding-failed", "converged", "finish-startup", "try-complete"])
        self.assertEqual(flow.settlement_count, 1)
        self.assertNotIn(session, flow.convergence.pending)

        converged = self.path.read_bytes()
        writes = _store_writes(self.path)
        self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
        self.assertEqual(self.path.read_bytes(), converged)
        self.assertEqual(_store_writes(self.path), writes)
        self.assertEqual(flow.settlement_count, 1)
        self.assertEqual(flow.events[-1], "try-complete-ignored")

    def test_replacement_session_converges_but_old_instance_and_replacement_binding_do_not(self):
        with self.subTest(case="current-replacement-session"):
            store, path, before, writes = self.fresh_store()
            bindings = CalendarDispatchBindingBehavior()
            old = CalendarSessionBehavior("S1", "Remote")
            new = CalendarSessionBehavior("S2", "Remote")
            flow = CalendarDispatchConvergenceFlow(
                store, bindings, "batch-a", {"remote": new})
            self.assertTrue(flow.start_dispatch(old, self.binding(), bind=False))
            flow.convergence.pending.remove(old)
            flow.convergence.mark_pending(new)
            self.assertTrue(flow.binding_failed(new, self.context(), "batch-a"))
            self.assertEqual(store.read()["runs"][0]["status"], "dispatch_failed")
            self.assertEqual(_store_writes(path), writes + 1)
            self.assertNotIn(old, flow.convergence.pending)

        with self.subTest(case="missing-binding"):
            store, path, before, writes = self.fresh_store()
            bindings = CalendarDispatchBindingBehavior()
            session = CalendarSessionBehavior("S1", "Remote")
            flow = CalendarDispatchConvergenceFlow(
                store, bindings, "batch-a", {"remote": session})
            flow.convergence.mark_pending(session)
            self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
            self.assert_unchanged(store, path, before, writes)

        with self.subTest(case="old-instance-after-replacement"):
            store, path, before, writes = self.fresh_store()
            bindings = CalendarDispatchBindingBehavior()
            session = CalendarSessionBehavior("S1", "Remote")
            replacement = CalendarSessionBehavior("S2", "Remote")
            flow = CalendarDispatchConvergenceFlow(
                store, bindings, "batch-a", {"remote": replacement})
            self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
            self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
            self.assert_unchanged(store, path, before, writes)

        with self.subTest(case="replacement-binding-on-current-session"):
            store, path, before, writes = self.fresh_store()
            bindings = CalendarDispatchBindingBehavior()
            old = CalendarSessionBehavior("S1", "Remote")
            current = CalendarSessionBehavior("S2", "Remote")
            flow = CalendarDispatchConvergenceFlow(
                store, bindings, "batch-a", {"remote": current})
            self.assertTrue(flow.start_dispatch(old, self.binding(), bind=False))
            self.assertTrue(bindings.bind(current, self.binding(token="token-new", batch_id="batch-new")))
            self.assertFalse(flow.binding_failed(current, self.context(), "batch-a"))
            self.assert_unchanged(store, path, before, writes)

        with self.subTest(case="same-session-binding-replaced"):
            store, path, before, writes = self.fresh_store()
            bindings = CalendarDispatchBindingBehavior()
            session = CalendarSessionBehavior("S1", "Remote")
            flow = CalendarDispatchConvergenceFlow(
                store, bindings, "batch-a", {"remote": session})
            self.assertTrue(flow.start_dispatch(session, self.binding()))
            bindings.by_session[session] = self.binding(token="token-new", batch_id="batch-new")
            self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
            self.assert_unchanged(store, path, before, writes)

    def test_binding_and_context_fields_must_match_the_startup_attempt(self):
        for name, overrides in (
                ("binding-token", {"token": "token-other"}),
                ("binding-batch", {"batch_id": "batch-other"}),
                ("binding-day", {"day": "2026-12-29"}),
                ("binding-slot", {"slot_id": "slot-b"}),
                ("binding-revision", {"revision": 5}),
                ("binding-scope", {"execution_scope": "weekly"}),
                ("binding-channel", {"channel_id": "Other"}),
                ("binding-session", {"session_id": "S0"})):
            with self.subTest(field=name):
                store, path, before, writes = self.fresh_store()
                bindings = CalendarDispatchBindingBehavior()
                session = CalendarSessionBehavior("S1", "Remote")
                flow = CalendarDispatchConvergenceFlow(
                    store, bindings, "batch-a", {"remote": session})
                self.assertTrue(flow.start_dispatch(session, self.binding(**overrides), bind=False))
                self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
                self.assert_unchanged(store, path, before, writes)

        for name, context_overrides, batch_id, store_overrides in (
                ("context-batch", {"batch_id": "batch-other"}, "batch-a", {}),
                ("arg-batch", {}, "batch-other", {}),
                ("context-token", {"token": "token-other"}, "batch-a", {}),
                ("context-day", {"day": "2026-12-29"}, "batch-a", {}),
                ("context-slot", {"slot_id": "slot-b"}, "batch-a", {}),
                ("context-revision", {"revision": 5}, "batch-a", {}),
                ("context-scope", {"execution_scope": "weekly"}, "batch-a", {}),
                ("run-day", {}, "batch-a", {"day": "2026-12-29"}),
                ("run-slot", {}, "batch-a", {"slot_id": "slot-b"})):
            with self.subTest(field=name):
                store, path, before, writes = self.fresh_store(**store_overrides) if store_overrides else self.fresh_store()
                bindings = CalendarDispatchBindingBehavior()
                session = CalendarSessionBehavior("S1", "Remote")
                flow = CalendarDispatchConvergenceFlow(
                    store, bindings, "batch-a", {"remote": session})
                self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
                self.assertFalse(flow.binding_failed(
                    session, self.context(**context_overrides), batch_id))
                self.assert_unchanged(store, path, before, writes)

    def test_explicit_release_invalidates_still_strongly_referenced_attempt(self):
        for release_by_batch in (False, True):
            with self.subTest(by_batch=release_by_batch):
                bindings = CalendarDispatchBindingBehavior()
                owner = CalendarSessionBehavior("S1", "Remote")
                replacement = CalendarSessionBehavior("S2", "Remote")
                self.assertTrue(bindings.record_attempt(owner, self.binding()))
                retained = bindings.attempt_for(owner, "batch-a", "Remote", "token-a")
                self.assertIsNotNone(retained)
                self.assertIs(bindings.attempt_for(replacement, "batch-a", "Remote", "token-a"), retained)
                if release_by_batch:
                    bindings.release_batch("batch-a")
                else:
                    bindings.release(owner)
                self.assertIsNone(bindings.attempt_for(replacement, "batch-a", "Remote", "token-a"))
                self.assertEqual(bindings.live_attempt_count(), 0)

    def test_context_session_is_not_the_convergence_authority(self):
        bindings = CalendarDispatchBindingBehavior()
        session = CalendarSessionBehavior("S1", "Remote")
        flow = CalendarDispatchConvergenceFlow(
            self.store, bindings, "batch-a", {"remote": session})
        self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
        self.assertTrue(flow.binding_failed(
            session, self.context(session_id="S2"), "batch-a"))
        self.assertEqual(self.store.read()["runs"][0]["status"], "dispatch_failed")

    def test_store_exception_keeps_pending_then_retry_succeeds_once(self):
        bindings = CalendarDispatchBindingBehavior()
        session = CalendarSessionBehavior("S1", "Remote")
        flow = CalendarDispatchConvergenceFlow(
            self.store, bindings, "batch-a", {"remote": session})
        self.assertTrue(flow.start_dispatch(session, self.binding()))
        self.store.write_failures = 1
        self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
        self.assertIn(session, flow.convergence.pending)
        self.assertIn("token-a", flow.retry_queue)
        self.assert_unchanged(self.store, self.path, self.before, self.writes)

        self.assertTrue(flow.retry(session, self.context(), "batch-a"))
        self.assertEqual(self.store.read()["runs"][0]["status"], "dispatch_failed")
        self.assertEqual(_store_writes(self.path), self.writes + 1)
        self.assertNotIn(session, flow.convergence.pending)
        self.assertNotIn("token-a", flow.retry_queue)
        self.assertEqual(flow.settlement_count, 1)
        self.assertEqual(flow.events, [
            "binding-failed", "pending-retained", "retry-converged",
            "finish-startup", "try-complete"])

        converged = self.path.read_bytes()
        writes = _store_writes(self.path)
        self.assertFalse(flow.retry(session, self.context(), "batch-a"))
        self.assertEqual(self.path.read_bytes(), converged)
        self.assertEqual(_store_writes(self.path), writes)
        self.assertEqual(flow.settlement_count, 1)

    def test_retry_failure_keeps_pending_until_a_later_write_succeeds(self):
        bindings = CalendarDispatchBindingBehavior()
        session = CalendarSessionBehavior("S1", "Remote")
        flow = CalendarDispatchConvergenceFlow(
            self.store, bindings, "batch-a", {"remote": session})
        self.assertTrue(flow.start_dispatch(session, self.binding()))
        self.store.write_failures = 2
        self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
        self.assertFalse(flow.retry(session, self.context(), "batch-a"))
        self.assertIn(session, flow.convergence.pending)
        self.assertIn("token-a", flow.retry_queue)
        self.assert_unchanged(self.store, self.path, self.before, self.writes)

        self.assertTrue(flow.retry(session, self.context(), "batch-a"))
        self.assertEqual(self.store.read()["runs"][0]["status"], "dispatch_failed")
        self.assertEqual(_store_writes(self.path), self.writes + 1)
        self.assertNotIn(session, flow.convergence.pending)
        self.assertEqual(flow.settlement_count, 1)
        self.assertEqual(flow.events, [
            "binding-failed", "pending-retained", "retry-pending",
            "retry-converged", "finish-startup", "try-complete"])

    def test_late_dispatched_and_case_differences_cannot_overwrite_or_settle(self):
        bindings = CalendarDispatchBindingBehavior()
        session = CalendarSessionBehavior("S1", "Remote")
        flow = CalendarDispatchConvergenceFlow(
            self.store, bindings, "batch-a", {"remote": session})
        self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
        self.assertTrue(flow.binding_failed(session, self.context(), "batch-a"))
        before = self.path.read_bytes()
        writes = _store_writes(self.path)
        for status in ("dispatched", "Dispatched", "DISPATCHED"):
            self.assertFalse(self.store.note_batch(
                "token-a", "batch-a", status, preserve_dispatch_failure=True))
        self.assertEqual(self.path.read_bytes(), before)
        self.assertEqual(_store_writes(self.path), writes)

        with self.subTest(case="case-insensitive-channel-and-slot-converge"):
            store, path, _, writes = self.fresh_store(slot_id="SLOT-A", channel_id="REMOTE")
            bindings = CalendarDispatchBindingBehavior()
            session = CalendarSessionBehavior("S1", "Remote")
            flow = CalendarDispatchConvergenceFlow(
                store, bindings, "batch-a", {"remote": session})
            self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
            self.assertTrue(flow.binding_failed(session, self.context(), "batch-a"))
            self.assertEqual(store.read()["runs"][0]["status"], "dispatch_failed")
            self.assertEqual(_store_writes(path), writes + 1)

        for name, overrides in (
                ("status-case", {"status": "Dispatched"}),
                ("batch-case", {"batch_id": "BATCH-A"}),
                ("token-case", {"token": "Token-A"})):
            with self.subTest(case=name):
                store, path, _, _ = self.fresh_store()
                data = store.read()
                data["runs"][0].update(overrides)
                path.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding="utf-8")
                before = path.read_bytes()
                writes = _store_writes(path)
                bindings = CalendarDispatchBindingBehavior()
                session = CalendarSessionBehavior("S1", "Remote")
                flow = CalendarDispatchConvergenceFlow(
                    store, bindings, "batch-a", {"remote": session})
                self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
                self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
                self.assertEqual(path.read_bytes(), before)
                self.assertEqual(_store_writes(path), writes)

    def test_non_dispatched_or_unowned_pending_state_does_not_converge(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "daily_orchestration.v2.json"
            store = CalendarStoreBehavior(path)
            store.try_claim_many(
                [_calendar_run("2026-12-28", "slot-a", "Remote", "token-a")], 0)
            before = path.read_bytes()
            writes = _store_writes(path)
            bindings = CalendarDispatchBindingBehavior()
            session = CalendarSessionBehavior("S1", "Remote")
            flow = CalendarDispatchConvergenceFlow(
                store, bindings, "batch-a", {"remote": session})
            self.assertTrue(flow.start_dispatch(session, self.binding(), bind=False))
            self.assertFalse(flow.binding_failed(session, self.context(), "batch-a"))
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(_store_writes(path), writes)

    def test_dispatch_binding_lifecycle_releases_and_4096_rounds_do_not_leak(self):
        bindings = CalendarDispatchBindingBehavior()
        active = CalendarSessionBehavior("S-active", "Remote")
        active_binding = self.binding(token="token-active", batch_id="batch-active")
        self.assertTrue(bindings.record_attempt(active, active_binding))
        self.assertTrue(bindings.bind(active, active_binding))

        collected = []
        for index in range(4096):
            session = CalendarSessionBehavior(f"S{index}", "Remote")
            binding = self.binding(token=f"token-{index}", batch_id=f"batch-{index}")
            self.assertTrue(bindings.record_attempt(session, binding))
            self.assertTrue(bindings.bind(session, binding))
            collected.append(weakref.ref(session))
            del session, binding
            if index % 128 == 0:
                gc.collect()
            self.assertLessEqual(bindings.live_attempt_count(), 1)
            self.assertLessEqual(len(bindings.by_session), 1)
            self.assertLessEqual(len(bindings.attempts_by_session), 1)

        gc.collect()
        self.assertLessEqual(bindings.live_attempt_count(), 1)
        self.assertTrue(bindings.attempt_for(active, "batch-active", "Remote", "token-active"))
        self.assertTrue(all(reference() is None for reference in collected))

        bindings.release(active)
        self.assertEqual(bindings.live_attempt_count(), 0)
        self.assertIsNone(bindings.attempt_for(active, "batch-active", "Remote", "token-active"))

        reusable = CalendarSessionBehavior("S-reused", "Remote")
        self.assertTrue(bindings.record_attempt(
            reusable, self.binding(token="token-reused", batch_id="batch-reused")))
        bindings.release_batch("batch-reused")
        self.assertEqual(bindings.live_attempt_count(), 0)
        self.assertFalse(bindings.attempt_for(
            reusable, "batch-reused", "Remote", "token-reused"))
        self.assertTrue(bindings.record_attempt(
            reusable, self.binding(token="token-reused", batch_id="batch-reused")))
        bindings.clear()
        self.assertEqual(bindings.live_attempt_count(), 0)
        self.assertEqual(len(bindings.by_session), 0)
        self.assertEqual(len(bindings.attempts_by_session), 0)

    def test_convergence_retry_exhaustion_rearm_and_cancel_are_bounded(self):
        async def run_flow():
            store, path, _, writes = self.fresh_store()
            bindings = CalendarDispatchBindingBehavior()
            session = CalendarSessionBehavior("S1", "Remote")
            convergence = CalendarDispatchConvergenceBehavior(
                store, bindings, "batch-a", {"remote": session})
            self.assertTrue(convergence.start_dispatch(session, self.binding()))
            store.write_failures = 1
            self.assertFalse(convergence.converge(session, self.context(), "batch-a"))
            self.assertIn("token-a", convergence.retry_evidence)
            store.write_failures = 5

            active = [True]
            finishes = []
            retry = CalendarConvergenceRetryBehavior(
                lambda run: convergence.converge(session, self.context(), "batch-a"),
                lambda run: finishes.append(run["token"]),
                delays=(0.001, 0.001, 0.001, 0.001, 0.001))
            lifetime = retry.start_batch("batch-a")
            retry.remember("token-a")
            context = {
                "token": "token-a",
                "active": lambda: active[0] and retry.lifetime is lifetime and
                retry.lifetime.batch_id == "batch-a",
            }
            first = retry.queue(session, context, "batch-a", "日历派发失败")
            self.assertIsNotNone(first)
            self.assertNotIn("token-a", retry.evidence)
            await first
            self.assertEqual(finishes, [])
            self.assertIn("token-a", lifetime.pending)
            self.assertEqual(retry.running, {})
            self.assertNotIn("token-a", retry.evidence)
            self.assertIn(("deferred", "token-a", 5, None), retry.reports)
            self.assertEqual(store.read()["runs"][0]["status"], "dispatched")

            store.write_failures = 0
            self.assertEqual(len(retry.rearm()), 1)
            self.assertEqual(len(retry.rearm()), 0)
            await retry.drain()
            self.assertEqual(finishes, ["token-a"])
            self.assertEqual(store.read()["runs"][0]["status"], "dispatch_failed")
            self.assertEqual(_store_writes(path), writes + 1)
            self.assertNotIn("token-a", lifetime.pending)
            self.assertNotIn("token-a", retry.evidence)
            self.assertEqual(retry.running, {})

            before = path.read_bytes()
            self.assertFalse(store.note_batch(
                "token-a", "batch-a", "dispatched", preserve_dispatch_failure=True))
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(_store_writes(path), writes + 1)

        asyncio.run(run_flow())

    def test_convergence_retry_ui_exception_keeps_pending_for_single_recovery(self):
        async def run_flow():
            store, path, _, writes = self.fresh_store()
            bindings = CalendarDispatchBindingBehavior()
            session = CalendarSessionBehavior("S1", "Remote")
            convergence = CalendarDispatchConvergenceBehavior(
                store, bindings, "batch-a", {"remote": session})
            self.assertTrue(convergence.start_dispatch(session, self.binding()))
            finishes = []
            settled = set()
            should_throw = [True]

            def finish_startup(run):
                if should_throw[0]:
                    should_throw[0] = False
                    raise RuntimeError("ui dispatch unavailable")
                token = run["token"]
                if token not in settled:
                    settled.add(token)
                    finishes.append(token)

            retry = CalendarConvergenceRetryBehavior(
                lambda run: convergence.converge(session, self.context(), "batch-a"),
                finish_startup, delays=(0.001, 0.001))
            lifetime = retry.start_batch("batch-a")
            retry.remember("token-a")
            context = {
                "token": "token-a",
                "active": lambda: retry.lifetime is lifetime and not lifetime.cancelled,
            }
            first = retry.queue(session, context, "batch-a", "日历派发失败")
            self.assertIsNotNone(first)
            await first
            self.assertEqual(finishes, [])
            self.assertIn("token-a", lifetime.pending)
            self.assertNotIn("token-a", retry.evidence)
            self.assertEqual(retry.running, {})
            self.assertIn(("deferred", "token-a", 1, "RuntimeError"), retry.reports)
            self.assertEqual(store.read()["runs"][0]["status"], "dispatch_failed")
            self.assertEqual(_store_writes(path), writes + 1)

            self.assertEqual(len(retry.rearm()), 1)
            await retry.drain()
            self.assertEqual(finishes, ["token-a"])
            self.assertNotIn("token-a", lifetime.pending)
            self.assertNotIn("token-a", retry.evidence)
            self.assertEqual(retry.running, {})
            self.assertEqual(_store_writes(path), writes + 1)

            before = path.read_bytes()
            self.assertFalse(store.note_batch(
                "token-a", "batch-a", "dispatched", preserve_dispatch_failure=True))
            self.assertEqual(path.read_bytes(), before)
            self.assertEqual(_store_writes(path), writes + 1)

        asyncio.run(run_flow())


if __name__ == "__main__":
    unittest.main()
