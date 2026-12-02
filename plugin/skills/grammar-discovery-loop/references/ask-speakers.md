# Step 5: ask speakers

Ask only what the corpus cannot settle, as word judgements: "Is *X* a word? Does it mean *Y*?", minimal pairs
("*A* or *B*, which do you say?"), "these six behave alike; does *Z* belong?".

- Batches of 5-10, chosen by the answer's power to change the rule's scope or polarity, each carrying a private
  predicted answer.
- Questions never contain the words feature, class, MSA, rule, allomorph, slot or cap.
- Record each answer on the hypothesis: `motif hypothesis answer <H-n> --project <p>.fwdata --question <n>
  --answer <text>`; read the log with `motif hypothesis report --project <p>.fwdata` (MCP `motif_hypothesis_report`, full).
- Store answers as approved analyses and `reviewed-negative` judgments (`motif parsimony negative confirm`).
- Ask before encoding when an answer could flip polarity.
