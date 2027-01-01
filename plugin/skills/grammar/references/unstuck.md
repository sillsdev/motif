# Unstuck: review, troubleshoot, and replan

Run these steps only after the person agrees to pause, or asks why progress is slow or how to get unstuck. Reach Motif through MCP tools (for the command line, see Help page `agents/start-here`). Tools marked **full** require the `--profile full` server profile.

## 1. Measure current state

Gather fresh numbers from the saved project and recent Trials so the diagnosis rests on current counts instead of an old backlog:

- **Overview and coverage.** Call `motif_overview()` for project health and baseline counts. Group the working corpus by parse state with `motif_query(from: "words", in: "corpus:<words.tsv>", group: "parse.state", at: "baseline")` to record parsed, unparsed, and ambiguous types and running words. For project Texts, `motif_progress(scope: { kind: "texts" })` (**full**) adds text-level progress.
- **Recent Proposals (last 3 to 5).** Call `motif_proposals(include_set_aside: true)` and read each recent Trial with `motif_proposal_trial(proposal_id: "<proposalId>")`. Record each Proposal's net running words gained, lost words, retries or splits, Trial failures, and any parser-work jump.
- **Quality, meaning, and Guide gaps.** Check Guide consistency with `motif_guide_check(run_blocks: false)` (add `claims: true` when checking claims against approved words). Check grammar warnings with `motif_check_grammar()` (**full**) and `motif_findings()` (**full**). Where relevant, check open parsimony items with `motif_parsimony_status(proposal: "<proposalId>")` (**full**).
- **Open backlog and session friction.** List open items with `motif_issue_list(open: true)` (**full**) and compare their `size` counts with the unparsed running words you just measured. Call `motif_activity()` (**full**) if recent tool calls had errors or repeats.

**Done when:** you have written down current parsed vs unparsed types and running words, a row for each of the last 3 to 5 Proposals (yield, losses, retries, failure reason, parser work), and every open quality or Guide gap.

## 2. Diagnose the stall

Match the evidence from step 1 to every pattern that fits. Record the evidence for each match, because one stall often combines two causes.

| Pattern | Observable signs | Corrective move |
|---|---|---|
| Micro-slicing / parse-cycle tax | Several recent Proposals each touched a handful of words while paying a full Trial cycle. | Batch small related fixes into one or two Proposals. Keep an isolated small Proposal only for a concrete reason, such as fixing a wrong published form. |
| Stale backlog / wrong layer | Top open items are small while a large bucket of corpus words remains unread, or later-layer affixes are being tuned before orthography, stems, or core inflection work cleanly. | Re-cluster the current unparsed words by running words (`motif_query(from: "words", in: "corpus:<words.tsv>", where: "parse.state = none", at: "baseline", limit: 50)`) and work from the largest early-layer bucket down. |
| Form-listing / mechanism drift | Five or more same-shape entries, variants, allomorphs, or tags are being added individually, or new items fight an existing rule. | Stop listing. Read the neighbouring rule and Guide section, test a broader rule with `rule-hypothesis-test`, and encode the default pattern first. Keep a list only after a recorded FAIL or for a genuine lexical fact. |
| Repeated Trial failures / friction | Recent Trials failed, timed out, hit work caps, or exposed missing test words. | Test small samples first with `motif_assess(words: ["..."])` and trace failing words with `motif_explain(word: "<word>", max_paths: 16)`. Fix the failing cause before queuing another full Trial. |
| Quality-gate loop | Meaning checks, approved-word checks, or overgeneration warnings fail repeatedly on the same error class. | Group the failing readings by root cause, fix the shared rule, sense, or gloss pattern once, and re-run the targeted check before another full Trial. |
| Diminishing returns / ready to finish | Unparsed words left are mostly rare names, foreign words, typos, or non-standard spellings, and core paradigms parse cleanly. | Stop adding grammar rules. Move to the finish checklist: Guide sync, meaning review, spelling decisions, and held-out check. |

**Done when:** you have named the primary stall pattern (plus any secondary pattern) and cited the specific counts or Proposal results that prove it.

## 3. Retrospect the workflow

Look at how the recent passes ran, separate from the grammar itself, and check five friction points:

- **Navigation:** Did finding the right Guide section, rule, or open item take extra calls? List sections once with `motif_guide_show()` (no `id`) before searching further.
- **Small check before full Trial:** Did a full Trial catch a mistake that `motif_assess` or `motif_explain` could have caught in seconds on a handful of words? Make the small check mandatory before the next Trial.
- **Batching:** Were independent small fixes split across separate Trials? Merge them into one Draft.
- **Stale measurements:** Were priorities picked from old counts? Replace them with fresh numbers from step 1.
- **Tool or parser friction:** Did the same Motif or parser defect cause repeated retries or workarounds? Gather a redacted local preview with `motif_report_problem()` and record the bug to report upstream instead of working around it again.

Split what you find into two lists: fixes you can apply immediately in this session, and Motif or parser issues to report separately.

**Done when:** every wasted pass in the last 3 to 5 Proposals maps to either an immediate workflow change or an upstream bug note.

## 4. Replan to finish

Build a short revised plan from the fresh numbers:

1. **Rank by running words.** Order remaining work largest first by running words affected, fixing earlier layers (orthography, core phonology, productive inflection) before tail items.
2. **Batch small fixes.** Combine small remaining fixes into 1 or 2 Proposals so you spend fewer Trial and review cycles.
3. **Set a cutover rule.** State the exact condition to stop tuning and move to final review, for example: "After these two Proposals, remaining unparsed words are under X% of running words and mostly names, loans, or typos; move straight to Guide sync, meaning review, and held-out check."
4. **Separate finish checks.** Put final Guide check (`motif_guide_check`), meaning review, and held-out evaluation as explicit closing steps so they do not get pushed back by tail tweaks.

**Done when:** you have a 3 to 5 step ordered plan, each step has an expected running-word impact (or "finish check"), and the cutover rule names a concrete stop condition.

## 5. Report to the linguist and confirm

Give the person a short, plain-language summary with no internal IDs, commit hashes, or tool names:

1. **What slowed progress:** one or two plain sentences naming the root cause and the recent yield in everyday terms (for example, how many words the last few changes moved vs how many remain).
2. **What we will change right away:** one sentence on the workflow fix (such as batching small fixes or testing a few example words before a full check).
3. **Revised plan (3 to 5 steps):** each step with what it changes in the language, roughly how many running words it touches, and the stop rule for moving to final review.
4. **Confirmation question:** end with:

> "Does this new plan look good, or should we adjust the order?"

Wait for the person's answer before starting the next Proposal or Trial. If they asked you to report a Motif problem, keep the redacted problem summary ready for them to send.

**Done when:** the person has received the plain-language summary and confirmed or adjusted the plan.
