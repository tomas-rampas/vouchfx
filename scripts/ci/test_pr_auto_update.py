"""Pull request auto-update: selection, the token's handling and the workflow's contract.

No GitHub access: the logic runs against an in-memory API, and the HTTP layer against a
server on the loopback interface.
"""

import http.server
import io
import json
import os
import re
import threading
import unittest
from unittest import mock
import urllib.error
import urllib.parse

from docker_ci_support import ROOT, workflow
import pr_auto_update as pau
import stale_pr_alert as spa
from test_stale_pr_alert import FakeReads, ago, check_run, head_of, pull

REPO = "example/repo"
TOKEN = "github_pat_EXAMPLE123"
READ_TOKEN = "ghs_123_eyJh.eyJp-c3_M.c2ln"      # the shape of the workflow's own token
GREEN = [check_run(conclusion="SUCCESS")]
DEPENDABOT = ("Bot", "dependabot")
# What GitHub sends, with HTTP 200, for an exhausted limit and for a secondary one.
PRIMARY_RATE_LIMIT = {"type": "RATE_LIMIT", "code": "graphql_rate_limit",
                      "message": "API rate limit already exceeded for user ID 1."}
SECONDARY_RATE_LIMIT_MESSAGE = "You have exceeded a secondary rate limit"


class FakeApi(pau.Api):
    """The real `Api` over in-memory replies: only `_send` is replaced."""

    def __init__(self, pulls, conflicts=(), timeouts=()):
        super().__init__(REPO, TOKEN, READ_TOKEN)
        self.reads, self.conflicts, self.timeouts = FakeReads(pulls), conflicts, timeouts
        self.rebased, self.comments = [], []
        self.thread = {}            # pull request number -> its comments
        self.head_age = 2           # days since every head commit
        self.failures = {}          # pull request number -> what its write raises or returns
        self.unreadable = ()        # pull requests whose comparison answers 404

    def _send(self, method, path, payload=None, write=False):
        if path == "graphql" and payload["query"] == pau.UPDATE_MUTATION:
            variables = payload["variables"]
            number = int(variables["id"].removeprefix("PR_"))
            if number in self.failures:
                failure = self.failures[number]
                if isinstance(failure, pau.ApiError):
                    raise failure
                return failure
            if number in self.timeouts:         # what `_send` raises for a lost reply
                raise pau.ApiError("POST graphql failed: TimeoutError")
            if number in self.conflicts:
                return {"data": {"updatePullRequestBranch": None},
                        "errors": [{"type": "UNPROCESSABLE", "message": "merge conflict\nbetween base and head"}]}
            self.rebased.append((number, variables["head"]))
            return {"data": {"updatePullRequestBranch": {"pullRequest": {"number": number}}}}
        if path == "graphql":
            return {"data": self.reads.graphql_reply(payload["query"], payload["variables"])}
        route, _, query = path.removeprefix(f"repos/{REPO}/").partition("?")
        if method == "GET" and route.startswith("commits/"):
            return {"commit": {"committer": {"date": ago(self.head_age)}}}
        if method == "GET" and route.startswith("compare/"):
            if any(head_of(n) in route for n in self.unreadable):
                raise pau.ApiError(f"GET {route} failed: HTTP 404", refused=True)
            return self.reads.compare_reply(route)
        number = int(re.fullmatch(r"issues/(\d+)/comments", route).group(1))
        if method == "GET":
            params = urllib.parse.parse_qs(query)
            size, page = int(params["per_page"][0]), int(params["page"][0])
            return self.thread.get(number, [])[(page - 1) * size:page * size]
        self.comments.append((number, payload["body"]))
        self.thread.setdefault(number, []).append({"body": payload["body"], "created_at": ago(0), "author_association": "OWNER"})
        return {}


