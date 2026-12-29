namespace SIL.Motif.Contract.Responses;

/// <summary>Names of the effect that lists the objects a change removes that its operations and other effects do not name.</summary>
public static class RemovedObjectViews
{
    /// <summary>Removed objects, keyed by id with the class as value; what each one owns goes with it and is not listed.</summary>
    public const string Field = "motif/removedObjects";
}
