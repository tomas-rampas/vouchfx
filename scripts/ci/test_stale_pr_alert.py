"""Stale pull request alert: selection, the single issue, and the workflow's contract.

No GitHub access: the client logic runs against an in-memory API.
"""

from datetime import datetime, timedelta, timezone
import json
import re
import subprocess
import unittest
from unittest import mock

from docker_ci_support import ROOT, workflow
import scheduled_run_alerts as sra
import stale_pr_alert as spa

REPO = "example/repo"
NOW = datetime(2026, 12, 23, 7, 41, tzinfo=timezone.utc)
BOT = {"login": sra.BOT_LOGIN, "type": "Bot"}


def ago(days):
    return sra.iso_time(NOW - timedelta(days=days))


def check_run(name="Build", conclusion="FAILURE", days=4, required=True, **extra):
    """A check run without a creation id, unless `databaseId` is given."""
    return {"__typename": "CheckRun", "databaseId": None, "name": name, "conclusion": conclusion,
            "startedAt": ago(days), "completedAt": ago(days), "isRequired": required, **extra}


def status(context="ci/legacy", state="FAILURE", days=4, required=True):
    return {"__typename": "StatusContext", "context": context, "state": state,
            "createdAt": ago(days), "isRequired": required}


def pull(number, checks=(), behind_days=(), draft=False, fork=False, base="main",
         author=("User", "someone")):
    """`behind_days` holds the age of each `main` commit that the head lacks, oldest first."""
    return {"number": number, "checks": list(checks), "behind_days": list(behind_days),
            "node": {"id": f"PR_{number}", "number": number, "isDraft": draft,
                     "isCrossRepository": fork, "baseRefName": base,
                     "author": {"__typename": author[0], "login": author[1]}}}


def head_of(number):
    return f"{number:040x}"


class FakeReads:
    """GraphQL and compare replies for a list of `pull(...)`, served in small pages."""

    PAGE = 2

    def __init__(self, pulls):
        self.pulls = {p["number"]: p for p in pulls}

    def _page(self, items, after):
        start = int(after or 0)
        end = start + self.PAGE
        return {"nodes": items[start:end],
                "pageInfo": {"hasNextPage": end < len(items), "endCursor": str(end)}}

    def graphql_reply(self, query, variables):
        if query == spa.PULL_REQUESTS_QUERY:
            nodes = [p["node"] for p in self.pulls.values()]
            return {"repository": {"pullRequests": self._page(nodes, variables["after"])}}
        assert query == spa.CHECKS_QUERY, query
        checks = self.pulls[variables["number"]]["checks"]
        rollup = {"contexts": self._page(checks, variables["after"])} if checks else None
        commit = {"oid": head_of(variables["number"]), "statusCheckRollup": rollup}
        return {"repository": {"pullRequest": {"commits": {"nodes": [{"commit": commit}]}}}}

    def compare_reply(self, path):
        base, head = re.fullmatch(r"compare/(.+)\.\.\.(.+)", path).groups()
        reverse = head == "main"
        days = self.pulls[int(base if reverse else head, 16)]["behind_days"]
        if not reverse:
            return {"behind_by": len(days), "commits": []}
        return {"behind_by": 1, "commits": [{"commit": {"committer": {"date": ago(d)}}} for d in days]}


class FakeGh(spa.Gh):
    def __init__(self, pulls=(), issues=()):
        super().__init__(REPO, owner="example")
        self.reads = FakeReads(pulls)
        self.issues = [dict(i) for i in issues]
        self.writes = []

    def graphql(self, query, variables):
        return self.reads.graphql_reply(query, variables)

    def _call(self, method, path, params=None, payload=None):
        if method == "GET" and path == "issues":
            return [i for i in self.issues if i["state"] == params["state"]] if params["page"] == 1 else []
        if method == "GET":
            return self.reads.compare_reply(path)
        self.writes.append((method, path, payload))
        if (method, path) == ("POST", "issues"):
            self.issues.append(issue(900, body=payload["body"], labels=payload["labels"]))
            return {"number": 900}
        target = next(i for i in self.issues if i["number"] == int(path.split("/")[1]))
        if method == "PATCH":
            target.update(payload)
        elif path.endswith("/labels"):
            target["labels"] = [{"name": name} for name in payload["labels"]]
        return {}

    def open_numbers(self):
        return [i["number"] for i in self.issues if i["state"] == "open"]


