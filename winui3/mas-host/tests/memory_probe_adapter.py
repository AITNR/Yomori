"""Synthetic isolated probe for MAS Worker memory sampling; it never starts a game."""
import asyncio
import json
import os
from pathlib import Path

from app.config import ConfigCollection, collection
from app.models.config import ScriptEntry, UserEntry
from app.plugin.base.script import ScriptAdapterPlugin, ScriptTypeDecl
from app.task.user_expander import UserExpander


class MemoryProbeUser(UserEntry):
    pass


class MemoryProbeScript(ScriptEntry):
    users: ConfigCollection[MemoryProbeUser] = collection(MemoryProbeUser)


class MemoryProbeExpander(UserExpander):
    def build_worker(self, user, config, *, device):
        raise AssertionError('memory probe has no accounts')

    async def main_task(self):
        package_root = Path(__file__).resolve().parents[2]
        marker_dir = package_root / '.memory-ready'
        marker_dir.mkdir(exist_ok=True)
        temporary = marker_dir / f'.{os.getpid()}.tmp'
        target = marker_dir / f'{os.getpid()}.json'
        temporary.write_text(json.dumps({'pid': os.getpid()}), 'utf8')
        temporary.replace(target)
        await asyncio.Event().wait()

    async def final_task(self):
        pass


class PLUGIN(ScriptAdapterPlugin):
    script_type_key = 'YomoriMemoryProbe'
    decl = ScriptTypeDecl(
        script_type=MemoryProbeScript,
        user_type=MemoryProbeUser,
        expander_class=MemoryProbeExpander,
        execution_session_check=lambda config, ctx: None,
    )
