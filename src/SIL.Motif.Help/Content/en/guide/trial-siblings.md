# Check a Proposal against corpus siblings

A short list of test words can pass a Proposal that breaks other forms of the same root. A **sibling** is a corpus word that shares a form the Proposal touches. `trial --siblings` adds siblings to the Trial, so the Trial measures them too.

## Run it

You need a corpus-types file (or a project that declares `[corpus] source`, which `--siblings` reads when you leave `--corpus-types` out) and a word list. The word list is the `--words` list of the Trial.

```powershell
motif trial --project "C:\Projects\Koro\Koro.fwdata" <proposalId> --words gold.tsv --siblings --corpus-types types.tsv --wait
```

Motif finds the forms the Proposal touches. For each one, it takes corpus words that contain the form and are not already in your list. It measures them like any other word in the list. It takes at most 1000 by default. `--siblings-max <n>` changes the cap.

A Proposal that edits an inflection class, a stem name, an affix slot, an environment or an affix template also changes the entries that use that object. Motif adds words of those entries too.

## Choose the forms yourself

`--siblings-pattern <regex>` replaces the automatic choice. Motif matches the pattern against whole words. `{form}` in the pattern stands for the touched forms. Use it when the Proposal names no form. `--no-siblings` turns siblings off.

Motif skips a form that is shorter than two characters, and a form found in more than 5% of the corpus types. It lists the skipped forms.

## Read the result

Siblings count like any word in the list. A sibling that stops parsing and is not in your retirement list is a mismatch. The Trial's `readings` read also has a `siblings` block that lists the sample, the lost words and the doubled words, with examples of each.

Motif refuses the run with `trial.siblings-invalid` if neither the corpus-types file nor `[corpus] source` can be read, the word list is missing, or the options contradict each other. It refuses with `trial.siblings-none` if no touched form is found, or no corpus word that is not already in the list shares one.

## Related pages

- [Trial a Proposal](cmd:trial) lists every Trial option.
- [Read grammar and Trial rows](cmd:query%20subject) reads the Trial's Reading changes as `readings`.
- [Query a corpus](guide:query-a-corpus) shows how to build a word list.
