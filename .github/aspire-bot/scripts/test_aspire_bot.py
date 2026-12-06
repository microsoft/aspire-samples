"""Tests for the Aspire Bot control plane. Run: python3 -m unittest discover -s .github/aspire-bot/scripts"""

import argparse
import json
import os
import unittest
from unittest import mock

import aspire_bot
from aspire_bot import (
    NOT_A_BOT_PR, Classification, classify, count_fix_attempts, decide, escalate_failing_ci, glob_to_regex,
    latest_verdict, load_policy, merge_approvals, merge_blockers, merges_enabled, push_provenance, resolve_mode,
    trip_breaker,
)

POLICY = load_policy()
BOT = "aspire-bot[bot]"
SHA = "a" * 40
OTHER_SHA = "b" * 40

CSPROJ_BUMP = """@@ -10,7 +10,7 @@
   <ItemGroup>
-    <PackageReference Include="Aspire.Hosting.Redis" Version="17.0.0" />
+    <PackageReference Include="Aspire.Hosting.Redis" Version="17.0.1" />
   </ItemGroup>"""

CSPROJ_NEW_PACKAGE = """@@ -10,6 +10,7 @@
   <ItemGroup>
     <PackageReference Include="Aspire.Hosting.Redis" Version="17.0.0" />
+    <PackageReference Include="Evil.Package" Version="1.0.0" />
   </ItemGroup>"""

CSPROJ_RENAME_PACKAGE = """@@ -10,7 +10,7 @@
-    <PackageReference Include="Aspire.Hosting.Redis" Version="17.0.0" />
+    <PackageReference Include="Aspire.Hosting.Rediss" Version="17.0.1" />"""

CI_PIN_BUMP = """@@ -50,7 +50,7 @@
-    - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
+    - uses: actions/checkout@0123456789abcdef0123456789abcdef01234567 # v7.0.2
@@ -20,1 +20,1 @@
-  ASPIRE_CLI_VERSION: '17.0.0'
+  ASPIRE_CLI_VERSION: '17.0.1'"""

CI_STEP_REMOVED = """@@ -100,5 +100,0 @@
-    - name: Test
-      run: dotnet test"""

CI_ACTION_SWAP = """@@ -50,1 +50,1 @@
-    - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
+    - uses: evil/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1"""

CI_STEP_MOVED = """@@ -10,3 +10,2 @@ jobs:
   build:
-      - run: dotnet test
       - run: echo build
@@ -40,2 +39,3 @@ jobs:
   deploy:
+      - run: dotnet test
       - run: echo deploy"""

CI_PINS_REORDERED = """@@ -20,2 +20,2 @@
-  ASPIRE_CLI_VERSION: '17.0.0'
-  DOTNET_VERSION: '10.0.100'
+  DOTNET_VERSION: '10.0.100'
+  ASPIRE_CLI_VERSION: '17.0.0'"""


NPM_BUMP = """@@ -5,1 +5,1 @@
-    "react": "^19.2.7",
+    "react": "^19.2.8","""

NPM_SOURCE_SWAP = """@@ -5,1 +5,1 @@
-    "react": "19.2.8",
+    "react": "1attacker/evil#0123456789abcdef0123456789abcdef01234567","""

YARN_REGISTRY = """@@ -9,1 +9,1 @@
-  resolved "https://registry.yarnpkg.com/react/-/react-19.2.7.tgz"
+  resolved "https://registry.yarnpkg.com/react/-/react-19.2.8.tgz\""""

YARN_UNTRUSTED = """@@ -9,1 +9,1 @@
-  resolved "https://registry.yarnpkg.com/react/-/react-19.2.7.tgz"
+  resolved "https://evil.example.com/react-19.2.8.tgz\""""

NPM_MIRROR = "https://ms-feed-25.pkgs.visualstudio.com/1es-public/_packaging/npm-public/npm/registry/"
REACT_OLD = {"version": "19.2.7", "resolved": "https://registry.npmjs.org/react/-/react-19.2.7.tgz"}
REACT_NEW = {"version": "19.2.8", "resolved": "https://registry.npmjs.org/react/-/react-19.2.8.tgz"}
LODASH_MIRROR = {"version": "4.17.21", "resolved": NPM_MIRROR + "lodash/-/lodash-4.17.21.tgz"}


