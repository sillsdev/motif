# Show the evidence for one word

`wordform expect show <form> --project <fwdata>` shows the evidence row in force for a word, with the Guide sections it cites, and any older rows of the same word that a later batch replaced. Older rows stay in the Guide until someone clears them. The answer stops at 8 KB; `--limit` and `--cursor` page the older rows.

```text
motif wordform expect show kitabu --project Koro.fwdata
```
