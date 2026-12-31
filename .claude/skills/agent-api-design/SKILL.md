---
name: agent-api-design
description: >-
  Use when adding, changing, renaming or removing a Motif CLI verb, MCP tool, option, argument,
  refusal, warning, permission or output shape, which MCP profile a tool belongs in, who may approve
  or apply, or a claim about what FieldWorks or HermitCrab does. Trigger on "add a verb", "new tool",
  "rename this option", "retire this command", "refusal", "warning", "permission", "approve",
  "should this be in the default profile".
---

# Agent API design

One CommandCatalog renders the CLI, the window and MCP ([ADR 0018](../../../docs/adr/0018-one-command-catalog-behind-the-cli-window-and-mcp.md),
[ADR 0009](../../../docs/adr/0009-assistants-reach-motif-through-one-agent-api.md)).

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
7. **A claim about FieldWorks or the engine needs grounding** ([ADR 0037](../../../docs/adr/0037-fieldworks-already-has-the-answer.md) D5).
8. **A write path proves the agent check covers it**, with a test per route.
9. **A new composer or changed `Exposure` regenerates the composer index:** `pwsh -NoProfile -Command '$env:MOTIF_UPDATE_GOLDEN=1; ./test.ps1 -Project SIL.Motif.Tests.Cli -Filter FullyQualifiedName~ComposerIndexTests'`.

## Pick the branch

- **New or changed verb or tool:** [references/checklist.md](references/checklist.md). Measure the call log
  first for a new verb, a retirement or a profile change ([references/call-log.md](references/call-log.md));
  a refusal tweak or a Help fix does not need it.
- **Refusal or warning:** [references/grounding.md](references/grounding.md), then checklist item 4.
- **Anything that writes, approves or applies:** [references/permissions.md](references/permissions.md).
- **Retiring or renaming something:** [references/retiring.md](references/retiring.md).
- **Writing a plugin skill:** [references/plugin-skills.md](references/plugin-skills.md).
- **Weekly re-cut from the logs:** [references/recut.md](references/recut.md).
- **Why the rules are what they are:** [references/decisions.md](references/decisions.md).

Help, goldens and `plugin/skills/` lines change in the same PR as the verb.
