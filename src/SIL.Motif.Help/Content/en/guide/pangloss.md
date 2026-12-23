# PanGloss

PanGloss is the parser Motif runs. It parses words with the project's grammar, and Motif compares its analyses with what FieldWorks stores. Motif records parser warnings and refusals alongside the results.

A FieldWorks Opinion of an analysis is Approved, Unknown or Disapproved. A word can also have no stored analysis. What PanGloss built is separate from that Opinion: a new or different reading, no parse, or a stopped search are parser results, not decisions. A staged choice is waiting for Apply.
