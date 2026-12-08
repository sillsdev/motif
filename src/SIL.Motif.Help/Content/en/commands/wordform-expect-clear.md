# Clear expected-ambiguity evidence

`wordform expect clear <form>... --project <fwdata> [--draft <name>]` stages the removal of every evidence row of the words, current and superseded, as a Draft change a person applies. Each batch that holds the word is edited in place: only that word's line is removed, and the batch keeps its identity, author and time, so Send/Receive cannot bring the word back and the other words in it keep their evidence. A batch left with no words stays and reads as no expectation; Motif never deletes one.

An agent may clear only rows whose recorded author is its own name; any other row, including every row a person staged, is refused (`evidence.not-yours`) and nothing is staged. A person at the CLI may clear any row. The name is attribution, not authentication: at the CLI `MOTIF_AGENT` and `MOTIF_LANE` only name the creator, so an agent that names itself as another, or that sets neither, is treated as that name. Over MCP the server names the caller. A word with no row is reported `not-found` and left alone.

```text
motif wordform expect clear kitabu --project Koro.fwdata
```
