# Read Trial evidence

Use `motif_difference` with a Proposal and an exact report id to read a Trial report. Select `summary`, `failures` or `full`; the full view pages all retained cases and returns a continuation when more remain. Select a case to inspect its retained readings and expectations. To trace a case, use `motif_trial` with action `read` and `trace`.

A stored report read does not run the parser. `motif_difference` refuses `trace`. An incomplete search and unavailable comparisons remain separate from observed failures.
