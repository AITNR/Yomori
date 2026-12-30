"""Offline, no compilation/installed apps/GitHub token required: run with Python 3.12."""
import datetime as dt
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "winui3/tools"))
import ci_validation_reuse as v

KEY = "c" * 64
SHA = "a" * 40
ENV = dict(GITHUB_REPOSITORY=v.REPO, GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="push",
           GITHUB_RUN_ATTEMPT="1", GITHUB_WORKFLOW_REF=v.REPO+"/"+v.WORKFLOW+"@refs/heads/main",
           GITHUB_RUN_NUMBER="42", REUSE_ALLOWED="true",
           GITHUB_REPOSITORY_ID="123", GITHUB_RUN_ID="42", GITHUB_SHA="b"*40)
KIND = "adaptations"


class Fixture:
    def __init__(self, kind=KIND):
        self.kind=kind
        self.run=dict(id=41,run_number=41,run_attempt=1,head_sha=SHA,head_branch="main",status="completed",
                      conclusion="success",event="push",path=v.WORKFLOW,repository={"id":123},
                      head_repository={"id":123},created_at=dt.datetime.now(dt.timezone.utc).isoformat())
        self.art=dict(id=1,name=v.proof_name(kind,KEY),expired=False,workflow_run=dict(
            id=41,head_sha=SHA,head_branch="main",repository_id=123,head_repository_id=123))
        self.job=dict(name=v.JOB[kind],status="completed",conclusion="success",steps=[
            dict(name=n,conclusion="success") for n in v.HEAVY[kind]|{"保存完整验证证明"}])
        self.proof=dict(schema=1,kind=kind,key=KEY,run=41,attempt=1,sha=SHA)
        self.fail_download=False

    def get(self,path):
        if path.startswith("artifacts?"): return {"artifacts":[self.art]}
        if path=="runs/42":
            return dict(id=42,path=v.WORKFLOW,event="push",head_branch="main",run_attempt=1,head_sha=ENV["GITHUB_SHA"],
                        repository={"id":123},head_repository={"id":123})
        if path=="runs/41": return self.run
        if path=="runs/41/attempts/1/jobs?per_page=100": return {"jobs":[self.job]}
        raise AssertionError(path)

    def download(self, art, dest, cap):
        if self.fail_download: raise OSError("unavailable")
        with zipfile.ZipFile(dest,"w") as z:
            z.writestr(v.RECORD,json.dumps(self.proof))


