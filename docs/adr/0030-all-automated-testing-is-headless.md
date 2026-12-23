# ADR 0030 — All automated testing is headless

**Status:** Accepted, 2026-11-14.

## Context

People and agents share the machine while tests run. Real input and the real clipboard disturb people and make
tests depend on desktop activity. This applies to Motif and SIL.TextEditing in `textediting/`, including
installed-package checks.

## Decisions

### D1. There is no UI, and tests touch no desktop

Automated tests make no OS input or clipboard calls, open no window and start no program that shows one. Code that
reaches the clipboard passes through a seam that tests fake. No category, trait, preflight or environment variable
restores a real-desktop test.

### D2. Real-OS behavior is checked by a person

Behavior that only the real OS can demonstrate, such as real clipboard formats, cannot be inferred from WSL or
headless success. A person checks it and records the result; agents do not drive the desktop to verify a change.

### D3. Final validation

Final-source validation runs `pwsh ./test.ps1 -All -Configuration Release` with `MOTIF_PANGLOSS_EXE` pointing to
the executable pinned in `pangloss-release.json`. Report source SHA, parser path/version, skipped categories and
any Windows-only follow-up. A missing parser, failed gate or absent final result means incomplete validation.

## Consequences

Full automated runs are safe while people work, including for the sealed textediting library.