class RunTests(unittest.TestCase):
    def go(self, *pulls, conflicts=(), timeouts=()):
        api = FakeApi(pulls, conflicts, timeouts)
        with mock.patch("sys.stdout", io.StringIO()) as output:
            self.assertEqual(0, pau.run(api))
        return api, output.getvalue()

    def assert_no_action(self, api):
        self.assertEqual(([], []), (api.rebased, api.comments))

    def test_behind_and_green_is_updated_by_rebase(self):
        api, output = self.go(pull(7, GREEN, behind_days=[1]))
        self.assertEqual([(7, head_of(7))], api.rebased)
        self.assertEqual([], api.comments)
        self.assertIn("updateMethod: REBASE", pau.UPDATE_MUTATION)
        self.assertIn("expectedHeadOid: $head", pau.UPDATE_MUTATION)    # `head` is the checked one
        self.assertIn("PR #7: rebased", output)

    def test_dependabot_behind_and_green_gets_a_comment_and_no_push(self):
        api, _ = self.go(pull(7, GREEN, behind_days=[1], author=DEPENDABOT))
        self.assertEqual([(7, "@dependabot rebase")], api.comments)
        self.assertEqual([], api.rebased)

    def run_again(self, api):
        with mock.patch("sys.stdout", io.StringIO()) as output:
            self.assertEqual(0, pau.run(api))
        return output.getvalue()

    def test_a_second_run_on_an_unchanged_head_does_not_ask_dependabot_again(self):
        api, _ = self.go(pull(7, GREEN, behind_days=[1], author=DEPENDABOT))
        output = self.run_again(api)
        self.assertEqual([(7, "@dependabot rebase")], api.comments)
        self.assertIn("PR #7: skipped (already asked; Dependabot has not rebased)", output)

    def test_a_head_newer_than_the_request_is_asked_again(self):
        api = FakeApi([pull(7, GREEN, behind_days=[1], author=DEPENDABOT)])
        api.thread[7] = [{"body": pau.DEPENDABOT_COMMENT, "created_at": ago(3), "author_association": "OWNER"}]
        self.run_again(api)
        self.assertEqual([(7, "@dependabot rebase")], api.comments)

    def test_only_the_exact_comment_counts_and_every_page_is_read(self):
        other = [{"body": "please @dependabot rebase", "created_at": ago(1)}] * 100
        api = FakeApi([pull(7, GREEN, behind_days=[1], author=DEPENDABOT),
                       pull(8, GREEN, behind_days=[1], author=DEPENDABOT)])
        api.thread = {7: other + [{"body": " @dependabot rebase\r\n", "created_at": ago(1),
                               "author_association": "COLLABORATOR"}],
                      8: list(other)}
        self.run_again(api)
        self.assertEqual([(8, "@dependabot rebase")], api.comments)

    def test_a_request_from_someone_who_cannot_write_does_not_count(self):
        api = FakeApi([pull(7, GREEN, behind_days=[1], author=DEPENDABOT)])
        api.thread[7] = [{"body": pau.DEPENDABOT_COMMENT, "created_at": ago(1),
                          "author_association": "NONE"}]
        self.run_again(api)
        self.assertEqual([(7, "@dependabot rebase")], api.comments)

    def test_an_unanswered_request_does_not_use_up_the_limit(self):
        api = FakeApi([pull(1, GREEN, behind_days=[1], author=DEPENDABOT),
                       *(pull(n, GREEN, behind_days=[1]) for n in range(2, 12))])
        api.thread[1] = [{"body": pau.DEPENDABOT_COMMENT, "created_at": ago(1),
                          "author_association": "OWNER"}]
        self.run_again(api)
        self.assertEqual(list(range(2, 12)), [number for number, _ in api.rebased])

    def test_an_unreadable_pull_request_does_not_stop_the_others_and_fails_the_run(self):
        api = FakeApi([pull(n, GREEN, behind_days=[1]) for n in (7, 8)])
        api.unreadable = (7,)
        with mock.patch("sys.stdout", io.StringIO()) as output, mock.patch.object(pau.time, "sleep"):
            self.assertEqual(1, pau.run(api))
        self.assertEqual([8], [number for number, _ in api.rebased])
        self.assertRegex(output.getvalue(), r"(?m)^PR #7: not updated, could not be read \(.*HTTP 404\)$")

    def test_a_refused_token_stops_the_run_and_fails_it(self):
        forbidden = {"data": None, "errors": [{"type": "FORBIDDEN", "message": "no access"}]}
        http_403 = pau.ApiError("POST graphql failed: HTTP 403", refused=True, denied=True)
        limited = {"errors": [PRIMARY_RATE_LIMIT]}
        other_spelling = {"data": None, "errors": [{"type": "RATE_LIMITED", "message": "slow down"}]}
        type_alone = {"data": None, "errors": [{"type": "RATE_LIMIT", "message": "slow down"}]}
        secondary = {"data": None, "errors": [{"message": SECONDARY_RATE_LIMIT_MESSAGE}]}
        for failure in (forbidden, http_403, limited, other_spelling, type_alone, secondary):
            api = FakeApi([pull(n, GREEN, behind_days=[1]) for n in (7, 8)])
            api.failures[7] = failure
            with mock.patch("sys.stdout", io.StringIO()) as output:
                self.assertEqual(1, pau.run(api))
            self.assertEqual([], api.rebased)
            self.assertIn("PR #7: not updated, GitHub refused the request", output.getvalue())
            self.assertNotIn("PR #8", output.getvalue())

    def test_a_refused_workflow_file_rebase_is_one_refusal_and_the_run_goes_on(self):
        # A refusal quotes names from the pull request: "rate limit" in one does not stop the run.
        refusals = [("FORBIDDEN", "refusing to allow a Personal Access Token to create or update workflow "
                                  f"`.github/workflows/{name}` without `workflow` scope")
                    for name in ("build.yml", "rate limit.yml")]
        refusals.append(("UNPROCESSABLE", 'Required status check "Rate limit tests" is expected'))
        for kind, message in refusals:
            api = FakeApi([pull(n, GREEN, behind_days=[1]) for n in (7, 8)])
            api.failures[7] = {"data": None, "errors": [{"type": kind, "message": message}]}
            with mock.patch("sys.stdout", io.StringIO()) as output:
                self.assertEqual(0, pau.run(api), message)
            self.assertEqual([8], [number for number, _ in api.rebased], message)
            self.assertIn("PR #7: not updated, branch left as it is", output.getvalue())

    def test_a_rate_limited_comment_stops_the_run_and_fails_it(self):
        api = FakeApi([pull(n, GREEN, behind_days=[1], author=DEPENDABOT) for n in (7, 8)])
        limited = pau.ApiError("POST comments failed: HTTP 429", refused=True, denied=True)
        with mock.patch.object(api, "comment", side_effect=limited) as comment, \
                mock.patch("sys.stdout", io.StringIO()):
            self.assertEqual(1, pau.run(api))
        self.assertEqual(1, comment.call_count)

    def test_an_untyped_graphql_error_counts_towards_the_limit(self):
        api = FakeApi([pull(n, GREEN, behind_days=[1]) for n in range(1, 13)])
        api.failures[1] = {"data": None, "errors": [{"message": "Something went wrong"}]}
        output = self.run_again(api)
        self.assertEqual(list(range(2, 11)), [number for number, _ in api.rebased])
        self.assertIn("PR #1: outcome unknown, counted towards the limit", output)

    def test_behind_with_a_failing_required_check_is_skipped(self):
        api, output = self.go(pull(7, [check_run("Build")], behind_days=[1]))
        self.assert_no_action(api)
        self.assertIn("PR #7: skipped (failing required check: Build)", output)

    def test_draft_is_skipped(self):
        api, output = self.go(pull(7, GREEN, behind_days=[1], draft=True))
        self.assert_no_action(api)
        self.assertIn("PR #7: skipped (draft)", output)

    def test_fork_head_is_skipped(self):
        api, output = self.go(pull(7, GREEN, behind_days=[1], fork=True))
        self.assert_no_action(api)
        self.assertIn("PR #7: skipped (head branch is in a fork)", output)

    def test_already_up_to_date_gets_no_action(self):
        api, output = self.go(pull(7, GREEN))
        self.assert_no_action(api)
        self.assertIn("PR #7: skipped (already up to date)", output)

    def test_conflict_is_logged_and_the_run_succeeds(self):
        api, output = self.go(pull(7, GREEN, behind_days=[1]), pull(8, GREEN, behind_days=[1]), conflicts=(7,))
        self.assertEqual([8], [number for number, _ in api.rebased])     # the run goes on
        self.assertRegex(output, r"(?m)^PR #7: not updated, branch left as it is \(GraphQL: merge "
                                 r"conflict between base and head\)$")

    def test_12_eligible_pull_requests_give_10_updates_and_2_deferred(self):
        api, output = self.go(*(pull(n, GREEN, behind_days=[1]) for n in range(12, 0, -1)))
        self.assertEqual(list(range(1, 11)), [number for number, _ in api.rebased])
        self.assertEqual(["11", "12"], re.findall(r"PR #(\d+): deferred", output))

    def test_a_refused_update_does_not_use_up_the_limit(self):
        api, _ = self.go(*(pull(n, GREEN, behind_days=[1]) for n in range(1, 13)), conflicts=(1, 2))
        self.assertEqual(list(range(3, 13)), [number for number, _ in api.rebased])

    def test_pending_checks_do_not_block_an_update(self):
        api, _ = self.go(pull(7, [check_run(conclusion=None, completedAt=None)], behind_days=[1]))
        self.assertEqual([(7, head_of(7))], api.rebased)

    def test_a_skipped_required_check_counts_as_reported(self):
        api, _ = self.go(pull(7, [check_run(conclusion="SKIPPED")], behind_days=[1]))
        self.assertEqual([(7, head_of(7))], api.rebased)

    def test_a_head_without_any_check_is_not_updated(self):
        api, output = self.go(pull(7, behind_days=[1]), pull(8, behind_days=[1], author=DEPENDABOT))
        self.assert_no_action(api)
        self.assertEqual(["7", "8"], re.findall(
            r"PR #(\d+): skipped \(no required check has reported\)", output))

    def test_a_head_with_only_optional_checks_is_not_updated(self):
        optional = [check_run(conclusion="SUCCESS", required=False)]
        api, output = self.go(pull(7, optional, behind_days=[1]),
                              pull(8, optional, behind_days=[1], author=DEPENDABOT))
        self.assert_no_action(api)
        self.assertEqual(["7", "8"], re.findall(
            r"PR #(\d+): skipped \(no required check has reported\)", output))

    def test_an_update_with_an_unknown_outcome_uses_up_the_limit(self):
        api, output = self.go(*(pull(n, GREEN, behind_days=[1]) for n in range(1, 13)), timeouts=(1, 2))
        self.assertEqual(list(range(3, 11)), [number for number, _ in api.rebased])
        self.assertEqual(["11", "12"], re.findall(r"PR #(\d+): deferred", output))
        self.assertIn("PR #1: outcome unknown, counted towards the limit", output)

    def test_a_pull_request_with_another_base_is_skipped(self):
        api, _ = self.go(pull(7, GREEN, behind_days=[1], base="feature"))
        self.assert_no_action(api)

    def test_only_the_bot_account_counts_as_dependabot(self):
        self.assertTrue(pau.is_dependabot({"__typename": "Bot", "login": "dependabot[bot]"}))
        self.assertFalse(pau.is_dependabot({"__typename": "User", "login": "dependabot"}))
        self.assertFalse(pau.is_dependabot(None))


