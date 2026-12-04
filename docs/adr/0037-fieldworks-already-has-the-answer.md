# 0037. FieldWorks already has the answer

**Status:** Accepted, 2026-11-30. D5 added 2026-12-04.

## Context

FieldWorks has modelled lexicons, morphology, phonology, writing systems and text analysis for more than twenty
years, across hundreds of languages and scripts. Its data model (LibLCM) and its parsers (Hermit Crab, XAmple)
record the answers to most linguistic modelling problems a grammar lane meets.

Motif has repeatedly been tempted to invent its own linguistic structure for a problem FieldWorks already
solves. The case that prompted this ADR: Tamil rules could not see the unwritten inherent vowel. The first
design for #399 was a Motif-only script-to-phoneme transform applied at export. FieldWorks' answer was already
there: make a phonemic writing system the default vernacular, which the parser reads, and keep the script as a
second vernacular writing system filled by a converter. The Motif-only design would also have made FLEx's own
parser disagree with Motif on the same project.

## Decisions

### D1. Stop and find the FieldWorks answer first

When a design would add grammar, phonological, lexical, writing-system or other linguistic structure that is
not a LibLCM object, STOP. First find how FieldWorks represents and handles it. Look in:

- the LibLCM model;
- FLEx's tools and Bulk Edit;
- the Hermit Crab and XAmple loaders;
- FieldWorks Help and SIL's guidance, including Black (ADR 0004).

The design record (ADR, issue or PR) names that answer, with a file or Help reference. "FieldWorks has no
answer" is a claim that needs the same evidence, and is expected to be rare.

### D2. Use the FieldWorks data model; improve the path to it

Motif may do better than FieldWorks in how work is done:

- faster: one call instead of hundreds;
- clearer: Markdown or text instead of forms and dialogs;
- checked: Trials, receipts, Grammar Health;
- agent-friendly: one catalog behind the CLI and MCP.

The underlying representation stays FieldWorks'. Motif's own notation lowers to LibLCM objects, and FLEx and
FieldWorks' parser must see the same grammar Motif parses. ADR 0003 limits what Motif writes; this ADR covers
what Motif designs.

### D3. A deliberate departure is a named exception

A departure needs a named exception in its own ADR. The ADR says:

- what FieldWorks does;
- why that answer fails here, with evidence;
- what interop the departure costs (FLEx display, FLEx's parser, C# Hermit Crab conformance).

Parser-only performance structure, such as indexes, caches and compiled forms, is not linguistic structure and
is out of scope.

### D4. Reviews ask the question

Design reviews, issue triage and PR reviews of linguistic features ask: "What does FieldWorks do here?"

A missing answer is a review finding. A grammar lane that hits a modelling wall first asks how a FLEx user
would model it, and the motif-cli lead records the FieldWorks answer on the issue before any Motif design.

#### Named exception: merging entries keeps forms that differ in restrictions (#943)

- **What FieldWorks does:** `LexEntry.MergeObject` (LibLCM `OverridesLing_Lex.cs` at da7140f0, lines 3455-3457 and
  3503-3522) joins a lexeme form with the merged entry's lexeme form when their classes match, and joins alternate
  forms whose type, default-vernacular text and morph type are equal. It compares nothing else. Neither `MoForm`
  nor `MoAffixAllomorph` overrides `MergeObject`, so the generic merge adds each item of the source's reference
  collections to the survivor's (`CmObject.cs` 1054-1061): the joined form's inflection classes and environments
  become the union of the two forms' sets. A reference atom the survivor already holds wins.
- **Why that fails:** the union changes what a form accepts in both directions. A form with no environment or class
  fits every stem; once it gains the survivor's three environments or six classes it is restricted to them, and a word
  it parsed (அசைவான்) goes from one output to none. A restricted form can also widen. The Tamil merge of ten per-class
  suffix entries lost 784 words this way (#943). Separately, merged forms are allomorphs of one entry, and the parser
  uses only the first that fits, so stems that take two of them lose readings; Motif does not change that.
- **What Motif does:** `compose-merge-lexical-entries` joins forms only when they are true duplicates (every field
  equal) and lists each pair it kept apart in the Dry Run. The result is plain LibLCM data.
- **Interop cost:** none. FLEx, C# Hermit Crab and PanGloss read the result as written. Motif drops the exception
  if LibLCM adopts the same rule.

### D5. A refusal or warning grounded in FieldWorks or engine behaviour needs three things first

D1 to D4 stop Motif inventing structure. A refusal or warning that says "FieldWorks does X" or "the engine does X"
is a different risk: it can be wrong while the code reading behind it is right. Before one lands, its PR shows:

1. **Intent from a definition.** The LibLCM data model's text, Black's HermitCrab documentation, the FLEx UI or the
   grammar sketch, or an open LT- ticket. Engine code is not a definition: it says what the engine does, not what
   FieldWorks means.
2. **Behaviour from a run.** An fpc (fieldworks-parser-conformance) fixture run on the C# reference. When the run and
   a reading of the code disagree, the run wins.
3. **The conformance lead's verdict:** intended, a Machine defect, or a FieldWorks defect. Only "intended" justifies
   refusing; the other two are fixed where the defect is.

The refusal's entry in `refusals.json` carries `grounding` with the fpc case, and a test fails when that case is not in
the pinned case list (`evals/fpc-cases.lock.json`). A `why` that names HermitCrab without a `grounding` also fails.

Two cases motivated this. In #954 the code was read correctly, but Motif took HermitCrab's behaviour for FieldWorks'
intent: Black, the data model and the FLEx sketch all say the opposite, so the engine was the defective side. In #1187
two agents read HCLoader's logged warning as a dropped slot and refused same-named slots; the conformance oracle had
been run and it parsed the words, but the run was filed as a reference defect instead of being believed
(fpc `edge-cases/duplicate-slot-name`).

## Consequences

- Fewer Motif-only concepts for agents and people to learn; FLEx users recognise the model.
- FLEx, C# Hermit Crab and PanGloss stay able to replay the same project.
- Some work moves from building to finding. A design starts with a FieldWorks search, which is cheaper than an
  invented structure that later has to be removed.
