"""Bring pull requests that are behind `main` up to date.

Used only by .github/workflows/pr-auto-update.yml. For each open pull request that is not
a draft, has its head branch in this repository, targets `main`, is behind it, has a
required check result and has no failing required check:

  - a Dependabot pull request gets the comment `@dependabot rebase`, unless that comment
    has already been made since the head commit;
  - any other one is rebased through the API, so no merge commit is added.

An update that GitHub refuses (a conflict, for example) is logged and the run goes on; the
branch is unchanged and stale_pr_alert.py reports it once it has been behind for long
enough. At most MAX_UPDATES pull requests are updated in one run, lowest number first; an
attempt counts unless GitHub explicitly refused it.

A read or a write that GitHub rejects because of the token or a rate limit stops the run:
HTTP 401, 403 or 429, or a GraphQL error that is FORBIDDEN, is typed RATE_LIMIT or
RATE_LIMITED, or says "rate limit" in its message. Such a read is not retried. The exception
is the FORBIDDEN refusal of a rebase that would rewrite a workflow file: that is one pull
request's refusal, and the run goes on. A pull request that cannot be read for another reason
is logged and passed over. A stopped run and an unreadable pull request both make the run
fail.

A head with no required check result may be waiting for a writer to approve its workflows.
A push made with the personal access token would start them without that approval.

PR_AUTOUPDATE_TOKEN is a fine-grained personal access token, used only for the two writes: a
push made with the workflow's own token would start no CI run. Every read uses the workflow's
own token (GH_TOKEN), because the personal token may be refused when reading check runs.
Each token is sent only in the Authorization header, only to api.github.com, and redirects
are refused so that it cannot follow one. Without the personal token the script does nothing
and succeeds. No pull request code is checked out or executed.
"""

import http.client
import json
import os
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

# See stale_pr_alert.py: isolated mode leaves the script's directory off the path.
sys.path.append(os.path.dirname(os.path.abspath(__file__)))
import scheduled_run_alerts as sra  # noqa: E402
import stale_pr_alert as spa  # noqa: E402

API_ROOT = "https://api.github.com"
TOKEN_VARIABLE = "PR_AUTOUPDATE_TOKEN"
READ_TOKEN_VARIABLE = "GH_TOKEN"
# The workflow's own token has the form `ghs_APPID_JWT`, so it contains dots and hyphens.
TOKEN_RE = re.compile(r"[A-Za-z0-9_.-]+")
MAX_UPDATES = 10
DEPENDABOT_LOGINS = frozenset({"dependabot", "dependabot[bot]", "app/dependabot"})
DEPENDABOT_COMMENT = "@dependabot rebase"
# Dependabot obeys only people who can write to the repository, so only their comment counts.
TRUSTED_ASSOCIATIONS = frozenset({"OWNER", "MEMBER", "COLLABORATOR"})
WORKFLOW_REFUSAL = re.compile(r"refusing to allow .* to create or update workflow", re.I)
# GitHub documents that a secondary rate limit can arrive as HTTP 200, and names no type for it.
RATE_LIMIT_TYPES = ("RATE_LIMIT", "RATE_LIMITED")
RATE_LIMIT_MESSAGE = re.compile(r"rate limit", re.I)

UPDATE_MUTATION = """
mutation($id: ID!, $head: GitObjectID!) {
  updatePullRequestBranch(input: {pullRequestId: $id, expectedHeadOid: $head, updateMethod: REBASE}) {
    pullRequest { number }
  }
}"""


# --- Selection ---------------------------------------------------------------------

def is_dependabot(author):
    """GraphQL reports the login as `dependabot` with type Bot; a user account does not count."""
    author = author or {}
    return author.get("__typename") == "Bot" and author.get("login") in DEPENDABOT_LOGINS


def fixed_skip_reason(node):
    """Why a pull request is never updated, whatever its checks say, or None."""
    if node["isDraft"]:
        return "draft"
    if node["isCrossRepository"]:
        return "head branch is in a fork"
    if node["baseRefName"] != spa.BASE_BRANCH:
        return f"does not target {spa.BASE_BRANCH}"
    return None


