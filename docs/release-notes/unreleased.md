# Unreleased

- `query words --at baseline` and `--at file:` say in the answer's `states` note that the state's corpus parse index is built when none is stored, with what the build cost or that it was cached, as `--at <proposalId>` does; a read that selects no parse column says nothing about an index (#1192).
- `guide pattern approve <pattern-id>` (CLI only, never an agent tool) records a person's approval of an ambiguity pattern: `query guide` shows `approved` and a `tier`, and the pattern block moves to version 3. An agent proposes a pattern with `guide pattern add` and cites a Guide section; a pattern counts once applied either way, so approval changes nothing it excuses.