class ReadFailureTests(unittest.TestCase):
    """The real `_send`, `_read` and `run`; only the connection is replaced."""

    def go(self, failing, failure, listing_fails=False):
        """Run over two pull requests that are due an update.

        `failing` is `checks` or `compare`: that read of #7 gets `failure`, an HTTP status
        or a GraphQL reply. Returns the exit code (or the exception), the requests made,
        the sleeps and the output.
        """
        reads = FakeReads([pull(n, GREEN, behind_days=[1]) for n in (7, 8)])
        requests = []

        def answer(request, timeout):
            route = request.full_url.removeprefix(f"{pau.API_ROOT}/")
            payload = json.loads(request.data) if request.data else {}
            query, variables = payload.get("query"), payload.get("variables", {})
            if query == spa.PULL_REQUESTS_QUERY:
                name, failed = "list", listing_fails
            elif query == spa.CHECKS_QUERY:
                name = f"checks {variables['number']}"
                failed = failing == "checks" and variables["number"] == 7
            elif query == pau.UPDATE_MUTATION:
                name, failed = f"rebase {variables['id']}", False
            else:
                route = route.removeprefix(f"repos/{REPO}/").partition("?")[0]
                name = f"compare {int(route.rpartition('...')[2], 16)}"
                failed = failing == "compare" and head_of(7) in route
            requests.append(name)
            if failed and isinstance(failure, int):
                raise urllib.error.HTTPError(request.full_url, failure, "", {}, io.BytesIO())
            if failed:
                reply = failure
            elif query == pau.UPDATE_MUTATION:
                reply = {"data": {}}
            elif query:
                reply = {"data": reads.graphql_reply(query, variables)}
            else:
                reply = reads.compare_reply(route)
            return io.BytesIO(json.dumps(reply).encode())

        api = pau.Api(REPO, TOKEN, READ_TOKEN)
        with mock.patch.object(api._opener, "open", side_effect=answer), \
                mock.patch.object(pau.time, "sleep") as sleep, \
                mock.patch("sys.stdout", io.StringIO()) as output:
            try:
                result = pau.run(api)
            except pau.ApiError as error:
                result = error
        return result, requests, sleep.call_count, output.getvalue()

    def test_a_denied_read_stops_the_run_without_a_retry(self):
        limited = {"data": None, "errors": [PRIMARY_RATE_LIMIT]}
        forbidden = {"data": None, "errors": [{"type": "FORBIDDEN", "message": "no access"}]}
        for failing, failure in (("checks", 401), ("checks", 403), ("checks", 429),
                                 ("checks", limited), ("checks", forbidden), ("compare", 429)):
            code, requests, sleeps, output = self.go(failing, failure)
            made = ["list", "checks 7", "compare 7"][:2 if failing == "checks" else 3]
            self.assertEqual((1, made, 0), (code, requests, sleeps), (failing, failure))
            self.assertRegex(output, r"(?m)^PR #7: not updated, GitHub refused a read; run stopped \(")
            self.assertEqual(["::error::GitHub refused the request on pull request #7 "
                              "(token or rate limit); see the log."],
                             [line for line in output.splitlines() if line.startswith("::")])
            self.assertNotIn("PR #8", output)

    def test_another_failed_read_is_retried_once_and_the_next_pull_request_is_rebased(self):
        for status in (404, 500):
            code, requests, sleeps, output = self.go("compare", status)
            self.assertEqual((1, 1), (code, sleeps), status)
            self.assertEqual(["list", "checks 7", "compare 7", "compare 7",
                              "checks 8", "compare 8", "rebase PR_8"], requests, status)
            self.assertIn("PR #7: not updated, could not be read", output)

    def test_a_denied_listing_fails_the_run_without_a_retry(self):
        for failure in (429, {"data": None, "errors": [PRIMARY_RATE_LIMIT]}):
            result, requests, sleeps, _ = self.go(None, failure, listing_fails=True)
            self.assertIsInstance(result, pau.ApiError, failure)
            self.assertTrue(result.denied, failure)
            self.assertEqual((["list"], 0), (requests, sleeps), failure)


