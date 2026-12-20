import asyncio
from dataclasses import replace
from unittest.mock import AsyncMock, Mock

from app.execution_session import ExecutionSessionManager
from app.execution_session.errors import SessionUnavailable, SessionUnsupported
from app.execution_session.types import ExecutionSessionTarget
from yomori_provider import Binding, YomoriSessionProvider


async def expect_raises(kinds, label, awaitable):
    try:
        await awaitable
    except kinds:
        return
    except Exception as error:
        raise AssertionError((label, type(error).__name__, str(error))) from error
    raise AssertionError("expected failure: " + label)


def make_provider(binding, process=None):
    bindings = [binding]
    bridge = Mock(
        snapshot=lambda: tuple(bindings),
        spawn=AsyncMock(return_value=process),
    )
    return YomoriSessionProvider(bridge), bridge, bindings


async def basic_manager_checks():
    original = Binding("one", "通道一", "S-1-5-21-1", 3, 101, "first")
    second = Binding("two", "通道二", "S-1-5-21-2", 4, 102, "other")
    bindings = [original, second]
    process = Mock(pid=42, session=original.session(), terminate=AsyncMock(), wait=AsyncMock())
    bridge = Mock(snapshot=lambda: tuple(bindings), spawn=AsyncMock(return_value=process))
    provider = YomoriSessionProvider(bridge)
    manager = ExecutionSessionManager()
    manager.register(provider)
    assert [o.value for o in provider.list_targets()] == ["local_user:one", "local_user:two"]
    assert [o.label for o in provider.list_targets()] == ["通道一", "通道二"]
    target = original.session().target
    lease = await manager.acquire_session_lease(target, for_task=True)
    assert manager.control_mode(target) == "manual"
    assert await lease.spawn_worker(Mock()) is process
    bindings[0] = replace(original, generation="reconnect")
    await expect_raises(SessionUnavailable, "stale generation", lease.spawn_worker(Mock()))
    bridge.spawn.assert_awaited_once()
    assert process.terminate.await_count == 0
    bindings[0] = original

    async def relogin(*args):
        bindings[0] = replace(original, logon_id=999)
        return process

    bridge.spawn.side_effect = relogin
    await expect_raises(SessionUnavailable, "relogin", lease.spawn_worker(Mock()))
    process.terminate.assert_awaited_once()
    process.wait.assert_awaited_once()
    lease.release()
    assert (await manager.request_close(target)).closed
    assert not provider.is_active()


async def resolve_checks():
    original = Binding("one", "通道一", "S-1-5-21-1", 3, 101, "first")
    target = original.session().target
    snapshot = [original]
    provider = YomoriSessionProvider(Mock(snapshot=lambda: tuple(snapshot)))

    assert provider.resolve(target) == original
    assert provider.probe_environment().available is True
    assert provider.conflicts_with() == ("child_session",)
    await expect_raises(
        SessionUnsupported, "mas control mode", provider.set_control_mode("mas")
    )
    assert await provider.set_control_mode("manual") is None

    await expect_raises(
        SessionUnavailable,
        "offline target",
        provider.ensure_ready(ExecutionSessionTarget(kind="local_user", channel_id="missing")),
    )
    await expect_raises(
        SessionUnavailable,
        "wrong target kind",
        provider.ensure_ready(ExecutionSessionTarget(kind="child_session")),
    )

    snapshot[:] = [original, replace(original, label="重复")]
    await expect_raises(SessionUnavailable, "duplicate target", provider.ensure_ready(target))

    for field, value in (
        ("sid", ""),
        ("session_id", 0),
        ("session_id", -1),
        ("session_id", None),
        ("session_id", True),
        ("logon_id", 0),
        ("logon_id", -1),
        ("logon_id", None),
        ("logon_id", True),
        ("generation", ""),
        ("generation", None),
    ):
        snapshot[:] = [replace(original, **{field: value})]
        await expect_raises(
            SessionUnavailable,
            f"incomplete binding {field}={value!r}",
            provider.ensure_ready(target),
        )


async def ensure_ready_checks():
    original = Binding("one", "通道一", "S-1-5-21-1", 3, 101, "first")
    provider, _, bindings = make_provider(original)
    target = original.session().target
    cancel = asyncio.Event()
    cancel.set()
    await expect_raises(
        asyncio.CancelledError,
        "pre-cancelled ensure_ready",
        provider.ensure_ready(target, cancel_event=cancel),
    )
    assert not provider.is_active()

    session = await provider.ensure_ready(target)
    assert session == original.session()
    assert provider.is_active()
    assert await provider.ensure_ready(target) == session

    bindings[0] = replace(original, logon_id=202)
    await expect_raises(SessionUnavailable, "rebind stale session", provider.ensure_ready(target))
    assert provider.bound[target] == original


