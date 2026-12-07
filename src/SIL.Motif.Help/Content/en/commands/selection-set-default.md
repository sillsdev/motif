# Choose a Default Selection

`selection set-default` saves which project Texts and added words Motif measures when a command does not name another Selection. It also saves the Selection's parser work limit and estimated or explicit time policy.

## When to use it

Use this to focus repeatable Assessments on a linguist-chosen set of material. Texts are identified by GUID, not by title, and added words can be included even when they do not occur in a Text.

## Example

```powershell
motif selection set-default --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --name "Verb examples" --texts <textGuid> --add-words "mala,ma" --parser-work-limit 20000000 --time-mode estimated
```

Use `--time-mode explicit --time-limit-ms <positive>` for a chosen time safety net, in milliseconds on this computer. `--time-mode estimated` rejects `--time-limit-ms`; `--parser-work-limit none` stores no step or time cap. To replace an existing Selection, first read its revision with [selection show](cmd:selection%20show) and pass it as `--expected-revision`.

## Keeping Texts out

`--exclude-texts <guid,guid>` keeps the named Texts out of the Selection for good, and every other Text stays in, including Texts added to the project later. Use it when a few Texts must never be parsed, such as Texts under licence.

- With `--exclude-texts` and no `--texts`, the Selection measures every Text of the project except the excluded ones. Each read, Trial and Assess that uses the Selection works out the Texts again from the project, so a new Text is measured without another save.
- With both `--texts` and `--exclude-texts`, exclusion wins: a Text named in both is out. If that leaves no Text and no added word, the save is refused with `selection.empty`.
- A GUID that is not a Text of the current Baseline is refused with `selection.excluded-not-text`, and the next step is [texts list](cmd:texts%20list).
- Every save replaces the whole Selection, so a save without `--exclude-texts` clears the exclusions. To change them, repeat the full list.
- [selection show](cmd:selection%20show) names the excluded Texts, and the Population of an Assess or Trial that used the Selection names them in its source.
- A Trial of the default Selection freezes its Texts and words when it is queued, so both sides measure that set, and a later save changes neither. Its Population names the Texts excluded at that time.
- A word you declare with `--expect-loss`, `--expect-gold-doubled`, `--expect-capped` or `--expect-gain`, and the words a Proposal's working set adds, are measured even when they occur only in an excluded Text. Exclusion keeps the Selection's own words out; it never drops a word you named.
- A Trial of a default Selection that keeps Texts out needs a current Baseline to know the words of the Texts it keeps in. Without one the Trial is refused with `selection.excluded-unresolved`, and the next step is [baseline capture](cmd:baseline%20capture).
- `query words` reads the whole corpus: it does not apply the Selection's Texts or exclusions.

```powershell
motif selection set-default --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --name "All but licensed" --exclude-texts <textGuid>,<textGuid>,<textGuid>
```

## A word list with counts

`--words-file <path>` takes the added words from a UTF-8 file, in place of `--add-words`. Each line is a word, or a word, a tab and a whole-number count. There is no header line, and the file is at most 8 MiB.

- A plain list of words gives no counts. A word with no count has a count that is not known, which is not the same as zero.
- Words are stored in NFD. A word on several lines has its counts added up.
- Motif stores the file's name and its SHA-256 with the Selection, so you can tell which list the counts came from.
- A later save that names no file keeps the stored list when the Texts and added words are the same, and any other change to the Texts or words drops it.
- A Selection that excludes Texts has Texts, so it ranks by places in them and ignores the file's counts, as one of chosen Texts does.
- A Selection of chosen Texts ranks its words by places in those Texts. A Selection with no Texts ranks them by the file's counts, and the Overview then names its bands By Frequency Band, never Text Coverage.
- The window shows the same count beside each word in the word list of a Selection with no Texts, most often used first. A word the file gave no count has a blank there, and a count of zero shows as zero. Once the words are edited so they are no longer the saved list, the counts are blank until the Selection is saved with a list.

```powershell
motif selection set-default --project "C:\FieldWorks\Projects\Koro\Koro.fwdata" --name "Frequent words" --words-file .\frequencies.tsv
```

## Words in another writing system

A word in another vernacular writing system moves to its default spelling or is refused, as [assess](cmd:assess) describes.

## What it prints

The command reports the saved Selection name and its settings. Add `--json` to receive the structured Selection response.

## Related commands

- [Show the Default Selection](cmd:selection%20show) reads what was saved.
- [List project Texts](cmd:texts%20list) finds Text GUIDs to select.
- [Set Selection limits](cmd:selection%20set-limits) changes limits without replacing the word list.
