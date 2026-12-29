# CODING_STANDARDS.md

Judgement standards enforced during PR review (loaded by reviewers, not on every implementation turn). Mechanical rules — comment length and references, test waits/needles/OS guards/quarantine traits, ADR links, Roslyn analyzers, and catalog/wire coverage tests — are enforced automatically by `./build.ps1` (`CommentHygiene`, `TestHygiene`, `DocsHygiene`) and CI. Do not restate those rules in review prose when the gate already fails on them.

For repo navigation and build/test commands, see [AGENTS.md](AGENTS.md).

## Non-negotiable design rules

1. The canonical input is semantic CRUD+ intent, never a low-level property script or reflection plan.
2. A generated LibLCM Mutation Plan is output-only. It may be previewed and recorded, never accepted as canonical input.
3. The caller supplies an already-loaded `LcmCache` and owns project lifecycle and persistence. When the caller does not own the project and intend to persist it, call `FwDataProjectLoader.LoadScratchCache`, not `LoadCache`.
4. One complete Proposal is one atomic LibLCM unit of work. Individual operation methods never commit or open independent transactions.
5. **Order is authoritative only where it is declared.** The runner honours declared dependencies (`requires`, `dependsOn`) and never infers one from array position. No two operations in a finalized Proposal may address the same slot — `(target, field, discriminator)`, where the discriminator is the writing system for `Multi*` fields and the member id for collections. See [ADR 0012](docs/adr/0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md).
6. Rebase may refresh baseline-relative evidence or unambiguous placement anchors. It may not alter target, verb, value, identity, create/delete intent, or operation order.
7. Unknown operation kinds and semantic properties are rejected. Tool metadata belongs only in explicit non-semantic `extensions`.
8. Portable entity IDs use a 22-character unpadded base64url suffix encoding exactly 128 bits. Prefix and provenance are optional and unenforced.
9. Never use `Guid.ToByteArray()` or `new Guid(byte[])` for canonical ID conversion. Use textual GUID/network byte order as specified in [docs/proposal-contract.md](docs/proposal-contract.md).
10. Same-type GUID collisions always warn about overwrite/reuse. Wrong-type collisions are genuine semantic conflicts unless an explicit storage-GUID override is authored.
11. Custom-field `flid` values are cache-local implementation details, never portable identity.
12. Diff is mechanical and linguistically unaware. Match entities only by exact canonical identity/GUID. Do not infer matches by forms, glosses, labels, fingerprints, or similarity.
13. Every LibLCM model member must be classified by a generated coverage inventory. Unclassified model changes fail CI.
14. Semantic snapshots follow LibLCM normalization conventions: NFD for plain Unicode and NFSC for rich strings. Text is NFD inside Motif (matching, keys, the parser, as in FieldWorks' `ParserWorker`) and NFC at every boundary a person or agent sees (JSON, files Motif writes, display, as FieldWorks saves `.fwdata`); input in either form is accepted and normalized before comparison. Route every user/agent-facing write through `OutputText` (`ProjectionJson`, `ReviewJson`, CLI writer); never change an internal key to NFC.
15. The runner is storage-agnostic. Do not add Git, database, review, permission, or hosting logic to it.
16. Do not vendor or submodule LibLCM. Use pinned packages with the opt-in override in [docs/local-libpalaso.md](docs/local-libpalaso.md).
17. **Every ADR opens with one or two sentences a non-specialist can read**, before any internal detail. State what changes for someone using the product and why it matters; then use internal vocabulary freely for the rest. A status line naming only machinery fails this rule.
18. **Linguistic decisions follow Andy Black's paper and guidance, and a judgement call belongs to whoever makes it** ([ADR 0004](docs/adr/0004-linguistic-decisions-follow-black-and-judgement-calls-are-the-linguists.md)). Derivational versus inflectional, and the same choice for reduplication, is a judgement a person or agent may make and record with a rationale. Whatever LibLCM can hold, Motif allows: refuse only an invalid model, never a preferred analysis, and let Grammar Health and Parsimony advise without blocking.
19. **Docs-only fast-forwards vs agent PRs.** The owner alone may commit ADRs, `AGENTS.md`, `CLAUDE.md`, `CODING_STANDARDS.md`, and `CONTEXT.md` straight to `main` (fast-forward only) to keep decisions visible. Agents always work in worktrees and land every change — docs included — through pull requests. `CLAUDE.md` points to `AGENTS.md`.
20. **Project store upgrades preserve authored data.** Opening an older project store carries Proposals and other authored data into a fresh current-schema store, retains the old store as a backup, and discards computed results for recomputation — except the Baseline group and Assessments with no Proposal, which are copied as-is when no crossed step lists them in its required `Changes`, their table definitions are unchanged, and the Baseline's projection version is current. Every step must state `Changes`, `[]` included. Upgrade output lists each computed result as kept or dropped with the command that rebuilds it. Newer schemas are refused. The machine store retains its own policy.

## Compatibility targets

**One runtime, one target: `net10.0`, everywhere.** Every Motif project — `SIL.Motif.Contract` included — targets `net10.0` and nothing else ([ADR 0018](docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md)). A separate FieldWorks invokes `motif` and reads JSON; it does not load a Motif assembly. The sealed `textediting/` library has its own target frameworks and rules ([docs/textediting-integration.md](docs/textediting-integration.md)).

- The machine database is the coordination boundary between Motif processes; one shipped artifact has one version, and processes do not peer through shared XML.
- All LibLCM-dependent projects pin `SIL.LCModel` through `SilVersions.props`.
- JSON response records live in `SIL.Motif.Contract` (no LibLCM reference, no explicit `System.Text.Json` pin). Their `LcmCache`-dependent builders remain in `SIL.Motif.Projection`.

### FieldWorks integration contract

At its save boundary, FieldWorks releases the project and calls `motif apply --all-pending`. It reads the exit code and the JSON fields `ok`, `applied`, `summary`, and failure `code`; it reloads after a confirmed Apply or an ambiguous reconciliation result. It references no Motif assembly and reads JSON rather than Motif's internal stores.

- On success, JSON is on stdout.
- On failure, `FailureEnvelope` (`ok: false`, `code`, `reason`, `message`, and `detail` when present) is on stderr and stdout is empty.
- A project with an unresolved reconciliation warning is refused with `apply.reconciliation-needed` (exit 4) until reconciled in Motif.
- A saved-but-unrecorded single Apply recovers by re-running `motif apply --proposal <id> --project <p>`: it records the Receipt only when the project's applied log holds the Proposal with a matching intent digest. While the warning stands, any Apply whose Proposal is absent from the log is refused with `apply.reconciliation-needed`.
- A command clears the warning only when it names saved-but-unrecorded Applies and none remains; a Save failure or an older warning with no boundary is cleared only by Refresh after a person inspects the project.

## Definition of done for each operation family

An operation family is complete only when it has:

- a closed schema;
- prose semantics;
- validation and lowering;
- preview effects;
- apply and read-back behavior;
- conflict/rebase behavior;
- semantic snapshot and diff support;
- positive, negative, rollback, round-trip, and conformance fixtures;
- a coverage-manifest mapping to the relevant LibLCM surface.

For a whole-graph owning delete, enumerate and bind every owned object, inspect all live incoming references, remove explicitly allowed external links before deletion, and verify that Apply removed every bound member. Generated delete kinds name one domain scope; they never authorize generic cascade deletion.

## Data-safety and fail-closed review checklist

Review diffs touching state transitions, external data, destructive commands, or user-supplied paths for:

- **Fail-closed on ambiguous state:** errors and missing prerequisites refuse with a typed code rather than silently succeeding, swallowing failures, or inventing fallback values.
- **State persisted across reruns:** when a run rejects, skips, or fails a bound row or input, verify the persisted state ensures the next run re-evaluates or re-parses it rather than masking it as fresh.
- **Destructive operation guards:** irreversible deletions (e.g. Texts) enforce person-only mode and verify incoming references before removing objects.
- **Readiness on partial/stopped states:** when an operation can stop or fail on multiple sides (e.g. before/after, primary/fallback), verify readiness reports reflect both sides accurately.
- **Edge-character sanitization:** user-, project-, or filename-derived strings written into markdown, JSON, shell/CLI hints, or logs neutralize control/separator characters (such as U+2028/U+2029, newlines, backticks) where they could break framing or rendering.
- **Licence and attribution notices:** any bundled or referenced external dataset/asset includes required licence and attribution notices (e.g. CC BY-SA for `SemDom.xml`) and reports load failures visibly.

## Help text, site, and media judgement rules

- Help and Guide pages are plain CommonMark read by `motif help` and the site — no front matter, MDX, or HTML.
- Cross-links use codes (`[text](cmd:assess)`, `[text](term:proposal)`, multi-word codes percent-encoded), targeting Released commands only.
- Every statement about the CLI must match the code. English (`src/SIL.Motif.Help/Content/en/`) is the source for Crowdin; keep prose out of code where a Title or Description belongs.
- Every committed image, video, and diagram belongs in `media.json` as `generated`, `source`, or `record`. Regenerate generated assets from their source with `./tools/Build-Media.ps1`.

## Decision and inventory maintenance

Edit a changed decision in its existing ADR; git keeps the history. Reserve new ADR numbers for new topics, never create supersession chains, and keep historical numbers in the ADR index crosswalk (`docs/adr/README.md`).

The raw LibLCM inventory currently lacks a committed generator. Until one exists, independently verify regenerated input and compare it with the committed inventory; classification alone does not prove raw inventory completeness.
