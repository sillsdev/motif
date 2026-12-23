# Proposal Parsimony

Parsimony is advisory evidence about a grammar or a Proposal. The [Parsimony commands](cmd:parsimony%20--measure%20all%20--wait) measure it, and [`parsimony status`](cmd:parsimony%20status) and [`parsimony show`](cmd:parsimony%20show) read what is stored.

A status may be not set up, not yet run, queued, running, ready, out of date or did not finish. Individual measures can be unavailable or inconclusive. These states do not mean no change. Findings keep their measure, recorded explanation and evidence. Motif does not add counts from different measures into a quality score.

The stored contract does not supply complete signed grammar-size changes. Motif leaves that comparison unavailable rather than turning added-object counts into a claim such as “one fewer rule.” Warnings and parser steps use their own compatible Trial evidence.

Parsimony adds no condition to Apply.