async def spawn_worker_checks():
    original = Binding("one", "通道一", "S-1-5-21-1", 3, 101, "first")
    target = original.session().target
    session = original.session()

    provider, bridge, _ = make_provider(original)
    await provider.ensure_ready(target)
    bridge.spawn.side_effect = RuntimeError("spawn failed")
    process = Mock(pid=42, session=session, terminate=AsyncMock(), wait=AsyncMock())
    await expect_raises(
        RuntimeError,
        "bridge spawn failure",
        provider.spawn_worker(session, worker_spec=Mock()),
    )
    process.terminate.assert_not_awaited()
    process.wait.assert_not_awaited()

    for label, worker in (
        ("session mismatch", Mock(pid=42, session=replace(session, logon_id=999))),
        ("pid zero", Mock(pid=0, session=session)),
        ("pid negative", Mock(pid=-1, session=session)),
        ("pid bool true", Mock(pid=True, session=session)),
        ("pid bool false", Mock(pid=False, session=session)),
        ("pid none", Mock(pid=None, session=session)),
        ("pid string", Mock(pid="42", session=session)),
    ):
        worker.terminate = AsyncMock()
        worker.wait = AsyncMock()
        bridge.spawn = AsyncMock(return_value=worker)
        await expect_raises(
            SessionUnavailable,
            label,
            provider.spawn_worker(session, worker_spec=Mock()),
        )
        worker.terminate.assert_awaited_once()
        worker.wait.assert_awaited_once()

    cleanup_worker = Mock(
        pid=42,
        session=replace(session, logon_id=999),
        terminate=AsyncMock(side_effect=RuntimeError("terminate failed")),
        wait=AsyncMock(side_effect=ValueError("wait failed")),
    )
    bridge.spawn = AsyncMock(return_value=cleanup_worker)
    await expect_raises(
        SessionUnavailable,
        "cleanup errors preserve session failure",
        provider.spawn_worker(session, worker_spec=Mock()),
    )
    cleanup_worker.terminate.assert_awaited_once()
    cleanup_worker.wait.assert_awaited_once()

    started = asyncio.Event()
    release = asyncio.Event()
    waited = asyncio.Event()

    async def blocking_terminate():
        started.set()
        await release.wait()

    async def mark_wait():
        waited.set()

    cancelled_worker = Mock(
        pid=42,
        session=replace(session, logon_id=999),
        terminate=blocking_terminate,
        wait=mark_wait,
    )
    bridge.spawn = AsyncMock(return_value=cancelled_worker)
    before = set(asyncio.all_tasks())
    task = asyncio.create_task(provider.spawn_worker(session, worker_spec=Mock()))
    await started.wait()
    task.cancel()
    await asyncio.sleep(0)
    assert not task.done(), "cleanup abandoned after cancellation"
    release.set()
    await expect_raises(asyncio.CancelledError, "cancel during reap", task)
    assert waited.is_set(), "wait not called during cancellation cleanup"
    leaked = [item for item in set(asyncio.all_tasks()) - before if not item.done()]
    assert not leaked, leaked


async def reap_failure_checks():
    worker = Mock(
        terminate=AsyncMock(side_effect=RuntimeError("terminate failed")),
        wait=AsyncMock(side_effect=ValueError("wait failed")),
    )
    await YomoriSessionProvider._reap(worker)
    worker.terminate.assert_awaited_once()
    worker.wait.assert_awaited_once()


async def request_close_checks():
    original = Binding("one", "通道一", "S-1-5-21-1", 3, 101, "first")
    provider, bridge, _ = make_provider(original)
    target = original.session().target
    session = await provider.ensure_ready(target)
    bridge.reset_mock()

    stale = replace(session, logon_id=999)
    result = await provider.request_close(stale, mode="logoff", force=True)
    assert result.closed is False and result.reason == "close_unverified", result
    assert provider.bound[target] == original
    assert bridge.mock_calls == [], bridge.mock_calls

    result = await provider.request_close(session, mode="logoff", force=True)
    assert result.closed is True, result
    assert target not in provider.bound
    assert bridge.mock_calls == [], bridge.mock_calls

    result = await provider.request_close(session, mode="logoff", force=True)
    assert result.closed is True, result
    assert bridge.mock_calls == [], bridge.mock_calls


async def check():
    await basic_manager_checks()
    await resolve_checks()
    await ensure_ready_checks()
    await spawn_worker_checks()
    await reap_failure_checks()
    await request_close_checks()


if __name__ == "__main__":
    asyncio.run(check())
