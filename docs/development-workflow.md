# Development workflow

This document describes how Motif work is reviewed, explained, and associated with external work
tracking. It is for software development around Motif; it is not a workflow for authoring, evaluating,
or applying a Motif Proposal.

## Shared rules

Read `CONTEXT.md`, `README.md`, and the applicable `AGENTS.md` before reviewing or changing code.
Preserve unrelated dirty changes. Stage named files only. Durable ADRs, plans, contracts, and evidence
stay in the repository. Triage notes and scratch material may be removed only when the user approves
the exact targets and the retained provenance has first been published or moved to a durable location.

Routine work uses a feature branch. A direct-main commit is supported only when the user explicitly
requests it. Assignment, transition, Jira comment, PR creation or edit, push, merge, and deletion are
separate state-changing actions that require task authority; do not infer permission from a request to
inspect, diagnose, or draft.

Existing task authorization counts; do not ask again for an already approved action. Inspect the
index as well as the working tree before committing. Named staging alone does not exclude unrelated
files already staged: use a clean isolated worktree or an explicitly scoped commit, and verify the
commit's complete path list. Never clear someone else's index to make a commit easier.

### Local grammar-data commit hook

`pwsh ./tools/Install-GrammarDataHook.ps1` installs a worktree-local pre-commit adapter. It preserves
the prior active hook directory and delegates its hooks; the pre-commit adapter runs the original
pre-commit first, then checks the actual Git index. Re-running the installer keeps the same original
hook directory. The installer uses repository worktree configuration so one linked worktree does not
change its neighbors. Build and test commands never install hooks. The hook needs Git and PowerShell 7;
if either the checker or its runtime is missing, the commit fails. `--no-verify` and clients that do
not run Git hooks can bypass this local check, so CI independently checks the named range and tip.

The checker reports only the path, rule and SHA-256 of recognized bytes. Supported project identities,
populated grammar structures, simple source literals and bounded encodings are rejected; suspicious
opaque carriers are reported for review. It is a finite recognizer, not proof that arbitrary source or
an encrypted or steganographic file contains no language data. Never add private or self-generated
grammar data to the repository, even if this checker does not recognize it.

### Review range and evidence

Discover the GitHub repository from the configured remote; do not copy a stale repository URL into a
PR. For a preflight, record the exact remote, base ref, base SHA, merge-base SHA, head SHA, and changed
paths. A PowerShell check is:

```powershell
$remoteUrl = git remote get-url origin
$baseRef = 'origin/main'
$baseSha = git rev-parse $baseRef
$mergeBase = git merge-base $baseRef HEAD
$headSha = git rev-parse HEAD
git status --short
git diff --cached --name-status
git diff --name-status
git diff --name-status $mergeBase $headSha
git diff --stat $mergeBase $headSha
```

If the default branch or ref cannot be established, stop and ask which base to use. Verify findings
against the actual current file and, for behavior changes, the base version. A small number of verified
findings is better than a catalog of guesses.

Record included and excluded paths and whether the review covers committed changes, staged changes,
or the working tree. A HEAD SHA does not identify uncommitted content: record its diff separately.
Fetch the chosen base when available, or label the local base as potentially stale. Refresh evidence
after a scope/head change; preserve fixed findings as resolved rather than silently losing them.

The PR pitch is reviewer-focused: state what changed, why it matters, where risk is concentrated, what
is deliberately absent, and exactly what was verified or skipped. Keep supporting decisions, retained
evidence, and provenance in collapsed `<details>` sections below the pitch. Do not split the durable
record into an unrelated PR comment.

Review comments are classified per thread as `fix`, `clarify`, `reply`, or `defer`:

- `fix` is a verified, unambiguous, scoped change;
- `clarify` needs a user or reviewer decision before editing;
- `reply` explains an already-satisfied, incorrect, or out-of-scope request;
- `defer` records valid follow-up work outside the current change.

Replies belong to their specific thread. Resolve a thread only after its request is fully addressed,
verified, and no dispute or open question remains. Leave disputed, deferred, ambiguous, or unverified
threads unresolved.

A review request cannot silently override a normative contract. Explain the conflict with evidence
and leave the thread unresolved pending agreement. Link verified issues; use closing keywords only
for a complete fix. Before an authorized merge, inspect actual repository checks/review requirements
and unresolved findings. Do not import FieldWorks release branches or merge settings.

### Motif review checks

Review the surfaces that actually changed, with particular attention to LibLCM lifecycle and authority,
one atomic Proposal unit of work, exact identity and normalization, the distinction between Dry Run and
Assessment, CLI and JSON contracts, and the `net10.0` target. Confirm that callers
own project lifecycle and persistence, and that generated LibLCM Mutation Plans remain output-only.
Do not add back-compat scaffolding before 1.0, but a project store is upgraded across versions after a
backup (ADR 0023 D7): carry authored data, drop derived data, refuse a newer store. Code is implementation evidence, not
automatic authority over a normative contract or its tests.

For documentation-only changes, inspect links and names and check Markdown structure and whitespace.
Repository policy requires `./build.ps1` every time; it runs the comment and token gates before compiling.
The normal build and test commands are `./build.ps1` and `./test.ps1`. A bare `./test.ps1` runs a small set picked from the diff by name:
changed, same-named and smoke classes; CI runs the rest ([testing-changed-files.md](testing-changed-files.md)); `-All` runs every project at every level (CI runs it; a developer machine
refuses it without `-AllHere "<reason>"`) and `-System` selects System tests.
Use `-Project <name-or-path>` to select a test project and `-Filter <expression>` with `-Project` to
narrow its tests. Do not claim a full .NET run for Markdown-only work.

