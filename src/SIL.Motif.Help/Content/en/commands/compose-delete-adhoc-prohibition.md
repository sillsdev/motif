# Delete a prohibition

`compose-delete-adhoc-prohibition` stages deletion of one flat allomorph or morpheme ad hoc prohibition. MCP offers `motif_delete_adhoc_prohibition`; nothing touches the live project until Apply.

Supply `target`, the prohibition's id, and nothing else. Find it with `motif query objects --where "class is adhoc_prohibition"`, which shows each prohibition's `adjacency`, `disabled`, `member-count`, `member-ids` and `member-labels`. Motif reads the prohibition's current state while staging and records it, so Apply refuses as stale if the prohibition changed after staging. Two changes to the same prohibition in one Draft each guard against its original state, so stage them as one edit.

`expected` is optional. Give the complete state (`kind`, nullable `first`, ordered `rest` and legacy `allomorphs` arrays, integer `adjacency`, Boolean `disabled`, the shape of [Retarget a prohibition](cmd:compose-edit-adhoc-prohibition-references)) to refuse at staging with `adhoc-prohibition.stale` when the project no longer holds it, including disabled or legacy occurrences. Unknown targets and groups refuse.

The Dry Run names the deleted prohibition and every grammatical analysis and stored word-analysis reference that native FieldWorks cleanup deletes. Referenced entries and forms are kept; Apply refuses as stale if the cleanup effects differ from the reviewed Dry Run. Stage the deletion before [deleting a process graph](cmd:compose-delete-affix-process) or `compose-delete-lexical-entry` that it currently refers to. A remaining native or custom incoming reference to the prohibition blocks deletion and is named.
