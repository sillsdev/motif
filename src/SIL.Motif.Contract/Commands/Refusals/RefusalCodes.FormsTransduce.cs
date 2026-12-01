namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A forms-transduce request omits a writing system or converter, names the same writing system twice, or asks to write with no Draft.</summary>
    public const string FormsTransduceRequestInvalid = "forms-transduce.request-invalid";
    /// <summary>The converter id names no ICU transliterator this installation has.</summary>
    public const string FormsTransduceUnknownConverter = "forms-transduce.unknown-converter";
    /// <summary>A writing system named in a forms-transduce request is not one of the project's vernacular writing systems.</summary>
    public const string FormsTransduceWritingSystemMissing = "forms-transduce.writing-system-missing";
}
