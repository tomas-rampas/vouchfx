"""Which pull requests may skip the .NET jobs. Python 3.12 and Git; no network or GitHub access."""

import io
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from unittest import mock

import classify_changes as cc


ROOT = Path(__file__).resolve().parents[2]
SCRIPT = Path(__file__).with_name("classify_changes.py")
GIT = ["git", "-c", "user.name=t", "-c", "user.email=t@example.invalid", "-c", "commit.gpgsign=false",
       "-c", "core.autocrlf=false"]


class PathRuleTests(unittest.TestCase):
    def assert_documentation(self, *paths):
        for path in paths:
            with self.subTest(path=path):
                self.assertTrue(cc.is_documentation(path))

    def assert_full_run(self, *paths):
        for path in paths:
            with self.subTest(path=path):
                self.assertFalse(cc.is_documentation(path))

    def test_code_directories_run_everything_markdown_included(self):
        for directory in ["src", "tests", "scripts", ".github"]:
            self.assert_full_run(f"{directory}/file.cs", f"{directory}/README.md", f"{directory}/a/b/NOTES.md",
                                 f"{directory}/docs/page.md")
        self.assert_full_run("SRC/README.md")

    def test_files_read_by_dotnet_tests_run_everything(self):
        self.assert_full_run("CHANGELOG.md", "mkdocs.yml", "docs/telemetry.md", "docs/language-reference.md")

    def test_files_read_by_dotnet_tests_still_exist(self):
        # A rename would leave a dead entry here and let the renamed file skip the tests that read it.
        self.assertEqual({"changelog.md", "mkdocs.yml", "docs/telemetry.md", "docs/language-reference.md"},
                         {path.lower() for path in cc.READ_BY_DOTNET_TESTS})
        tracked = subprocess.run(["git", "ls-files", "-z"], cwd=ROOT, check=True, capture_output=True,
                                 timeout=30).stdout.decode("utf-8").split("\0")
        for path in cc.READ_BY_DOTNET_TESTS:
            with self.subTest(path=path):
                self.assertIn(path, tracked)

    def test_file_types_discovered_across_the_checkout_run_everything(self):
        for directory in ["docs", "site", "overrides", "examples"]:
            self.assert_full_run(*(f"{directory}/{name}" for name in [
                "suite.e2e.yaml", "suite.E2E.YAML", "Directory.Build.rsp", "a.RSP", "a.csproj", "a.CsProj",
                "a.fsproj", "a.vbproj", "a.proj", "Directory.Build.props", "a.Targets", "NuGet.Config"]))

    def test_documentation_inputs(self):
        self.assert_documentation(
            "docs/ci-integration.md", "docs/assets/logo.svg", "docs/decisions/a.md", "docs/examples/plain.yaml",
            "site/index.html", "overrides/main.html", "site-publication-inputs.json", "requirements-docs.txt",
            "README.md", "CONTRIBUTING.md", "examples/reference/README.md", "tools/vscode-vouchfx/README.md")

    def test_documentation_matching_is_case_sensitive(self):
        self.assert_full_run("Docs/page.html", "SITE/index.html", "README.MD", "Requirements-Docs.txt")

    def test_anything_else_runs_everything(self):
        self.assert_full_run(
            "vouchfx.sln", "global.json", "LICENSE", ".editorconfig", "Directory.Packages.props", "ci/template.yml",
            "examples/app/Program.cs", "tools/vscode-vouchfx/package.json", "installer/build.sh", "docs",
            "docs-extra/a.html", "examples/site-publication-inputs.json", "examples/mkdocs.yml")


class ClassifyTests(unittest.TestCase):
    def classify(self, paths, event="pull_request"):
        with mock.patch.object(cc, "changed_paths", return_value=paths):
            return cc.classify(event, ".")

    def test_every_path_must_be_documentation(self):
        self.assertTrue(self.classify(["docs/a.md", "README.md"])[0])
        docs_only, reason = self.classify(["docs/a.md", "src/first.cs", "src/second.cs"])
        self.assertFalse(docs_only)
        self.assertIn("src/first.cs", reason)
        self.assertNotIn("second", reason)

    def test_empty_list_runs_everything(self):
        self.assertFalse(self.classify([])[0])

    def test_other_events_run_everything_without_asking_git(self):
        for event in ["push", "schedule", "workflow_dispatch", "pull_request_target", "", None]:
            with self.subTest(event=event), mock.patch.object(cc, "changed_paths") as changed:
                self.assertFalse(cc.classify(event, ".")[0])
                changed.assert_not_called()

    def test_reason_cannot_start_a_workflow_command(self):
        _, reason = self.classify(["src/a\n::set-output name=docs_only::true"])
        self.assertEqual(1, len(reason.splitlines()))

    def test_errors_run_everything(self):
        for error in [OSError("no git"), subprocess.CalledProcessError(128, "git"),
                      subprocess.TimeoutExpired("git", 1), UnicodeDecodeError("utf-8", b"\xff", 0, 1, "x"),
                      ValueError("parents")]:
            with self.subTest(error=type(error).__name__), \
                    mock.patch.object(cc, "changed_paths", side_effect=error):
                self.assertFalse(cc.classify("pull_request", ".")[0])

    def test_undecodable_path_runs_everything(self):
        with mock.patch.object(cc, "git", side_effect=[b"c p1 p2\n", b"docs/\xff.md\0"]):
            self.assertFalse(cc.classify("pull_request", ".")[0])

    def test_unwritable_output_still_exits_zero(self):
        with tempfile.TemporaryDirectory() as directory, redirect_stdout(io.StringIO()):
            for environment in [{}, {"GITHUB_OUTPUT": directory}]:
                with self.subTest(environment=environment), \
                        mock.patch.dict(os.environ, environment, clear=True):
                    self.assertEqual(0, cc.main())


