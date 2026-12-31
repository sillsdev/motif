# AGENTS.md

**Boundary rule:** anything a deployed app (Vern, Paratext, a web app) would need — text intake, normalization, tokenizing, classification, parsing, or spell checking — belongs in PanGloss and Motif calls it; Motif builds grammars. See [ADR 0049](docs/adr/0049-deployable-tech-lives-in-pangloss-and-grammar-building-lives-in-motif.md).

**Cost limits:** builds, tests, and commands each have a limit in `tools/cost-limits.json` that warns, never fails, and only goes down; raising one needs the owner's yes. See [ADR 0050](docs/adr/0050-each-cost-has-one-limit-that-warns.md). Work follows the size of the change, not the project, and a test counts it: [ADR 0053](docs/adr/0053-work-follows-the-size-of-the-change.md).

**Grammar data ban:** commit schemas, contracts, lock references, retrieval tools, and generic fixture builders only — never grammar XML/JSON/YAML, FieldWorks project files, SQLite stores, backups, or serialized payloads of any provenance ([ADR 0002](docs/adr/0002-grammar-data-never-belongs-in-motif.md)).

**Linguistic decisions** follow Andy Black's paper and guidance. Derivational versus inflectional and similar judgement calls belong to the person or agent making them; what LibLCM can hold, Motif allows ([ADR 0004](docs/adr/0004-linguistic-decisions-follow-black-and-judgement-calls-are-the-linguists.md)).

**Every agent program follows these rules.** Rules live here, never in a file for one program; repo skills live in `.claude/skills`, which `.agents/skills.json` lists for `agy`.

## Core commands

Use these scripts instead of bare `dotnet` so hygiene gates run before compilation:

```
./build.ps1              # hygiene gates, then compile
./test.ps1               # build, then changed-files guard set (all levels)
./build.ps1 -HygieneOnly # grammar-data, comment, test, and docs hygiene
./build.ps1 -PrePush     # hygiene, analyzers on touched projects and the guard tests before push
```

- Local Debug builds skip Roslyn analyzers; `MOTIF_ANALYZERS=1` runs them locally and CI's `linux-build` enforces all of them as errors.
- Locally run only the test classes you changed and their closest neighbours, then push a draft PR. CI is the merge gate: PRs run the changed-files guard set on Ubuntu 22.04 (auto-escalating on high-blast-radius changes); the merge queue runs `-All` once. Land code only through the merge queue after review and green checks on the exact head commit.
- **Permanent CI cost rule (2026-12-17):** macOS CI runners run only on the nightly `schedule` and manual `workflow_dispatch`, never on `pull_request`, `merge_group`, or `push`.
- **Docs vs code landing:** the owner alone may fast-forward ADRs, `AGENTS.md`, `CLAUDE.md`, `CODING_STANDARDS.md`, and `CONTEXT.md` straight to `main`. Agents always use worktrees and PRs.

## Hygiene and vocabulary

- `./build.ps1` enforces comment hygiene, test hygiene, docs hygiene, and the grammar-data guard with zero tolerance. Run `tools/verify-comment-only.ps1` after a comment-only sweep.
- Edit a changed decision in its existing ADR (new number only for a new topic; keep historical numbers in `docs/adr/README.md`).
- **Vocabulary (ADR 0020):** `Proposal` replaces *change set*; `Dry Run` is the LibLCM-side evaluation; `Assessment` means a PanGloss run and nothing else. Pre-2026-07-31 docs use older words.

## Context pointers

- **Build/test/CI/locks/caches/ICU/output layout** → [docs/build-and-test.md](docs/build-and-test.md)
- **Changed-files test selection & local caps** → [docs/testing-changed-files.md](docs/testing-changed-files.md)
- **Slow-scale scheduled tests** → [docs/testing-slow-run.md](docs/testing-slow-run.md)
- **Touching `textediting/`** → [docs/textediting-integration.md](docs/textediting-integration.md) and `textediting/AGENTS.md`
- **Building against a local `libpalaso`** → [docs/local-libpalaso.md](docs/local-libpalaso.md)
- **Reviewing a PR, design rules, FieldWorks contract, or operation-family DoD** → [CODING_STANDARDS.md](CODING_STANDARDS.md)
- **Comment rules** → [.claude/skills/code-comments/SKILL.md](.claude/skills/code-comments/SKILL.md)
- **Adding, changing, renaming, or removing a CLI verb, MCP tool, option, or output shape** → [.claude/skills/agent-api-design/SKILL.md](.claude/skills/agent-api-design/SKILL.md)
- **Cross-platform code (child processes, env, locks, paths, natives, timestamps, UI) or non-Linux CI failure** → [.claude/skills/cross-platform/SKILL.md](.claude/skills/cross-platform/SKILL.md)
- **PR review, copy, landing, Jira, or test quarantine** → [docs/development-workflow.md](docs/development-workflow.md) (skills: `pr-preflight`, `pr-pitch`, `respond-to-review-comments`, `jira-bugfix`)
- **Interpreting Parsimony findings** → [plugin/skills/parsimony-review/SKILL.md](plugin/skills/parsimony-review/SKILL.md)
- **Canonical glossary (binding terms)** → [CONTEXT.md](CONTEXT.md)
- **Docs map, Help/site, and media** → [README.md](README.md), [docs/README.md](docs/README.md)