class Tests(unittest.TestCase):
    def setUp(self):
        holder=tempfile.TemporaryDirectory()
        self.addCleanup(holder.cleanup)
        self.tmp=Path(holder.name)
        self.work=self.tmp/"repo"; self.work.mkdir()
        self.env=dict(ENV,RUNNER_TEMP=str(self.tmp))

    def restore(self,f):
        return v.restore(f,f.kind,KEY,self.env)

    def test_event_gate(self):
        self.assertTrue(v.eligible(self.env,"adaptations"))
        with self.assertRaises(ValueError):
            v.eligible(self.env,"mas")
        for overrides in [dict(GITHUB_EVENT_NAME="pull_request"),dict(GITHUB_EVENT_NAME="workflow_dispatch"),
                          dict(REUSE_ALLOWED="false"),dict(GITHUB_RUN_ATTEMPT="2"),dict(GITHUB_REPOSITORY="fork/Yomori"),
                          dict(GITHUB_REF="refs/heads/topic"),dict(DISABLE_VALIDATION_REUSE="true"),
                          dict(GITHUB_WORKFLOW_REF=v.REPO+"/.github/workflows/release.yml@refs/heads/main"),
                          dict(GITHUB_WORKFLOW_REF=v.REPO+"/.github/workflows/mas-components.yml@refs/heads/main")]:
            with self.subTest(overrides=overrides):
                self.assertFalse(v.eligible(dict(self.env,**overrides),"adaptations"))

    def test_verified_adaptation_hit(self):
        self.assertEqual(self.restore(Fixture()),41)
        self.assertEqual(list(self.work.iterdir()),[])

    def test_rejected_sources_and_incomplete_jobs(self):
        for field,bad in [("run_attempt",2),("conclusion","failure"),("conclusion","cancelled"),("status","in_progress"),
                          ("event","pull_request"),("head_branch","topic"),("path",".github/workflows/other.yml"),
                          ("head_repository",{"id":999}),("repository",{"id":999}),("id",42),
                          ("created_at","2020-01-01T00:00:00Z")]:
            with self.subTest(field=field,bad=bad):
                f=Fixture();f.run[field]=bad
                self.assertIsNone(self.restore(f))
        for alter in [
            lambda f:f.art.update(expired=True),lambda f:f.art["workflow_run"].update(repository_id=0),
            lambda f:f.art["workflow_run"].update(head_sha="d"*40),lambda f:f.job.update(conclusion="skipped"),
            lambda f:f.job["steps"][0].update(conclusion="skipped"),lambda f:f.proof.update(key="e"*64),
            lambda f:f.proof.update(sha="f"*40),lambda f:f.proof.update(kind="mas"),
            lambda f:f.proof.update(attempt=2),lambda f:f.proof.update(schema=5),
            lambda f:setattr(f,"fail_download",True)]:
            f=Fixture();alter(f);self.assertIsNone(self.restore(f))

    def test_receipt_rejects_unexpected_members(self):
        for extra in [{"mas-components.json":"{}"},{"../unexpected.zip":"blocked"}]:
            archive=self.tmp/f"receipt-{len(extra)}.zip"
            with zipfile.ZipFile(archive,"w") as z:
                z.writestr(v.RECORD,"{}")
                for name,body in extra.items(): z.writestr(name,body)
            dest=self.tmp/"unpacked"; dest.mkdir(exist_ok=True)
            with self.assertRaises(ValueError):
                v.unpack_receipt(archive,dest)
            self.assertEqual(list(dest.iterdir()),[])

    def test_digest_and_stream_checks(self):
        data=b"some archived bytes"
        for good,size,digest in [(True,len(data),v.hashlib.sha256(data).hexdigest()),
                                (False,len(data),"e"*64),(False,2,v.hashlib.sha256(data).hexdigest())]:
            dest=self.tmp/str(size)/digest;dest.parent.mkdir(exist_ok=True)
            with patch.object(v.Actions,"request",return_value=io.BytesIO(data)):
                if good:
                    v.Actions("dummy").download(dict(id=5,digest="sha256:"+digest,size_in_bytes=size),dest,100)
                    self.assertEqual(dest.read_bytes(),data)
                else:
                    with self.assertRaises(ValueError):
                        v.Actions("dummy").download(dict(id=5,digest="sha256:"+digest,size_in_bytes=size),dest,100)

    def test_key_separates_real_inputs(self):
        rules=v.read_json(v.RULES)
        self.assertEqual(set(rules),{"schema","shared","adaptations"})
        self.assertEqual(set(v.JOB),{"adaptations"})
        for path,adapt in [
            ("winui3/src/Yomori.App/Views/TasksPage.xaml.cs",False),("docs/guide.md",False),
            ("winui3/agent-rs/Cargo.lock",False),("winui3/mas-host/admin_policy.json",False),
            ("winui3/src/Yomori.App/mas-components.json",False),(".github/workflows/mas-components.yml",False),
            ("script-adaptations/icons/new.png",True),("script-adaptations/samples/example.json",True),
            ("winui3/src/Yomori.App/Presets/launch_presets.json",True),
            ("winui3/tests/RunnerMemoryChecks/Program.cs",True),("Directory.Build.props",True),
            (".github/workflows/ci.yml",True),("winui3/tools/ci_validation_reuse.py",True),
            ("winui3/tools/ci_validation_inputs.json",True),
            ("winui3/src/Yomori.App/Services/ScriptRunner.cs",True),
            ("winui3/src/Yomori.App/Models/TaskConfig.cs",True),
            ("winui3/src/Yomori.App/Helpers/PathHelper.cs",True)]:
            self.assertEqual(v.selected(path,"adaptations",rules),adapt,path)
        self.assertEqual(v.proof_name("adaptations",KEY),f"validation-v{v.PROTOCOL}-adaptations-{KEY}")
        with self.assertRaises(ValueError):
            v.proof_name("mas",KEY)

    def test_added_deleted_renamed_and_linked_inputs(self):
        def git(*args):
            subprocess.run(["git","-c","user.name=CI Fixture","-c","user.email=fixture@example.invalid",
                            "-c","commit.gpgSign=false",*args],cwd=self.work,check=True,stdout=subprocess.DEVNULL)
        def write(rel,data):
            p=self.work/rel;p.parent.mkdir(exist_ok=True,parents=True);p.write_text(data,encoding="utf8")
        def save():git("add",".");git("commit","-qm","fixture")
        def keys():return v.source_identity("adaptations",self.work)
        write(v.RULES.relative_to(v.ROOT),v.RULES.read_text("utf8"))
        write(v.PROJECT,'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="../../../extra/*.cs"/></ItemGroup></Project>')
        for i in range(10):
            write(f"script-adaptations/projects/{i}.json","{}")
        git("init","-q");save()
        a=keys()
        write("extra/x.cs","// linked");save()
        a1=keys();self.assertNotEqual(a1,a)
        (self.work/"extra/x.cs").rename(self.work/"extra/y.cs");save();self.assertNotEqual(keys(),a1)
        (self.work/"extra/y.cs").unlink();save();self.assertEqual(keys(),a)
        write("winui3/src/Yomori.App/Presets/extra.json","{}");save()
        a2=keys();self.assertNotEqual(a2,a)
        write("docs/guide.md","guide");save()
        self.assertEqual(keys(),a2)
        write(v.PROJECT,'<Project Sdk="Microsoft.NET.Sdk"><Import Project="custom.targets"/></Project>');save()
        with self.assertRaises(ValueError):
            keys()

    def test_recursive_adapter_glob_includes_files_directly_under_builtins(self):
        runner = self.work / v.PROJECT
        runner.parent.mkdir(parents=True)
        runner.write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
            '<EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>'
            r'<ItemGroup><Compile Include="BuiltIns\**\*AdapterDescriptor.cs;Contracts\*.cs" />'
            '</ItemGroup></Project>', encoding="utf8")
        expected = {(v.PROJECT.parent / name).as_posix() for name in (
            "BuiltIns/FlatAdapterDescriptor.cs", "BuiltIns/A/AAdapterDescriptor.cs",
            "BuiltIns/A/B/BAdapterDescriptor.cs", "Contracts/Api.cs")}
        unrelated = {(v.PROJECT.parent / name).as_posix() for name in (
            "BuiltIns/A/Other.cs", "Contracts/Child/Other.cs")}
        self.assertEqual(v.project_inputs(self.work, expected | unrelated), expected)

    def test_only_reviewed_core_project_and_all_its_sources_are_inputs(self):
        runner = self.work / v.PROJECT
        core = self.work / v.CORE
        runner.parent.mkdir(parents=True)
        core.parent.mkdir(parents=True)
        ref = "../../src/Yomori.Core/Yomori.Core.csproj"
        project = ('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>'
                   '<EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup>'
                   f'<ItemGroup><ProjectReference Include="{ref}" /></ItemGroup></Project>')
        runner.write_text(project, encoding="utf8")
        core.write_text((ROOT / v.CORE).read_text("utf8"), encoding="utf8")
        files = {v.CORE.as_posix(), (v.CORE.parent / "Domain/Runs/FutureRule.cs").as_posix()}
        self.assertEqual(v.project_inputs(self.work, files), files)
        with self.assertRaises(ValueError):
            v.project_inputs(self.work, files | {"winui3/src/Directory.Build.targets"})
        runner.write_text(project.replace(ref, "../../src/Other/Other.csproj"), encoding="utf8")
        with self.assertRaises(ValueError):
            v.project_inputs(self.work, files)
        runner.write_text(project, encoding="utf8")
        core.write_text('<Project Sdk="Microsoft.NET.Sdk"><Import Project="extra.targets"/></Project>', encoding="utf8")
        with self.assertRaises(ValueError):
            v.project_inputs(self.work, files)

    def test_nuget_only_allows_core_in_addition_to_hashed_packages(self):
        self.assertTrue(v.has_library_identity({"type": "package", "sha512": "fixture"}))
        self.assertFalse(v.has_library_identity({"type": "package"}))
        self.assertTrue(v.has_library_identity({"type": "project",
                                                "msbuildProject": "../../src/Yomori.Core/Yomori.Core.csproj"}))
        self.assertTrue(v.has_library_identity({"type": "project",
                                                "msbuildProject": r"..\..\src\Yomori.Core\Yomori.Core.csproj"}))
        self.assertFalse(v.has_library_identity({"type": "project", "msbuildProject": "../../src/Other/Other.csproj"}))
        self.assertFalse(v.has_library_identity({"type": "project"}))

    def test_seed_record_binds_attempt(self):
        env=dict(self.env,VALIDATION_KEY=KEY,GITHUB_OUTPUT=str(self.tmp/"outputs"))
        with patch.dict(os.environ,env,clear=True),patch.object(sys,"argv",["run","record","adaptations"]):
            v.main()
        record=v.read_json(self.tmp/v.RECORD)
        self.assertEqual(record,{"schema":1,"kind":"adaptations","key":KEY,"run":42,"attempt":1,"sha":ENV["GITHUB_SHA"]})
        self.assertIn("written=true",(self.tmp/"outputs").read_text())
        dest=self.tmp/v.RECORD;dest.unlink()
        for extra in [dict(GITHUB_EVENT_NAME="pull_request"),dict(GITHUB_RUN_ATTEMPT="2"),
                      dict(DISABLE_VALIDATION_REUSE="typo"),
                      dict(GITHUB_WORKFLOW_REF=v.REPO+"/.github/workflows/mas-components.yml@refs/heads/main")]:
            with patch.dict(os.environ,dict(env,**extra),clear=True),patch.object(sys,"argv",["run","record","adaptations"]):
                v.main()
            self.assertFalse(dest.exists())

    def test_probe_keeps_failure_cold_and_does_not_seed_on_hit(self):
        for fresh,expect_hit,lookup in [("true",False,False),("false",True,True)]:
            env=dict(self.env,GH_TOKEN="offline-fixture",GITHUB_OUTPUT=str(self.tmp/"outputs"),
                     GITHUB_STEP_SUMMARY=str(self.tmp/"summary"),FORCE_FRESH=fresh)
            with (patch.dict(os.environ,env,clear=True),patch.object(sys,"argv",["run","probe","adaptations"]),
                  patch.object(v,"source_identity",return_value=KEY),patch.object(v,"tool_identity",return_value=KEY)):
                with patch.object(v,"restore",return_value=41) as mock_restore:
                    (self.tmp/"outputs").write_text("");v.main()
                    self.assertEqual("hit=true" in (self.tmp/"outputs").read_text(),expect_hit)
                    self.assertEqual(mock_restore.called,lookup)
        env["FORCE_FRESH"]="false"
        with (patch.dict(os.environ,env,clear=True),patch.object(sys,"argv",["run","probe","adaptations"]),
              patch.object(v,"source_identity",return_value=KEY),patch.object(v,"tool_identity",return_value=KEY),
              patch.object(v,"restore",side_effect=TimeoutError)):
            (self.tmp/"outputs").write_text("");v.main()
            self.assertNotIn("hit=true",(self.tmp/"outputs").read_text())

    def test_wiring(self):
        ci=(ROOT/".github/workflows/ci.yml").read_text("utf8")
        release=(ROOT/".github/workflows/release.yml").read_text("utf8")
        adapt=ci.split("\n  calendar-v2:\n",1)[0]
        self.assertNotIn("allow_reuse:",release)
        self.assertIn("保存完整验证证明",adapt)
        self.assertIn("steps.probe.outputs.key != '' && steps.probe.outputs.hit != 'true'",adapt)
        self.assertIn("ci_validation_reuse.py probe adaptations",adapt)
        self.assertIn("ci_validation_reuse.py record adaptations",adapt)
        unconditional = adapt.split("        id: resolve", 1)[0].split("\n      - ")
        for command in ("python winui3/tests/test_extension_manifest.py",
                        "python winui3/tests/test_modular_package.py",
                        'python -m unittest discover -s winui3/tests -p "test_modular_*.py"'):
            steps = [step for step in unconditional if f"        run: {command}" in step.splitlines()]
            self.assertEqual(len(steps), 1, command)
            self.assertNotIn("if:", steps[0])
            self.assertNotIn("continue-on-error:", steps[0])
        self.assertIn("steps.changes.outputs.data_only",ci)
        self.assertIn("needs: [adaptations, calendar-v2]",ci)
        actions=v.re.findall(r"uses: (actions/[^@\s]+)@(\S+)",adapt)
        self.assertTrue(actions and all(v.re.fullmatch("[a-f0-9]{40}",ref) for _,ref in actions))
        for token in ("mas-compatibility","mas-components","mas_tag","mas-assets","package_runtime"):
            self.assertNotIn(token,ci)
            self.assertNotIn(token,release)


if __name__=="__main__":
    unittest.main(verbosity=2)
