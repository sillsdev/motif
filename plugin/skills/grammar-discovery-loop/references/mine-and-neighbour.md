# Steps 0-2: segments, mine, neighbour check

## 0. Orthography and segments

Abugidas and other scripts with combining signs: settle the segment inventory and one normalisation form before
any lexicon import. Done when each vowel sign and conjunct is a named segment. `motif_query` composes the
pattern and the corpus to NFC (motif#556 is closed), so one pattern returns one count whether it was typed in
NFC or NFD. Check once: run the same `form ~` pattern typed both ways and compare the counts. Guide blocks that are not NFC are
flagged by `motif_guide_check`.

## 1. Mine

Mine the discovery set, not failures. Cluster the words the grammar does not parse yet (unparsed and Open
types); that is where the next rule comes from.

- Affix candidates ranked by distinct stems: `motif_query(from: "words", in: "file:<words.tsv>", pair: "suffix", examples: 5)` (or `"prefix"`; `group: "base"` lists each base with the Xs it takes, `with: "an,in"` keeps bases taking all of them, `x: "<regex>"` the Xs that match; default).
- Unparsed words by shape and token mass: `motif_query(from: "words", in: "corpus:<words.tsv>", where: "parse.state = none",
  group: "shape", at: "file:<p>.fwdata", project: "<p>.fwdata")` (default).
- Recurring partials, paradigm tables, alternation candidates from near-pairs (stem plus affix expected,
  surface differs by one edit at the boundary): [question-command-table.md](question-command-table.md).

Output: a pattern ledger ranked by token mass. No grammar edit. Done when each candidate has a pattern (not a
word list), its stems and its token mass. Never open held-out books.

## 2. Neighbour check

Query the live rules for the same change, environment, host class or slot
(`motif_query(from: "objects", project: "<p>.fwdata", where: "class is natural_class")` shows how to read grammar objects),
and read the Guide section and the issues that name it.

- A rule that stands is widened or merged.
- A recorded failed attempt permits a list.
- Done when the result is written down in the record's `neighbour` field, or `none-found`.
