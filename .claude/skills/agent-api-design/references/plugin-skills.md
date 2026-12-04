# Plugin skills disclose in layers

Agents read the top and stop, so the top must route.

1. `SKILL.md` is a short router: when to use it, the few verbs of the default path, and a link per
   next step. Target under 60 lines (#692 brings the three oversized skills under it); no tables of every verb, no worked examples.
2. `references/` holds the detail, one topic per file, linked from the line that needs it.
3. `motif help <topic>` holds verb syntax. A skill names the verb and points to Help; it never copies
   options. Prefer the one-call verb over a recipe of several calls.
4. Name the surface the agents really use. If the lanes run the CLI, give CLI verbs; mark MCP tools
   that are only in the full profile.
5. Every refusal and Help page ends in the next command (`next`), so an agent that misses the skill
   still lands on the right call.
6. No stale tense: no "until #NNN lands" once #NNN is closed, and no tool the catalog dropped.
