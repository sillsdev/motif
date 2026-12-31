using System;
using System.Collections.Generic;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.Operations;

/// <summary>Identity checks shared by the hand-written owning creates.</summary>
internal static class CreateIdentity
{
    /// <summary>A guid derived from the owning object's guid and a role, so Trial and Apply give a new owned object the same identity (#1808).</summary>
    public static Guid Derived(Guid parent, string role)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{parent:D}/{role}")).AsSpan(0, 16).ToArray();
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x80);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    // The only removal that takes every Draft and every operation; the runner does not know the Draft's name.
    private static string RemoveWith(CanonicalId operationId) =>
        $"Remove it with 'remove-operations --project <fwdata> --draft <draft> {operationId.Value}' " +
        "(remove the operations that depend on it first). If you did not stage it, ask the person who did";

    /// <summary>The guid staged for the paragraph this operation adds, checked unused; a Draft staged without one is refused (#1802).</summary>
    public static Guid StagedLineGuid(LcmCache cache, CanonicalId operationId, System.Text.Json.JsonElement after, string kind,
        string stageAgain)
    {
        if (!after.TryGetProperty("lineEntity", out _))
            throw new InvalidOperationException($"'{kind}': this change was staged before its new paragraph had a fixed identity. {RemoveWith(operationId)}, then stage it again with '{stageAgain}'.");
        var id = ClosedPayloadParsing.GetRequiredCanonicalId(after, "lineEntity", kind);
        RequireFresh(cache, id, kind, "StTxtPara");
        return id.ToGuid();
    }

    /// <summary>The guid staged for a list this create makes, checked unused; a Draft staged without one is refused (#1793).</summary>
    public static Guid StagedListGuid(LcmCache cache, CanonicalId operationId, System.Text.Json.JsonElement after, string kind,
        string stageAgain)
    {
        if (!after.TryGetProperty("listEntity", out _))
            throw new InvalidOperationException($"'{kind}': this change was staged before its new list had a fixed identity. {RemoveWith(operationId)}, then stage it again with '{stageAgain}'.");
        var id = ClosedPayloadParsing.GetRequiredCanonicalId(after, "listEntity", kind);
        RequireFresh(cache, id, kind, "CmPossibilityList");
        return id.ToGuid();
    }

    /// <summary>
    /// Throws for the zero identity and for any identity already in use; the message separates reuse by the
    /// expected class from a conflict with another class.
    /// </summary>
    public static void RequireFresh(LcmCache cache, CanonicalId entityId, string kind, string expectedClass)
    {
        var guid = entityId.ToGuid();
        if (guid == Guid.Empty)
            throw new InvalidOperationException($"'{kind}': the zero identity cannot be authored.");
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        if (!repository.IsValidObjectId(guid)) return;
        var existingClass = repository.GetObject(guid).ClassName;
        if (existingClass != expectedClass)
            throw new InvalidOperationException($"'{kind}': identity '{entityId.Value}' already exists as {existingClass}, " +
                $"expected {expectedClass}; this is a semantic conflict. Choose a fresh identity.");
        throw new InvalidOperationException($"'{kind}': identity '{entityId.Value}' already exists; " +
            "creation would overwrite/reuse storage. Choose a fresh identity.");
    }

    /// <summary>Records an identity that already names an object outside the slot, so drift sees the collision.</summary>
    public static void AddCollision(LcmCache cache, CanonicalId entityId, Guid? occupant, Dictionary<string, string> current)
    {
        var guid = entityId.ToGuid();
        if (guid == occupant) return;
        if (cache.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(guid))
            current["collision"] = entityId.Value;
    }
}