class RealRepositoryTests(unittest.TestCase):
    """Run the script as the workflow does, in a repository whose HEAD is a merge commit."""

    def setUp(self):
        directory = tempfile.TemporaryDirectory(ignore_cleanup_errors=True)
        self.addCleanup(directory.cleanup)
        self.repo = Path(directory.name) / "repo"
        self.repo.mkdir()
        self.output = Path(directory.name) / "output"
        self.git("init", "-q", "-b", "main")
        self.write("src/moved.md", "a page long enough for Git to recognise a rename\n" * 5)
        self.write("docs/page.md", "one\n")
        self.commit("base")

    def git(self, *args):
        subprocess.run(GIT + list(args), cwd=self.repo, check=True, capture_output=True, timeout=30)

    def write(self, path, text):
        target = self.repo / path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_text(text, encoding="utf-8", newline="\n")

    def commit(self, message):
        self.git("add", "-A")
        self.git("commit", "-q", "-m", message)

    def merge(self, change):
        self.git("checkout", "-q", "-b", "topic")
        change()
        self.commit("topic")
        self.git("checkout", "-q", "main")
        # The base moves on after the branch was cut: its own changes are not the pull request's.
        self.write("examples/base.cs", "// base\n")
        self.commit("base moves on")
        self.git("merge", "-q", "--no-ff", "-m", "merge", "topic")

    def run_script(self, event="pull_request", cwd=None):
        self.output.write_text("", encoding="utf-8")
        environment = dict(os.environ, GITHUB_EVENT_NAME=event, GITHUB_OUTPUT=str(self.output))
        environment["GIT_CEILING_DIRECTORIES"] = str(self.repo.parent)
        completed = subprocess.run([sys.executable, "-B", str(SCRIPT)], cwd=cwd or self.repo, env=environment,
                                   capture_output=True, text=True, timeout=60)
        self.assertEqual(0, completed.returncode, completed.stderr)
        return self.output.read_text(encoding="utf-8"), completed.stdout

    def test_documentation_only_merge(self):
        self.merge(lambda: self.write("docs/žluťoučký page.md", "two\n"))
        self.assertEqual("docs_only=true\n", self.run_script()[0])
        for event in ["push", "schedule", "workflow_dispatch"]:
            with self.subTest(event=event):
                self.assertEqual("docs_only=false\n", self.run_script(event)[0])

    def test_mixed_merge_names_the_first_path_that_forced_a_full_run(self):
        def change():
            self.write("docs/page.md", "two\n")
            self.write("src/code.cs", "// code\n")
        self.merge(change)
        output, log = self.run_script()
        self.assertEqual("docs_only=false\n", output)
        self.assertIn("src/code.cs", log)

    def test_rename_from_src_to_docs_runs_everything(self):
        self.merge(lambda: self.git("mv", "src/moved.md", "docs/moved.md"))
        output, log = self.run_script()
        self.assertEqual("docs_only=false\n", output)
        self.assertIn("src/moved.md", log)

    def test_deleted_source_file_runs_everything(self):
        self.merge(lambda: self.git("rm", "-q", "src/moved.md"))
        self.assertEqual("docs_only=false\n", self.run_script()[0])

    def test_head_with_one_parent_runs_everything(self):
        self.write("docs/page.md", "two\n")
        self.commit("documentation, but not a merge commit")
        self.assertEqual("docs_only=false\n", self.run_script()[0])

    def test_merge_without_changes_runs_everything(self):
        self.git("checkout", "-q", "-b", "topic")
        self.git("commit", "-q", "--allow-empty", "-m", "empty")
        self.git("checkout", "-q", "main")
        self.git("merge", "-q", "--no-ff", "-m", "merge", "topic")
        self.assertEqual("docs_only=false\n", self.run_script()[0])

    def test_git_failure_runs_everything(self):
        outside = self.repo.parent / "not-a-repository"
        outside.mkdir()
        self.assertEqual("docs_only=false\n", self.run_script(cwd=outside)[0])


if __name__ == "__main__":
    unittest.main(verbosity=2)
