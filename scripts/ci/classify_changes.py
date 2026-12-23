"""Decide whether a pull request changes documentation only, so the .NET jobs may be skipped.

Writes `docs_only=true` or `docs_only=false` to GITHUB_OUTPUT. The answer is `true` only for a
`pull_request` run in which every changed path is a documentation input. Any other event, any
error and an empty list give `false`, which skips no job under this rule. The exit code
is always 0.

HEAD is the pull request's merge commit, so its diff against the first parent is the change.
"""

from fnmatch import fnmatchcase
import os
import subprocess


# Always a full run, Markdown included.
CODE_DIRECTORIES = ("src/", "tests/", "scripts/", ".github/")

# Documentation that the .NET tests read. Skipping the tests for these would let a pull request
# merge green and turn `main` red on the next push. NOTHING detects a new reader automatically:
# when a .NET test starts reading another documentation file, add the file here by hand.
READ_BY_DOTNET_TESTS = (
    "CHANGELOG.md",                # HostProviderAdmissionTests
    "mkdocs.yml",                  # LanguageReferenceLinkTests
    "docs/telemetry.md",           # TelemetryDisclosureTests
    "docs/language-reference.md",  # LanguageReferenceLinkTests, LanguageReferenceGoldenTests
)

# File types the .NET tests discover across the whole checkout, `docs/` included
# (EmittedCodeBaselineTests, AspireAuditSuppressionGuardTests, OutOfSolutionProjectAuditGuardTests).
DISCOVERED_BY_DOTNET_TESTS = ("*.e2e.yaml", "*.rsp", "*.*proj", "*.props", "*.targets", "nuget.config")

DOCUMENTATION_DIRECTORIES = ("docs/", "site/", "overrides/")
DOCUMENTATION_FILES = ("site-publication-inputs.json", "requirements-docs.txt")


def is_documentation(path):
    # The rules that force a full run ignore case and come first; the rules that allow a skip
    # are case-sensitive. Each is the safe direction.
    lowered = path.lower()
    name = lowered.rsplit("/", 1)[-1]
    if lowered.startswith(CODE_DIRECTORIES):
        return False
    if lowered in {item.lower() for item in READ_BY_DOTNET_TESTS}:
        return False
    if any(fnmatchcase(name, pattern) for pattern in DISCOVERED_BY_DOTNET_TESTS):
        return False
    return path.startswith(DOCUMENTATION_DIRECTORIES) or path in DOCUMENTATION_FILES or path.endswith(".md")


def git(repo, *args):
    return subprocess.run(["git", *args], cwd=repo, check=True, stdout=subprocess.PIPE, timeout=60).stdout


def changed_paths(repo):
    parents = git(repo, "rev-list", "--parents", "-n", "1", "HEAD").split()[1:]
    if len(parents) != 2:
        raise ValueError(f"HEAD has {len(parents)} parent(s), not the two of a merge commit")
    # --no-renames lists both sides of a rename, so a move out of src/ is not documentation-only.
    listing = git(repo, "diff", "--name-only", "--no-renames", "-z", "HEAD^1", "HEAD")
    return [path for path in listing.decode("utf-8").split("\0") if path]


def classify(event, repo):
    """Return (docs_only, reason)."""
    if event != "pull_request":
        return False, f"event {event!a} skips no job under this rule"
    try:
        paths = changed_paths(repo)
    except (OSError, subprocess.SubprocessError, ValueError) as error:  # UnicodeDecodeError is a ValueError
        return False, f"the changed files could not be read: {error!a}"
    if not paths:
        return False, "the list of changed files is empty"
    for path in paths:
        if not is_documentation(path):
            # !a keeps a newline in a file name from starting a workflow command in the log.
            return False, f"{path!a} is not a documentation-only input"
    return True, f"all {len(paths)} changed file(s) are documentation inputs"


def main():
    docs_only, reason = classify(os.environ.get("GITHUB_EVENT_NAME"), os.getcwd())
    value = "true" if docs_only else "false"
    print(f"docs_only={value}: {reason}", flush=True)
    try:
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8", newline="\n") as output:
            output.write(f"docs_only={value}\n")
    except (KeyError, OSError) as error:
        # An empty output skips no job under this rule, so this must not fail the job.
        print(f"GITHUB_OUTPUT could not be written: {error!a}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
