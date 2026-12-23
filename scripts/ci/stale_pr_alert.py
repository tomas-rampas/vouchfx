"""One alert issue for the pull requests that are stuck.

Used only by .github/workflows/stale-pr-alert.yml. An open, non-draft pull request that
targets `main` is listed when, for more than STALE_AFTER, it has had a failing required
check on its current head or has been behind `main`. The list lives in the body of one
open issue labelled `stale-pr-alert`: the script creates it, rewrites it on each run and
closes it when the list is empty. A pull request that cannot be read is logged, the run
fails, and the issue is not closed.

Selection and text are pure functions; GitHub is reached only through the client from
scheduled_run_alerts.py plus one GraphQL method, so the tests need no network. Which
checks are required is read from GitHub for each pull request, never listed here. Check
names come from pull requests and are untrusted: they reach the issue only inside a code
span. Nothing from a pull request is checked out or executed.

pr_auto_update.py reuses the read functions, so both scripts agree on what "failing" and
"behind" mean.
"""

import argparse
from datetime import datetime, timedelta, timezone
import json
import os
import subprocess
import sys
import time

# Isolated mode (`python3 -I`) leaves the script's directory off the path. Append it, so
# that a file here can never shadow the standard library.
sys.path.append(os.path.dirname(os.path.abspath(__file__)))
import scheduled_run_alerts as sra  # noqa: E402

BASE_BRANCH = "main"
LABEL = "stale-pr-alert"
TITLE = "Stale pull requests"
MARKER = "<!-- vouchfx-stale-pr-alert -->"
STALE_AFTER = timedelta(days=3)
# Pending, missing, skipped, neutral and stale are not failures. CheckRun conclusions and
# StatusContext states share this set.
FAILING = frozenset({"FAILURE", "TIMED_OUT", "CANCELLED", "ACTION_REQUIRED",
                     "STARTUP_FAILURE", "ERROR"})
MAX_REASON_LENGTH = 1000

PULL_REQUESTS_QUERY = """
query($owner: String!, $name: String!, $after: String) {
  repository(owner: $owner, name: $name) {
    pullRequests(states: OPEN, first: 100, after: $after,
                 orderBy: {field: CREATED_AT, direction: ASC}) {
      pageInfo { hasNextPage endCursor }
      nodes { id number isDraft isCrossRepository baseRefName author { __typename login } }
    }
  }
}"""

CHECKS_QUERY = """
query($owner: String!, $name: String!, $number: Int!, $after: String) {
  repository(owner: $owner, name: $name) {
    pullRequest(number: $number) {
      commits(last: 1) { nodes { commit {
        oid
        statusCheckRollup { contexts(first: 100, after: $after) {
          pageInfo { hasNextPage endCursor }
          nodes {
            __typename
            ... on CheckRun {
              name conclusion startedAt completedAt isRequired(pullRequestNumber: $number)
            }
            ... on StatusContext {
              context state createdAt isRequired(pullRequestNumber: $number)
            }
          }
        } }
      } } }
    }
  }
}"""


# --- Selection ---------------------------------------------------------------------

def normalise(node):
    """A CheckRun or StatusContext node as name, result, start time and finish time."""
    if node["__typename"] == "StatusContext":
        return {"name": node["context"], "result": node["state"],
                "started": node["createdAt"], "finished": node["createdAt"]}
    return {"name": node["name"], "result": node["conclusion"], "started": node["startedAt"],
            "finished": node["completedAt"] or node["startedAt"]}


def failing_required(nodes):
    """Failing required checks, by name. Only the newest result of each name counts.

    A re-run can leave the superseded result in the list. A check that has not started has
    no start time and is newer than any that has.
    """
    newest = {}
    for check in (normalise(n) for n in nodes if n["isRequired"]):
        rank = (check["started"] is None, check["started"] or "")
        if check["name"] not in newest or rank >= newest[check["name"]][0]:
            newest[check["name"]] = (rank, check)
    return [check for _, (_, check) in sorted(newest.items()) if check["result"] in FAILING]


def stale_entry(pull, now):
    """`{number, days, reason}` when the pull request belongs on the list, else None.

    `pull` has `number`, `draft`, `failing` (from `failing_required`) and `behind_since`
    (a datetime, or None when up to date). When both conditions have lasted long enough,
    the failing checks are the reason.
    """
    if pull["draft"]:
        return None
    candidates = []
    finished = [sra.parse_time(c["finished"]) for c in pull["failing"] if c["finished"]]
    if finished:
        names = ", ".join(c["name"] for c in pull["failing"])
        candidates.append((f"failing: {names}", min(finished)))
    if pull["behind_since"]:
        candidates.append(("behind", pull["behind_since"]))
    for reason, since in candidates:
        if now - since > STALE_AFTER:
            return {"number": pull["number"], "days": (now - since).days, "reason": reason}
    return None


def entry_line(entry):
    return (f"#{int(entry['number'])}: {int(entry['days'])} days, "
            f"{sra.inline_code(entry['reason'], MAX_REASON_LENGTH)}")


def issue_body(entries):
    return "\n".join([
        MARKER,
        "These open pull requests have had a failing required check, or have been behind "
        f"`{BASE_BRANCH}`, for more than {STALE_AFTER.days} days. `stale-pr-alert.yml` rewrites "
        "this list every day and closes the issue when the list is empty. `CONTRIBUTING.md` "
        "says what to do about each reason.", "",
        *(f"- {entry_line(e)}" for e in entries)])


# --- GitHub access -----------------------------------------------------------------

