import copy
import importlib.util
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from task_fixture import valid_issue
from urllib.error import HTTPError
from unittest.mock import mock_open, patch
from urllib.parse import parse_qs, urlsplit


sys.path.insert(0, str(Path(__file__).parents[1]))

MODULE = Path(__file__).parents[1] / "contribution_metadata.py"
spec = importlib.util.spec_from_file_location("contribution_metadata", MODULE)
metadata = importlib.util.module_from_spec(spec)
spec.loader.exec_module(metadata)


def valid_pr():
    return {
        "title": "ci: check contribution metadata",
        "body": """## Problem
Changes need an issue and a verifiable result.
## Changes
Add a metadata check that reads current repository data.
## Verification
Run the checker tests and inspect the current-head status.
## Risk and recovery
Revert this workflow if it blocks valid contributions.
## Related work
Refs #42.
""",
        "labels": [{"name": "type:process"}, {"name": "area:documentation"}],
        "assignees": [{"login": "lumenpearson"}],
        "milestone": {"title": "G4 — Interface and documentation"},
    }


class MetadataTests(unittest.TestCase):
    def errors(self, pr):
        return metadata.validate(pr, {42: valid_issue()}, "lumenpearson/cdpiui")

    def test_complete_current_metadata_passes(self):
        self.assertEqual([], self.errors(valid_pr()))

    def test_missing_each_required_field_fails(self):
        for field in ["title", "body", "labels", "assignees", "milestone"]:
            with self.subTest(field=field):
                pr = valid_pr()
                pr[field] = None
                self.assertTrue(self.errors(pr))

    def test_unrelated_and_nonexistent_issue_references_fail(self):
        for reference in ["https://github.com/other/repo/issues/42", "#999", "#42fake", "issue 42", "https://github.com/lumenpearson/cdpiui/pull/42"]:
            with self.subTest(reference=reference):
                pr = valid_pr()
                pr["body"] = pr["body"].replace("Refs #42.", reference)
                self.assertTrue(self.errors(pr))

    def test_repository_issue_url_passes(self):
        pr = valid_pr()
        pr["body"] = pr["body"].replace("#42", "https://github.com/lumenpearson/cdpiui/issues/42")
        self.assertEqual([], self.errors(pr))

    def test_reference_only_in_fenced_example_does_not_pass(self):
        pr = valid_pr()
        pr["body"] = pr["body"].replace("Refs #42.", "```text\nRefs #42\n```")
        self.assertTrue(self.errors(pr))

    def test_reference_only_in_inline_example_does_not_pass(self):
        pr = valid_pr()
        pr["body"] = pr["body"].replace("Refs #42.", "For example, `Refs #42`.")
        self.assertTrue(self.errors(pr))

    def test_blank_or_placeholder_section_fails(self):
        for value in ["", "TODO", "Describe your checks here.", "- [ ] TODO"]:
            with self.subTest(value=value):
                pr = valid_pr()
                pr["body"] = pr["body"].replace("Run the checker tests and inspect the current-head status.", value)
                self.assertTrue(self.errors(pr))

    def test_one_type_and_at_least_one_area_are_required(self):
        for labels in [[], [{"name": "bug"}], [{"name": "type:bug"}], [{"name": "area:security"}], [{"name": "type:bug"}, {"name": "type:security"}, {"name": "area:security"}]]:
            with self.subTest(labels=labels):
                pr = valid_pr()
                pr["labels"] = labels
                self.assertTrue(self.errors(pr))

    def test_unknown_taxonomy_values_fail(self):
        pr = valid_pr()
        pr["labels"] = [{"name": "type:invented"}, {"name": "area:invented"}]
        self.assertTrue(self.errors(pr))

    def test_an_extra_unsupported_area_is_different_from_a_missing_area(self):
        pr = valid_pr()
        pr["labels"] = [{"name": "type:security"}]
        missing = self.errors(pr)
        pr["labels"].extend([{"name": "area:security"}, {"name": "area:store"}])
        extra = self.errors(pr)
        self.assertIn("Set at least one", missing[0])
        self.assertIn("unsupported", extra[0].lower())
        pr["labels"].pop()
        self.assertEqual([], self.errors(pr))

    def test_metadata_correction_and_removal_are_rechecked(self):
        pr = valid_pr()
        pr["milestone"] = None
        self.assertTrue(self.errors(pr))
        pr["milestone"] = valid_pr()["milestone"]
        self.assertEqual([], self.errors(pr))
        pr["assignees"] = []
        self.assertTrue(self.errors(pr))

    def test_hostile_text_is_only_data(self):
        pr = copy.deepcopy(valid_pr())
        pr["title"] = "fix: handle $(echo attack) and `echo attack` as text"
        pr["body"] += "\n<script>never_execute()</script>"
        self.assertEqual([], self.errors(pr))

    def test_milestone_must_be_a_gate(self):
        pr = valid_pr()
        pr["milestone"] = {"title": "Unscoped work"}
        self.assertTrue(self.errors(pr))

    def test_non_object_payload_fails(self):
        for pr in [None, [], "text"]:
            with self.subTest(pr=pr):
                self.assertTrue(self.errors(pr))