def issue(number, body=spa.MARKER + "\nold list", labels=(spa.LABEL,), user=BOT, **extra):
    return {"number": number, "state": "open", "body": body, "user": dict(user),
            "labels": [{"name": name} for name in labels], **extra}


def run(gh):
    with mock.patch("builtins.print"):
        return spa.run(gh, NOW)


class SelectionTests(unittest.TestCase):
    def entries(self, *pulls):
        entries, unreadable = spa.stale_entries(FakeGh(pulls), NOW)
        self.assertEqual([], unreadable)
        return entries

    def test_failing_4_days_is_listed(self):
        self.assertEqual([{"number": 7, "days": 4, "reason": "failing: Build"}],
                         self.entries(pull(7, [check_run()])))

    def test_failing_2_days_is_not_listed(self):
        self.assertEqual([], self.entries(pull(7, [check_run(days=2)])))

    def test_behind_4_days_and_green_is_listed_as_behind(self):
        green = [check_run(conclusion="SUCCESS")]
        self.assertEqual([{"number": 7, "days": 4, "reason": "behind"}],
                         self.entries(pull(7, green, behind_days=[4, 1])))

    def test_draft_is_not_listed(self):
        self.assertEqual([], self.entries(pull(7, [check_run()], behind_days=[9], draft=True)))
        self.assertIsNone(spa.stale_entry({"number": 7, "draft": True, "failing": [],
                                           "behind_since": NOW - timedelta(days=9)}, NOW))

    def test_conflicted_automatic_rebase_behind_more_than_3_days_is_listed_as_behind(self):
        # The refused update left the branch as it was: green, on an old base.
        green = [check_run(conclusion="SUCCESS", days=6)]
        self.assertEqual([{"number": 12, "days": 5, "reason": "behind"}],
                         self.entries(pull(12, green, behind_days=[5, 4, 0])))

    def test_failing_and_behind_is_listed_once_with_the_failing_reason(self):
        self.assertEqual([{"number": 7, "days": 4, "reason": "failing: Build"}],
                         self.entries(pull(7, [check_run()], behind_days=[8])))

    def test_recent_failure_does_not_hide_a_long_time_behind(self):
        self.assertEqual([{"number": 7, "days": 8, "reason": "behind"}],
                         self.entries(pull(7, [check_run(days=1)], behind_days=[8])))

    def test_exactly_3_days_is_not_listed(self):
        self.assertEqual([], self.entries(pull(7, [check_run(days=3)], behind_days=[3])))

    def test_3_days_and_1_second_is_listed_and_exactly_3_days_is_not(self):
        def failed(number, age):
            when = sra.iso_time(NOW - age)
            return pull(number, [check_run(startedAt=when, completedAt=when)])

        self.assertEqual([{"number": 7, "days": 3, "reason": "failing: Build"}],
                         self.entries(failed(7, timedelta(days=3, seconds=1)),
                                      failed(8, timedelta(days=3))))

    def test_a_pull_request_with_another_base_is_not_listed(self):
        self.assertEqual([], self.entries(pull(7, [check_run()], behind_days=[9], base="feature")))

    def test_age_counts_from_the_earliest_failure_and_names_every_failing_check(self):
        checks = [check_run("Windows", days=1), check_run("Build", days=6), status(days=5)]
        self.assertEqual([{"number": 7, "days": 6, "reason": "failing: Build, Windows, ci/legacy"}],
                         self.entries(pull(7, checks)))

    def test_every_page_of_pull_requests_is_read(self):
        self.assertEqual([1, 2, 3, 4, 5],
                         [e["number"] for e in self.entries(*(pull(n, [check_run()]) for n in range(5, 0, -1)))])


