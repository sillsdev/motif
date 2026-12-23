# The LCModel adapter

`src/SIL.TextEditing.LCModel` (netstandard2.0, net10.0) is the LCModel adapter (ADR 0016). It references `SIL.LCModel.Core`.

**It is not trimmable or AOT-compatible.** It is for FieldWorks' and Motif's LCModel-side host code.

## Conversion

`TsStringConversion` maps `ITsString`, and an IStText-shaped list of paragraphs, to runs and a `Document` and back. It carries every int
property (with its variation) and every string text property by number, ObjData and NamedStyle included.

- The host supplies the writing-system handle mapping (`IWritingSystemHandles`) and the paragraph keys.
  A host with a loaded `LcmCache` can use `ProjectWritingSystems` from `SIL.TextEditing.Project` for the mapping;
  it also supplies Markdown defaults, choices and details ([Project adapters](projects.md#srcsiltexteditingproject-netstandard20-net100)).
- A property liblcm cannot load back is left out of the `ITsString`, and reported to an optional callback (with none, it is dropped silently); the run model's bag keeps it either way. The callback,
  the `DroppedProperty` shape and the finding ids are in [Findings: LCModel adapter](../formats/findings.md#lcmodel-adapter). These
  refusals retire once FieldWorks pins a liblcm with the fixes (issue #159).

## Tests

`tests/SIL.TextEditing.LCModel.Tests` (net48, net10.0): round trips of the adapter against real `TsStrFactory` strings, edits that leave
other properties alone, and the properties liblcm refuses. To test against a local liblcm build, see `AGENTS.md`.
