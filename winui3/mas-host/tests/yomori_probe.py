"""CI-only adapter. Does not launch any games or change account settings."""
import asyncio
import psutil
from app.core import Publisher
from app.config import ConfigCollection, collection
from app.models.config import ScriptEntry, UserEntry
from app.plugin.base.script import ScriptAdapterPlugin, ScriptTypeDecl
from app.task.user_expander import UserExpander


class ProbeUser(UserEntry):
    pass


class ProbeScript(ScriptEntry):
    users: ConfigCollection[ProbeUser] = collection(ProbeUser)


class ProbeExpander(UserExpander):
    def build_worker(self, user, config, *, device):
        raise AssertionError("probe has no accounts")

    async def main_task(self):
        mem = psutil.Process().memory_info()
        Publisher.emit({"type": "probe", "private": mem.private, "rss": mem.rss})
        if self.script_info.info.params.get("wait"):
            await asyncio.Event().wait()

    async def final_task(self):
        pass


class PLUGIN(ScriptAdapterPlugin):
    script_type_key = "YomoriProbe"
    decl = ScriptTypeDecl(script_type=ProbeScript, user_type=ProbeUser,
                          expander_class=ProbeExpander,
                          execution_session_check=lambda config, ctx: None)
