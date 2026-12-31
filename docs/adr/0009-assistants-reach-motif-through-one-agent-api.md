# 0009. Assistants reach Motif through one agent API

**Status:** Accepted, 2026-11-14.

**Amended 2026-11-17:** Hand-analysis annotation and its full-fidelity Home boundary.

**Amended 2026-11-30:** Advanced AI mode and the AI Handoff are retired ([ADR 0038](0038-advanced-ai-mode-and-the-ai-handoff-are-retired.md)); D3, D12, D13 and D14 are removed and D16 is cut to the Try a Word export.

**Amended 2026-12-04:** D1: only Released commands whose agent class is not HumanOnly become MCP tools (`CommandSurfacePolicy.IsAgentEligible`). The Autonomous surface is CLI only. An Autonomous verb becomes a tool by moving to Released, for a named caller and with its agent permission route tested. `guide list`, `guide check` and `guide decide` moved this way. This replaces the 2026-12-01 amendment, which said every Autonomous command becomes a tool.

**Amended 2026-12-02:** D1: the target is that every CLI verb is an MCP tool except an explicit list for a person or the CLI (approvals, Apply, discarding another run's Drafts). The current list is longer than that target and is pinned by a test; the owner's target list is set in #980, which will cut it.

**Amended 2026-12-04:** D1: a CLI call counts as a person; agents are told apart by MCP. Rules 1-4 under D1.

**Amended 2026-12-31 (owner):** D1: how an agent's version of a person's decision is named.

## Context

An assistant needs to discover a linguistic Composer, draft a change, measure it, read what happened and
revise before handing it over. The command line and MCP must teach the same workflow. A bundled tunnel lets
ChatGPT reach the same local server.

## Decisions

### D1. One catalog defines the CLI and MCP renderings

Every CLI verb is an MCP tool, with the same arguments (snake_case of the flag names) and the same
response JSON, except an explicit list a person or the CLI keeps, set by the owner and pinned exactly by
`HumanOnlyListTests`. HumanOnly is the agent class of that list and nothing else. It has four groups:
approvals (`remove-analysis`, `source approve`, `parsimony negative confirm`, `parsimony negative retract`); Apply and store
restore (`apply`, `apply --all-pending`, `apply --proposal`, `store restore`); `delete --proposal`; and edits to the
`[gate]` policy, which is a configuration file and has no verb. `remove-pending-change` is not on it: an agent removes
a pending change only when an agent staged it, and one a person staged, or with no recorded stager, is refused naming
those changes (owner decision, 2026-12-05). Discarding is not on it: a Draft and a Proposal record
their creator (the call-log identity over MCP, the user at the CLI), and over MCP `discard-draft`,
`defer`, `undefer` and `supersede` act only on the caller's own; another caller's is refused with `proposal.not-yours`,
naming the creator, and a row recorded before creators were kept reads as unknown, which is someone else's. The CLI runs every
HumanOnly verb. Developer-surface verbs and the `compose-*` editors opted out with `ExposeAsAgentTool = false` stay off
MCP for now; `ToolSurfaceTests` pins what is not a tool. A lane worker
discovers, authors, runs Trials and reads results through MCP alone; the lead approves, gates and Applies through the CLI.
A file a tool writes (`out`, `write_words`) resolves a relative path against the server's working directory and is never
overwritten without `force`, the same as on the CLI.
Which tools a profile offers is separate (D11).

Who is calling is decided by the route, not by guesswork (owner, 2026-12-04):

1. A Motif CLI call counts as a person. An agent is told apart by MCP.
2. `--autonomous` and `MOTIF_AUTONOMOUS` stay unchanged as an opt-in. A lane that passes them is held to agent
   rules: no approvals, people-only verbs refused. `MOTIF_AGENT` and `MOTIF_LANE` grant or withhold no permission.
   `CallerIdentity.IsAgent` is unchanged.
3. Claude Desktop registers Motif as MCP only.
4. Claude Code gets guidance: use Motif through MCP, and ask the person before using the CLI, unless the developer has
   said "act on my behalf". The full text is the Help page `guide:agents/start-here`.

Naming follows weight (owner, 2026-12-31). The plain word, such as Ruling or Opinion, means a person's decision. When an
agent's version carries less weight, its name is the plain word with "Agent" in front, and the word "Agent" is always shown.
Where the author changes nothing about the weight, as with an Answer or a Comment, there is one term and the author is
shown. Attestation and Objection become Agent Approval and Agent Disapproval (#2847).

The agent API consists of Released catalog commands whose agent class is not HumanOnly.
Developer commands and HumanOnly effects do not become tools; the Autonomous surface stays CLI-only. CLI verbs and MCP tools render one definition
and response, including the same refusal code, reason, message, detail and next step. No capability or
interpretation belongs to one rendering alone. Every command-bearing skill and guide shows both routes.
Descriptions derive from catalog metadata, Help Title/Description and request-field documentation, never
handwritten copies. Glossary terminology binds tool descriptions too; profile verbosity reaches every
handler. There is no separate tool-group design.

Apply by a person, and store deletion, remain unavailable to MCP; unattended Autonomous Apply stays outside it. “Finalize” is used consistently, not finish,
submit or commit. Individual older drafting/removal commands are Released; the default profile
consolidates them under the tools below rather than exposing a primitive route.

`discard-draft` hard-deletes a Draft that was never finalized. It refuses the pending-changes Draft, which belongs to the person's window. It is a Released agent tool that acts only on a Draft the caller created.
The Autonomous audience is a catalog surface of its own beside Released and Developer: it holds the CLI commands an autonomous run drives, is listed in help with its switch (`MOTIF_AUTONOMOUS=1` or `--autonomous`), and is not rendered as tools. A verb that an agent needs over MCP moves to Released.
`MOTIF_DEVELOPER_COMMANDS` stays for true developer diagnostics only; a refusal for a command that moved names the
Autonomous switch.

All Proposal writes continue through the one Apply orchestration and its evidence gates. Hand analysis has
its own bounded semantic annotation command, shared by CLI and MCP, with no Proposal or Apply Receipt.
An Annotation command class permits only these immediate actions and conveys no grammar Apply power.
CLI can record explicitly asserted speaker or analyst intent. Audit names the actual caller and supplied
source; it must never relabel an agent as a person. Automatic parser intake approves nothing.
MCP describes annotation as an immediate write and requires the host's ordinary write confirmation.
Supplied labels are not verified identity, and an MCP caller cannot claim a person as its operator.

### D2. The default profile has seven always-loaded tools

| Tool | Effect | Role |
| --- | --- | --- |
| `motif_projects` | read | List Known projects |
| `motif_read` | read | Project `view`: overview, grammar, lexicon, word, texts, proposals |
| `motif_find_composer` | read | Find a Composer by linguistic goal/Subject with schema, example and Subject Help |
| `motif_trace` | read | Read a word against the project, or a Proposal's collected Trial result |
| `motif_results` | read | Page a Proposal's Trial results by aspect |
| `motif_proposal` | write | `action`: start, rationale, trial, finalize, withdraw |
| `motif_compose` | write | One or more Composer steps and operations to remove |

Server instructions begin with a short complete map. Reads never write, preserving hosts' write-confirmation
behaviour. Each action/view accepts only its arguments; irrelevant arguments refuse. A single compose step
and a batch use one call. The full evaluation profile exposes one tool per Composer and the older separate
tools to measure equivalence; it is not required for normal sessions and no other profile is retained.
Request and Comment capabilities remain on the shared catalog under ADRs 0007 and 0008.

The completed hand-analysis surface adds a distinct annotation tool to the default profile; it never
hides live writes behind the Draft compose tool. Until the writer and Home prerequisites are implemented,
only the CLI read-only check is exposed; there is no hand-analysis MCP route.

### D3. (Retired) Advanced AI mode no longer gates tools

The mode is gone. Every Released command whose agent class is not HumanOnly is a tool, always; the guard is the
agent class and the profile, not a setting. An overview names missing prerequisites such as no Baseline or no
worker, rather than presenting plausible empty project data.

### D4. Every call names a Known project; the server has no current project

The MCP server starts without `--project`. Each project-specific tool takes `project`, identifying a Known
project; project discovery lists them. Only a person adds a Known project through Motif's open action or
CLI; no agent tool adds one. One conversation may work across projects, but a Proposal belongs to exactly
one. Repeating a change in two projects makes separate Proposals, each Dry Run, Trialled, Finalized and
Applied independently, with each Rationale naming the other.

### D5. Draft measurement is bound to content and Baseline

A Draft can be Dry Run and Trialled. Evidence names its content digest and the project Baseline and counts
only for that exact pair. Finalizing unchanged content preserves the evidence. Applying a different
Proposal changes the project, making older evidence stale. There is no merge other than Apply.
Stored evidence lacking required identity keys is refused, not silently reinterpreted.

The assistant loop is draft, Dry Run as part of Trial, inspect results, revise, Finalize. The workflow
resource and skills are generated or tested against the real tools. Finalize is not a prerequisite for
checking a Draft.

### D6. A Trial collects the Proposal's evidence once

A Trial includes Dry Run, grammar warnings and Parsimony, measured-word parses and timings, standing
against human decisions, changes from Baseline, and parser explanations for changed or still-failing
words. A repeat creates a new Trial. Result reads compute nothing live on the Proposal. `motif_results`
offers `summary`, `warnings`, `changes`, `decisions`, `parsimony`, `timing`, `word` and `object`, all paged
as needed. An uncollected aspect says **not collected**; a word outside the Trial says **not measured**
and explains how to include it. A Proposal word read uses collected evidence, not a fresh parse of its
scratch copy. Tracing and inspecting the current project remain available.

Inline Trial summary orders: words that should not parse but now do; words that parsed but no longer do;
cases the parser did not finish; other changed analyses; counts. Incomplete work is never called rejection.
The full Difference is paged by category. A project Assessment may also be run without a Proposal.
Readiness uses current, exactly bound evidence; latest-Trial selection and report shape follow ADRs 0020
and 0021 rather than an MCP-specific rule.

### D7. Find Composers by Subject and linguistic goal

Discovery uses `motif_find_composer`, and authoring `motif_compose`, without depending on host tool search.
A Composer's linguistic-intent name is its CLI verb and compose-step `verb`. Subjects form a closed catalog:
grammar Subjects are Phenomena (sound inventory, natural classes, rules/environments, conditioned
allomorphy, templates/slots, agreement/features, noun class/gender, inflection classes, stem alternation,
infixation and reduplication); other Subjects cover lexicography, description, texts/analyses and Parsimony
rulings. A new Subject arrives with its first Composer and Help page explaining order and pitfalls.

Each Composer supplies translatable example goals searched with its Title and Description. Missing Subject,
Help or example goals fails the build. A Composer is never language-specific. Agents never stage Layer 0
primitives, including behind a Trial; no gated escape route exists. The long tail is served by adding
Composers with linguistic policy, under ADR 0013.

### D8. A Composer is declared once and verified through the real write path

When existing operation kinds suffice, add the Runner intent record, closed parser and lowering step;
refuse unknown properties and compare IDs by identity. Add one Commands definition with verb, provenance
name, closed field shape, exposure, Subjects, replacement rules, batch label and related objects as needed.
Add Help Title/Description, field documentation, two to four language-independent goals and a Help page.
Tests cover positive cases, refusals, Dry Run and Apply read-back on a blank project, and real-parser
behaviour when parsing is the point.

Generate CLI usage/dispatch, catalog entry, compose membership/schema, discovery results, full-profile tool
and descriptions from that definition. A new operation family also needs closed schema, semantics,
validation/lowering, preview effects, Apply/read-back, conflict/update-baseline behaviour, snapshot/diff,
positive/negative/rollback/round-trip/conformance coverage and a manifest row. New Composers should take days,
not weeks, without weakening those requirements. Test inputs follow
[ADR 0002](0002-grammar-data-never-belongs-in-motif.md).

### D9. Responses have consistent names and actionable refusals

Tools use `motif_<verb>` or `motif_<verb>_<noun>` and snake_case arguments; `proposal` and `project` mean the
same thing everywhere. Return IDs exactly with prefixes; `detail` is concise by default or detailed.
Responses above about 4000 tokens page instead of inlining. Every paged read takes the same pair, an opaque `cursor` and a `limit`, and returns a string
`nextCursor` that is absent on the last page; there are no page numbers, offsets, `after` cursors or
per-tool continuation fields. A malformed cursor or an out-of-range limit refuses with `paging.invalid`, the one code every paged read uses for either; no per-command cursor or page code exists. The largest limit is 200, except phonology examples, whose largest limit is 100 because of the serialized page-size cap. Proposal label, Rationale, Comments and
operation citations follow [ADR 0007](0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md).
Every Proposal response says whether a person commented since Rationale was set and tells the agent to
read it when needed; no server-initiated turn is assumed.

Refusal codes come from one closed registry mapping reason, hint and next step across CLI, MCP and Help.
Name the missing precondition and the call that satisfies it in the caller's rendering. A read unable to
look must refuse with why, never return zeros or an empty list as if it looked. Obvious successful next
steps appear in `next`.

### D10. Command material in skills is generated; playbooks are authored once

Generate command routes on both renderings, the Subject index and CLI/tool crosswalk. Hand-author one
playbook: choose a Subject, cite source, start with a Rationale, read the person's Comments, compose, Trial,
read results, Finalize and record evidence, explaining how returned IDs feed later calls. Build validation
rejects unresolved tools, verbs and Help links.

### D11. Surface changes are versioned and measured

Before 1.0 renames have no aliases or deprecated arguments; post-1.0 stability is a later decision.
Release notes include generated tool-list differences. Composer retirement/merging is free because stored
Proposals contain operations and only name Composers as provenance.

Each Subject has a small public-test-grammar task across differing language types, evaluated by
[ADR 0010](0010-measuring-agents-fairly.md). Record calls/errors, turns, tokens, wall time, refusal codes
and whether the expected Composer was found. Grade the resulting grammar, never the call sequence.
Real-session activity stays local and records tool, Composer, refusal code and whether the next call used
the tool named by the previous `next`; arguments are not compared. Read earlier log lines with missing
fields blank. `motif activity` reads the named session log; a default log for every session is undecided.
Nothing is sent elsewhere.

### D12-D14. (Retired) The Handoff, its orientation and its format links

The file Handoff and its pasted header are removed ([ADR 0038](0038-advanced-ai-mode-and-the-ai-handoff-are-retired.md)). An assistant reads
the grammar, Texts and Assessments through the MCP tools. The format documents Motif still owns are
`docs/handoff/trace-diagnostic-format.md` and `grammar-health-format.md`, linked at a pinned ref; PanGloss owns
`docs/formats/`.

### D15. Measured parsing and explanatory tracing retain distinct meanings

An Assessment collection has a merged timed batch phase, then selected traced/unmerged word re-parses in
the same logical run. All comparable timings come from the batch; tracing may amplify the search and is
bounded separately. Selection includes typed words, Texts and entries; typed words need not exist in the
project. Trace choices include typed words, the N slowest and all words of selected Texts. Show count and
cost (parser steps with measured time); impose no fixed trace-count ceiling. When narrowing, prefer typed
words, then failures/limit-hits, then slowest words.

Publish the retained invocation after the batch and before traces. Traces join as available. Cancelling
traces preserves the Assessment marked partial with counts. A trace's own cap/timeout cannot lose batch
evidence. Keep the full parser tree when supplied, with per-word outcome, recorded steps, completion,
distinct failure reasons and deepest named rule; do not prune to presumed important branches. Linked or
inline trace material is addressed from the word's Assessment record. The contained invocation contract
belongs to ADR 0019.

Do not promise partial trees from a killed process: the parser writes its tree only on completion.
A clean exit does not prove that a hidden step cap was not reached. Without an explicit parser completion
signal, report only what is known, never `complete` by inference; batch tracing remains an upstream
capability rather than a second public run.

### D16. A one-word trace preserves the diagnostic and its Baseline

Try a Word exports the displayed diagnostic unchanged with its captured Baseline, even if a newer Baseline
exists. That route runs neither another Assessment nor another trace.

Preserve PanGloss fields and summarize only reason codes actually in the tree, not neighbouring events.
Use `completion: "unknown"` for clean exit without cap information, `incomplete` for an explicit stop and
`not-run` for an invalid word shape. The window's "Copy for a chat model" is removed ([ADR 0038](0038-advanced-ai-mode-and-the-ai-handoff-are-retired.md)). Released `motif trace` and `motif trace --load` have Help and the same typed
interpretation for live and saved diagnostics.

### D17. ChatGPT reaches local stdio MCP through a supervised bundled tunnel

Ship pinned OpenAI `tunnel-client` with adjacent cloudflared in the per-runtime Velopack payload. On explicit
Connect, Motif launches its hidden uncatalogued `motif tunnel-supervise` for each `init` and `run`. It
forwards tunnel output; tunnel-client wraps adjacent `motif mcp` using a private temporary local-stdio
profile. Do not expose the machine as a separate public server or run two clients for one tunnel ID:
replicas cannot route stdio sessions.

On Windows the supervisor enters a kill-on-close Job before starting the tunnel, which inherits membership.
On Unix it creates a separate session/process group first; Linux also makes it a child subreaper. Watch
the owner Motif PID and process-start identity. Owner death, closed input, tunnel exit, Disconnect,
desktop-session close and unexpected supervisor exit invoke cleanup. On Unix send group SIGTERM then
SIGKILL after a grace period only while the recorded leader's start identity matches. If unverifiable,
enumerate and signal only members whose resolved executables are inside the recorded bundle directory.
Linux uses `/proc` groups/executables and kernel start ticks; macOS uses `proc_listpgrppids`/`proc_pidpath`
from [Apple libproc](https://github.com/apple-oss-distributions/xnu/blob/main/libsyscall/wrappers/libproc/libproc.h).

Keep a locked run record per owner with owner PID/start, tunnel PID/start and actual executable; Unix also
records group, leader identity and resolved bundle directory before tunnel start. Startup and pre-Connect
recovery stop only a dead owner's matching group, independently of the current install path. Never
interrupt a live owner. With verified leader, retain the record until no live group member remains; with
unverifiable leader, leave unrelated members alone and drop it when no verified bundled executable remains.
On Windows the Job kills the supervisor/tree. Tunnel-client may restart a failed stdio child; Motif never
automatically restarts a failed tunnel. A later Connect starts fresh.

### D18. Tunnel credentials and package inputs have explicit boundaries

The runtime key has Tunnels Read and Use access. Store it only in Windows Credential Manager, macOS
Keychain or Linux Secret Service. Pass it via supervisor to the tunnel in `CONTROL_PLANE_API_KEY`, never
arguments, Motif files or logs. If Linux libsecret/Secret Service is absent, hold it only in memory and
explain that re-entry is needed. Profiles name the variable, never embed its literal value.

Pin every supported archive and verify SHA-256 before extraction; a missing pin blocks packaging. Keep
both executables adjacent. Include tunnel-client's Apache-2.0 licence/NOTICE and cloudflared's licence
information and upstream third-party report. Upstream contracts are the
[OpenAI secure MCP tunnels guide](https://developers.openai.com/api/docs/guides/secure-mcp-tunnels) and
[tunnel-client configuration](https://github.com/openai/tunnel-client/blob/master/docs/configuration.md); packaging cannot assume an unpinned installed client.

## Open

Live account validation has not established eligible ChatGPT plan tiers, Plus/Pro write-tool permission,
desktop-app connector support or caller identity visible to Motif. Plan and workspace policy may affect
availability. This ADR does not claim a hands-on account/tunnel test. Post-1.0 tool stability and a default
activity log remain undecided.

## Consequences

The same semantic work is discoverable and readable through CLI, local assistants and the remote connector.
Trials remain the sole source of Proposal evidence. Host limitations produce explicit missing/unverified
results rather than plausible answers or invented trace completeness. Credentials and supervised processes remain bound to their owning installation.