class FailingRequiredTests(unittest.TestCase):
    def names(self, *nodes):
        return [c["name"] for c in spa.failing_required(nodes)]

    def test_failing_results_of_both_node_types(self):
        for result in ("FAILURE", "TIMED_OUT", "CANCELLED", "ACTION_REQUIRED", "STARTUP_FAILURE"):
            self.assertEqual(["Build"], self.names(check_run(conclusion=result)), result)
        for state in ("FAILURE", "ERROR"):
            self.assertEqual(["ci/legacy"], self.names(status(state=state)), state)

    def test_passing_pending_and_optional_checks_are_not_failing(self):
        for result in ("SUCCESS", "SKIPPED", "NEUTRAL", None):
            self.assertEqual([], self.names(check_run(conclusion=result)), result)
        for state in ("SUCCESS", "PENDING", "EXPECTED"):
            self.assertEqual([], self.names(status(state=state)), state)
        self.assertEqual([], self.names(check_run(required=False), status(required=False)))

    def test_only_the_newest_result_of_a_name_counts(self):
        old, new = check_run(days=5), check_run(conclusion="SUCCESS", days=1)
        self.assertEqual([], self.names(old, new))
        self.assertEqual([], self.names(new, old))
        queued = check_run(conclusion=None, startedAt=None, completedAt=None)
        self.assertEqual([], self.names(queued, old))
        self.assertEqual(["Build"], self.names(check_run(conclusion="SUCCESS", days=5), check_run(days=1)))

    def assert_failing(self, expected, *nodes):
        """The answer does not depend on the order in which GitHub lists the results."""
        self.assertEqual(expected, self.names(*nodes))
        self.assertEqual(expected, self.names(*reversed(nodes)))

    def timed(self, number, conclusion, started=None, finished=None):
        """A check run with a creation id; times are given as of one day, `HH:MM:SS`."""
        at = [t and f"2026-12-22T{t}Z" for t in (started, finished)]
        return check_run(conclusion=conclusion, databaseId=number, startedAt=at[0], completedAt=at[1])

    def test_an_older_run_cancelled_after_its_replacement_started_does_not_count(self):
        cancelled = self.timed(1, "CANCELLED", finished="12:01:00")
        passed = self.timed(2, "SUCCESS", "12:00:30", "12:02:00")
        self.assert_failing([], cancelled, passed)
        running = self.timed(2, None, "12:00:30")
        self.assert_failing([], cancelled, running)

    def test_one_missing_id_sends_the_whole_group_to_the_time_order(self):
        self.assert_failing([], self.timed(5, "FAILURE", "11:55:00", "12:00:00"),
                            self.timed(None, "SUCCESS", "12:05:00", "12:10:00"))

    def test_ids_are_compared_as_numbers(self):
        self.assert_failing([], self.timed(9, "FAILURE", "11:55:00", "12:00:00"),
                            self.timed(10, "SUCCESS", "12:05:00", "12:10:00"))

    def test_a_running_re_run_supersedes_an_old_failure(self):
        self.assert_failing([], self.timed(1, "FAILURE", "11:55:00", "12:00:00"),
                            self.timed(2, None, "12:05:00"))

    def test_a_later_failing_run_supersedes_an_old_success(self):
        self.assert_failing(["Build"], self.timed(1, "SUCCESS", "11:55:00", "12:00:00"),
                            self.timed(2, "FAILURE", "12:05:00", "12:10:00"))

    def test_a_run_cancelled_before_it_started_with_no_later_run_is_failing(self):
        cancelled = self.timed(2, "CANCELLED", finished="12:01:00")
        self.assert_failing(["Build"], cancelled)
        self.assert_failing(["Build"], self.timed(1, "SUCCESS", "11:55:00", "12:00:00"), cancelled)

    def test_the_query_asks_for_the_creation_id_of_a_check_run(self):
        self.assertRegex(spa.CHECKS_QUERY, r"\.\.\. on CheckRun \{\s+databaseId ")

    def test_without_an_id_a_run_cancelled_before_it_started_is_ranked_by_its_completion(self):
        cancelled = check_run(conclusion="CANCELLED", days=5, startedAt=None)
        passed = check_run(conclusion="SUCCESS", days=1)
        self.assertEqual([], self.names(cancelled, passed))
        self.assertEqual([], self.names(passed, cancelled))
        later = check_run(conclusion="CANCELLED", days=0, startedAt=None)
        self.assertEqual(["Build"], self.names(later, passed))
        queued = check_run(conclusion=None, startedAt=None, completedAt=None)
        self.assertEqual([], self.names(queued, later))
        self.assertEqual([], self.names(later, queued))

    def test_a_check_run_and_a_status_of_one_name_must_both_pass(self):
        for failed, passed in ((check_run("x", days=5), status("x", state="SUCCESS", days=1)),
                               (status("x", days=5), check_run("x", conclusion="SUCCESS", days=1))):
            self.assertEqual(["x"], self.names(failed, passed))
            self.assertEqual(["x"], self.names(passed, failed))

    def test_a_name_failing_as_both_types_is_reported_once_with_the_older_failure(self):
        for nodes in ((check_run("x", days=1), status("x", days=6)),
                      (status("x", days=1), check_run("x", days=6))):
            (only,) = spa.failing_required(nodes)
            self.assertEqual(("x", ago(6)), (only["name"], only["finished"]))


