using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An agent's <c>--out</c> resolves, after symlinks, outside the roots Motif lets an agent write to.</summary>
    public const string ReadOutOutsideAllowedRoots = "read.out-outside-allowed-roots";

    /// <summary>An agent's input file path resolves, after symlinks, outside the roots Motif lets an agent read from.</summary>
    public const string ReadInputOutsideAllowedRoots = "read.input-outside-allowed-roots";

    /// <summary><c>--force</c> would replace a file Motif did not write, or one it wrote and that has changed since.</summary>
    public const string ReadOutNotMotifFile = "read.out-not-motif-file";

    /// <summary><c>--out</c> names a directory, which no call replaces.</summary>
    public const string ReadOutIsDirectory = "read.out-is-directory";

    /// <summary><c>--out</c> names Motif's own ledger file, which no call may write.</summary>
    public const string ReadOutReservedName = "read.out-reserved-name";

    /// <summary>Motif could not record an agent's file in the folder's ledger, so it wrote nothing.</summary>
    public const string ReadOutLedgerUnwritable = "read.out-ledger-unwritable";

    /// <summary><c>--out</c> names an existing file and <c>--force</c> was not given.</summary>
    public const string ReadOutExists = "read.out-exists";

    /// <summary><c>--out</c> names no file, or the file could not be written there.</summary>
    public const string ReadOutUnwritable = "read.out-unwritable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsReadOut() =>
    [
        Spec(RefusalCodes.ReadOutOutsideAllowedRoots, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ReadInputOutsideAllowedRoots, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutNotMotifFile, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutIsDirectory, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutReservedName, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutLedgerUnwritable, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutExists, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.ReadOutUnwritable, FailureReason.InvalidArgument, NextStep.Repeat()),
    ];
}