class TokenTests(unittest.TestCase):
    def main(self, token):
        env = {"GITHUB_REPOSITORY": REPO, "GH_TOKEN": READ_TOKEN,
               **({} if token is None else {pau.TOKEN_VARIABLE: token})}
        with mock.patch.dict(os.environ, env, clear=True), \
                mock.patch("sys.stdout", io.StringIO()) as output, \
                mock.patch.object(pau.urllib.request.OpenerDirector, "open") as calls:
            return pau.main(), output.getvalue(), calls.call_count

    def test_token_absent_makes_zero_api_calls_and_exits_0(self):
        for token in (None, "", "  \n"):
            code, output, calls = self.main(token)
            self.assertEqual((0, 0), (code, calls), repr(token))
            self.assertTrue(output.startswith("::notice::"), output)

    def test_main_without_the_workflow_token_fails_before_any_request(self):
        env = {"GITHUB_REPOSITORY": REPO, pau.TOKEN_VARIABLE: TOKEN}
        with mock.patch.dict(os.environ, env, clear=True), \
                mock.patch("sys.stdout", io.StringIO()) as output, \
                mock.patch.object(pau.time, "sleep"), \
                mock.patch.object(pau.urllib.request.OpenerDirector, "open",
                                  side_effect=OSError) as calls, \
                self.assertRaises(SystemExit) as caught:
            pau.main()
        self.assertEqual(0, calls.call_count)
        self.assertIn("GH_TOKEN", str(caught.exception))
        self.assertNotIn(TOKEN, str(caught.exception) + output.getvalue())

    def test_a_malformed_token_is_refused_without_being_shown(self):
        with self.assertRaises(SystemExit) as caught:
            pau.Api(REPO, "part1\npart2", READ_TOKEN)
        self.assertNotIn("part1", str(caught.exception))

    def test_a_missing_or_malformed_workflow_token_is_refused_without_being_shown(self):
        # It never falls back to the personal token.
        for read_token in ("", "part1\npart2"):
            with self.assertRaises(SystemExit) as caught:
                pau.Api(REPO, TOKEN, read_token)
            self.assertIn("GH_TOKEN", str(caught.exception))
            self.assertNotIn("part1", str(caught.exception))
            self.assertNotIn(TOKEN, str(caught.exception))