class IssueTests(unittest.TestCase):
    def test_empty_list_closes_the_issue(self):
        gh = FakeGh([pull(7)], [issue(50)])
        self.assertEqual(0, run(gh))
        self.assertEqual([], gh.open_numbers())
        self.assertEqual(("PATCH", "issues/50", {"state": "closed", "state_reason": "completed"}),
                         gh.writes[-1])

    def test_empty_list_without_an_issue_writes_nothing(self):
        gh = FakeGh([pull(7)])
        run(gh)
        self.assertEqual([], gh.writes)

    def test_existing_open_alert_issue_is_updated_not_duplicated(self):
        gh = FakeGh([pull(7, [check_run()])], [issue(50)])
        run(gh)
        self.assertEqual([("PATCH", "issues/50")], [w[:2] for w in gh.writes])
        self.assertIn("- #7: 4 days, `failing: Build`", gh.issues[0]["body"])
        self.assertEqual([50], gh.open_numbers())

    def test_an_unreadable_pull_request_fails_the_run_but_the_others_are_listed(self):
        class OneMissing(FakeGh):
            def _call(self, method, path, params=None, payload=None):
                if method == "GET" and path.startswith("compare/") and head_of(7) in path:
                    raise sra.GhError("gh api failed:\n::error::x (HTTP 404)", "(HTTP 404)")
                return super()._call(method, path, params, payload)

        gh = OneMissing([pull(7, behind_days=[4]), pull(8, behind_days=[4])], [issue(50)])
        with mock.patch("builtins.print") as printed:
            self.assertEqual(1, spa.run(gh, NOW))
        self.assertIn("- #8: 4 days, `behind`", gh.issues[0]["body"])
        self.assertIn(mock.call("PR #7: could not be read (gh api failed: ::error::x (HTTP 404))"),
                      printed.call_args_list)

        # Nothing readable qualifies: the issue stays open and says the list is incomplete.
        gh = OneMissing([pull(7, behind_days=[4])], [issue(50)])
        self.assertEqual(1, run(gh))
        self.assertEqual([("PATCH", "issues/50")], [w[:2] for w in gh.writes])
        self.assertEqual([50], gh.open_numbers())
        self.assertIn(spa.incomplete_note([7]), gh.issues[0]["body"].splitlines())

    def test_the_issue_names_every_unreadable_pull_request(self):
        class TwoMissing(FakeGh):
            def _call(self, method, path, params=None, payload=None):
                if method == "GET" and path.startswith("compare/") \
                        and (head_of(7) in path or head_of(9) in path):
                    raise sra.GhError("gh api failed (HTTP 404)", "(HTTP 404)")
                return super()._call(method, path, params, payload)

        pulls = [pull(n, behind_days=[4]) for n in (7, 8, 9)]
        for existing in ([issue(50)], []):          # updated, or newly created
            gh = TwoMissing(pulls, existing)
            self.assertEqual(1, run(gh))
            lines = gh.writes[0][2]["body"].splitlines()
            self.assertIn("**Incomplete list:** #7, #9 could not be read on the last run, so this "
                          "list may be missing pull requests. See the workflow log.", lines)
            self.assertIn("- #8: 4 days, `behind`", lines)

    def test_unreadable_pull_requests_alone_do_not_create_an_issue(self):
        gh = FakeGh()
        self.assertEqual("none", spa.apply(gh, [], [7]))
        self.assertEqual([], gh.writes)

    def test_a_complete_list_carries_no_incomplete_note(self):
        gh = FakeGh([pull(7, behind_days=[4])])
        run(gh)
        self.assertNotIn("Incomplete", gh.writes[0][2]["body"])

    def test_issue_is_created_once_with_the_label(self):
        gh = FakeGh([pull(7, behind_days=[4])])
        run(gh)
        run(gh)
        self.assertEqual([("POST", "issues"), ("PATCH", "issues/900")], [w[:2] for w in gh.writes])
        self.assertEqual([spa.LABEL], gh.writes[0][2]["labels"])
        self.assertIn("- #7: 4 days, `behind`", gh.writes[0][2]["body"])

    def test_an_issue_that_lost_its_label_is_relabelled(self):
        gh = FakeGh([pull(7, behind_days=[4])], [issue(50, labels=())])
        run(gh)
        self.assertEqual([("PATCH", "issues/50"), ("POST", "issues/50/labels")], [w[:2] for w in gh.writes])

    def test_a_second_open_alert_issue_is_closed(self):
        gh = FakeGh([pull(7, behind_days=[4])], [issue(60), issue(50)])
        run(gh)
        self.assertEqual([50], gh.open_numbers())

    def test_issues_of_other_authors_and_pull_requests_are_left_alone(self):
        person = {"login": "someone", "type": "User"}
        gh = FakeGh([pull(7)], [issue(50, user=person), issue(51, pull_request={}),
                                issue(52, body="other", labels=())])
        run(gh)
        self.assertEqual([], gh.writes)

    def test_check_names_cannot_add_markup(self):
        hostile = "x`@everyone\n- #1: [y](http://e)"
        body = spa.issue_body([{"number": 7, "days": 4, "reason": f"failing: {hostile}"}])
        self.assertEqual(1, len([line for line in body.splitlines() if line.startswith("- #")]))
        self.assertNotIn("@", re.sub(r"`[^`]*`", "", body))


