"""Contract for the engine-source resolution in the reusable vouchfx-run.yml workflow.

Python 3.12, Bash, yq 4.53.2. No network or Docker: the resolve step's real `run:`
block is executed through Bash with the step's `env:` names bound to fixture values.
"""

from pathlib import Path
import os
import subprocess
import tempfile
import unittest

from docker_ci_support import BASH, ROOT, step, workflow


REUSABLE = ROOT / ".github/workflows/vouchfx-run.yml"
RESOLVE = "Resolve vouchfx source ref"
CHECKOUT = "Check out vouchfx source"
ENGINE = "tomas-rampas/vouchfx"
ENV_NAMES = {"INPUT_REPO", "INPUT_REF", "CALLER_REPO", "CALLER_SHA"}


class VouchfxRunContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not BASH or not Path(BASH).is_file():
            raise AssertionError("Bash is mandatory; Windows uses Git Bash, never WSL")
        cls.data = workflow(REUSABLE)
        cls.job = "run-suite"
        cls.resolve = step(RESOLVE, cls.data, job_name=cls.job)
        cls.tmp = tempfile.TemporaryDirectory(prefix="vouchfx-run-contract-")
        cls.addClassCleanup(cls.tmp.cleanup)
        cls.scratch = Path(cls.tmp.name)

    def execute(self, name, input_repo, input_ref, caller_repo, caller_sha="c0ffee" * 6 + "c0ff"):
        directory = Path(tempfile.mkdtemp(prefix=name + "-", dir=self.scratch))
        output = directory / "output"
        output.write_bytes(b"")
        script = directory / "resolve.sh"
        script.write_text(self.resolve["run"], encoding="utf-8", newline="\n")
        env = {k: v for k, v in os.environ.items() if k not in ENV_NAMES}
        env.update(INPUT_REPO=input_repo, INPUT_REF=input_ref, CALLER_REPO=caller_repo,
                   CALLER_SHA=caller_sha, GITHUB_OUTPUT=str(output))
        self.cwd = directory
        result = subprocess.run([BASH, str(script)], env=env, cwd=directory, capture_output=True,
                                timeout=30, text=True)
        return result, output.read_text(encoding="utf-8")

    def test_resolve_step_is_first_and_checkout_consumes_its_output(self):
        steps = self.data["jobs"][self.job]["steps"]
        self.assertEqual(RESOLVE, steps[0]["name"])
        checkout = step(CHECKOUT, self.data, job_name=self.job)
        self.assertEqual(f"${{{{ steps.{self.resolve['id']}.outputs.ref }}}}", checkout["with"]["ref"])
        self.assertEqual("${{ inputs.vouchfx-repo }}", checkout["with"]["repository"])

    def test_declared_defaults(self):
        inputs = self.data["on"]["workflow_call"]["inputs"]
        self.assertEqual(ENGINE, inputs["vouchfx-repo"]["default"])
        self.assertEqual("", inputs["vouchfx-ref"]["default"])
        self.assertIn(ENGINE, inputs["vouchfx-repo"]["description"])
        self.assertIn("github.sha", inputs["vouchfx-ref"]["description"])
        self.assertIn("no default", inputs["vouchfx-ref"]["description"].lower())

    def test_resolve_step_takes_values_only_through_env(self):
        self.assertEqual(ENV_NAMES, set(self.resolve["env"]))
        self.assertNotIn("${{", self.resolve["run"])

    def test_header_documents_the_required_ref(self):
        header = []
        for line in REUSABLE.read_text(encoding="utf-8").splitlines():
            if not line.startswith("#"):
                break
            header.append(line)
        text = "\n".join(header)
        self.assertIn("vouchfx-ref: <engine-tag-or-sha>", text)
        flat = " ".join(text.replace("#", " ").split())
        self.assertNotIn("defaults to this workflow's own ref", flat)
        self.assertNotIn("default `vouchfx-ref` is this workflow's own SHA", flat)

    def test_ref_given_is_used_verbatim(self):
        result, output = self.execute("given", ENGINE, "v1.2.1", "acme/consumer")
        self.assertEqual(0, result.returncode, "resolve step failed")
        self.assertEqual("ref=v1.2.1\n", output)

    def test_ref_empty_from_engine_repository_falls_back_to_sha(self):
        result, output = self.execute("engine", ENGINE, "", ENGINE, "a" * 40)
        self.assertEqual(0, result.returncode, "resolve step failed")
        self.assertEqual(f"ref={'a' * 40}\n", output)

    def test_ref_empty_from_engine_repository_ignores_case(self):
        result, output = self.execute("case", ENGINE, "", "Tomas-Rampas/Vouchfx", "b" * 40)
        self.assertEqual(0, result.returncode, "resolve step failed")
        self.assertEqual(f"ref={'b' * 40}\n", output)

    def test_ref_empty_from_another_repository_fails_naming_the_input(self):
        result, output = self.execute("other", ENGINE, "", "acme/consumer")
        self.assertNotEqual(0, result.returncode)
        self.assertEqual("", output)
        self.assertIn("::error", result.stdout)
        self.assertIn("vouchfx-ref", result.stdout)
        self.assertIn("tag or a full commit SHA", result.stdout)

    def test_ref_empty_from_a_fork_with_the_default_repo_fails(self):
        result, output = self.execute("fork", ENGINE, "", "someone/vouchfx")
        self.assertNotEqual(0, result.returncode)
        self.assertEqual("", output)
        self.assertIn("::error", result.stdout)
        self.assertIn("vouchfx-ref", result.stdout)

    def test_empty_repo_with_a_ref_fails_before_writing_output(self):
        result, output = self.execute("emptyrepo", "", "v1.2.1", "acme/consumer")
        self.assertNotEqual(0, result.returncode)
        self.assertIn("::error", result.stdout)
        self.assertIn("vouchfx-repo", result.stdout)
        self.assertNotIn("ref=", output)

    def test_ref_containing_a_newline_fails_before_writing_output(self):
        for value in ("v1\nevil=1", "v1\revil=1"):
            with self.subTest(value=repr(value)):
                result, output = self.execute("newline", ENGINE, value, "acme/consumer")
                self.assertNotEqual(0, result.returncode)
                self.assertIn("::error", result.stdout)
                self.assertIn("vouchfx-ref", result.stdout)
                self.assertEqual("", output)

    def test_hostile_ref_is_not_executed(self):
        hostile = "$(touch pwned)`touch pwned`"
        result, output = self.execute("hostile", ENGINE, hostile, "acme/consumer")
        self.assertEqual(0, result.returncode, "hostile ref run failed")
        self.assertEqual(f"ref={hostile}\n", output, "hostile ref was altered")
        self.assertFalse((self.cwd / "pwned").exists(), "hostile ref was executed")


if __name__ == "__main__":
    unittest.main()