class HttpTests(unittest.TestCase):
    """The real HTTP layer against a loopback server."""

    def setUp(self):
        self.requests = requests = []
        self.replies = replies = {}

        class Handler(http.server.BaseHTTPRequestHandler):
            def answer(self):
                body = self.rfile.read(int(self.headers.get("Content-Length") or 0))
                requests.append((self.command, self.path, self.headers.get("Authorization"), body))
                code, text = replies.get(self.path.split("?")[0], (200, "{}"))
                self.send_response(code)
                if code == 302:
                    self.send_header("Location", "/elsewhere")
                self.send_header("Content-Length", str(len(text)))
                self.end_headers()
                self.wfile.write(text.encode())

            do_GET = do_POST = answer

            def log_message(self, *args):
                pass

        server = http.server.HTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)
        for patcher in (mock.patch.object(pau, "API_ROOT", f"http://127.0.0.1:{server.server_port}"),
                        mock.patch.object(pau.time, "sleep")):
            patcher.start()
            self.addCleanup(patcher.stop)
        self.api = pau.Api(REPO, TOKEN, READ_TOKEN)

    def test_the_token_travels_only_in_the_authorization_header(self):
        self.api.get("compare/a...b", per_page=1)
        self.api.comment(7, pau.DEPENDABOT_COMMENT)
        self.assertEqual([("GET", f"/repos/{REPO}/compare/a...b?per_page=1", f"Bearer {READ_TOKEN}", b""),
                          ("POST", f"/repos/{REPO}/issues/7/comments", f"Bearer {TOKEN}",
                           json.dumps({"body": pau.DEPENDABOT_COMMENT}).encode())], self.requests)

    def test_a_whole_run_reads_with_the_workflow_token_and_writes_with_the_personal_one(self):
        reads = FakeReads([pull(7, GREEN, behind_days=[1]),
                           pull(8, GREEN, behind_days=[1], author=DEPENDABOT)])
        seen = []                   # (is a write, token sent, method, route)
        send = self.api._opener.open

        def answer(request, timeout):
            path = request.full_url.removeprefix(f"{pau.API_ROOT}/")
            payload = json.loads(request.data) if request.data else {}
            query = payload.get("query")
            route = path.removeprefix(f"repos/{REPO}/").partition("?")[0]
            write = query == pau.UPDATE_MUTATION or (request.get_method() == "POST" and not query)
            seen.append((write, request.get_header("Authorization"), request.get_method(), route))
            if write:
                reply = {"data": {}}
            elif query:
                reply = {"data": reads.graphql_reply(query, payload["variables"])}
            elif route.startswith("compare/"):
                reply = reads.compare_reply(route)
            elif route.startswith("commits/"):
                reply = {"commit": {"committer": {"date": ago(2)}}}
            else:
                reply = []
            self.replies[urllib.parse.urlsplit(request.full_url).path] = (200, json.dumps(reply))
            return send(request, timeout=timeout)

        with mock.patch.object(self.api._opener, "open", side_effect=answer), \
                mock.patch("sys.stdout", io.StringIO()):
            self.assertEqual(0, pau.run(self.api))
        self.assertEqual([("POST", "graphql"), ("POST", "issues/8/comments")],
                         [(method, route) for write, _, method, route in seen if write])
        for write, sent, method, route in seen:
            self.assertEqual(f"Bearer {TOKEN if write else READ_TOKEN}", sent, (method, route))
        for route in ("graphql", "issues/8/comments", f"commits/{head_of(8)}"):
            self.assertIn((False, route), [(write, r) for write, _, _, r in seen])
        self.assertEqual([sent for _, sent, _, _ in seen], [sent for _, _, sent, _ in self.requests])

    def test_the_api_root_is_the_only_address_in_the_script(self):
        source = (ROOT / "scripts/ci/pr_auto_update.py").read_text(encoding="utf-8")
        self.assertEqual(["https://api.github.com"], re.findall(r"https?://[^\s\"']+", source))

    def test_a_redirected_write_is_not_followed(self):
        self.replies[f"/repos/{REPO}/issues/7/comments"] = (302, "")
        self.replies["/graphql"] = (302, "")
        for write in (lambda: self.api.comment(7, pau.DEPENDABOT_COMMENT),
                      lambda: self.api.rebase("PR_7", head_of(7))):
            with self.assertRaises(pau.ApiError):
                write()
        self.assertNotIn("/elsewhere", [path for _, path, _, _ in self.requests])

    def test_a_redirect_is_not_followed(self):
        self.replies[f"/repos/{REPO}/x"] = (302, "")
        with self.assertRaises(pau.ApiError):
            self.api.get("x")
        self.assertNotIn("/elsewhere", [path for _, path, _, _ in self.requests])

    def test_a_read_is_repeated_once_and_a_write_is_not(self):
        self.replies.update({f"/repos/{REPO}/x": (502, ""), "/graphql": (502, "")})
        with self.assertRaises(pau.ApiError) as caught:
            self.api.get("x")
        self.assertEqual(2, len(self.requests))
        self.assertNotIn(TOKEN, str(caught.exception))
        with self.assertRaises(pau.ApiError):
            self.api.rebase("PR_7", head_of(7))
        self.assertEqual(3, len(self.requests))

    def test_a_repeated_read_still_uses_the_workflow_token(self):
        self.replies[f"/repos/{REPO}/x"] = (502, "")
        with self.assertRaises(pau.ApiError):
            self.api.get("x")
        self.assertEqual([f"Bearer {READ_TOKEN}"] * 2, [sent for _, _, sent, _ in self.requests])

    def test_only_a_4xx_or_typed_graphql_errors_count_as_a_refusal(self):
        typed, untyped = '{"type": "UNPROCESSABLE", "message": "conflict"}', '{"message": "oops"}'
        for reply, refused, denied in (
                ((401, ""), True, True), ((403, ""), True, True), ((422, ""), True, False),
                ((429, ""), True, True),
                ((200, json.dumps({"errors": [PRIMARY_RATE_LIMIT]})), True, True),
                ((200, '{"errors": [{"type": "RATE_LIMIT", "message": "slow down"}]}'), True, True),
                ((200, '{"errors": [{"type": "RATE_LIMITED", "message": "slow down"}]}'), True, True),
                # Untyped, so not a named refusal, but it still stops the run.
                ((200, json.dumps({"errors": [{"message": SECONDARY_RATE_LIMIT_MESSAGE}]})), False, True),
                ((200, '{"errors": [{"message": "API Rate Limit exceeded"}]}'), False, True),
                ((502, ""), False, False), ((200, "not json"), False, False),
                ((200, f'{{"errors": [{typed}]}}'), True, False),
                ((200, f'{{"errors": [{untyped}]}}'), False, False),
                ((200, f'{{"errors": [{typed}, {untyped}]}}'), False, False),
                ((200, '{"errors": [{"type": "FORBIDDEN", "message": "no"}]}'), True, True)):
            self.replies["/graphql"] = reply
            with self.assertRaises(pau.ApiError) as caught:
                self.api.rebase("PR_7", head_of(7))
            self.assertEqual((refused, denied),
                             (caught.exception.refused, caught.exception.denied), reply)

    def test_a_transport_failure_is_not_a_refusal(self):
        for failure in (TimeoutError(), pau.http.client.IncompleteRead(b"")):
            with mock.patch.object(self.api._opener, "open", side_effect=failure), \
                    self.assertRaises(pau.ApiError) as caught:
                self.api.rebase("PR_7", head_of(7))
            self.assertFalse(caught.exception.refused, repr(failure))

    def test_an_error_message_cannot_start_a_workflow_command(self):
        message = "a\n::warning::b\r::error::c ##[error]d"
        self.replies["/graphql"] = (200, json.dumps({"errors": [{"message": message}]}))
        with self.assertRaises(pau.ApiError) as caught:
            self.api.graphql("query", {})
        self.assertEqual("GraphQL: a ::warning::b ::error::c ## [error]d", str(caught.exception))

    def test_a_partial_graphql_reply_is_an_error(self):
        # Otherwise checks that the token cannot read would look like no failing checks.
        self.replies["/graphql"] = (200, '{"data": {}, "errors": [{"message": "not accessible"}]}')
        with self.assertRaises(pau.ApiError):
            self.api.graphql("query", {})


class WorkflowContractTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.path = ROOT / ".github/workflows/pr-auto-update.yml"
        cls.source = cls.path.read_text(encoding="utf-8")
        cls.data = workflow(cls.path)
        cls.job = cls.data["jobs"]["update"]

    def test_triggers_are_push_to_main_and_manual_dispatch(self):
        self.assertEqual({"push", "workflow_dispatch"}, set(self.data["on"]))
        self.assertEqual({"branches": ["main"]}, self.data["on"]["push"])
        self.assertNotRegex(self.source, r"pull_request(_target)?:")
        self.assertEqual("github.ref == 'refs/heads/main'", self.job["if"])

    def test_the_own_token_can_only_read(self):
        self.assertEqual({"contents": "read", "pull-requests": "read", "checks": "read",
                          "statuses": "read"}, self.data["permissions"])
        self.assertNotIn("permissions", self.job)

    def test_a_newer_push_cancels_an_older_run(self):
        self.assertEqual({"group": "pr-auto-update-${{ github.ref }}", "cancel-in-progress": True},
                         self.data["concurrency"])

    def test_the_token_comes_from_the_main_only_environment(self):
        self.assertEqual("pr-auto-update", self.job["environment"])

    def test_only_the_api_step_receives_the_token(self):
        self.assertEqual({"update"}, set(self.data["jobs"]))
        self.assertEqual(1, self.source.count("secrets."))
        for owner in (self.data, self.job):
            self.assertNotIn("env", owner)
        checkout, api = self.job["steps"]
        self.assertNotIn("env", checkout)
        self.assertEqual({"GH_TOKEN": "${{ github.token }}",
                          "PR_AUTOUPDATE_TOKEN": "${{ secrets.PR_AUTOUPDATE_TOKEN }}"}, api["env"])
        self.assertEqual(
            'if [ -z "${PR_AUTOUPDATE_TOKEN}" ]; then\n'
            '  echo "::notice::PR_AUTOUPDATE_TOKEN is not set; no pull request was updated."\n'
            "  exit 0\n"
            "fi\n"
            "python3 -I -B scripts/ci/pr_auto_update.py\n", api["run"])

    def test_the_only_action_is_a_pinned_checkout_of_main(self):
        checkout = self.job["steps"][0]
        self.assertEqual(1, len(re.findall(r"\buses:", self.source)))
        self.assertRegex(checkout["uses"], r"^actions/checkout@[0-9a-f]{40}$")
        self.assertEqual({"persist-credentials": False}, checkout["with"])      # no `ref`


if __name__ == "__main__":
    unittest.main()
