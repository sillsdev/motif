# Changing an analysis

[`compose-edit-analysis-decision`](cmd:compose-edit-analysis-decision) stages one decision about a word's analysis in a Draft: approve it, disapprove it, return it to unknown, mark the spelling incorrect, or keep a parser reading as an unknown analysis.

```powershell
motif compose-edit-analysis-decision --draft <name> --project <fwdata> --intent '<intent JSON>'
```

`motif help compose-edit-analysis-decision --full` gives the intent's fields with examples. Decide only what the evidence decides; otherwise ask the linguist.

A decision applies to the word form everywhere. Nothing is written to FieldWorks while you are staging or reviewing. Read the Draft with [`show`](cmd:show), measure it with [`trial`](cmd:trial), and see [Apply to FieldWorks](guide:apply-to-fieldworks) before applying.
