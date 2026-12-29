# Unreleased Release-Note Fragments

Add one file per pull request in this directory instead of appending to `../unreleased.md`, so concurrent PRs never conflict on release notes.

## File name

`<pr-or-slug>.md` using lowercase letters, digits, dots, underscores, or hyphens (matching `^[a-z0-9][a-z0-9._-]*\.md$`), for example:

- `2691-pre-push-gate.md`
- `fix-refresh-report-counts.md`

## Format

Start each fragment with either a single Markdown bullet (`- ...`) or a section heading (`## ...`).

```markdown
- `build.ps1 -PrePush` runs hygiene gates and builds touched projects with `MOTIF_ANALYZERS=1`.
```

`tools/DocsHygiene/Check-Docs.ps1` validates fragment filenames, non-empty content, leading bullet or heading, and links. Write relative Markdown links from this directory (e.g. `../0.2.0-beta003.md` or `../../adr/0001-...md`); `Assemble-ReleaseNotes.ps1` strips one leading `../` when moving fragments into `docs/release-notes/<version>.md`.

## Cutting a release

Run:

```powershell
pwsh ./tools/Assemble-ReleaseNotes.ps1 -Version <version>
```

This merges any legacy entries remaining in `../unreleased.md` and all sorted fragments from this directory into `../<version>.md`, and removes the consumed fragment files.