# --- GitHub access -----------------------------------------------------------------

class ApiError(SystemExit):
    """A failed API call. A SystemExit, so an uncaught one fails the job.

    `refused` means that GitHub answered and said no, so a write did not happen. `denied`
    means that it rejected the token or reported a rate limit, so further requests are
    pointless. The message can quote GitHub: it is kept on one line, without the runner's
    `##[` command prefix.
    """

    def __init__(self, message, refused=False, denied=False):
        super().__init__(sra.inline_code(message, 500)[1:-1].replace("##[", "## ["))
        self.refused, self.denied = refused, denied


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


class Api:
    def __init__(self, repo, token, read_token):
        if not sra.REPO_RE.fullmatch(repo):
            raise SystemExit(f"Refusing unexpected repository name {repo!r}")
        # http.client quotes an invalid header value in its error, so refuse it here first.
        for variable, value in ((TOKEN_VARIABLE, token), (READ_TOKEN_VARIABLE, read_token)):
            if not TOKEN_RE.fullmatch(value):
                raise SystemExit(f"{variable} is empty or contains characters that no GitHub token has")
        self.repo, self._write_token, self._read_token = repo, token, read_token
        self._opener = urllib.request.build_opener(NoRedirect)

    def _send(self, method, path, payload=None, write=False):
        """One HTTP request. The only place that reads either token.

        `write` selects the personal token. A request is a read unless it says otherwise.
        """
        token = self._write_token if write else self._read_token
        request = urllib.request.Request(
            f"{API_ROOT}/{path}", method=method,
            data=None if payload is None else json.dumps(payload).encode(),
            headers={"Authorization": f"Bearer {token}", "User-Agent": "pr-auto-update",
                     "Accept": "application/vnd.github+json", "Content-Type": "application/json"})
        try:
            with self._opener.open(request, timeout=60) as response:
                return json.loads(response.read())
        except urllib.error.HTTPError as error:
            error.close()
            raise ApiError(f"{method} {path} failed: HTTP {error.code}",
                           refused=400 <= error.code < 500,
                           denied=error.code in (401, 403, 429)) from None
        except (OSError, ValueError, http.client.HTTPException) as error:
            raise ApiError(f"{method} {path} failed: {type(error).__name__}") from None

    def _read(self, *request):
        """A read is safe to repeat once, unless GitHub denied it; a write is not."""
        try:
            return self._send(*request)
        except ApiError as error:
            if error.denied:
                raise
            time.sleep(sra.RETRY_DELAY_SECONDS)
            return self._send(*request)

    @staticmethod
    def _stops_the_run(kind, message):
        """Whether one GraphQL error is about the token or a rate limit, not one pull request.

        The workflow-file refusal and an UNPROCESSABLE refusal quote names from the pull
        request, so their message is not searched for the words "rate limit".
        """
        if kind in RATE_LIMIT_TYPES:
            return True
        if WORKFLOW_REFUSAL.search(message):
            return False
        return kind == "FORBIDDEN" or (kind != "UNPROCESSABLE" and bool(RATE_LIMIT_MESSAGE.search(message)))

    @staticmethod
    def _data(reply):
        errors = reply.get("errors")
        if errors:
            # A refusal names its type. An untyped error can be a server-side failure.
            # GitHub also answers FORBIDDEN for one pull request whose rebase would rewrite a
            # workflow file, which this token may not do. That is not a refused token.
            types = [e.get("type") for e in errors]
            denied = any(Api._stops_the_run(e.get("type"), str(e.get("message"))) for e in errors)
            raise ApiError("GraphQL: " + "; ".join(str(e.get("message")) for e in errors),
                           refused=all(types), denied=denied)
        return reply["data"]

    def get(self, path, **params):
        return self._read("GET", f"repos/{self.repo}/{path}?{urllib.parse.urlencode(params)}")

    def graphql(self, query, variables):
        return self._data(self._read("POST", "graphql", {"query": query, "variables": variables}))

    def rebase(self, node_id, head):
        """Rebase the branch, unless its head is no longer the commit that was checked."""
        payload = {"query": UPDATE_MUTATION, "variables": {"id": node_id, "head": head}}
        self._data(self._send("POST", "graphql", payload, write=True))

    def comment(self, number, body):
        self._send("POST", f"repos/{self.repo}/issues/{int(number)}/comments", {"body": body},
                   write=True)