class Gh(sra.Gh):
    """The scheduled-run alert client plus read-only GraphQL."""

    def graphql(self, query, variables):
        command = ["gh", "api", "graphql", "--input", "-"]
        data = json.dumps({"query": query, "variables": variables})
        for attempt in range(2):
            result = subprocess.run(command, input=data, capture_output=True, text=True,
                                    encoding="utf-8", timeout=60)
            if not result.returncode:       # gh also fails when the reply carries errors
                return json.loads(result.stdout)["data"]
            if attempt == 0:
                time.sleep(sra.RETRY_DELAY_SECONDS)
        raise sra.GhError(f"gh api graphql failed ({result.returncode}): {result.stderr.strip()}",
                          result.stderr)


def repository_variables(client):
    owner, name = client.repo.split("/")
    return {"owner": owner, "name": name}


def open_pull_requests(client):
    """Every open pull request, lowest number first."""
    pulls, after = [], None
    while True:
        data = client.graphql(PULL_REQUESTS_QUERY, {**repository_variables(client), "after": after})
        page = data["repository"]["pullRequests"]
        pulls += page["nodes"]
        if not page["pageInfo"]["hasNextPage"]:
            return sorted(pulls, key=lambda p: p["number"])
        after = page["pageInfo"]["endCursor"]


def head_and_failing(client, number):
    """The head commit, its failing required checks, and whether any required check has a result.

    Pending and skipped checks count as a result; only the auto-update reads the last value.
    """
    nodes, after = [], None
    while True:
        data = client.graphql(CHECKS_QUERY, {**repository_variables(client), "number": number,
                                             "after": after})
        commit = data["repository"]["pullRequest"]["commits"]["nodes"][0]["commit"]
        rollup = commit["statusCheckRollup"]
        if rollup is None:                  # no check has reported yet
            return commit["oid"], [], False
        nodes += rollup["contexts"]["nodes"]
        if not rollup["contexts"]["pageInfo"]["hasNextPage"]:
            return commit["oid"], failing_required(nodes), any(n["isRequired"] for n in nodes)
        after = rollup["contexts"]["pageInfo"]["endCursor"]


def behind_by(client, head):
    return client.get(f"compare/{BASE_BRANCH}...{head}", per_page=1)["behind_by"]


def behind_since(client, head):
    """Committer date of the oldest `main` commit the head lacks, or None when up to date."""
    if not behind_by(client, head):
        return None
    # The reverse comparison lists the missing commits, oldest first.
    missing = client.get(f"compare/{head}...{BASE_BRANCH}", per_page=100)["commits"]
    return min(sra.parse_time(c["commit"]["committer"]["date"]) for c in missing)


def stale_entries(client, now):
    """The entries for the list, and the number of pull requests that could not be read."""
    entries, unreadable = [], 0
    for node in open_pull_requests(client):
        if node["isDraft"] or node["baseRefName"] != BASE_BRANCH:
            continue
        number = node["number"]
        try:
            head, failing, _ = head_and_failing(client, number)
            entry = stale_entry({"number": number, "draft": False, "failing": failing,
                                 "behind_since": behind_since(client, head)}, now)
        except (sra.GhError, subprocess.TimeoutExpired) as error:
            unreadable += 1
            text = sra.inline_code(error, 500)[1:-1].replace("##[", "## [")
            print(f"PR #{int(number)}: could not be read ({text})")
            continue
        if entry:
            entries.append(entry)
    return entries, unreadable


def has_label(issue):
    return any(label["name"] == LABEL for label in issue.get("labels", []))


def open_alert_issues(gh):
    """Open alert issues, oldest first: written by the Actions bot, and labelled or marked.

    The marker finds an issue that lost its label, so it is relabelled, not duplicated.
    """
    return sorted((i for i in gh.open_issues()
                   if "pull_request" not in i and sra.is_bot(i.get("user"))
                   and (has_label(i) or (i.get("body") or "").startswith(MARKER))),
                  key=lambda i: i["number"])


def close(gh, number, comment, reason):
    gh.write("POST", f"issues/{number}/comments", {"body": comment})
    gh.write("PATCH", f"issues/{number}", {"state": "closed", "state_reason": reason})


def apply(gh, entries, complete=True):
    """Make the one alert issue match the list. Returns the step taken.

    An empty list closes the issue only when it is `complete`: every pull request was read.
    """
    existing = open_alert_issues(gh)
    if not entries:
        if not complete:
            return "none"
        for issue in existing:
            close(gh, issue["number"], "No open pull request is stale any more. Closing this issue.",
                  "completed")
        return "close" if existing else "none"
    if not existing:
        gh.create_assigned({"title": TITLE, "body": issue_body(entries), "labels": [LABEL]})
        return "create"
    keep, *extras = existing
    gh.write("PATCH", f"issues/{keep['number']}", {"body": issue_body(entries)})
    if not has_label(keep):
        gh.write("POST", f"issues/{keep['number']}/labels", {"labels": [LABEL]})
    for issue in extras:
        close(gh, issue["number"], f"Duplicate of #{keep['number']}, which stays up to date.",
              "not_planned")
    return "update"


def run(gh, now):
    entries, unreadable = stale_entries(gh, now)
    for entry in entries:
        print(entry_line(entry))
    print(f"{len(entries)} stale pull request(s): {apply(gh, entries, complete=not unreadable)}")
    if unreadable:
        print(f"::error::{unreadable} pull request(s) could not be read; see the log.")
    return 1 if unreadable else 0


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--dry-run", action="store_true", help="print writes instead of calling them")
    args = parser.parse_args(argv)
    gh = Gh(os.environ["GITHUB_REPOSITORY"], dry_run=args.dry_run,
            owner=os.environ.get("GITHUB_REPOSITORY_OWNER"))
    return run(gh, datetime.now(timezone.utc))


if __name__ == "__main__":
    sys.exit(main())
