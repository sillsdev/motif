# PanGloss grammar-health fixtures

`pangloss-v0.6.2-seeded.json` is the unmodified JSON captured from the pinned Linux x64
PanGloss 0.6.2 executable, SHA-256
`ee955edee049e8710dce4748c0609a011002d5abeec20eb23d37edc033f75c2b`.
`PinnedGrammarAdviceTests.PinnedParserSuppliesAdviceForEverySeededFinding` builds a blank
LibLCM project using `PristineProjectFixture`, authors `WarningGrammar`, and calls
`RealParserProject.PrepareForParsing` to define the required boundary. It invokes
`pangloss grammar-health <seeded-project.fwdata> --fw-project "Seeded advice"` through
`PanGlossInvoker` with the pinned executable and records stdout beside the test binaries as
`seeded-advice-raw.json`. See `pangloss-fixtures.md` for the capture command.
The captured report has six findings across three kinds: `grammar.allomorph.unsegmentable`,
`grammar.msa.no-allomorphs`, and `substrate.classification-ambiguous`. Explanation and guidance
are direct properties of every diagnostic, rather than a separate catalog or explain command.

`catalog-advice-v0.6.2.json` contains exact catalog strings for the five additional kinds
used by the screenshot fixture `SeededGrammarFindings`. Its source is PanGloss tag `v0.6.1`,
commit `8d7055b2ba95c90a9b0e05f527caa53abad92da8`,
`rust/crates/pg-snapshot/src/warning_metadata.rs`, function `import_diagnostic_advice`.
It includes the producer's revised FieldWorks advice for invalid environments and unsegmentable
forms. The fixture expands `{subject}` with its authored subject name, using `the item` for an
unnamed subject, as the producer does. It supplies no Motif-authored advice and preserves the
existing window titles, subject names, messages and counts.

The schema-v4 producer and error fixtures cover structured subject status and navigation.

## Released PanGloss 0.10.0

`pangloss-v0.10.0-producer.json` is unmodified stdout from the official Linux x64 release, SHA-256 `2158b777b90b9450ef56150c407111f9e8619d11333196d4f485e363a1d18887`. Its report still uses schema 4. It covers an authored morph-type reference, an unresolved reference and provisional phonemes, including titles, source classes and navigation identities. `GrammarHealthReleaseTests` reads this capture directly; its empty/malformed variants are explicitly derived test inputs.

The input is the synthetic `rust/crates/pg-fwdata/tests/data/fixture.fwdata` from PanGloss tag `v0.10.0`, prepared exactly as `pg-cli/src/tests.rs::fwdata_fixture_with_pattern_root` with no extra HC settings: repair the dangling environment reference, replace the ranna form with `t[V]*d`, and change that entry's MSA category to Noun. Prepared input SHA-256: `7076b021c908d0a9d8cc9b0945bb678b180c4e5744dc54da303e661887819ce0`. Capture command: `pangloss grammar-health fixture.fwdata --fw-project "release compatibility probe"`. Output SHA-256: `7acccd09b6dd4927b66bb222d8bcdf034d9487632ca2ca74d383e80e18f17fc0`. The recorded project name is synthetic.

`import-warning-codes-v0.39.14.json` lists the 85 `ImportWarningCode` values of PanGloss tag `v0.39.14`, commit
`f158cbd3fa9e730b0b6e3b6fd652e85a72a5ca12`, `rust/crates/pg-snapshot/src/warning.rs` (`import_warning_codes!`). Its separate `grammarHealthCodes` array
contains the 15 additional codes documented under `docs/diagnostics/`; these are not import codes.
The two arrays cover all 101 diagnostic pages at that tag. It holds codes only and no
grammar data. `DroppedGrammarClassifierTests` checks that every code on Motif's dropped-grammar list is in it.

## Schema 6 reader fixtures

The `schema-v6-*` files are explicit schema-6 derivatives of the historical captures and synthetic
fixtures above, with `schema_version` rewritten as the `schema` id and `schemaVersion` 6. They add `fst_checked: false`, `fst_check_error: null`, and nonblocking FST labels.
They are not claimed as unmodified release captures. `schema-v6-navigation.json` derives from the
0.10.0 capture and `schema-v6-seeded.json` from the 0.6.2 capture. The parser integration tests build
disposable LibLCM projects and verify schema 6 directly with the pinned 0.39.14 executable.

`pangloss-v0.16.0-producer.json` is unmodified stdout from the released Linux x64 0.16.0 binary,
SHA-256 `5d40168401ef7fb6a0c2851ee6b3969d8f0e580c22825a096303833284675f9a`.
Build a disposable project with `SIL.Motif.SampleProjects interface-probe <private-root>`, then run
`pangloss grammar-health <projectPath> --stored-analyses off --snapshot-out <snapshot.json>
--facts-out <facts.sqlite> --facts-context <context.json> --facts-light` with a baseline facts context.
Only the diagnostic report is kept here; neither the project, snapshot nor facts database is committed.
Report SHA-256: `063f1f27cee4ba26e587a3830fa8b03cefafced70394ea0eafd4ba7620c62bd4`.