def npm_lock(**packages):
    return json.dumps({"name": "app", "lockfileVersion": 3, "packages": {"": {"name": "app"}, **packages}}, indent=2)


def reader(base, head):
    return lambda path, side: base if side == "base" else head


def f(name, patch=None, status="modified", previous=None):
    entry = {"filename": name, "status": status, "patch": patch}
    if previous:
        entry["previous_filename"] = previous
    return entry


def pr(author=BOT, labels=(), draft=False, base="main", sha=SHA):
    return {"user": {"login": author}, "labels": [{"name": n} for n in labels], "draft": draft,
            "base": {"ref": base}, "head": {"sha": sha}, "number": 1}


def review(body, commit=SHA, login=BOT, when="2026-01-01T00:00:00Z"):
    return {"user": {"login": login}, "commit_id": commit, "body": body, "submitted_at": when}


LOW = Classification("low")
MEDIUM = Classification("medium")
HIGH = Classification("high", ["x"])


def lines(count):
    return "@@ -1,0 +1,%d @@\n" % count + "\n".join(f"+line {i}" for i in range(count))


class ModeTests(unittest.TestCase):
    def test_fail_closed(self):
        self.assertEqual(resolve_mode(None), "stopped")
        self.assertEqual(resolve_mode(""), "stopped")
        self.assertEqual(resolve_mode("go-wild"), "stopped")
        self.assertEqual(resolve_mode(" Active "), "active")
        self.assertEqual(resolve_mode("paused"), "paused")

    def test_merge_switch_needs_enabled(self):
        self.assertTrue(merges_enabled(" Enabled "))
        for raw in (None, "", "true", "on", "active"):
            with self.subTest(raw=raw):
                self.assertFalse(merges_enabled(raw))


class GlobTests(unittest.TestCase):
    def test_globs(self):
        self.assertTrue(glob_to_regex("**/*.md").match("README.md"))
        self.assertTrue(glob_to_regex("**/*.md").match("samples/a/README.md"))
        self.assertFalse(glob_to_regex(".github/workflows/*.lock.yml").match(".github/workflows/x/y.lock.yml"))
        self.assertTrue(glob_to_regex(".github/workflows/aspire-bot-*").match(".github/workflows/aspire-bot-retro.md"))


class ClassifyTests(unittest.TestCase):
    def tier(self, *files):
        return classify(list(files), POLICY).tier

    def test_version_bumps_are_low(self):
        self.assertEqual(self.tier(f("samples/a/A.csproj", CSPROJ_BUMP), f("README.md", "+x")), "low")
        self.assertEqual(self.tier(f(".github/workflows/ci.yml", CI_PIN_BUMP)), "low")
        self.assertEqual(self.tier(f("samples/js/package.json", NPM_BUMP)), "low")
        self.assertEqual(self.tier(f("samples/js/yarn.lock", YARN_REGISTRY)), "low")

    def test_dependency_source_swaps_are_high(self):
        self.assertEqual(self.tier(f("samples/js/package.json", NPM_SOURCE_SWAP)), "high")
        self.assertEqual(self.tier(f("samples/js/yarn.lock", YARN_UNTRUSTED)), "high")
        self.assertEqual(self.tier(f("samples/js/yarn.lock", '+  resolved "git+ssh://x"')), "high")
        self.assertEqual(self.tier(f("samples/js/yarn.lock", None)), "high")

    def test_non_version_changes_are_high(self):
        self.assertEqual(self.tier(f("samples/a/A.csproj", CSPROJ_NEW_PACKAGE)), "high")
        self.assertEqual(self.tier(f("samples/a/A.csproj", CSPROJ_RENAME_PACKAGE)), "high")
        self.assertEqual(self.tier(f(".github/workflows/ci.yml", CI_STEP_REMOVED)), "high")
        self.assertEqual(self.tier(f(".github/workflows/ci.yml", CI_ACTION_SWAP)), "high")
        self.assertEqual(self.tier(f("samples/a/Program.cs", "+x")), "high")
        self.assertEqual(self.tier(f("samples/a/A.csproj", None)), "high")
        self.assertEqual(self.tier(f("samples/a/A.csproj", CSPROJ_BUMP, status="added")), "high")
        self.assertEqual(self.tier(), "high")

    def test_moved_or_reordered_lines_are_not_version_only(self):
        self.assertEqual(self.tier(f(".github/workflows/ci.yml", CI_STEP_MOVED)), "high")
        self.assertEqual(self.tier(f(".github/workflows/ci.yml", CI_PINS_REORDERED)), "high")

    def test_self_control_files_are_high_even_if_markdown(self):
        for path in [".github/workflows/aspire-bot-improver.md", ".github/aspire-bot/policy.json",
                     ".github/policies/auto-merge.yml", ".github/workflows/aspire-bot-triage.lock.yml",
                     ".github/workflows/shared/aspire-bot.md", ".github/agents/agentic-workflows.md",
                     ".github/dependabot.yml", "build/build.sh"]:
            with self.subTest(path=path):
                self.assertEqual(self.tier(f(path, "+x")), "high")

    def test_rename_into_low_path_is_still_checked(self):
        self.assertEqual(self.tier(f("docs/x.md", "+x", status="renamed", previous="samples/a/Program.cs")), "high")


