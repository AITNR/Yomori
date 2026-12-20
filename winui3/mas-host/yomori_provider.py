"""AUTO-MAS local_user provider. Only Yomori owns the Windows session."""
import asyncio
from dataclasses import dataclass
from typing import Protocol

from app.execution_session.errors import SessionUnavailable, SessionUnsupported
from app.execution_session.provider import WorkerHandle
from app.execution_session.types import (
    CloseResult, EnvironmentProbeResult, ExecutionSessionOption,
    ExecutionSessionTarget, ReadySession, WorkerLaunchSpec,
)


@dataclass(frozen=True)
class Binding:
    channel: str
    label: str
    sid: str
    session_id: int
    logon_id: int
    generation: str

    def session(self):
        target = ExecutionSessionTarget(kind="local_user", channel_id=self.channel)
        return ReadySession(target, self.session_id, self.sid, self.logon_id, adopted=True)


class AgentBridge(Protocol):
    def snapshot(self) -> tuple[Binding, ...]: ...
    async def spawn(self, binding: Binding, spec: WorkerLaunchSpec) -> WorkerHandle:
        """Recheck generation atomically at dispatch and reap on cancellation."""
        ...


class YomoriSessionProvider:
    kind = "local_user"

    def __init__(self, bridge: AgentBridge):
        self.bridge = bridge
        self.bound: dict[ExecutionSessionTarget, Binding] = {}

    def list_targets(self):
        return [ExecutionSessionOption(b.session().target.ref, b.label)
                for b in self.bridge.snapshot()]

    def probe_environment(self):
        return EnvironmentProbeResult(True)

    def conflicts_with(self):
        return ("child_session",)

    def is_active(self):
        return bool(self.bound)

    def resolve(self, target):
        matches = [b for b in self.bridge.snapshot() if b.channel == target.channel_id]
        if target.kind != self.kind or len(matches) != 1:
            raise SessionUnavailable("Yomori 通道离线或目标不唯一")
        b = matches[0]
        if not isinstance(b.sid, str) or not b.sid or \
                not isinstance(b.session_id, int) or isinstance(b.session_id, bool) or b.session_id <= 0 or \
                not isinstance(b.logon_id, int) or isinstance(b.logon_id, bool) or b.logon_id <= 0 or \
                not isinstance(b.generation, str) or not b.generation:
            raise SessionUnavailable("通道登录身份不完整")
        return b

    async def ensure_ready(self, target, *, timeout=None, control_mode="mas", cancel_event=None):
        if cancel_event is not None and cancel_event.is_set():
            raise asyncio.CancelledError
        binding = self.resolve(target)
        if target in self.bound and self.bound[target] != binding:
            raise SessionUnavailable("旧会话尚未释放")
        self.bound[target] = binding
        return binding.session()

    async def set_control_mode(self, mode):
        if mode != "manual":
            raise SessionUnsupported("会话由 Yomori 管理")

    def current(self, session):
        binding = self.resolve(session.target)
        if self.bound.get(session.target) != binding or binding.session() != session:
            raise SessionUnavailable("代理重连或登录代次已变化，请重新派发")
        return binding

    async def spawn_worker(self, session, *, worker_spec):
        binding = self.current(session)
        worker = await self.bridge.spawn(binding, worker_spec)
        try:
            self.current(session)
            if worker.session != session or not isinstance(worker.pid, int) or \
                    isinstance(worker.pid, bool) or worker.pid <= 0:
                raise SessionUnavailable("执行器与目标账户不匹配")
            return worker
        except BaseException:
            await self._reap(worker)
            raise

    @staticmethod
    async def _reap(worker):
        async def cleanup():
            try:
                await worker.terminate()
            except BaseException:
                pass
            try:
                await worker.wait()
            except BaseException:
                pass

        cancelled = None
        task = asyncio.create_task(cleanup())
        while not task.done():
            try:
                await asyncio.shield(task)
            except asyncio.CancelledError as error:
                cancelled = error
                continue
            except BaseException:
                break
        if not task.done():
            task.cancel()
        await asyncio.gather(task, return_exceptions=True)
        if cancelled is not None:
            raise cancelled

    async def request_close(self, session, *, mode="logoff", force=False):
        # Release the logical binding only. Never log off a Yomori account.
        current = self.bound.get(session.target)
        if current is not None and current.session() != session:
            return CloseResult(False, "close_unverified")
        if current is None:
            return CloseResult(True)
        self.bound.pop(session.target, None)
        return CloseResult(True)
