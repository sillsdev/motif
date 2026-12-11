# Unreleased

- `query words --at baseline` and `--at file:` say in the answer's `states` note that the state's corpus parse index is built when none is stored, with what the build cost or that it was cached, as `--at <proposalId>` does; a read that selects no parse column says nothing about an index (#1192).
