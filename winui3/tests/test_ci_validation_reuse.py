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
           GITHUB_RUN_NUMBER="42", CURRENT_TAG="build-42", REUSE_ALLOWED="true",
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
        self.asset=dict(self.art,id=2,name="mas-components",digest="sha256:"+"b"*64)
        self.proof.update(components_id=2, components_sha256="b"*64)
        self.fail_download=False
        self.payload={}
    def get(self,path):
        if path.startswith("artifacts?"): return {"artifacts":[self.art]}
        if path=="runs/42":
            return dict(id=42,path=v.WORKFLOW,event="push",head_branch="main",run_attempt=1,head_sha=ENV["GITHUB_SHA"],
                        repository={"id":123},head_repository={"id":123})
        if path=="runs/41": return self.run
        if path=="runs/41/attempts/1/jobs?per_page=100": return {"jobs":[self.job]}
        if path=="artifacts/2": return self.asset
        raise AssertionError(path)
    def download(self, art, dest, cap):
        if self.fail_download: raise OSError("unavailable")
        with zipfile.ZipFile(dest,"w") as z:
            if art is self.art:
                z.writestr(v.RECORD,json.dumps(self.proof))
            else:
                for k,b in self.payload.items():z.writestr(k,b)


class Tests(unittest.TestCase):
    def setUp(self):
        holder=tempfile.TemporaryDirectory()
        self.addCleanup(holder.cleanup)
        self.tmp=Path(holder.name)
        self.work=self.tmp/"repo"; self.work.mkdir()
        self.env=dict(ENV,RUNNER_TEMP=str(self.tmp))
    def restore(self,f):
        return v.restore(f,f.kind,KEY,self.env,self.work)

    def test_event_gate(self):
        self.assertTrue(v.eligible(self.env,"mas"))
        for overrides in [dict(GITHUB_EVENT_NAME="pull_request"),dict(GITHUB_EVENT_NAME="workflow_dispatch"),
                          dict(REUSE_ALLOWED="false"),dict(GITHUB_RUN_ATTEMPT="2"),dict(GITHUB_REPOSITORY="fork/Yomori"),
                          dict(GITHUB_REF="refs/heads/topic"),dict(CURRENT_TAG="v1"),dict(DISABLE_VALIDATION_REUSE="true"),
                          dict(GITHUB_WORKFLOW_REF=v.REPO+"/.github/workflows/release.yml@refs/heads/main")]:
            with self.subTest(overrides=overrides):self.assertFalse(v.eligible(dict(self.env,**overrides),"mas"))

    def test_verified_adaptation_hit(self):
        self.assertEqual(self.restore(Fixture()),41)
        self.assertFalse((self.work/"mas-assets").exists())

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

    def test_corrupt_mas_never_populates_workspace(self):
        for change in [lambda f:f.asset.update(expired=True),lambda f:f.asset.update(digest="sha256:"+"e"*64),
                       lambda f:f.asset.update(name="wrong"),lambda f:f.asset["workflow_run"].update(id=22),
                       lambda f:f.payload.update({"../unexpected.zip":"blocked"}),
                       lambda f:f.payload.update({"mas-components.json":"{}"})]:
            f=Fixture("mas");change(f);self.assertIsNone(self.restore(f))
            self.assertEqual(list(self.work.iterdir()),[])

    def test_mas_success_only_after_consumer_checks(self):
        f=Fixture("mas"); f.payload.update({"mas-components.json":"{}","mas-runtime.zip":"fixture"})
        def verify(assets,old,new):
            self.assertEqual((old,new),("build-41","build-42"));self.assertTrue((assets/"mas-runtime.zip").is_file())
        with patch.object(v.runtime,"retag_verified_assets",side_effect=verify) as verify_fn:
            self.assertEqual(self.restore(f),41);verify_fn.assert_called_once()
        self.assertTrue((self.work/"mas-assets/mas-runtime.zip").exists())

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
        for path,mas,adapt in [
            ("winui3/src/Yomori.App/Views/TasksPage.xaml.cs",False,False),("docs/guide.md",False,False),
            ("winui3/agent-rs/Cargo.lock",True,False),("winui3/mas-host/admin_policy.json",True,False),
            ("winui3/src/Yomori.App/Services/MasRunHost.cs",True,True),
            ("winui3/src/Yomori.App/mas-components.json",True,False),(".github/workflows/mas-components.yml",True,False),
            ("script-adaptations/icons/new.png",False,True),("script-adaptations/samples/example.json",False,True),
            ("winui3/src/Yomori.App/Presets/launch_presets.json",False,True),
            ("winui3/tests/RunnerMemoryChecks/Program.cs",False,True),("Directory.Build.props",False,True),
            (".github/workflows/ci.yml",True,True),("winui3/tools/ci_validation_reuse.py",True,True)]:
            self.assertEqual((v.selected(path,"mas",rules),v.selected(path,"adaptations",rules)),(mas,adapt),path)
        self.assertNotEqual(v.proof_name("mas",KEY),v.proof_name("adaptations",KEY))

    def test_added_deleted_renamed_and_linked_inputs(self):
        def git(*args):
            subprocess.run(["git","-c","user.name=CI Fixture","-c","user.email=fixture@example.invalid",
                            "-c","commit.gpgSign=false",*args],cwd=self.work,check=True,stdout=subprocess.DEVNULL)
        def write(rel,data):
            p=self.work/rel;p.parent.mkdir(exist_ok=True,parents=True);p.write_text(data,encoding="utf8")
        def save():git("add",".");git("commit","-qm","fixture")
        write(v.RULES.relative_to(v.ROOT),v.RULES.read_text("utf8"))
        write(v.PROJECT,'<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="../../../extra/*.cs"/></ItemGroup></Project>')
        for i in range(10):
            write(f"script-adaptations/projects/{i}.json","{}");write(f"winui3/agent-rs/src/mod{i}.rs","// fixture")
        git("init","-q");save()
        def keys():return v.source_identity("mas",self.work),v.source_identity("adaptations",self.work)
        m,a=keys()
        write("extra/x.cs","// linked");save()
        m1,a1=keys();self.assertEqual(m1,m);self.assertNotEqual(a1,a)
        (self.work/"extra/x.cs").rename(self.work/"extra/y.cs");save();self.assertNotEqual(keys()[1],a1)
        (self.work/"extra/y.cs").unlink();save();self.assertEqual(keys(),(m,a))
        write("winui3/src/Yomori.App/mas-components.json","{}");save()
        self.assertNotEqual(keys()[0],m);self.assertEqual(keys()[1],a)
        write(v.PROJECT,'<Project Sdk="Microsoft.NET.Sdk"><Import Project="custom.targets"/></Project>');save()
        with self.assertRaises(ValueError):keys()

    def test_seed_record_binds_asset_and_attempt(self):
        env=dict(self.env,VALIDATION_KEY=KEY,GITHUB_OUTPUT=str(self.tmp/"outputs"),COMPONENTS_ID="23",
                 COMPONENTS_SHA256="3"*64)
        with patch.dict(os.environ,env,clear=True),patch.object(sys,"argv",["run","record","mas"]):
            v.main()
        record=v.read_json(self.tmp/v.RECORD)
        self.assertEqual((record["run"],record["sha"],record["key"],record["components_id"],
                          record["components_sha256"]),(42,ENV["GITHUB_SHA"],KEY,23,"3"*64))
        dest=self.tmp/v.RECORD;dest.unlink()
        for extra in [dict(GITHUB_EVENT_NAME="pull_request"),dict(GITHUB_RUN_ATTEMPT="2"),
                      dict(DISABLE_VALIDATION_REUSE="typo")]:
            with patch.dict(os.environ,dict(env,**extra),clear=True),patch.object(sys,"argv",["run","record","mas"]):
                v.main()
            self.assertFalse(dest.exists())

    def test_probe_keeps_failure_cold_and_does_not_seed_on_hit(self):
        for fresh,expect_hit,lookup in [("true",False,False),("false",True,True)]:
            env=dict(self.env,GH_TOKEN="offline-fixture",GITHUB_OUTPUT=str(self.tmp/"outputs"),
                     GITHUB_STEP_SUMMARY=str(self.tmp/"summary"),FORCE_FRESH=fresh)
            with (patch.dict(os.environ,env,clear=True),patch.object(sys,"argv",["run","probe","adaptations"]),
                  patch.object(v,"source_identity",return_value=KEY),patch.object(v,"tool_identity",return_value=KEY),
                  patch.object(v,"restore",return_value=41) as mock_restore):
                (self.tmp/"outputs").write_text("");v.main()
                self.assertEqual("hit=true" in (self.tmp/"outputs").read_text(),expect_hit)
                self.assertEqual(mock_restore.called,lookup)
        # Negative proof cannot cause a false green when the source API is unavailable.
        env["FORCE_FRESH"]="false"
        with (patch.dict(os.environ,env,clear=True),patch.object(sys,"argv",["run","probe","adaptations"]),
              patch.object(v,"source_identity",return_value=KEY),patch.object(v,"tool_identity",return_value=KEY),
              patch.object(v,"restore",side_effect=TimeoutError)):
            (self.tmp/"outputs").write_text("");v.main()
            self.assertNotIn("hit=true",(self.tmp/"outputs").read_text())

    def test_wiring(self):
        ci=(ROOT/".github/workflows/ci.yml").read_text("utf8")
        mas=(ROOT/".github/workflows/mas-components.yml").read_text("utf8")
        release=(ROOT/".github/workflows/release.yml").read_text("utf8")
        self.assertNotIn("allow_reuse:",release)
        for text,kind in [(mas,"mas"),(ci.split("\n  calendar-v2:\n")[0],"adaptations")]:
            self.assertIn("保存完整验证证明",text)
            self.assertIn("steps.probe.outputs.key != '' && steps.probe.outputs.hit != 'true'",text)
            self.assertIn("ci_validation_reuse.py probe "+kind,text)
            actions=v.re.findall(r"uses: (actions/[^@\s]+)@(\S+)",text)
            self.assertTrue(actions and all(v.re.fullmatch("[a-f0-9]{40}",ref) for _,ref in actions))
        for path in ["actions/cache/save","upstream/mas","uv export --frozen","-Mode Build","runtime_cache_check.py"]:
            i=mas.index(path);start=mas.rfind("\n      - ",0,i);end=mas.find("\n      - ",i)
            self.assertIn("steps.probe.outputs.hit != 'true'",mas[start:end])
        self.assertIn('tag: \u0024{{ steps.published_tag.outputs.tag }}',mas)
        self.assertIn("steps.changes.outputs.data_only",ci)
        self.assertIn('needs.mas-compatibility.outputs.tag !=',ci)
        self.assertIn('needs: [adaptations, calendar-v2, mas-compatibility]',ci)


if __name__=="__main__":
    unittest.main(verbosity=2)
