# Limits, checks and data folders

## Parsing limits

A project's [Default Selection](term:default-selection) carries the parser work limit per word and the time policy. Change them without replacing the chosen Texts and words with [`selection set-limits`](cmd:selection%20set-limits):

```powershell
motif selection set-limits --project <fwdata> --name <name> --expected-revision <revision> --parser-work-limit 20000000 --time-mode estimated
```

The next parse uses the new limits; earlier results keep the limits from their own run. With `--time-mode estimated`, a parse gives each word ten times the estimated time as a safety net, so a slow computer reaches the parser work limit first. `--time-mode explicit --time-limit-ms <ms>` sets your own time limit. `--parser-work-limit none` stores no step or time limit.

## Grammar checks

[`grammar check`](cmd:grammar%20check) can also check that each word's saved analyses still parse, which is the one part that slows down as a project grows. `--stored-analyses budget` stops after a fixed amount of work and says how many words were left, `all` compares every word, and `off` skips the comparison.

## Versions, data folders and reports

`motif --version` prints the Motif version. Motif keeps each project's records in a store beside the `.fwdata` file and its Baselines and parser files under the worker root; see [Installing Motif](guide:install). To report a problem, see [When something goes wrong](guide:when-something-goes-wrong).
