"""Validate current GitHub metadata. Never import or run code from a pull request."""

import json
import os
import re
import sys
from datetime import datetime
from pathlib import Path
from typing import NamedTuple
from urllib.error import HTTPError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

from task_contract import AREAS, TYPES, validate_issue


TYPE_LABELS = {"type:" + name for name in TYPES}
AREA_LABELS = {"area:" + name for name in AREAS.values()}
SECTIONS = ("Problem", "Changes", "Verification", "Risk and recovery", "Related work")
SIGNAL_PATH = ".github/workflows/contribution-metadata-signal.yml"


class PullRequestIdentity(NamedTuple):
    id: int
    number: int
    base_repository: int
    base_ref: str
    head_repository: int
    head_ref: str
    head_sha: str


def get_object(value):
    return value if isinstance(value, dict) else {}


def positive_id(value):
    return type(value) is int and value > 0


def pull_request_identity(value):
    pr = get_object(value)
    base = get_object(pr.get("base"))
    head = get_object(pr.get("head"))
    identity = PullRequestIdentity(pr.get("id"), pr.get("number"),
                                   get_object(base.get("repo")).get("id"), base.get("ref"),
                                   get_object(head.get("repo")).get("id"), head.get("ref"), head.get("sha"))
    ids = (identity.id, identity.number, identity.base_repository, identity.head_repository)
    refs = (identity.base_ref, identity.head_ref, identity.head_sha)
    if all(positive_id(value) for value in ids) and all(isinstance(value, str) and value for value in refs):
        return identity
    return None


def event_timestamp(value):
    if isinstance(value, str):
        try:
            return datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ")
        except ValueError:
            pass
    return None


def signal_pull_request(request, event, repository, repository_id):
    """Use the signal as a selector. The PR association still needs a fresh API read."""
    event = get_object(event)
    workflow = get_object(event.get("workflow"))
    run = get_object(event.get("workflow_run"))
    run_path = run.get("path")
    if (event.get("action") != "completed" or workflow.get("path") != SIGNAL_PATH
            or not positive_id(workflow.get("id")) or not positive_id(run.get("workflow_id"))
            or run["workflow_id"] != workflow["id"] or not isinstance(run_path, str)
            or run_path.partition("@")[0] != SIGNAL_PATH or run.get("event") != "pull_request"
            or run.get("status") != "completed" or run.get("conclusion") != "success"):
        return None
    for source in (event, run):
        repo = get_object(source.get("repository"))
        if not positive_id(repo.get("id")) or repo["id"] != repository_id or repo.get("full_name") != repository:
            return None
    head_repo = get_object(run.get("head_repository"))
    head_id = head_repo.get("id")
    head_ref = run.get("head_branch")
    sha = run.get("head_sha")
    title = run.get("display_title")
    match = re.fullmatch(r"Contribution metadata signal for PR ([1-9][0-9]{0,15})", title) if isinstance(title, str) else None
    candidates = run.get("pull_requests")
    if (not positive_id(head_id) or not isinstance(head_ref, str) or not head_ref
            or not isinstance(sha, str) or not re.fullmatch(r"[0-9a-f]{40}", sha)
            or not match or not isinstance(candidates, list)):
        return None

    # GitHub can omit the PR association. Require a unique result even across closed PRs.
    if not candidates:
        owner = get_object(head_repo.get("owner")).get("login")
        started = event_timestamp(run.get("created_at"))
        if not isinstance(owner, str) or not owner or started is None:
            return None
        query = urlencode({"state": "all", "head": f"{owner}:{head_ref}", "per_page": 2})
        candidates = request(f"pulls?{query}")
        if not isinstance(candidates, list) or len(candidates) != 1:
            return None
        opened = event_timestamp(get_object(candidates[0]).get("created_at"))
        if opened is None or opened > started:
            return None
    if len(candidates) != 1:
        return None
    identity = pull_request_identity(candidates[0])
    if identity and (identity.number, identity.base_repository, identity.head_repository,
                     identity.head_ref, identity.head_sha) == (int(match[1]), repository_id, head_id, head_ref, sha):
        return identity
    return None


def sections(body):
    """Read actual prose, excluding comments, fenced examples and block quotes."""
    body = re.sub(r"<!--[\s\S]*?-->", "", body or "")
    body = re.sub(r"(?ms)^\s*(`{3,}|~{3,}).*?^\s*\1\s*$", "", body)
    body = "\n".join(line for line in body.splitlines() if not line.lstrip().startswith(">"))
    matches = list(re.finditer(r"(?m)^##\s+(.+?)\s*$", body))
    return {m[1]: body[m.end(): matches[i + 1].start() if i + 1 < len(matches) else len(body)].strip()
            for i, m in enumerate(matches)}


