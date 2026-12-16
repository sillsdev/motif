# Read the project Overview

`overview` presents the latest evidence Motif has already stored for a project: counts, Text Coverage, agreement with manual analyses, parse time, and warnings. Add `--proposal <id>` to read the latest Trial recorded for that Proposal.

## When to use it

Use it for a quick read of where the project stands. The Overview is a projection of stored evidence; returning to it does not capture a Baseline or start PanGloss.

## Example

```powershell
motif overview --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --json
motif overview --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --proposal <proposalId> --json
```

## What it prints

Human output shows the available project measurements and warnings. The **Work** line gives a percentage change only when an exact paired Trial and Baseline Assessment can be compared over the selected words. Otherwise it explains that the comparison is unavailable. Warnings give counts by level and, when a stored Assessment matches, how many words use a named object by identity; spelling candidates are shown separately and are not confirmed uses. JSON emits the same Overview in a structured response.

The **Project** line names its three grammar counts instead of summing them. **Affix forms** counts each affix allomorph form, so one affix morpheme with two forms counts twice; stem allomorphs are not included. **Compound rules** counts the project's compound rules. **Phonological rules** counts all the phonological rules in the project, of every kind (regular, metathesis and reduplication), and not its phonemes or natural classes. The grammar counts are read from the saved project file each time Overview runs, so they show the project as it is now; the wordform and lexeme counts come from the Baseline. Before the first Baseline the line reads "grammar counts: no Baseline yet", and JSON gives `grammarCounts` as null. JSON carries them as `grammarCounts.affixForms`, `grammarCounts.compoundRules` and `grammarCounts.phonologicalRules`.

The warning word headline counts exact uses only. Membership candidates and spelling candidates have separate counts; spelling candidates are not confirmed uses of the named item.

## Related commands

- [Measure a Selection](cmd:assess) records new parser evidence.
- [Read grammar warnings](cmd:warnings) inspects stored grammar-check findings.