class MediumTierTests(unittest.TestCase):
    def classify(self, *files, blocker=None):
        return classify(list(files), POLICY, medium_blocker=blocker)

    def test_small_trusted_sample_fix_is_medium(self):
        result = self.classify(f("samples/a/Program.cs", lines(10)), f("samples/a/A.csproj", CSPROJ_BUMP))
        self.assertEqual((result.tier, result.reasons), ("medium", []))

    def test_untrusted_provenance_is_high(self):
        result = self.classify(f("samples/a/Program.cs", "+x"), blocker="octocat pushed to its branch")
        self.assertEqual(result.tier, "high")
        self.assertIn("octocat pushed to its branch", result.reasons[0])
        self.assertEqual(classify([f("samples/a/Program.cs", "+x")], POLICY).tier, "high")
        self.assertIn(NOT_A_BOT_PR, classify([f("samples/a/Program.cs", "+x")], POLICY).reasons[0])

    def test_limits(self):
        self.assertEqual(self.classify(f("samples/a/Program.cs", lines(101))).tier, "high")
        self.assertEqual(self.classify(*[f(f"samples/a/F{i}.cs", "+x") for i in range(6)]).tier, "high")
        self.assertEqual(self.classify(f("samples/a/logo.png", None, status="added")).tier, "high")

    def test_sensitive_files_inside_samples_stay_high(self):
        for path in ["samples/a/nuget.config", "samples/a/NuGet.Config", "samples/js/.npmrc", "samples/js/.yarnrc.yml",
                     "samples/a/Dockerfile", "samples/a/Dockerfile.dev", "samples/a/run.sh", "samples/a/setup.ps1",
                     "samples/java/mvnw", "samples/java/mvnw.cmd", "samples/java/.mvn/wrapper/maven-wrapper.properties",
                     "samples/a/Custom.targets", "samples/a/Custom.props", "tests/SamplesIntegrationTests/AppHostTests.cs"]:
            with self.subTest(path=path):
                self.assertEqual(self.classify(f(path, "+x")).tier, "high")
        self.assertEqual(self.classify(f("samples/a/Directory.Build.props", CSPROJ_BUMP)).tier, "low")


