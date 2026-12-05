# Clear expected-ambiguity evidence

`wordform expect clear <form>... --project <fwdata> [--draft <name>]` stages the removal of every evidence row of the words, current and superseded, as a Draft change a person applies. The batch that holds a row is deleted and written again without it, keeping its original author and time, so the other words in it keep their evidence.

An agent may clear only rows whose recorded author is its own name; any other row, including every row a person staged, is refused (`evidence.not-yours`) and nothing is staged. A person at the CLI may clear any row. The name is attribution, not authentication: at the CLI `MOTIF_AGENT` and `MOTIF_LANE` only name the creator, so an agent that names itself as another, or that sets neither, is treated as that name. Over MCP the server names the caller. A word with no row is reported `not-found` and left alone.

```text
motif wordform expect clear kitabu --project Koro.fwdata
```