def referenced_issues(body, repository):
    related = sections(body).get("Related work", "")
    related = re.sub(r"`+[^`]*`+", "", related)
    numbers = {int(n) for n in re.findall(r"(?<![\w/#])#([1-9]\d*)\b(?!\w)", related)}
    pattern = r"https://github\.com/" + re.escape(repository) + r"/issues/([1-9]\d*)\b(?![\w/])"
    numbers.update(int(n) for n in re.findall(pattern, related))
    return numbers


def validate(pr, known_issues, repository):
    if not isinstance(pr, dict):
        return ["The pull request payload must be an object."]
    errors = []
    title = pr.get("title") or ""
    if not re.fullmatch(r"(?:build|chore|ci|docs|feat|fix|perf|refactor|revert|test)(?:\([\w.-]+\))?!?: .+", title) or len(title) > 100:
        errors.append("Use a conventional title with at most 100 characters, for example: fix: preserve settings after cancellation.")
    content = sections(pr.get("body"))
    for name in SECTIONS:
        text = content.get(name, "")
        if len(text) < (1 if name == "Related work" else 12) or re.search(r"\b(?:TODO|TBD)\b|Describe your checks here", text, re.I):
            errors.append(f"Complete the {name!r} section with specific evidence or a justified limitation.")
    labels = {item.get("name", "") for item in pr.get("labels") or [] if isinstance(item, dict)}
    types = {label for label in labels if label.startswith("type:")}
    areas = {label for label in labels if label.startswith("area:")}
    if len(types) != 1 or not types <= TYPE_LABELS:
        errors.append("Set exactly one documented type: label.")
    if not areas:
        errors.append("Set at least one documented area: label.")
    elif not areas <= AREA_LABELS:
        errors.append("Remove unsupported area: labels. Keep only the areas listed in docs/delivery-gates.md.")
    if not pr.get("assignees"):
        errors.append("Assign a maintainer or the agreed implementation owner.")
    milestone = pr.get("milestone") or {}
    if not isinstance(milestone, dict) or not re.match(r"^G[1-5] — ", milestone.get("title", "")):
        errors.append("Set the G1–G5 milestone that owns this work.")
    linked = referenced_issues(pr.get("body"), repository) & set(known_issues)
    if not linked:
        errors.append("Link an existing issue in this repository from the Related work section.")
    elif not isinstance(known_issues, dict) or not any(
            not validate_issue(known_issues[number], require_open=True) for number in linked):
        errors.append("Link an open owning task with a complete detailed contract and matching issue metadata; see docs/task-lifecycle.md.")
    return errors


def required_metadata(pr):
    """Exclude unrelated repository, user and milestone counters from freshness checks."""
    milestone = pr.get("milestone") or {}
    return (pr.get("title"), pr.get("body"), pr.get("state"), pr.get("head", {}).get("sha"),
            frozenset(item.get("name") for item in pr.get("labels") or []),
            frozenset(item.get("login") for item in pr.get("assignees") or []),
            milestone.get("number"), milestone.get("title"))


def report_decision(number, sha, state, errors):
    """Only write fixed diagnostics. PR text and label values are untrusted."""
    print(f"Metadata result: {state}; PR {number}; HEAD {sha}.")
    for error in errors:
        print(f"PR #{number}: {error}")
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with Path(summary).open("a", encoding="utf-8") as output:
            print(f"### PR #{number} · Contribution metadata · {state}\n\n`{sha}`\n", file=output)
            if errors:
                print("Merge blocked. Correct the following fields to trigger a new check.\n", file=output)
                for error in errors:
                    print(f"- {error}", file=output)
                print("\nAllowed areas: " + ", ".join(sorted(AREA_LABELS)) + ".\n", file=output)


def validate_snapshot(request, repository, number, pr, expected_identity):
    """Return policy errors, or None if the inputs changed during validation."""
    known = {}
    for issue_number in referenced_issues(pr.get("body"), repository):
        try:
            issue = request(f"issues/{issue_number}")
            if "pull_request" not in issue:
                known[issue_number] = issue
        except HTTPError as error:
            if error.code != 404:
                raise
    errors = validate(pr, known, repository)
    for issue_number, issue in known.items():
        current = request(f"issues/{issue_number}")
        if "pull_request" in current or required_metadata(issue) != required_metadata(current):
            print("A linked task changed during validation. Discard the result.")
            return None
    latest = request(f"pulls/{number}")
    if ((expected_identity is not None and pull_request_identity(latest) != expected_identity)
            or required_metadata(pr) != required_metadata(latest)):
        print("Metadata or HEAD changed during validation. Discard the result.")
        return None
    return errors


