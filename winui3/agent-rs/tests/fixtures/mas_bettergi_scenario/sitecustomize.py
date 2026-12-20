"""Game-free scenario fixture for the Rust MAS Worker acceptance test.

Active only when MAS_RUST_WORKER_SCENARIO is set. Keeps the real bettergi adapter
config, task tree and result pipeline, while replacing the account run entry point
with a deterministic stand-in that never starts BetterGI or the game.
Mirrors the bgi_* patches in winui3/mas-host/tests/compatibility_check.py.
"""
from __future__ import annotations

import os

_SCENARIO = os.environ.get('MAS_RUST_WORKER_SCENARIO')
_SCENARIOS = {'success', 'cancel', 'exception'}

if _SCENARIO in _SCENARIOS:
    import contextlib
    import importlib
    import sys
    from importlib.machinery import PathFinder

    # 必须在 Worker 启动阻塞 stdin 读取线程前完成 NumPy 扩展初始化。
    import numpy  # noqa: F401

    try:
        import pywin32_bootstrap  # noqa: F401
    except ImportError:
        pass

    async def _patched_async_noop(*args, **kwargs):
        return None

    @contextlib.asynccontextmanager
    async def _null_async_cm(*args, **kwargs):
        yield

    _patched = {'manager': False, 'auto': False, 'hit': False}

    def _patch_manager(module) -> None:
        module.script_install.installation_access = (
            lambda root: contextlib.nullcontext()
        )
        module.program_update.recover_update_notice = lambda root: None
        module.program_update.confirm_current_install = _patched_async_noop
        module.archive_native_backup = lambda *args, **kwargs: None
        module.prepare_program_update = _patched_async_noop
        original_build_worker = module.BetterGIExpander.build_worker

        def guarded_build_worker(self, *args, **kwargs):
            importlib.import_module('bettergi_adapter.AutoProxy')
            if not (
                _patched['manager'] and _patched['auto'] and _patched['hit']
            ):
                raise RuntimeError(
                    'bettergi_adapter scenario stand-in was not installed'
                )
            return original_build_worker(self, *args, **kwargs)

        module.BetterGIExpander.build_worker = guarded_build_worker

    def _patch_auto(module) -> None:
        task_cls = module.AutoProxyTask

        async def kill_managed_process(self):
            return True

        async def fake_run_account(self):
            import asyncio
            from datetime import datetime
            from pathlib import Path

            from app.models.task import LogRecord

            self._ready = True
            self.run_complete = False
            self.log_monitor = None
            self.wait_event = asyncio.Event()
            self.push_log_mode = '关闭'
            self.push_log = []
            self.drop_statistics_enabled = False
            self.partial_failed_steps = 0
            self.warning_steps = 0
            self.execution_failure_summary = ''
            self._user_scripts_started = False
            self.user_start_time = datetime.now()
            self.log_start_time = datetime.now().astimezone()
            root = Path(self.script_config.Info.RootPath)
            self.script_root_path = root
            self.script_exe_path = root / 'BetterGI.exe'
            if _SCENARIO == 'success':
                self.cur_user_log = await self.cur_user_item.add_log_record(
                    datetime.now().astimezone(),
                    LogRecord(
                        status='Success!',
                        content=['BetterGI 自动代理完成\n'],
                    ),
                )
                self.run_complete = True
                return
            if _SCENARIO == 'cancel':
                self.cur_user_log = await self.cur_user_item.add_log_record(
                    datetime.now().astimezone(), LogRecord()
                )
                await asyncio.Event().wait()
                return
            self.cur_user_log = await self.cur_user_item.add_log_record(
                datetime.now().astimezone(),
                LogRecord(
                    status='BetterGI 正常运行中',
                    content=['运行中\n'],
                ),
            )
            raise RuntimeError('受控异常')

        task_cls.kill_managed_process = kill_managed_process
        task_cls._close_game = _patched_async_noop
        task_cls._native_one_dragon_task_names = lambda self: []
        task_cls._restore_one_dragon_config = lambda self: None
        task_cls.run_user_scripts_before = _patched_async_noop
        task_cls.run_user_scripts_after = _patched_async_noop
        task_cls.wait_game_exit_before_next_user = _patched_async_noop
        task_cls._replay_before_stop = lambda self, **kwargs: _null_async_cm()
        task_cls.run_account = fake_run_account

    def _mark_ready() -> None:
        hit_path = os.environ.get('MAS_RUST_WORKER_HIT_FILE')
        if hit_path:
            from pathlib import Path

            Path(hit_path).write_text(_SCENARIO, encoding='utf8')

    class _BettergiPatchFinder:
        def find_spec(self, fullname, path=None, target=None):
            if fullname not in {
                'bettergi_adapter',
                'bettergi_adapter.manager',
                'bettergi_adapter.AutoProxy',
            }:
                return None
            spec = PathFinder.find_spec(fullname, path, target)
            if spec is None or spec.loader is None:
                return None
            loader = spec.loader
            original_exec = getattr(loader, 'exec_module', None)
            if not callable(original_exec):
                raise RuntimeError(
                    'bettergi_adapter loader does not support exec_module'
                )

            def exec_module(module):
                original_exec(module)
                if fullname == 'bettergi_adapter':
                    if not _patched['manager']:
                        raise RuntimeError(
                            'bettergi_adapter manager scenario stand-in was not installed'
                        )
                elif fullname == 'bettergi_adapter.manager':
                    _patch_manager(module)
                    _patched['manager'] = True
                else:
                    _patch_auto(module)
                    _patched['auto'] = True
                if (
                    _patched['manager']
                    and _patched['auto']
                    and not _patched['hit']
                ):
                    _patched['hit'] = True
                    _mark_ready()

            loader.exec_module = exec_module
            return spec

    sys.meta_path.insert(0, _BettergiPatchFinder())
