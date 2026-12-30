# Why a grammar is slow

A grammar can find the right analysis and still make the parser do too much work. Optional slots, broad environments, duplicated affixes and empty affixes can each give it more paths to explore, but none of them is always costly: measure before you change anything.

An optional slot lets the parser consider a form both with and without that slot. Broad environments let a rule apply in many places, creating more possible continuations. An empty affix adds no visible letters, so the parser can add it without consuming part of the word, though PanGloss often handles these cheaply: in the synthetic Bantu-style sample, 160 empty allomorphs added no measurable work. A duplicated real affix is different; there, copying one object marker into a second slot multiplied the work.

Keep a rule that describes the language correctly, even if it is slow. What to look for is work the language does not ask for. See [faithful before fast](guide:encoding/mechanism-ladder).

Check that each optional slot is truly optional, each environment names the sounds it should, and each affix appears only where intended. Read and edit rules in FieldWorks. Change one thing at a time and measure again. Each word's recorded parser work shows which words cost most.
