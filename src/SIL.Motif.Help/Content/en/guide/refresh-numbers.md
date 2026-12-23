# Refresh the project

After saving changes in FieldWorks, capture a new [Baseline](term:baseline) so Motif reads that saved state. It does not parse words.

1. Save your work in FieldWorks.
2. Run [`motif baseline capture --project <fwdata>`](cmd:baseline%20capture).
3. Run [`motif grammar check --project <fwdata>`](cmd:grammar%20check) to check the grammar for warnings.
4. Run [`motif assess <fwdata>`](cmd:assess) to measure the current [Default Selection](term:default-selection).

Until a parse completes, the saved parse results do not describe the new Baseline.
