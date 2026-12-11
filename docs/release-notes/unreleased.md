# Unreleased

- Motif pins PanGloss v0.39.31 (was v0.39.30). PanGloss now refuses a final template in a stratum whose partial rules no word can reach from its part of speech, so analysis of a large grammar does less work and words that hit the memory cap can return readings; parse results may change for such grammars. The import-warning and trace-reason catalogs and the CLI flags Motif sends are unchanged.
- `guide pattern approve <pattern-id>` (CLI only, never an agent tool) records a person's approval of an ambiguity pattern: `query guide` shows `approved` and a `tier`, and the pattern block moves to version 3. An agent proposes a pattern with `guide pattern add` and cites a Guide section; a pattern counts once applied either way, so approval changes nothing it excuses.
