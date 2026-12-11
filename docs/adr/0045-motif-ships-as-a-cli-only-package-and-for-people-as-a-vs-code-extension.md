# ADR 0045 — Motif ships as a CLI-only package and, for people, as a VS Code extension

**Status:** Accepted, 2026-12-11.

## Context

Motif's users work with agents, so the CLI and MCP are the primary surface. The Avalonia window needs its own installer
and update channel, and Paratext 10 uses a similar editor-hosted stack. Vern already has React webviews and a Grammar
Guide viewer.

## Decisions

### D1. A CLI-only archive per platform

Each platform ships one archive holding the CLI, MCP server, worker, PanGloss, ICU and skills. `motif mcp install`
registers the MCP server with the agent hosts. This package keeps its own PanGloss.

### D2. GUI 1.0 is a VS Code extension

The person-facing views are VS Code webviews, shipped as one self-contained VSIX per platform (`win32-x64`,
`linux-x64`). macOS waits for a PanGloss macOS build. The VSIX downloads its payload on first run only if the
Marketplace rejects its size. Marketplace updates keep everyone current.

### D3. Vern supplies the only PanGloss in the editor

The extension declares vern as an `extensionDependency`. Vern exposes its PanGloss path and version; Motif checks them
against its own pin and refuses PanGloss-backed features on a mismatch, with no silent fallback. Vern and Motif release
in lockstep, vern first.

### D4. The Avalonia app is paused, not deleted

`src/SIL.Motif.App` stays in the tree and is not built into releases or extended. This is the one exception to the
rule against keeping retired code.

## Supersedes

This replaces the window and installer decisions of ADRs 0001, 0027, 0028 and 0031, and the "two windows" design.
