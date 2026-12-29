using System;
using System.Xml;

namespace SIL.Motif.Runner.Composers;

/// <summary>The refusal a composer gives when the project's parser settings cannot be read as XML.</summary>
internal static class BrokenParserSettings
{
    internal static InvalidOperationException Refusal(string construct, XmlException error) => new(
        $"'{construct}': the project's parser settings (ParserParameters) are not well-formed XML, so nothing was " +
        $"staged. Repair them in FieldWorks or restore them from a project backup, then compose again. ({error.Message})");
}
