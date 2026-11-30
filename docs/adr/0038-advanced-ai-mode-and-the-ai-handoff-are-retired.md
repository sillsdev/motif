# 0038. Advanced AI mode and the AI Handoff are retired

**Status:** Accepted, 2026-11-30.

## Context

Two features existed to make an AI assistant useful before a good connection existed. **Advanced AI mode** was a
setting that kept the assistant-eligible commands and the MCP tools hidden until a person turned it on. The
**AI Handoff** wrote a folder of files (the grammar, Texts, results, a Python reader and an orientation page) and a
pasted header for a person to drag into a chat model.

Both cost more than they gave. The mode was on by default and gated nothing the agent class and the launch profile
do not already gate; it added a setting, a CLI verb, a file, a refusal and a setup step for every assistant. The
Handoff was a second, file-shaped route to evidence that the MCP tools already return, with its own writer, format
documents, Python helper, window panel, drag-out, copy buttons and refusal codes to keep in step with the first.

The owner decision of 2026-11-30: there is only hide or show Diagnostics; there is no Advanced AI mode; there is no
AI Handoff; assume no handoffs but that Claude Desktop or ChatGPT is installed.

## Decisions

### D1. There is no Advanced AI mode

`CommandSurface` is Released, Developer or Autonomous. Every command that was on the Advanced AI surface is Released.
A command is an MCP tool when its surface is Released and its agent class is not HumanOnly; the launch profile
chooses which of those tools are shown. No setting gates them. `motif settings advanced-ai`, the preference file
`advanced-ai-mode.json`, `MOTIF_ADVANCED_AI_MODE_PATH`, the `command.advanced-ai-mode-required` and
`advanced-ai.disabled` refusals, the `motif_advanced_ai_setup` MCP prompt and the Settings page's Assistant Access
group are deleted, with no alias. A saved Assistant Access group in a user's preferences is ignored on load, as the
earlier `AssistantConnections` and `AssistantAccess` groups already are.

### D2. There is no AI Handoff

The `handoff` CLI verb, its writer and Python reader, its eleven `handoff.*` refusal codes, the window's AI Handoff
panel, its folder and file-path copy buttons, its starter prompt and "try asking" questions, the pasted header, the
drag-out of its files, its Settings switch, and the Help pages that taught them are deleted. The FlexText-JSON and
Assessment-JSON writers existed only for it and are deleted with it.

An assistant reads the grammar, Texts and Assessments through the MCP tools. The window's Copy for a chat model on a Try a Word diagnostic is removed with the
Handoff; Copy Trace and Copy diagnostic JSON remain as ordinary clipboard copies.

### D3. The setup story is one route

Connect an assistant is one Help page: add `motif mcp` to the assistant's MCP configuration (in Claude Desktop,
upload the plugin ZIP in Customize, Plugins) and restart it. Motif's tools are then there; nothing is turned on in
Motif. The page says "an assistant that can launch a local MCP server". A ChatGPT-specific route is not documented
here, because Motif ships none.

### D4. The safety rules do not move

The guard was never the setting; it is the agent class and the profile.

- Apply is HumanOnly. No MCP tool applies, discards or deletes a store.
- Every assistant write stages a Draft, and a Draft reaches FieldWorks only through a person's Apply.
- The Autonomous surface is unchanged and is CLI only. It needs `MOTIF_AUTONOMOUS=1` or `--autonomous`, and an
  autonomous Apply needs a green declared Gate and `--message`, never `--force`.
- View, Diagnostics stays the only window mode.

Advanced AI mode was on by default, so removing it takes away an opt-out and exposes no write that was not exposed.

### D5. Format documents stay where integrations find them

`docs/handoff/` is a stable integration path ([docs README](../README.md)) and released builds link into it, so it
keeps its name. It keeps `trace-diagnostic-format.md`, which describes the Try a Word diagnostic Motif reads, and
`grammar-health-format.md`. `assessment-format.md` and `flextext-json-format.md` described only the Handoff's files
and are deleted. A later move to `docs/formats/` leaves a redirect stub at each old URL.

## Consequences

Setup is one step shorter and one setting smaller. The catalogue has no surface that exists only to be switched on,
and the CLI and MCP renderings stay one definition. Help, the golden files, the plugin skills and the site lose a
feature and its pages. Nothing here changes what a person must do to Apply: review, then press Apply.

[ADR 0009](0009-assistants-reach-motif-through-one-agent-api.md) is amended in place: its D3, D12, D13 and D14 are
retired and its D16 keeps only the Try a Word export. [ADR 0018](0018-one-command-catalog-behind-the-cli-window-and-mcp.md)
keeps its catalogue-parity rule, now over three surfaces.
