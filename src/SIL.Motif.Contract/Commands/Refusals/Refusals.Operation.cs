using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string OperationCascadingDelete = "operation.cascading-delete";
    public const string OperationInvalidDependency = "operation.invalid-dependency";
    /// <summary>An operation id is missing or not valid.</summary>
    public const string OperationInvalidId = "operation.invalid-id";
    /// <summary>An operation target is not a valid canonical id, does not exist, or is the wrong class.</summary>
    public const string OperationInvalidTarget = "operation.invalid-target";
    /// <summary>An operation's writing system is empty.</summary>
    public const string OperationInvalidWritingSystem = "operation.invalid-writing-system";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsOperation() =>
    [
        Spec(RefusalCodes.OperationCascadingDelete, FailureReason.Refused),
        Spec(RefusalCodes.OperationInvalidDependency, FailureReason.InvalidArgument),
        Spec(RefusalCodes.OperationInvalidId, FailureReason.InvalidArgument),
        Spec(RefusalCodes.OperationInvalidTarget, FailureReason.InvalidArgument),
        Spec(RefusalCodes.OperationInvalidWritingSystem, FailureReason.InvalidArgument),
    ];
}
