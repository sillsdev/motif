---
name: agent-api-design
description: >-
  Use when adding, changing, renaming or removing a Motif CLI verb, MCP tool, option, argument,
  refusal or output shape, or when deciding which MCP profile a tool belongs in. Holds the decisions
  (one CommandCatalog, a small default profile, no migrations and no legacy), the checklist for a
  new or changed surface, the call-log practice and the retirement procedure. Trigger on "add a
  verb", "new tool", "rename this option", "retire this command", "should this be in the default
  profile".
---

# Agent API design

Motif has one agent API: the CommandCatalog renders the CLI, the window and MCP
([ADR 0018](../../../docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md),
[ADR 0009](../../../docs/adr/0009-assistants-reach-motif-through-one-agent-api.md)). Every surface
change goes through the rules below. The default profile stays small; the surface does not grow by
one-offs.

## Rules

1. **No migrations, no legacy.** Owner standing order, 2026-11-27. A retired or renamed verb, tool,
   option or field is deleted in the same PR. No alias, shim, deprecation note, compat fallback or
   "formerly" text. The PR body lists every removed name, and the grammar lanes get that list with
   the rig build.
2. **One catalog.** Define a command once in the CommandCatalog. Never add a CLI-only or MCP-only
   copy. The window is not a reason to keep a verb; the GUI follows the catalog.
3. **Default profile stays small.** A tool joins the default profile only with a reason and, after
   its first week, call-log evidence. Everything else is reached by `motif_find_composer` or a full
   profile.
4. **Merge before adding.** If an existing tool covers the job, extend or merge it.
5. **Refusals carry `next`** on both surfaces, naming the call that fixes the problem.
6. **Sources are read in place** ([ADR 0024](../../../docs/adr/0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md)).
   A verb never copies a source into the store to make reading easier.

## First: what are agents actually calling?

Required before any surface change, and it is the first line of the PR description. Run the usage
and misuse queries in [docs/call-log.md](../../../docs/call-log.md), or `motif activity --log <calls folder>`
for a quick count, over the lane's MOTIF_CALL_LOG folder or the default one
([references/call-log.md](references/call-log.md) has the paths). Ask:

- Which surface do the lanes use (CLI, MCP, window)? A tool nobody can reach is not evidence of use.
- Is that what the skills prescribe? A verb in a skill that is never called, or a verb called thousands
  of times that no skill names, means the skill or the verb is wrong.
- Which calls repeat with the same arguments, page in a loop, or end in `user_error`? Fix the verb
  (one call that returns the whole answer, a `next` on the refusal) before adding another.
- Are lane scripts doing work a verb should do? Count lane `*.py` files that read the corpus or the
  store; each cluster is a candidate verb.

Cite the numbers (calls, misuse %, refusal codes, the date range) in the PR. Re-run the same query
after the lanes switch to the build and put the delta on the issue. An absent log (`lane=unknown`, no
`MOTIF_LANE`, zero calls on a surface) is itself a finding: fix the tag first.

## Before you add or change a surface

Work the checklist in [references/checklist.md](references/checklist.md). Skills and Help are part of
the surface: the same PR that adds, renames or removes a verb or tool updates `src/SIL.Motif.Help/Content/`,
the goldens, and every `plugin/skills/` line that names it. Grep both `motif <verb>` and `motif_<tool>`
in `plugin/` before you merge.

## Plugin skills disclose in layers

Agents read the top and stop, so the top must route.

1. `SKILL.md` is a short router: when to use it, the few verbs of the default path, and a link per
   next step. Target under 60 lines (#692 brings the three oversized skills under it); no tables of every verb, no worked examples.
2. `references/` holds the detail, one topic per file, linked from the line that needs it.
3. `motif help <topic>` holds verb syntax. A skill names the verb and points to Help; it never copies
   options. Prefer the one-call verb over a recipe of several calls.
4. Name the surface the agents really use. If the lanes run the CLI, give CLI verbs; mark MCP tools
   that are only in the full profile.
5. Every refusal and Help page ends in the next command (`next`), so an agent that misses the skill
   still lands on the right call.
6. No stale tense: no "until #NNN lands" once #NNN is closed, and no tool the catalog dropped.

## Re-cut from logs

Every week of real lane work (and after each profile or Help change), re-cut: aggregate the logs per
lane, tool and refusal code, list verbs never called, tools called outside their profile, repeated
calls and paging loops, and compare with what the skills prescribe. File one issue per finding
(retire, merge, one-call verb, skill fix). Share aggregates only, never raw lines.

## Measuring and retiring

- Call-log fields, settings and queries: [references/call-log.md](references/call-log.md).
- Removing a verb or tool cleanly: [references/retiring.md](references/retiring.md).
- Decisions with their ADR sources, and outside practice: [references/decisions.md](references/decisions.md).