class NpmLockfileTests(unittest.TestCase):
    PATH = "samples/js/package-lock.json"

    def tier(self, base, head, status="modified"):
        return classify([f(self.PATH, "+x", status=status)], POLICY, reader(base, head)).tier

    def test_registry_bump_is_low_beside_unchanged_mirror_entries(self):
        base = npm_lock(**{"node_modules/react": REACT_OLD, "node_modules/lodash": LODASH_MIRROR})
        head = npm_lock(**{"node_modules/react": REACT_NEW, "node_modules/lodash": LODASH_MIRROR})
        self.assertEqual(self.tier(base, head), "low")
        self.assertEqual(self.tier(None, npm_lock(**{"node_modules/react": REACT_NEW}), status="added"), "low")

    def test_added_or_changed_packages_must_resolve_from_the_registry(self):
        base = npm_lock(**{"node_modules/react": REACT_OLD})
        for entry in ({"version": "19.2.8", "resolved": "https://evil.example.com/react-19.2.8.tgz"},
                      {"version": "19.2.8", "resolved": NPM_MIRROR + "react/-/react-19.2.8.tgz"},
                      {"version": "github:attacker/react#0123456"},
                      {"resolved": "../evil", "link": True}):
            with self.subTest(entry=entry):
                self.assertEqual(self.tier(base, npm_lock(**{"node_modules/react": entry})), "high")

    def test_formatting_cannot_hide_a_source(self):
        base = npm_lock(**{"node_modules/react": REACT_OLD})
        head = base.replace(f'"resolved": "{REACT_OLD["resolved"]}"',
                            '"resolved"\n        :   "https://evil.example.com/react-19.2.8.tgz"')
        self.assertEqual(self.tier(base, head), "high")

    def test_unreadable_lockfiles_are_high(self):
        lock = npm_lock(**{"node_modules/react": REACT_NEW})
        self.assertEqual(self.tier(lock, "{not json"), "high")
        self.assertEqual(self.tier(lock, None, status="removed"), "high")
        self.assertEqual(classify([f(self.PATH, "+x")], POLICY).tier, "high")


class VerdictTests(unittest.TestCase):
    def test_bound_to_head_sha(self):
        body = f"aspire-bot-verdict: approve\naspire-bot-reviewed-sha: {SHA}"
        self.assertEqual(latest_verdict([review(body)], BOT, SHA, POLICY), "approve")
        self.assertIsNone(latest_verdict([review(body, commit=OTHER_SHA)], BOT, SHA, POLICY))
        stale = f"aspire-bot-verdict: approve\naspire-bot-reviewed-sha: {OTHER_SHA}"
        self.assertIsNone(latest_verdict([review(stale)], BOT, SHA, POLICY))

    def test_only_bot_reviews_count(self):
        body = f"aspire-bot-verdict: approve\naspire-bot-reviewed-sha: {SHA}"
        self.assertIsNone(latest_verdict([review(body, login="someone")], BOT, SHA, POLICY))

    def test_footer_must_be_unambiguous(self):
        quoted = (f"> aspire-bot-verdict: approve\n> aspire-bot-reviewed-sha: {SHA}\n\nProblems found.\n"
                  f"aspire-bot-verdict: request-changes\naspire-bot-reviewed-sha: {SHA}")
        self.assertIsNone(latest_verdict([review(quoted)], BOT, SHA, POLICY))
        not_last = f"aspire-bot-verdict: approve\naspire-bot-reviewed-sha: {SHA}\nMore text"
        self.assertIsNone(latest_verdict([review(not_last)], BOT, SHA, POLICY))
        quoted_only = f"> aspire-bot-verdict: approve\n> aspire-bot-reviewed-sha: {SHA}"
        self.assertIsNone(latest_verdict([review(quoted_only)], BOT, SHA, POLICY))

    def test_newest_wins(self):
        old = review(f"aspire-bot-verdict: approve\naspire-bot-reviewed-sha: {SHA}", when="2026-01-01T00:00:00Z")
        new = review(f"**aspire-bot-verdict: request-changes**\naspire-bot-reviewed-sha: `{SHA}`", when="2026-01-02T00:00:00Z")
        self.assertEqual(latest_verdict([old, new], BOT, SHA, POLICY), "request-changes")