class LiveStatusTests(unittest.TestCase):
    def run_with_latest(self, change, issue_change=None, latest_issue_change=None):
        pr = valid_pr()
        pr.update(state="open", head={"sha": "a" * 40, "repo": {"pushed_at": "2026-11-10T12:00:00Z"}})
        latest = copy.deepcopy(pr)
        change(latest)
        issue = valid_issue()
        if issue_change:
            issue_change(issue)
        latest_issue = copy.deepcopy(issue)
        if latest_issue_change:
            latest_issue_change(latest_issue)
        reads = iter([pr, issue, latest_issue, latest])
        writes = []

        def request(req, timeout):
            self.assertEqual(timeout, 30)
            if req.data:
                writes.append((req.full_url, json.loads(req.data)))
                value = {}
            else:
                value = next(reads)
            return io.BytesIO(json.dumps(value).encode())

        env = {"GITHUB_REPOSITORY": "lumenpearson/cdpiui", "PR_NUMBER": "10",
               "GITHUB_TOKEN": "unit-test-placeholder", "GITHUB_SERVER_URL": "https://github.com",
               "GITHUB_RUN_ID": "123"}
        with patch.dict(metadata.os.environ, env, clear=True), patch.object(metadata, "urlopen", side_effect=request):
            result = metadata.run_live()
        return result, writes

    def test_unrelated_repository_activity_does_not_leave_status_pending(self):
        result, writes = self.run_with_latest(lambda pr: pr["head"]["repo"].update(pushed_at="2026-11-10T12:00:01Z"))
        self.assertEqual(0, result)
        self.assertEqual(["pending", "success"], [data["state"] for _, data in writes])
        self.assertTrue(all(url.endswith("/statuses/" + "a" * 40) for url, _ in writes))

    def test_incomplete_linked_issue_publishes_failure(self):
        result, writes = self.run_with_latest(lambda pr: None, lambda issue: issue.update(body="Only an incomplete note."))
        self.assertEqual(1, result)
        self.assertEqual("failure", writes[-1][1]["state"])

    def test_head_change_does_not_publish_success_for_stale_validation(self):
        result, writes = self.run_with_latest(lambda pr: pr["head"].update(sha="b" * 40))
        self.assertEqual(1, result)
        self.assertEqual(["pending"], [data["state"] for _, data in writes])

    def test_irrelevant_embedded_metadata_does_not_leave_status_pending(self):
        changes = [lambda pr: pr["milestone"].update(open_issues=9, closed_issues=6),
                   lambda pr: pr["labels"][0].update(color="ffffff", description="New description"),
                   lambda pr: pr["assignees"][0].update(avatar_url="https://example.invalid/avatar")]
        for change in changes:
            with self.subTest(change=change):
                result, writes = self.run_with_latest(change)
                self.assertEqual(0, result)
                self.assertEqual(["pending", "success"], [data["state"] for _, data in writes])

    def test_linked_issue_change_does_not_publish_stale_success(self):
        result, writes = self.run_with_latest(lambda pr: None, latest_issue_change=lambda issue: issue.update(body="Changed task contract."))
        self.assertEqual(1, result)
        self.assertEqual(["pending"], [data["state"] for _, data in writes])

    def test_required_metadata_change_does_not_publish_stale_success(self):
        result, writes = self.run_with_latest(lambda pr: pr.update(assignees=[]))
        self.assertEqual(1, result)
        self.assertEqual(["pending"], [data["state"] for _, data in writes])


