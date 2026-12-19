import asyncio
from dataclasses import replace
from unittest.mock import AsyncMock, Mock
from app.execution_session import ExecutionSessionManager
from app.execution_session.errors import SessionUnavailable
from yomori_provider import Binding, YomoriSessionProvider


async def check():
    original = Binding("one", "通道一", "S-1-5-21-1", 3, 101, "first")
    second = Binding("two", "通道二", "S-1-5-21-2", 4, 102, "other")
    bindings = [original, second]
    process = Mock(pid=42, session=original.session(), terminate=AsyncMock(), wait=AsyncMock())
    bridge = Mock(snapshot=lambda: tuple(bindings), spawn=AsyncMock(return_value=process))
    provider = YomoriSessionProvider(bridge)
    manager = ExecutionSessionManager()
    manager.register(provider)
    assert [o.value for o in provider.list_targets()] == ["local_user:one", "local_user:two"]
    target = original.session().target
    lease = await manager.acquire_session_lease(target, for_task=True)
    assert manager.control_mode(target) == "manual"
    assert await lease.spawn_worker(Mock()) is process
    bindings[0] = replace(original, generation="reconnect")
    try:
        await lease.spawn_worker(Mock())
    except SessionUnavailable:
        pass
    else:
        raise AssertionError("stale generation accepted")
    bridge.spawn.assert_awaited_once()
    bindings[0] = original
    async def relogin(*args):
        bindings[0] = replace(original, logon_id=999)
        return process
    bridge.spawn.side_effect = relogin
    try:
        await lease.spawn_worker(Mock())
    except SessionUnavailable:
        pass
    else:
        raise AssertionError("relogin accepted")
    process.terminate.assert_awaited_once()
    process.wait.assert_awaited_once()
    lease.release()
    assert (await manager.request_close(target)).closed
    assert not provider.is_active()


if __name__ == "__main__":
    asyncio.run(check())
