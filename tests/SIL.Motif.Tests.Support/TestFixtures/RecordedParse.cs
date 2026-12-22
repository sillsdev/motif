namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// What <c>pangloss batch --analyses --morph-spans</c> v0.34.0 wrote for tikas, tika, itkas and zzz on the fw-metathesis fixture PanGloss
/// ships (entries tika, itka and the suffix s), one <c>pangloss.parse-analysis</c> line per word, unedited. Each reading carries
/// <c>morphSpans</c>: the NFD surface, one entry per morph with its runs and their <c>text</c>, and the unattributed runs. The fixture
/// grammar produces no typed null span, so tests that need one derive it from these lines by changing only the span fields they name.
/// </summary>
public static class RecordedParse
{
    /// <summary>The four batch lines, joined by newlines.</summary>
    public const string BatchAnalyses = @"{""schema"":""pangloss.parse-analysis"",""schemaVersion"":1,""index"":0,""word"":""tikas"",""elapsedMs"":0,""capped"":false,""timedOut"":false,""invalidShape"":false,""analyses"":[{""morphs"":[{""form"":""573d0f58-2271-409c-ba66-dac1d356373a"",""msa"":""568c4482-a8ab-46c5-8434-beadf5fcd625"",""inflType"":null,""guessedString"":null},{""form"":""99bbd021-3a3c-4a01-85ce-d419bd3fb849"",""msa"":""26438485-59b3-4166-9401-f767251e5508"",""inflType"":null,""guessedString"":null}],""morphSpans"":{""morphemes"":[{""item"":0,""reason"":null,""rule"":null,""spans"":[{""offsets"":[0,4],""segments"":[0,4],""text"":""tika""}]},{""item"":1,""reason"":null,""rule"":null,""spans"":[{""offsets"":[4,5],""segments"":[4,5],""text"":""s""}]}],""segmentCount"":5,""surface"":""tikas"",""unattributed"":[]}}],""unavailable"":[]}
{""schema"":""pangloss.parse-analysis"",""schemaVersion"":1,""index"":1,""word"":""tika"",""elapsedMs"":0,""capped"":false,""timedOut"":false,""invalidShape"":false,""analyses"":[{""morphs"":[{""form"":""573d0f58-2271-409c-ba66-dac1d356373a"",""msa"":""568c4482-a8ab-46c5-8434-beadf5fcd625"",""inflType"":null,""guessedString"":null}],""morphSpans"":{""morphemes"":[{""item"":0,""reason"":null,""rule"":null,""spans"":[{""offsets"":[0,4],""segments"":[0,4],""text"":""tika""}]}],""segmentCount"":4,""surface"":""tika"",""unattributed"":[]}}],""unavailable"":[]}
{""schema"":""pangloss.parse-analysis"",""schemaVersion"":1,""index"":2,""word"":""itkas"",""elapsedMs"":0,""capped"":false,""timedOut"":false,""invalidShape"":false,""analyses"":[{""morphs"":[{""form"":""831cd6f4-35c5-4566-aad8-68b655cf4982"",""msa"":""d2dad7bf-da2f-48ad-ab9f-655099a763d1"",""inflType"":null,""guessedString"":null},{""form"":""99bbd021-3a3c-4a01-85ce-d419bd3fb849"",""msa"":""26438485-59b3-4166-9401-f767251e5508"",""inflType"":null,""guessedString"":null}],""morphSpans"":{""morphemes"":[{""item"":0,""reason"":null,""rule"":null,""spans"":[{""offsets"":[0,4],""segments"":[0,4],""text"":""itka""}]},{""item"":1,""reason"":null,""rule"":null,""spans"":[{""offsets"":[4,5],""segments"":[4,5],""text"":""s""}]}],""segmentCount"":5,""surface"":""itkas"",""unattributed"":[]}}],""unavailable"":[]}
{""schema"":""pangloss.parse-analysis"",""schemaVersion"":1,""index"":3,""word"":""zzz"",""elapsedMs"":0,""capped"":false,""timedOut"":false,""invalidShape"":true,""analyses"":[],""unavailable"":[]}";
}