class IssueEventTests(unittest.TestCase):
    def test_issue_event_delivers_failure_then_success_when_the_contract_is_repaired(self):
        pr = signal_pr()
        page = [{"number": 10, "body": pr["body"]}]
        env = {"GITHUB_REPOSITORY": "lumenpearson/cdpiui", "GITHUB_TOKEN": "unit-test-placeholder",
               "GITHUB_EVENT_NAME": "issues", "ISSUE_NUMBER": "42", "GITHUB_SERVER_URL": "https://github.com",
               "GITHUB_RUN_ID": "123"}
        broken = dict(valid_issue(), state="closed")
        for issue, expected in [(broken, "failure"), (valid_issue(), "success")]:
            with self.subTest(expected=expected):
                reads = iter([page, pr, issue, issue, pr])
                writes = []

                def request(req, timeout):
                    if req.data:
                        self.assertTrue(req.full_url.endswith("/statuses/" + pr["head"]["sha"]))
                        writes.append(json.loads(req.data)["state"])
                        return io.BytesIO(b"{}")
                    return io.BytesIO(json.dumps(next(reads)).encode())

                with patch.dict(metadata.os.environ, env, clear=True), patch.object(metadata, "urlopen", side_effect=request):
                    self.assertEqual(0, metadata.run_live())
                self.assertEqual(["pending", expected], writes)

    def test_all_open_pr_pages_are_checked_for_the_edited_issue(self):
        pages = []

        def request(path):
            pages.append(path)
            if path.endswith("page=1"):
                return [{"number": n, "body": "## Related work\nRefs #999."} for n in range(1, 100)] + [
                    {"number": 100, "body": "## Related work\nRefs #42."}]
            return [{"number": 101, "body": "## Related work\nhttps://github.com/lumenpearson/cdpiui/issues/42"},
                    {"number": 102, "body": "## Related work\n`Refs #42`"},
                    {"number": 103, "body": "## Related work\nhttps://github.com/other/repo/issues/42"}]

        self.assertEqual([100, 101], metadata.affected_pull_requests(request, "lumenpearson/cdpiui", 42))
        self.assertEqual(2, len(pages))

    def test_unrelated_issue_event_does_not_write_a_status(self):
        env = {"GITHUB_REPOSITORY": "lumenpearson/cdpiui", "GITHUB_TOKEN": "unit-test-placeholder",
               "PR_NUMBER": "", "ISSUE_NUMBER": "42"}
        with patch.dict(metadata.os.environ, env), patch.object(metadata, "urlopen", return_value=io.BytesIO(b"[]")) as urlopen:
            self.assertEqual(0, metadata.run_live())
        self.assertEqual(1, urlopen.call_count)
        self.assertIsNone(urlopen.call_args.args[0].data)

    def test_related_issue_event_revalidates_the_affected_pr(self):
        env = {"GITHUB_REPOSITORY": "lumenpearson/cdpiui", "GITHUB_TOKEN": "unit-test-placeholder",
               "PR_NUMBER": "", "ISSUE_NUMBER": "42"}
        page = [{"number": 10, "body": "## Related work\nRefs #42."}]
        with patch.dict(metadata.os.environ, env), patch.object(metadata, "urlopen", return_value=io.BytesIO(json.dumps(page).encode())), \
                patch.object(metadata, "check_pull_request", return_value=1) as check:
            self.assertEqual(1, metadata.run_live())
        check.assert_called_once()
        self.assertEqual(("lumenpearson/cdpiui", 10), check.call_args.args[1:])


def signal_pr():
    pr = valid_pr()
    pr.update(id=100, number=10, state="open", created_at="2026-12-03T02:17:30Z",
              head={"sha": "a" * 40, "ref": "dev/a+b", "repo": {"id": 9}},
              base={"ref": "main", "repo": {"id": 9}})
    return pr


def signal_event(*associated):
    path = ".github/workflows/contribution-metadata-signal.yml"
    repository = {"id": 9, "full_name": "lumenpearson/cdpiui", "owner": {"login": "lumenpearson"}}
    return {"action": "completed", "repository": repository,
            "workflow": {"id": 80, "path": path},
            "workflow_run": {"workflow_id": 80, "path": path, "event": "pull_request",
                             "status": "completed", "conclusion": "success",
                             "repository": repository, "head_repository": repository,
                             "head_sha": "a" * 40, "head_branch": "dev/a+b",
                             "display_title": "Contribution metadata signal for PR 10",
                             "created_at": "2026-12-03T02:17:31Z", "pull_requests": list(associated)}}