class DecideTests(unittest.TestCase):
    def decide(self, p, mode="active", c=LOW, verdict="approve", attempts=0):
        return decide(p, mode, c, verdict, attempts, BOT, POLICY)

    def test_eligible_bot_pr_merges_and_never_gets_persistent_label(self):
        d = self.decide(pr())
        self.assertTrue(d.merge)
        self.assertNotIn("auto-merge", d.add_labels)
        self.assertIn("auto-merge", self.decide(pr(labels=["auto-merge"])).remove_labels)

    def test_dependabot_does_not_need_verdict_but_honors_request_changes(self):
        self.assertTrue(self.decide(pr(author="dependabot[bot]"), verdict=None).merge)
        d = self.decide(pr(author="dependabot[bot]", labels=["auto-merge"]), verdict="request-changes")
        self.assertFalse(d.merge)
        self.assertIn("auto-merge", d.remove_labels)

    def test_disarms_when_not_active(self):
        for mode in ("paused", "stopped"):
            d = self.decide(pr(labels=["auto-merge"]), mode=mode, c=None if mode == "stopped" else LOW)
            self.assertFalse(d.merge)
            self.assertEqual(d.remove_labels[:1], ["auto-merge"])
        self.assertEqual(self.decide(pr(labels=["auto-merge"]), mode="stopped", c=None).add_labels, [])

    def test_blockers(self):
        self.assertFalse(self.decide(pr(), c=HIGH).merge)
        self.assertIn("needs-human-review", self.decide(pr(), c=HIGH).add_labels)
        self.assertFalse(self.decide(pr(), verdict=None).merge)
        self.assertFalse(self.decide(pr(labels=["aspire-bot:hold"])).merge)
        self.assertFalse(self.decide(pr(labels=["needs-human-review"])).merge)
        self.assertFalse(self.decide(pr(draft=True)).merge)
        self.assertFalse(self.decide(pr(base="release")).merge)
        exhausted = self.decide(pr(), verdict="request-changes", attempts=3)
        self.assertTrue(exhausted.needs_human)

    def test_repository_kill_switches_block_merges(self):
        d = decide(pr(), "active", LOW, "approve", 0, BOT, POLICY, blockers=["`ASPIRE_BOT_MERGE` is not `enabled`"])
        self.assertFalse(d.merge)
        self.assertIn("`ASPIRE_BOT_MERGE` is not `enabled`", d.reasons)

    def test_github_auto_merge_is_disarmed_on_bot_prs_only(self):
        armed = dict(pr(), auto_merge={"merge_method": "squash"})
        self.assertTrue(self.decide(armed, mode="stopped", c=None).disable_auto_merge)
        self.assertFalse(self.decide(pr()).disable_auto_merge)
        self.assertFalse(self.decide(dict(armed, user={"login": "octocat"})).disable_auto_merge)

    def test_humans_are_untouched(self):
        d = self.decide(pr(author="octocat", labels=["auto-merge"]), mode="stopped")
        self.assertIsNone(d.merge)
        self.assertEqual((d.add_labels, d.remove_labels), ([], []))

    def test_medium_tier_merges_only_approved_bot_prs(self):
        d = self.decide(pr(labels=["aspire-bot:tier-low"]), c=MEDIUM)
        self.assertTrue(d.merge)
        self.assertEqual((d.add_labels, d.remove_labels), (["aspire-bot:tier-medium"], ["aspire-bot:tier-low"]))
        self.assertFalse(self.decide(pr(), c=MEDIUM, verdict=None).merge)
        dependabot = self.decide(pr(author="dependabot[bot]"), c=MEDIUM, verdict=None)
        self.assertFalse(dependabot.merge)
        self.assertTrue(dependabot.needs_human)


class MergeApprovalTests(unittest.TestCase):
    APPROVER = "microsoft-github-policy-service[bot]"

    def approval(self, review_id, commit=SHA, login=APPROVER, state="APPROVED"):
        return {"id": review_id, "user": {"login": login}, "commit_id": commit, "state": state}

    def test_only_a_policy_approval_on_the_head_counts(self):
        reviews = [self.approval(1), self.approval(2, login="octocat"), self.approval(3, state="COMMENTED")]
        self.assertEqual(merge_approvals(reviews, SHA, POLICY, keep=True), (True, []))
        self.assertEqual(merge_approvals(reviews, OTHER_SHA, POLICY, keep=True), (False, [1]))

    def test_ineligible_pull_requests_lose_every_policy_approval(self):
        reviews = [self.approval(1), self.approval(2, commit=OTHER_SHA)]
        self.assertEqual(merge_approvals(reviews, SHA, POLICY, keep=False), (False, [1, 2]))


