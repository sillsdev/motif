# Step 5: ask speakers

Ask only what the corpus cannot settle, as word judgements: "Is *X* a word? Does it mean *Y*?", minimal pairs
("*A* or *B*, which do you say?"), "these six behave alike; does *Z* belong?".

- Batches of 5-10, chosen by the answer's power to change the rule's scope or polarity, each carrying a private
  predicted answer.
- Questions never contain the words feature, class, MSA, rule, allomorph, slot or cap.
- Record each answer on the hypothesis: `motif_hypothesis_answer(hypothesis_id: "<H-n>", project: "<p>.fwdata", question: <n>,
  answer: "<text>")`; read the log with `motif_hypothesis_report(project: "<p>.fwdata")` (full).
- Store answers as approved analyses and `reviewed-negative` judgments (confirming a reviewed negative is the person's call: ask them to do it in Motif).
- Ask before encoding when an answer could flip polarity.