class WorkflowSignalTests(unittest.TestCase):
    def run_signal(self, event, pr_reads=(), candidates=(), issue_reads=(), summary=None, fail_post=False):
        pr_reads = iter(pr_reads)
        issue_reads = iter(issue_reads)
        writes = []
        paths = []

        def request(req, timeout):
            url = urlsplit(req.full_url)
            path = url.path.removeprefix("/repos/lumenpearson/cdpiui/")
            paths.append(path)
            if req.data:
                if fail_post:
                    raise HTTPError(req.full_url, 403, "Forbidden", {}, None)
                writes.append((path, json.loads(req.data)))
                value = {}
            elif path == "pulls":
                self.assertEqual({"state": ["all"], "head": ["lumenpearson:dev/a+b"], "per_page": ["2"]},
                                 parse_qs(url.query))
                value = candidates
            elif path == "pulls/10":
                value = next(pr_reads)
            elif path == "issues/42":
                value = next(issue_reads, valid_issue())
            else:
                self.fail(f"Unexpected API read: {req.full_url}")
            return io.BytesIO(json.dumps(value).encode())

        env = {"GITHUB_REPOSITORY": "lumenpearson/cdpiui", "GITHUB_REPOSITORY_ID": "9",
               "GITHUB_EVENT_NAME": "workflow_run", "GITHUB_EVENT_PATH": "event.json",
               "GITHUB_TOKEN": "unit-test-placeholder", "GITHUB_SERVER_URL": "https://github.com",
               "GITHUB_RUN_ID": "123"}
        if summary is not None:
            env["GITHUB_STEP_SUMMARY"] = str(summary)
        with patch.dict(metadata.os.environ, env, clear=True), patch.object(metadata, "open", mock_open(read_data=json.dumps(event)), create=True), \
                patch.object(metadata, "urlopen", side_effect=request):
            result = metadata.run_live()
        return result, paths, writes

    def test_exact_association_posts_only_a_final_status(self):
        pr = signal_pr()
        result, paths, writes = self.run_signal(signal_event(pr), [pr, pr])
        self.assertEqual(0, result)
        self.assertEqual(["pulls/10", "issues/42", "issues/42", "pulls/10", "statuses/" + "a" * 40], paths)
        self.assertEqual([("success", "Contribution metadata", "https://github.com/lumenpearson/cdpiui/actions/runs/123")],
                         [(data["state"], data["context"], data["target_url"]) for _, data in writes])

    def test_missing_association_requires_a_unique_exact_api_match(self):
        pr = signal_pr()
        event = signal_event()
        event["workflow_run"]["path"] += "@refs/pull/10/merge"
        result, paths, writes = self.run_signal(event, [pr, pr], [pr])
        self.assertEqual(0, result)
        self.assertEqual(["pulls", "pulls/10"], paths[:2])
        self.assertEqual(["success"], [data["state"] for _, data in writes])

    def test_missing_association_with_no_unique_candidate_never_posts(self):
        for candidates in ([], [signal_pr(), dict(signal_pr(), id=101, number=11, state="closed")],
                           [dict(signal_pr(), created_at="2026-12-03T02:17:32Z")],
                           [dict(signal_pr(), number=11)]):
            with self.subTest(candidates=candidates):
                self.assertEqual((0, ["pulls"], []), self.run_signal(signal_event(), candidates=candidates))

    def test_unrelated_or_ambiguous_associations_never_fall_back(self):
        pr = signal_pr()
        for associated in ([pr, dict(pr, id=101, number=11)], [dict(pr, number=11)],
                           [dict(pr, base={"ref": "main", "repo": {"id": 99}})],
                           [dict(pr, head={"sha": "b" * 40, "ref": "dev/a+b", "repo": {"id": 9}})]):
            with self.subTest(associated=associated):
                self.assertEqual((0, [], []), self.run_signal(signal_event(*associated)))

    def test_unrelated_incomplete_or_malformed_signal_never_reads_or_posts(self):
        for field, value in (("workflow_id", 81), ("path", ".github/workflows/other.yml"), ("event", "push"),
                             ("conclusion", "cancelled"), ("display_title", "Other signal for PR 10"),
                             ("repository", {"id": 99, "full_name": "lumenpearson/cdpiui"}),
                             ("head_sha", "invalid"), ("head_repository", None), ("pull_requests", None)):
            with self.subTest(field=field):
                event = signal_event(signal_pr())
                event["workflow_run"][field] = value
                self.assertEqual((0, [], []), self.run_signal(event))

    def test_stale_or_closed_current_pull_request_never_posts(self):
        pr = signal_pr()
        for current in (dict(pr, id=101), dict(pr, state="closed"), dict(pr, base={"ref": "other", "repo": {"id": 9}}),
                        dict(pr, head={"sha": "b" * 40, "ref": "dev/a+b", "repo": {"id": 9}})):
            with self.subTest(current=current):
                self.assertEqual((0, ["pulls/10"], []), self.run_signal(signal_event(pr), [current]))

    def test_superseded_signal_never_writes_to_the_replacement(self):
        pr = signal_pr()
        for latest in (dict(pr, state="closed"), dict(pr, base={"ref": "other", "repo": {"id": 9}}),
                       dict(pr, head={"sha": "b" * 40, "ref": "dev/a+b", "repo": {"id": 9}})):
            with self.subTest(latest=latest):
                result, _, writes = self.run_signal(signal_event(pr), [pr, latest, latest])
                self.assertEqual((0, []), (result, writes))

    def test_signal_rechecks_all_metadata_before_posting_one_stable_decision(self):
        pr = signal_pr()
        missing = dict(pr, assignees=[])
        for old, current, expected in [(pr, missing, "failure"), (missing, pr, "success")]:
            with self.subTest(expected=expected):
                result, paths, writes = self.run_signal(signal_event(pr), [old, current, current, current])
                self.assertEqual(0, result)
                self.assertEqual(4, paths.count("pulls/10"))
                self.assertEqual(4, paths.count("issues/42"))
                self.assertEqual([("statuses/" + "a" * 40, expected)],
                                 [(path, data["state"]) for path, data in writes])

    def test_signal_does_not_reuse_the_first_issue_after_a_change(self):
        pr = signal_pr()
        closed = dict(valid_issue(), state="closed")
        issues = [valid_issue(), closed, closed, closed]
        result, paths, writes = self.run_signal(signal_event(pr), [pr, pr, pr], issue_reads=issues)
        self.assertEqual(0, result)
        self.assertEqual(4, paths.count("issues/42"))
        self.assertEqual(["failure"], [data["state"] for _, data in writes])

    def test_second_conflict_fails_without_a_status_or_an_unbounded_retry(self):
        pr = signal_pr()
        changed = dict(pr, assignees=[])
        result, paths, writes = self.run_signal(signal_event(pr), [pr, changed, changed, pr])
        self.assertEqual(4, paths.count("pulls/10"))
        self.assertEqual((1, []), (result, writes))

    def test_invalid_fresh_metadata_posts_failure_on_exact_head(self):
        pr = signal_pr()
        incomplete = dict(pr, assignees=[])
        result, _, writes = self.run_signal(signal_event(pr), [incomplete, incomplete])
        self.assertEqual((0, [("statuses/" + "a" * 40, "failure")]),
                         (result, [(path, data["state"]) for path, data in writes]))

    def test_repeated_rejections_are_delivered_and_correction_passes_on_the_same_head(self):
        pr = signal_pr()
        invalid = dict(pr, labels=pr["labels"] + [{"name": "area:store"}])
        with tempfile.TemporaryDirectory() as root:
            summary = Path(root) / "summary.md"
            for current, expected in [(invalid, "failure"), (invalid, "failure"), (pr, "success")]:
                result, _, writes = self.run_signal(signal_event(pr), [current, current], summary=summary)
                self.assertEqual(0, result)
                self.assertEqual(1, len(writes))
                path, data = writes[0]
                self.assertEqual("statuses/" + pr["head"]["sha"], path)
                self.assertEqual(("Contribution metadata", expected), (data["context"], data["state"]))
                self.assertLessEqual(len(data["description"]), 140)
                if expected == "failure":
                    self.assertIn("unsupported", data["description"].lower())
            text = summary.read_text(encoding="utf-8")
            self.assertIn("PR #10", text)
            self.assertIn(pr["head"]["sha"], text)
            self.assertIn("unsupported", text.lower())
            self.assertIn("success", text)

    def test_untrusted_label_text_cannot_enter_the_summary_or_description(self):
        pr = signal_pr()
        pr["labels"].append({"name": "area:input\n::error::not-a-command"})
        with tempfile.TemporaryDirectory() as root:
            summary = Path(root) / "summary.md"
            result, _, writes = self.run_signal(signal_event(pr), [pr, pr], summary=summary)
            self.assertEqual(0, result)
            self.assertEqual("failure", writes[0][1]["state"])
            self.assertNotIn("not-a-command", summary.read_text(encoding="utf-8"))
            self.assertNotIn("not-a-command", writes[0][1]["description"])

    def test_status_delivery_errors_fail_the_job_for_both_policy_results(self):
        pr = signal_pr()
        for current in [pr, dict(pr, assignees=[])]:
            with self.subTest(valid=bool(current["assignees"])), self.assertRaises(HTTPError):
                self.run_signal(signal_event(pr), [current, current], fail_post=True)


if __name__ == "__main__":
    unittest.main()
