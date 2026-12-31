# Architecture decisions

One line per ADR, with its status, then the crosswalk from earlier file numbers. Decisions in force are edited in place; a new topic takes a new number. A number that is absent was retired and its file deleted, and git history keeps the text: 0027, 0028 and 0031 (the window and its installer, retired by 0046 D11 and 0045), 0041 (folded into 0044), 0043 (folded into 0047).

- [0001](0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md) People work through five things; Diagnostics are behind a switch. Accepted, 2026-11-14.
- [0002](0002-grammar-data-never-belongs-in-motif.md) Grammar data never belongs in Motif. Accepted, 2026-11-14.
- [0003](0003-motif-writes-only-what-fieldworks-can-create.md) Motif writes only what FieldWorks can create. Accepted, 2026-11-14.
- [0004](0004-linguistic-decisions-follow-black-and-judgement-calls-are-the-linguists.md) Linguistic decisions follow Black; judgement calls are the linguist's. Accepted, 2026-11-14.
- [0005](0005-the-grammar-guide.md) The Grammar Guide. Accepted, 2026-11-14.
- [0006](0006-rich-text-is-fieldworks-markdown-in-the-shared-textediting-field.md) Rich text is FieldWorks Markdown in the shared TextEditing field. Accepted, 2026-11-14.
- [0007](0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md) A Proposal: one lifecycle, a conversation, citations, one Apply path. Accepted, 2026-11-14.
- [0008](0008-requests-how-a-person-asks-claude-for-a-proposal.md) Requests: how a person asks Claude for a Proposal. Accepted, 2026-11-14.
- [0009](0009-assistants-reach-motif-through-one-agent-api.md) Assistants reach Motif through one agent API. Accepted, 2026-11-14.
- [0010](0010-measuring-agents-fairly.md) Measuring agents fairly. Accepted, 2026-11-14.
- [0011](0011-the-hypothesis-ledger-lives-in-the-motif-store-and-the-cli-writes-it.md) The hypothesis ledger lives in the Motif store; the CLI writes it. Superseded by ADR 0046 D11 (#1684).
- [0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) A Proposal is an ordered list of operations with a canonical digest. Accepted, 2026-11-14.
- [0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) The operation catalog is generated from the LibLCM model. Accepted, 2026-11-14.
- [0014](0014-text-analysis-and-writing-system-changes-are-proposal-operations.md) Text, analysis and writing-system changes are Proposal operations. Accepted, 2026-11-14.
- [0015](0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md) Phonology and allomorphy are authored as FieldWorks authors them. Accepted.
- [0016](0016-sil-icu-and-writing-system-display-follow-fieldworks.md) SIL ICU and writing-system display follow FieldWorks. Accepted, 2026-11-14.
- [0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) Dry Runs and Trials use a scratch copy; Apply is read back. Accepted, 2026-11-14.
- [0018](0018-one-command-catalog-behind-the-cli-window-and-mcp.md) One command catalog behind the CLI, the window and MCP. Accepted, 2026-11-14.
- [0019](0019-every-parser-run-is-one-contained-pangloss-invocation.md) Every parser run is one contained PanGloss invocation. Accepted, 2026-11-14.
- [0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) A Job produces Assessments; scope decides comparability. Accepted; word part of "scope" superseded by 0040.
- [0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) A Trial's review report: three levels, red flags, no verdict. Accepted; D6 superseded by 0040, D13 by 0046, D2 to D5 by 0046 D4 once removed; D16 amended by 0051 and 0052.
- [0022](0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) Parsimony and grammar warnings advise; blocking is opt-in. Accepted, 2026-11-14.
- [0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) One store beside each project, inside a byte budget. Accepted, 2026-11-14.
- [0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) Sources are read in place; scripture stays in Paratext. Accepted; D15 Proposed.
- [0025](0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md) motif-Bible is an expanded interlinearizer on FW Lite. Accepted; Home architecture in 0026 Proposed.
- [0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) A project's Home is .fwdata or a Harmony log; everything else is built. Proposed.
- [0029](0029-help-walkthroughs-and-the-docs-site-come-from-one-source.md) Help, Walkthroughs and the docs site come from one source. Accepted, 2026-11-14.
- [0030](0030-all-automated-testing-is-headless.md) All automated testing is headless. Accepted, 2026-11-14.
- [0033](0033-lexicon-import-accepts-only-lift-and-lowers-through-composers.md) Lexicon import accepts only LIFT and lowers through composers. Accepted, 2026-11-17.
- [0034](0034-the-record-store-is-sqlite-rows-and-typed-blobs-reached-by-bulk-writes-then-streaming.md) The record store is SQLite rows plus typed BLOBs, reached by bulk writes and then streaming. Accepted, 2026-11-20.
- [0035](0035-the-record-text-format-covers-rich-text-notation-and-labels-and-typed-operations-cover-the-rest.md) The record text format covers rich text, notation and labels; typed operations cover the rest. Accepted, 2026-11-23.
- [0036](0036-motif-query-v2-is-one-json-ast-with-a-text-and-a-builder-view.md) Motif Query v2 is one JSON AST, with a text view and a builder view. Accepted, 2026-11-23.
- [0037](0037-fieldworks-already-has-the-answer.md) FieldWorks already has the answer. Accepted, 2026-11-30.
- [0038](0038-advanced-ai-mode-and-the-ai-handoff-are-retired.md) Advanced AI mode and the AI Handoff are retired. Accepted, 2026-11-30.
- [0039](0039-one-read-model.md) One read model. Accepted, 2026-12-02.
- [0040](0040-a-trial-measures-the-affected-set.md) A Trial measures the Affected Set. Accepted, 2026-12-03.
- [0042](0042-typed-sources-are-items-of-a-guide-sources-list-and-a-section-cites-one-by-link.md) Typed sources are items of a Guide Sources list, and a section cites one by link. Accepted.
- [0044](0044-an-ambiguity-pattern-is-a-guide-item-with-one-child-item-per-concurrent-form.md) An ambiguity pattern is a Guide item with one child item per concurrent form. Accepted; carries the live decisions of retired 0041 (D11 to D14).
- [0045](0045-motif-ships-as-a-cli-only-package-and-for-people-as-a-vs-code-extension.md) Motif ships as a CLI-only package and, for people, as a VS Code extension. Accepted, 2026-12-11.
- [0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) Motif builds grammars; PanGloss diagnoses the parser. Accepted.
- [0047](0047-issues-and-epics-are-notebook-records-recognised-by-their-own-fields.md) Issues and epics are Notebook records, recognised by their own fields. Accepted; carries the Backlog rules of retired 0043 (D7 to D12).
- [0048](0048-each-place-gets-one-reading-the-machine-picks-and-dont-care-is-an-explicit-pattern.md) Each place gets one reading, the machine picks, and "don't care" is an explicit pattern. Accepted; describes a decision, nothing built.
- [0049](0049-deployable-tech-lives-in-pangloss-and-grammar-building-lives-in-motif.md) Deployable tech lives in PanGloss; grammar building lives in Motif. Accepted.
- [0050](0050-each-cost-has-one-limit-that-warns.md) Each cost has one limit that warns and only goes down. Accepted, 2026-12-22.
- [0051](0051-each-words-result-is-decided-once.md) Each word's result is decided once. Accepted, 2026-12-28; a decision, the code follows in slices.
- [0052](0052-unified-trial-gate-delta-check-capped-evidence-and-text-ownership.md) Unified Trial Gate, Delta Check, capped evidence, and Motif-owned Text deletion semantics. Accepted, 2026-12-29; amends 0021 D16 and refines 0051.
- [0053](0053-work-follows-the-size-of-the-change.md) Work follows the size of the change, and better is shown with numbers. Accepted, 2026-12-31; amends 0050 D4.

## Historical crosswalk

The left column lists file names from an earlier numbering; those numbers (including the old `0049-...` files) have nothing to do with the current ADRs of the same number.

| Former file | Current ADR |
| --- | --- |
| `0001-hermitcrab-projection-not-canonical.md` | [ADR 0003](0003-motif-writes-only-what-fieldworks-can-create.md) |
| `0002-effect-comparison-over-declared-compatibility.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0003-feasibility-findings.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0004-prerequisite-graph-stable-ids-bound-apply.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0005-schema-operations-non-undoable-uow.md` | [ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) |
| `0006-engine-reality-apply-readback-preflight.md` | [ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) |
| `0007-cross-language-digest-determinism.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0008-operation-model-reparent-and-compound-ops.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0009-layered-api-primitives-and-composers.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0010-hermitcrab-experimentation-is-the-primary-purpose.md` | [ADR 0001](0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md) |
| `0011-experiment-loop-boundary-motif-is-the-record.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0012-build-order-hc-spine-first-kinds-generated.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0013-harmony-is-the-change-mechanism.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0014-generate-the-crdt-layer-from-masterlcmodel.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0015-proposal-assessment-dry-run-vocabulary.md` | [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) |
| `0016-scratch-cache-copy-not-undo.md` | [ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) |
| `0017-text-and-analysis-destination-scope.md` | [ADR 0014](0014-text-analysis-and-writing-system-changes-are-proposal-operations.md) |
| `0018-change-class-is-two-axes-not-one.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0019-observed-intent-and-proposal-edit-mode.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0020-cli-first-fieldworks-planned-not-built.md` | [ADR 0018](0018-one-command-catalog-behind-the-cli-window-and-mcp.md) |
| `0021-cli-is-the-full-surface-layer-1-churns.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0022-structure-is-derived-policy-is-five-rows.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0023-derived-kind-names-required-descriptions.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0024-group-is-derived-domain-is-editorial.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0025-parser-first-build-order.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0026-order-is-declared-not-positional.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0027-what-counts-as-the-same-word-analysis.md` | [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) |
| `0028-feeding-reorders-require-a-grammar-delta.md` | [ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) |
| `0029-agents-address-layer-1-only.md` | [ADR 0013](0013-the-operation-catalog-is-generated-from-the-liblcm-model.md) |
| `0030-one-writer-cli-locks-like-fieldworks.md` | [ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) |
| `0031-collaboration-follows-the-data-not-the-surface.md` | [ADR 0007](0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md) |
| `0032-stem-assessment-is-pangloss-supplied-lexicon.md` | [ADR 0019](0019-every-parser-run-is-one-contained-pangloss-invocation.md) |
| `0033-three-systems-and-who-owns-which-measure.md` | [ADR 0019](0019-every-parser-run-is-one-contained-pangloss-invocation.md) |
| `0034-the-boundary-with-fieldworks-state-versus-change.md` | [ADR 0003](0003-motif-writes-only-what-fieldworks-can-create.md) |
| `0035-reports-are-advisory-queries-over-stored-assessments.md` | [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) |
| `0036-motif-has-its-own-data-store.md` | [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) |
| `0037-fetching-lives-outside-motif.md` | [ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) |
| `0038-expectations-are-fieldworks-approved-analyses.md` | [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) |
| `0039-one-worker-baseline-and-live-host-authority.md` | [ADR 0018](0018-one-command-catalog-behind-the-cli-window-and-mcp.md) |
| `0040-one-api-the-cli.md` | [ADR 0018](0018-one-command-catalog-behind-the-cli-window-and-mcp.md) |
| `0041-the-database-is-the-only-store.md` | [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) |
| `0042-a-job-produces-assessments-an-assessor-makes-them.md` | [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) |
| `0043-one-command-catalog-two-front-ends.md` | [ADR 0018](0018-one-command-catalog-behind-the-cli-window-and-mcp.md) |
| `0044-every-parser-process-is-one-pangloss-invocation.md` | [ADR 0019](0019-every-parser-run-is-one-contained-pangloss-invocation.md) |
| `0045-the-handoff-is-five-files-and-a-pasted-header.md` | [ADR 0009](0009-assistants-reach-motif-through-one-agent-api.md) |
| `0046-pages-not-stages.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0047-generated-help-walkthroughs-and-docs-site.md` | [ADR 0029](0029-help-walkthroughs-and-the-docs-site-come-from-one-source.md) |
| `0048-cross-platform-parser-containment.md` | [ADR 0019](0019-every-parser-run-is-one-contained-pangloss-invocation.md) |
| `0049-fieldworks-opinions-and-now-after-apply.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0049-velopack-installers.md` | [ADR 0045](0045-motif-ships-as-a-cli-only-package-and-for-people-as-a-vs-code-extension.md) |
| `0050-sil-icu-everywhere.md` | [ADR 0016](0016-sil-icu-and-writing-system-display-follow-fieldworks.md) |
| `0051-writing-system-display-follows-fieldworks.md` | [ADR 0016](0016-sil-icu-and-writing-system-display-follow-fieldworks.md) |
| `0052-lazy-text-reads-share-one-evidence-context.md` | [ADR 0018](0018-one-command-catalog-behind-the-cli-window-and-mcp.md) |
| `0053-word-presentation-owns-layout-and-text-metrics.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0054-installed-release-pathway-check.md` | [ADR 0045](0045-motif-ships-as-a-cli-only-package-and-for-people-as-a-vs-code-extension.md) |
| `0055-window-editing-shortcuts.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0056-human-judgments-belong-to-the-fieldworks-project.md` | [ADR 0003](0003-motif-writes-only-what-fieldworks-can-create.md) |
| `0057-explicit-allomorph-retirement.md` | [ADR 0015](0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md) |
| `0058-the-agent-edit-loop.md` | [ADR 0009](0009-assistants-reach-motif-through-one-agent-api.md) |
| `0059-measuring-agents-fairly.md` | [ADR 0010](0010-measuring-agents-fairly.md) |
| `0060-parsimony-evidence-and-advisory-dispositions.md` | [ADR 0022](0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) |
| `0061-proposal-mode-is-a-lens-over-one-set-of-pages.md` | [ADR 0007](0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md) |
| `0062-velopack-installers.md` | [ADR 0045](0045-motif-ships-as-a-cli-only-package-and-for-people-as-a-vs-code-extension.md) |
| `0063-a-fixed-grid-adapts-to-window-width.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0064-every-operation-can-cite-its-source.md` | [ADR 0007](0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md) |
| `0065-phonology-example-sets-are-advisory-evidence.md` | [ADR 0022](0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) |
| `0066-one-compact-scale-for-the-window.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0067-proposal-difference-against-human-decisions.md` | [ADR 0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) |
| `0068-an-ids-identity-is-its-guid.md` | [ADR 0012](0012-a-proposal-is-an-ordered-list-of-operations-with-a-canonical-digest.md) |
| `0069-the-agent-api.md` | [ADR 0009](0009-assistants-reach-motif-through-one-agent-api.md) |
| `0070-the-window-follows-the-fieldworks-ux-guide.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0071-motif-is-ahead-on-avalonia-12-and-net10.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0072-window-text-lives-in-resx-help-content-stays-json.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0073-menus-buttons-access-keys-and-shortcuts-follow-fieldworks.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0074-tokens-map-onto-fwavaloniatheme-and-never-override-semi.md` | [ADR 0046](0046-motif-builds-grammars-and-pangloss-diagnoses-the-parser.md) |
| `0075-headless-checks-are-the-ui-gate-screenshots-are-for-people.md` | [ADR 0030](0030-all-automated-testing-is-headless.md) |
| `0076-grammar-data-never-belongs-in-motif.md` | [ADR 0002](0002-grammar-data-never-belongs-in-motif.md) |
| `0077-project-store-upgrades-carry-authored-data.md` | [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) |
| `0078-case-handling-in-host-layer.md` | [ADR 0019](0019-every-parser-run-is-one-contained-pangloss-invocation.md) |
| `0079-linguistic-decisions-follow-black-and-judgement-calls-are-the-linguists.md` | [ADR 0004](0004-linguistic-decisions-follow-black-and-judgement-calls-are-the-linguists.md) |
| `0080-parsimony-runs-in-two-groups-grammar-and-text.md` | [ADR 0022](0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) |
| `0081-motif-counts-and-limits-parsing-in-parser-work.md` | [ADR 0019](0019-every-parser-run-is-one-contained-pangloss-invocation.md) |
| `0082-stores-and-user-data-stay-inside-a-byte-budget.md` | [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) |
| `0083-grammar-design-records-live-in-the-fieldworks-project.md` | [ADR 0005](0005-the-grammar-guide.md) |
| `0084-proposal-discussion-rationale-comments-and-pictures.md` | [ADR 0007](0007-a-proposal-has-one-lifecycle-a-conversation-citations-and-one-apply-path.md) |
| `0085-proposal-snapshots-are-disposable-derived-files.md` | [ADR 0017](0017-dry-runs-and-trials-use-a-scratch-copy-and-apply-is-read-back.md) |
| `0086-parsimony-keeps-reports-and-drill-down-rows-and-discards-grammar-facts.md` | [ADR 0022](0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) |
| `0087-phonological-features-are-authored-like-any-liblcm-feature-and-an-archiphoneme-is-a-phoneme.md` | [ADR 0015](0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md) |
| `0088-phonological-rules-are-edited-in-place-and-hold-one-item-each-side.md` | [ADR 0015](0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md) |
| `0089-gdr-text-is-human-editable-fieldworks-markdown.md` | [ADR 0006](0006-rich-text-is-fieldworks-markdown-in-the-shared-textediting-field.md) |
| `0090-underlying-distinctions-survive-until-the-grammar-realizes-the-written-form.md` | [ADR 0015](0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md) |
| `0091-proposal-review-report-three-levels-and-red-flags-no-verdict.md` | [ADR 0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) |
| `0092-textediting-is-a-sealed-folder-with-its-own-build.md` | [ADR 0006](0006-rich-text-is-fieldworks-markdown-in-the-shared-textediting-field.md) |
| `0093-proposals-release-computed-data-on-close-and-after-seven-days-untouched.md` | [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) |
| `0094-corpus-files-harvesters-and-stored-word-analysis.md` | [ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) |
| `0094-requests-how-a-linguist-asks-an-assistant-for-a-proposal.md` | [ADR 0008](0008-requests-how-a-person-asks-claude-for-a-proposal.md) |
| `0095-rich-text-edits-are-two-generic-field-addressed-operations.md` | [ADR 0006](0006-rich-text-is-fieldworks-markdown-in-the-shared-textediting-field.md) |
| `0096-writing-system-changes-are-proposal-operations-character-class-first.md` | [ADR 0014](0014-text-analysis-and-writing-system-changes-are-proposal-operations.md) |
| `0097-a-text-proposal-replaces-the-notes-of-existing-segments-one-operation-per-segment.md` | [ADR 0014](0014-text-analysis-and-writing-system-changes-are-proposal-operations.md) |
| `0098-chatgpt-reaches-motif-through-a-bundled-tunnel-client.md` | [ADR 0009](0009-assistants-reach-motif-through-one-agent-api.md) |
| `0099-rationale-and-comments-are-fieldworks-markdown.md` | [ADR 0006](0006-rich-text-is-fieldworks-markdown-in-the-shared-textediting-field.md) |
| `0100-motif-has-two-stages-grow-and-polish.md` | [ADR 0001](0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md) |
| `0101-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0102-grammar-classes-are-motif-registered-harmony-types-that-ride-lexbox-opaquely.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0103-a-proposal-is-held-back-harmony-changes-over-a-recorded-base.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0104-ordered-grammar-is-one-list-valued-property.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0105-a-build-reports-errors-and-never-repairs-the-home.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0106-phase-one-keeps-fwdata-as-home-with-harmony-shaped-operations.md` | [ADR 0025](0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md) |
| `0107-one-owner-per-field-and-guids-are-kept-never-made-at-build.md` | [ADR 0026](0026-a-project-home-is-fwdata-or-a-harmony-log-everything-else-is-built.md) |
| `0108-approval-is-per-occurrence-and-progress-is-scripture-centric.md` | [ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) |
| `0109-evidence-is-separate-from-the-baseline-and-always-current.md` | [ADR 0020](0020-a-job-produces-assessments-and-scope-decides-comparability.md) |
| `0110-scripture-stays-in-paratext-and-judgements-ride-on-wfiwordform.md` | [ADR 0024](0024-sources-are-read-in-place-and-scripture-stays-in-paratext.md) |
| `0111-all-automated-testing-is-headless.md` | [ADR 0030](0030-all-automated-testing-is-headless.md) |
| `0112-motif-writes-only-what-fieldworks-can-create.md` | [ADR 0003](0003-motif-writes-only-what-fieldworks-can-create.md) |
| `0113-a-newer-trial-releases-the-trials-it-supersedes.md` | [ADR 0023](0023-one-store-beside-each-project-inside-a-byte-budget.md) |
| `0113-the-phase-1-paratext-plugin-is-an-expanded-interlinearizer-on-fw-lite.md` | [ADR 0025](0025-motif-bible-is-an-expanded-interlinearizer-on-fw-lite.md) |
| `0114-trial-reports-split-attested-from-generated-gains-and-record-grammar-size.md` | [ADR 0021](0021-a-trial-review-report-has-three-levels-and-no-verdict.md) |
| `0115-tag-by-query-picks-the-cheaper-polarity-and-a-replacement-proves-readings-identical-from-the-trial.md` | [ADR 0015](0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md) |
| `0116-same-shape-additions-need-a-rule-attempt-and-parsimony-runs-weekly.md` | [ADR 0022](0022-parsimony-and-grammar-warnings-advise-and-blocking-is-opt-in.md) |
| `0117-the-hypothesis-ledger-lives-in-the-motif-store-and-the-cli-writes-it.md` | [ADR 0011](0011-the-hypothesis-ledger-lives-in-the-motif-store-and-the-cli-writes-it.md) |
| `0118-remove-exception-feature-edits-stems-and-rule-branches-in-one-pass.md` | [ADR 0015](0015-phonology-and-allomorphy-are-authored-as-fieldworks-authors-them.md) |
| `0119-the-gdr-sync-check-reads-links-headings-and-stored-trial-rows.md` | [ADR 0005](0005-the-grammar-guide.md) |
| `0120-people-work-through-five-things-diagnostics-are-behind-a-switch.md` | [ADR 0001](0001-people-work-through-five-things-diagnostics-are-behind-a-switch.md) |
| `0121-the-grammar-guide.md` | [ADR 0005](0005-the-grammar-guide.md) |