class GraphqlTests(unittest.TestCase):
    def call(self, *results):
        replies = [subprocess.CompletedProcess([], code, out, "boom") for code, out in results]
        with mock.patch.object(spa.subprocess, "run", side_effect=replies) as called, \
                mock.patch.object(spa.time, "sleep"):
            try:
                return called, spa.Gh(REPO).graphql("query", {"number": 1})
            except SystemExit as error:
                return called, error

    def test_query_travels_on_stdin(self):
        called, data = self.call((0, '{"data": {"a": 1}}'))
        self.assertEqual({"a": 1}, data)
        self.assertEqual(["gh", "api", "graphql", "--input", "-"], called.call_args.args[0])
        self.assertEqual({"query": "query", "variables": {"number": 1}},
                         json.loads(called.call_args.kwargs["input"]))

    def test_a_second_failure_fails_the_job(self):
        called, error = self.call((1, ""), (1, ""))
        self.assertIsInstance(error, SystemExit)
        self.assertEqual(2, called.call_count)


class WorkflowContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.path = ROOT / ".github/workflows/stale-pr-alert.yml"
        cls.data = workflow(cls.path)
        cls.job = cls.data["jobs"]["alert"]

    def test_triggers_are_a_daily_schedule_and_manual_dispatch(self):
        self.assertEqual({"schedule", "workflow_dispatch"}, set(self.data["on"]))
        (entry,) = self.data["on"]["schedule"]
        self.assertRegex(entry["cron"], r"^\d{1,2} \d{1,2} \* \* \*$")

    def test_issues_is_the_only_write_permission(self):
        self.assertEqual({"contents": "read", "pull-requests": "read", "checks": "read",
                          "statuses": "read", "issues": "write"}, self.data["permissions"])
        self.assertEqual({"alert"}, set(self.data["jobs"]))
        self.assertNotIn("permissions", self.job)

    def test_a_running_alert_is_not_cancelled(self):
        self.assertEqual({"group": "stale-pr-alert", "cancel-in-progress": False},
                         self.data["concurrency"])

    def test_runs_the_script_from_main_only(self):
        self.assertEqual("github.ref == 'refs/heads/main'", self.job["if"])
        checkout, script = self.job["steps"]
        self.assertRegex(checkout["uses"], r"^actions/checkout@[0-9a-f]{40}$")
        self.assertEqual({"persist-credentials": False}, checkout["with"])
        self.assertEqual({"GH_TOKEN": "${{ github.token }}"}, script["env"])
        self.assertEqual("python3 -I -B scripts/ci/stale_pr_alert.py", script["run"])


if __name__ == "__main__":
    unittest.main()