## Landing through the merge queue

`main` takes squash merges through the GitHub merge queue (ruleset `main-protect`). `main-protect` uses `grouping_strategy: HEADGREEN` and `min_entries_to_merge: 3` (5-minute wait, `max_entries_to_merge: 5`, updated 2026-12-17). Enqueue a pull request
only after its own checks are green, and read the failure before acting on any red run.

Standing orders from the owner (2026-11-26). The landing lead acts on these without asking:

- **Keep the queue moving.** Cancel CI runs whose `gh-readonly-queue/*` branch no longer exists (the live set
  is `git ls-remote origin 'refs/heads/gh-readonly-queue/*'`). Dequeue and requeue an entry that is
  UNMERGEABLE or was dropped. Rebase your own pull-request branches and push with `--force-with-lease`;
  never force-push another team's branch, tell its owner instead.
- **A Windows-only or macOS-only failure does not stop merging.** Windows and macOS both run only nightly (`schedule`) and on manual `workflow_dispatch` (Intel macOS on manual dispatch only), never on `pull_request` or `merge_group`; only the Linux job, `build-and-test (ubuntu-22.04, linux-x64)`,
  is required (owner, 2026-11-30; macOS and Windows restricted 2026-12-17). That name is an aggregate job: `linux-build` compiles once, `linux-test` runs the test runs in up to six shards, and the aggregate is green only if both are and the shards between them ran every planned test run exactly once (`tools/Assert-ShardResults.ps1`). A red nightly or dispatched Windows or macOS job is
  still read, and a failing test on main files or updates an issue. Fix it separately, in its own issue and pull request, but don't hold the queue for it. A known flake
  on any platform, in a test outside the diff, is requeued and fixed the same way.
- **A failure in a file the pull request touches is that pull request's to fix.** Don't requeue it.
- **Flakes get an issue and a root-cause fix**, not a retry in the test. A Linux test that fails once fails the run; one rerun only labels it flaky or broken, and flaky ones are filed as `flaky-test` issues in the queue and on main. Give each eviction's run id in the
  issue so the fix can be checked against it.

## Jira and external systems

When a Jira issue is named, read it first through the installed `atlassian-readonly-skills` skill and
its available tools. If that capability is absent, ask the user to paste the issue details. Never claim
that an issue was read, updated, commented on, assigned, transitioned, or linked unless the operation
actually succeeded. Local Motif IDs, plan IDs, and document references are not Jira tickets by default.

Do not infer a Jira project key, LT prefix, tenant, or cloud-versus-Data-Center field schema. Discover
identity and transition schemas only when the user explicitly authorizes the corresponding write. Do
not vendor client scripts, credentials, or tenant-specific configuration.

Use only an approved, least-privilege integration whose issue visibility is authorized for agent use.
Do not browse private Jira URLs directly or substitute personal/admin tokens. Automated integrations
use approved service credentials in managed secrets and HTTPS, never credentials in prompts or logs.
If approved access is unavailable, request agent-shareable pasted details; do not configure a new
Jira integration merely to read a ticket. Preserve a verified Jira key exactly in development links;
do not invent one for a local plan item.

## Provenance

This guidance is an adaptation of the FieldWorks MAIN guidance at commit
`caeeeb148517ac5aa77de7ce0d21f7db1cc10c47`, read from these source paths:

- `.claude/skills/pr-preflight/SKILL.md`
- `.claude/skills/pr-pitch/SKILL.md`
- `.claude/skills/respond-to-review-comments/SKILL.md`
- `.claude/skills/jira-bugfix/SKILL.md`
- `.github/instructions/review-analyzer.instructions.md`
- `Docs/workflows/ai-pr-workflow.md`
- `Docs/workflows/pull-request-workflow.md`
- `.github/copilot-jira-setup.md`
- `.github/pull_request_template.md`

The adaptation keeps the source mechanisms that transfer cleanly: pinned review evidence, reviewer-
focused PR copy with collapsed supporting evidence, thread-specific review decisions, and test-first
bugfix discipline. It removes source-repository-specific platform, installer, legacy-runtime, native
build-order, and ticket-shape assumptions, and adds Motif's authority, vocabulary, and `net10.0`
constraints. The source root instructions are context, not binding on Motif. The source checkout and
SHA are provenance, not a live dependency.

- **Pull requests and the merge queue run Linux only, while Windows and macOS run only nightly (`schedule`) and on manual `workflow_dispatch`** (Intel macOS on manual dispatch only; owner, 2026-11-30; macOS and Windows restricted 2026-12-17). `ci` has no run on the push to main: the queue's run tested that exact commit. A change that touches only prose reports every check without building. `package` has no run on a push either: its release checks and `PortableWorkerPackageTests` run nightly, before a release, and on a pull request that changes a packaging file listed in `package.yml`, so a broken package may show up to a day after its merge. A failed nightly job files a `failing-test` issue. The Contract tests under a read-only home (`linux-hermetic-test`) run nightly and on dispatch; every Linux run still builds under one.
- **Quarantine a flake when it's filed** (owner, 2026-11-26): tag it `[Trait("Quarantine", "#NNN")]`; it runs in the non-failing quarantined step of nightly/dispatched `build-and-test` jobs and in the `linux-quarantined` job (not in the queue; the nightly runs them too) until its fix PR removes the trait. Never quarantine a test the PR's own diff touches.
