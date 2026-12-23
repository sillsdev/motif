# Parse all words

A parse run asks PanGloss to parse the words you chose and keeps the result with the version of the project and the words it measured. Run it with [`assess`](cmd:assess):

```powershell
motif assess "C:\FieldWorks\Projects\Koro\Koro.fwdata"
```

With no words or Texts named, it parses the [Default Selection](term:default-selection). The result tells you which words parsed, which approved analyses PanGloss built again, and the time on this computer. Parser work gives a more stable measure for comparing grammar changes. A search that was interrupted or stopped at a limit is saved as not finished; it should not be read as a completed “no parse.”

[`overview`](cmd:overview) reads the saved result and does not run PanGloss.

After saving in FieldWorks, [capture a new Baseline](guide:refresh-numbers) and parse again. A parse is evidence about one run, not a verdict that the grammar is good or bad.