def check_pull_request(request, repository, number, expected_identity=None, *, automatic=False):
    # Only a PR signal pins the identity and HEAD across a fresh set of reads.
    attempts = 2 if expected_identity is not None else 1
    for _ in range(attempts):
        pr = request(f"pulls/{number}")
        if expected_identity is not None and pull_request_identity(pr) != expected_identity:
            print("The current pull request does not match the signal. No status is published.")
            return 0
        if pr["state"] != "open":
            print("The pull request is closed. No delivery state is inferred.")
            return 0
        sha = pr["head"]["sha"]
        if expected_identity is None:
            request(f"statuses/{sha}", {"state": "pending", "context": "Contribution metadata",
                                       "description": "Read current issue, label, owner and milestone data."})
        errors = validate_snapshot(request, repository, number, pr, expected_identity)
        if errors is not None:
            break
    else:
        print("No stable result. Check the next event or run manual validation.")
        return 1
    state = "failure" if errors else "success"
    run_url = f"{os.environ['GITHUB_SERVER_URL']}/{repository}/actions/runs/{os.environ['GITHUB_RUN_ID']}"
    request(f"statuses/{sha}", {"state": state, "context": "Contribution metadata",
                              "description": errors[0] if errors else "Issue, description, labels, owner and milestone are valid.",
                              "target_url": run_url})
    report_decision(number, sha, state, errors)
    # A delivered failure blocks the PR. Only manual dispatch also fails the
    # diagnostic run for a policy rejection. API and freshness failures still fail.
    return int(bool(errors) and not automatic)


def affected_pull_requests(request, repository, issue_number):
    """Read all open PR pages; an issue edit only rechecks its actual dependants."""
    result = []
    page = 1
    while True:
        batch = request(f"pulls?state=open&per_page=100&page={page}")
        result.extend(pr["number"] for pr in batch if issue_number in referenced_issues(pr.get("body"), repository))
        if len(batch) < 100:
            return result
        page += 1


def run_live():
    """Execute only from the trusted base branch on a GitHub-hosted runner."""
    repository = os.environ["GITHUB_REPOSITORY"]
    api = os.environ.get("GITHUB_API_URL", "https://api.github.com").rstrip("/")
    token = os.environ["GITHUB_TOKEN"]

    def request(path, data=None):
        payload = None if data is None else json.dumps(data).encode()
        req = Request(f"{api}/repos/{repository}/{path}", data=payload, headers={
            "Authorization": f"Bearer {token}", "Accept": "application/vnd.github+json",
            "X-GitHub-Api-Version": "2022-11-28", "Content-Type": "application/json",
        })
        with urlopen(req, timeout=30) as response:
            return json.load(response)

    event_name = os.environ.get("GITHUB_EVENT_NAME")
    if event_name == "workflow_run":
        try:
            with open(os.environ["GITHUB_EVENT_PATH"], encoding="utf-8") as payload:
                event = json.load(payload)
            repository_id = int(os.environ["GITHUB_REPOSITORY_ID"])
        except (KeyError, OSError, ValueError):
            print("Cannot read the workflow signal identity. No status is published.")
            return 0
        identity = signal_pull_request(request, event, repository, repository_id)
        if identity is None:
            print("No unique pull request matches the workflow signal. Use manual dispatch if a recheck is needed.")
            return 0
        return check_pull_request(request, repository, identity.number, expected_identity=identity, automatic=True)
    if os.environ.get("PR_NUMBER"):
        numbers = [int(os.environ["PR_NUMBER"])]
    else:
        issue_number = int(os.environ["ISSUE_NUMBER"])
        if issue_number < 1:
            raise ValueError("ISSUE_NUMBER must be positive.")
        numbers = affected_pull_requests(request, repository, issue_number)
    if any(number < 1 for number in numbers):
        raise ValueError("PR_NUMBER must be positive.")
    results = [check_pull_request(request, repository, number, automatic=event_name == "issues") for number in numbers]
    return int(any(results))


if __name__ == "__main__":
    try:
        sys.exit(run_live())
    except HTTPError as error:
        print(f"GitHub API request failed: HTTP {error.code}. No credential or response body is printed.", file=sys.stderr)
        sys.exit(1)
