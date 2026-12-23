# When a Change No Longer Fits

A staged change names the project content it was made against. A later FieldWorks save can leave that change unable to fit, or leave its occurrence uncertain. Apply stays unavailable until the engine can establish that the changes fit.

[Capture a new Baseline](guide:refresh-numbers), then read the changes with [`show`](cmd:show); `--current` adds the value each changed field holds now. Remove a pending change you no longer want, or remove it and stage a replacement against the current project. Motif does not force an uncertain change onto a different place. See [Replace a Pending Change](guide:replace-a-pending-change).