class MergeRevalidationTests(unittest.TestCase):
    def test_fresh_copy_must_still_be_eligible(self):
        fresh = dict(pr(), state="open")
        self.assertEqual(merge_blockers(fresh, SHA, POLICY, "main"), [])
        self.assertTrue(merge_blockers(dict(fresh, head={"sha": OTHER_SHA}), SHA, POLICY, "main"))
        self.assertTrue(merge_blockers(dict(fresh, state="closed"), SHA, POLICY, "main"))
        self.assertTrue(merge_blockers(dict(pr(draft=True), state="open"), SHA, POLICY, "main"))
        for label in ("aspire-bot:hold", "needs-human-review", "aspire-bot:stop"):
            with self.subTest(label=label):
                self.assertTrue(merge_blockers(dict(pr(labels=[label]), state="open"), SHA, POLICY, "main"))


class FixAttemptTests(unittest.TestCase):
    def test_every_fixer_run_counts_not_only_pushes(self):
        commits = [{"commit": {"message": "Fix build [aspire-bot fix]"}}]
        attempt = {"user": {"login": BOT}, "body": f"Couldn't fix it.\naspire-bot-fix-attempt: {SHA}"}
        self.assertEqual(count_fix_attempts(commits, [attempt] * 3, BOT, POLICY), 3)
        self.assertEqual(count_fix_attempts(commits, [], BOT, POLICY), 1)
        self.assertEqual(count_fix_attempts([], [dict(attempt, user={"login": "someone"})], BOT, POLICY), 0)


class FakeGitHub:
    repo = "o/r"

    def __init__(self, comments=()):
        self.comments = list(comments)
        self.writes = []

    def get(self, path, paginate=False):
        return self.comments if "/comments" in path else [{"number": 7}]

    def write(self, method, path, payload=None):
        self.writes.append((method, path, payload))


class BreakerTests(unittest.TestCase):
    def test_trips_once_per_cause(self):
        gh = FakeGitHub()
        self.assertTrue(trip_breaker(gh, POLICY, "ci:abc", "CI failed on main."))
        self.assertIn(("POST", "repos/o/r/issues/7/labels", {"labels": ["aspire-bot:stop"]}), gh.writes)
        cleared = FakeGitHub(comments=[gh.writes[-1][2]])
        self.assertFalse(trip_breaker(cleared, POLICY, "ci:abc", "CI failed on main."))
        self.assertEqual(cleared.writes, [])


class RoutedGitHub:
    """Answers GET requests from the first route whose key appears in the path."""
    repo = "o/r"

    def __init__(self, routes):
        self.routes = routes
        self.writes = []

    def get(self, path, paginate=False):
        for key, value in self.routes.items():
            if key in path:
                if isinstance(value, Exception):
                    raise value
                return value
        raise AssertionError(f"unexpected GET {path}")

    def write(self, method, path, payload=None):
        self.writes.append((method, path, payload))


class ProvenanceTests(unittest.TestCase):
    def pull(self, repo="o/r"):
        return {"number": 1, "head": {"ref": "aspire-bot/fix", "repo": {"full_name": repo}}}

    def provenance(self, activity, repo="o/r"):
        return push_provenance(RoutedGitHub({"/activity": activity}), self.pull(repo), BOT)

    def test_only_bot_pushes_are_trusted(self):
        bot = {"actor": {"login": BOT}}
        self.assertIsNone(self.provenance([bot, bot]))
        self.assertIn("octocat", self.provenance([bot, {"actor": {"login": "octocat"}}]))
        self.assertIn("unknown", self.provenance([bot, {"actor": None}]))

    def test_unverifiable_branches_are_not_trusted(self):
        self.assertIsNotNone(self.provenance([]))
        self.assertIsNotNone(self.provenance(RuntimeError("HTTP 403")))
        self.assertIsNotNone(self.provenance([{"actor": {"login": BOT}}], repo="fork/r"))


