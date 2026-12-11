# Unreleased

- Motif pins PanGloss v0.39.31 (was v0.39.30). PanGloss now refuses a final template in a stratum whose partial rules no word can reach from its part of speech, so analysis of a large grammar does less work and words that hit the memory cap can return readings; parse results may change for such grammars. The import-warning and trace-reason catalogs and the CLI flags Motif sends are unchanged.