def log(number, text):
    """One line per pull request. Check names and API messages are untrusted: kept on one line."""
    print(f"PR #{int(number)}: {sra.inline_code(text, 500)[1:-1]}")


def already_asked(api, number, head):
    """True when the rebase comment is newer than the head commit, so it is still unanswered."""
    committed = sra.parse_time(api.get(f"commits/{head}")["commit"]["committer"]["date"])
    page = 1
    while True:
        comments = api.get(f"issues/{int(number)}/comments",
                           per_page=sra.COMMENTS_PER_PAGE, page=page)
        if any((c.get("body") or "").strip() == DEPENDABOT_COMMENT
               and c.get("author_association") in TRUSTED_ASSOCIATIONS
               and sra.parse_time(c["created_at"]) > committed for c in comments):
            return True
        if len(comments) < sra.COMMENTS_PER_PAGE:
            return False
        page += 1


def skip_reason(api, node):
    """(reason, head): why the pull request needs no update or must not get one, or None."""
    reason = fixed_skip_reason(node)
    if reason:
        return reason, None
    head, failing, reported = spa.head_and_failing(api, node["number"])
    if failing:
        return "failing required check: " + ", ".join(c["name"] for c in failing), head
    if not reported:
        return "no required check has reported", head
    if spa.behind_by(api, head) <= 0:
        return "already up to date", head
    if is_dependabot(node["author"]) and already_asked(api, node["number"], head):
        return "already asked; Dependabot has not rebased", head
    return None, head


def update(api, node, head):
    if is_dependabot(node["author"]):
        api.comment(node["number"], DEPENDABOT_COMMENT)
        return "asked Dependabot to rebase"
    api.rebase(node["id"], head)
    return "rebased"


def run(api):
    updated = unknown = 0       # a write with an unknown outcome may have happened
    unreadable, denied = 0, False
    for node in spa.open_pull_requests(api):
        number = node["number"]
        try:
            reason, head = skip_reason(api, node)
        except ApiError as error:
            if error.denied:
                denied = True
                log(number, f"not updated, GitHub refused a read; run stopped ({error})")
                print(f"::error::GitHub refused the request on pull request #{int(number)} "
                      "(token or rate limit); see the log.")
                break
            unreadable += 1
            log(number, f"not updated, could not be read ({error})")
            continue
        if reason:
            log(number, f"skipped ({reason})")
        elif updated + unknown == MAX_UPDATES:
            log(number, f"deferred (limit of {MAX_UPDATES} updates in one run)")
        else:
            try:
                log(number, update(api, node, head))
                updated += 1
            except ApiError as error:
                if error.denied:
                    denied = True
                    log(number, f"not updated, GitHub refused the request; run stopped ({error})")
                    print(f"::error::GitHub refused the request on pull request #{int(number)} "
                          "(token or rate limit); see the log.")
                    break
                if error.refused:
                    log(number, f"not updated, branch left as it is ({error})")
                else:
                    unknown += 1
                    log(number, f"outcome unknown, counted towards the limit ({error})")
                print(f"::warning::Pull request #{int(number)} was not confirmed as updated; see the log.")
    print(f"{updated} pull request(s) updated.")
    if unreadable:
        print(f"::error::{unreadable} pull request(s) could not be read; see the log.")
    return 1 if denied or unreadable else 0


def main():
    token = os.environ.get(TOKEN_VARIABLE, "").strip()
    if not token:
        print(f"::notice::{TOKEN_VARIABLE} is not set; no pull request was updated.")
        return 0
    return run(Api(os.environ["GITHUB_REPOSITORY"], token,
                   os.environ.get(READ_TOKEN_VARIABLE, "").strip()))


if __name__ == "__main__":
    sys.exit(main())
