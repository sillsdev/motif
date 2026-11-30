# Window decisions

These decisions preserve the current window choices and record the work that belongs with Proposals.

- The window has five pages (Progress, Texts, Words, Grammar Guide, Proposals), optional Diagnostics and Settings.
  The pages that came before them (Overview, Analyze Texts, Lists, Review Changes, Timing, AI Handoff) are gone, and
  nothing in Help, walkthroughs or the pictures names them.
- Check These Changes, in a Proposal's document, checks for a lost approved reading on words shared by the two
  Assessments and compares parse coverage over those shared words. When the word sets are equal, a new failing word
  that dilutes parse coverage is a regression. When they share no words, the window says the check could not compare.
- A Proposal's before-and-after evidence lives in its own document on Proposals, beside its Rationale and Comments.
- The Grammar Guide becomes the centre of the window (owner direction, 2026-11-30). The window is being redone so
  that a person who is not an expert can make progress from the Guide: it says which grammar phenomenon is next,
  shows an example from the texts, and shows whether the grammar now covers it. Everything advanced moves under
  Diagnostics: Proposals as the unit of change (Draft, Dry Run, Trial, Review, Apply), Trial reports, Parsimony
  and Speed by Rule. ADR 0001 D1 and D2 already keep the Guide among the five things people work through and put
  Diagnostics behind a per-user switch; this decision makes the Guide the first of the five and the page the
  window opens on, and it does not change D2. Agents work through the same CLI and MCP tools, under review, and
  an agent cannot Apply.
- The redone window is a target design, not shipped behaviour. The page list above describes the window as built
  today until the redone window lands; the pitch describes the target and says so.