class FailingCiTests(unittest.TestCase):
    RUN = {"head_sha": SHA, "html_url": "https://example.test/run/1"}

    def gh(self, comments=()):
        doctor = [{"number": 5, "labels": [{"name": "aspire-bot:ci-failure"}]},
                  {"number": 6, "labels": [{"name": "aspire-bot:ci-failure"}, {"name": "needs-human-review"}]}]
        return RoutedGitHub({"labels=aspire-bot%3Aci-failure": doctor, "labels=aspire-bot%3Astatus": [{"number": 7}],
                             "/comments": list(comments)})

    def test_flags_ci_doctor_items_and_notifies_once_per_commit(self):
        gh = self.gh()
        escalate_failing_ci(gh, POLICY, "main", self.RUN)
        self.assertIn(("POST", "repos/o/r/issues/5/labels", {"labels": ["needs-human-review"]}), gh.writes)
        self.assertNotIn("repos/o/r/issues/6/labels", [path for _, path, _ in gh.writes])
        comment = gh.writes[-1]
        self.assertEqual(comment[1], "repos/o/r/issues/7/comments")
        self.assertIn("#5, #6", comment[2]["body"])
        again = self.gh(comments=[comment[2]])
        escalate_failing_ci(again, POLICY, "main", self.RUN)
        self.assertNotIn("repos/o/r/issues/7/comments", [path for _, path, _ in again.writes])


class MergeCommandTests(unittest.TestCase):
    """The merge job rechecks signals that can change after reconcile without moving the head SHA."""
    APPROVED = f"aspire-bot-verdict: approve\naspire-bot-reviewed-sha: {SHA}"
    CHANGES = f"aspire-bot-verdict: request-changes\naspire-bot-reviewed-sha: {SHA}"

    def run_merge(self, ci="success", verdicts=(APPROVED,), author=BOT):
        reviews = [{"id": 1, "user": {"login": POLICY["mergeApprover"]}, "commit_id": SHA, "state": "APPROVED"}]
        reviews += [review(body, when=f"2026-01-0{i + 1}T00:00:00Z") for i, body in enumerate(verdicts)]
        gh = RoutedGitHub({
            "actions/workflows/": {"workflow_runs": [{"conclusion": ci, "head_sha": OTHER_SHA, "html_url": "u"}]},
            "/check-runs": {"check_runs": [{"started_at": "t", "status": "completed", "conclusion": "success"}]},
            f"commits/{OTHER_SHA}/pulls": [],
            "/commits?sha=": [],
            "/issues?state=open": [],
            "/pulls/1/reviews": reviews,
            "/pulls/1": dict(pr(author=author), state="open"),
        })
        get = gh.get
        gh.get = lambda path, paginate=False: {"default_branch": "main"} if path == "repos/o/r" else get(path, paginate)
        env = {"GITHUB_REPOSITORY": "o/r", "ASPIRE_BOT_MODE": "active", "ASPIRE_BOT_MERGE": "enabled"}
        args = argparse.Namespace(bot_login=BOT, candidates=json.dumps([{"number": 1, "sha": SHA}]), dry_run=False)
        with mock.patch.dict(os.environ, env), mock.patch.object(aspire_bot, "GitHub", lambda repo, dry_run: gh), \
                mock.patch.object(aspire_bot, "write_summary"):
            aspire_bot.merge_command(args)
        return [w for w in gh.writes if w[1].endswith("/merge")]

    def test_merges_when_still_eligible(self):
        self.assertEqual(len(self.run_merge()), 1)

    def test_default_branch_ci_failing_after_reconcile_blocks_merge(self):
        self.assertEqual(self.run_merge(ci="failure"), [])

    def test_newer_verdict_after_reconcile_blocks_merge(self):
        self.assertEqual(self.run_merge(verdicts=(self.APPROVED, self.CHANGES)), [])
        self.assertEqual(self.run_merge(verdicts=()), [])
        self.assertEqual(self.run_merge(author="dependabot[bot]", verdicts=(self.CHANGES,)), [])
        self.assertEqual(len(self.run_merge(author="dependabot[bot]", verdicts=())), 1)


if __name__ == "__main__":
    unittest.main()
