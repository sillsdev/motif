using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// An addressed field value, entire field, or deleted entity. A null field denotes entity deletion. A slot that
/// <paramref name="ReleasesMember"/> takes a member out of the target's list and leaves the target itself alone,
/// so deleting the target afterwards is safe; it still conflicts with every other slot on the same member. A deletion
/// that <paramref name="SupersedesEdits"/> may follow edits of the deleted entity, though not its creation. A slot that
/// only adds <paramref name="Appended"/> to the value stands beside one adding different text to the same value, and
/// conflicts with every other write of it.
/// </summary>
public readonly record struct OperationSlot(
    CanonicalId Target, string? Field, string? Discriminator = null, bool WholeField = false, bool ReleasesMember = false,
    bool SupersedesEdits = false, string? Appended = null)
{
    internal const string IdentityField = "$identity";

    /// <summary>The slot without its release flag, which is how two operations on the same member are matched.</summary>
    internal OperationSlot Key => this with { ReleasesMember = false };

    /// <summary>The value this slot writes, whatever it appends.</summary>
    internal OperationSlot Value => Key with { Appended = null };
}

/// <summary>Closed slot policies for every operation kind, registered with its handler.</summary>
public static class OperationSlotRegistry
{
    private sealed record Policy(Func<OperationEnvelope, IReadOnlyList<OperationSlot>> Select, string? Exemption);
    private static readonly Dictionary<string, Policy> Policies = new(StringComparer.Ordinal);

    public static IReadOnlyCollection<string> RegisteredKinds => Policies.Keys;

    public static void Register(string kind, Func<OperationEnvelope, OperationSlot?> selector) =>
        RegisterMany(kind, operation => selector(operation) is { } slot ? [slot] : []);

    public static void RegisterMany(string kind, Func<OperationEnvelope, IReadOnlyList<OperationSlot>> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        Add(kind, new Policy(selector, null));
    }

    /// <summary>Records why a kind addresses no slot; exemptions remain explicit coverage decisions.</summary>
    public static void RegisterExempt(string kind, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        Add(kind, new Policy(_ => [], reason));
    }

    public static IReadOnlyList<OperationSlot> Resolve(OperationEnvelope operation)
    {
        if (!Policies.TryGetValue(operation.Kind, out var policy))
            throw new ContractParseException($"Operation kind '{operation.Kind}' has no registered slot policy.");
        return policy.Select(operation).Select(slot => slot with { Target = ByGuid(slot.Target) }).ToArray();
    }

    /// <summary>
    /// The form two ids of one object share: design rule 8 makes the prefix optional and unenforced, so only the
    /// GUID the suffix encodes identifies a slot's target or member.
    /// </summary>
    public static CanonicalId ByGuid(CanonicalId id) => CanonicalId.FromGuid(id.ToGuid());

    /// <summary>A member discriminator that compares by GUID, for the same reason as <see cref="ByGuid"/>.</summary>
    public static string MemberKey(CanonicalId member) => ByGuid(member).Value;

    public static string? ExemptionReason(string kind) => Policies.TryGetValue(kind, out var policy)
        ? policy.Exemption : null;

    public static void RegisterScalar(string kind, string field) =>
        Register(kind, operation => new OperationSlot(Target(operation), field));

    public static void RegisterAlternative(string kind, string field) =>
        Register(kind, operation => new OperationSlot(Target(operation), field,
            ClosedPayloadParsing.GetRequiredString(After(operation), "ws", kind)));

    /// <summary>An append of <c>after.text</c> to one writing-system alternative.</summary>
    public static void RegisterAlternativeAppend(string kind, string field) =>
        Register(kind, operation => new OperationSlot(Target(operation), field,
            ClosedPayloadParsing.GetRequiredString(After(operation), "ws", kind),
            Appended: ClosedPayloadParsing.GetRequiredString(After(operation), "text", kind)));

    public static void RegisterMember(string kind, string field) =>
        Register(kind, operation => new OperationSlot(Target(operation), field,
            MemberKey(ClosedPayloadParsing.GetRequiredCanonicalId(After(operation), "member", kind))));

    public static void RegisterOwningCreate(string kind, string field, bool atomic) =>
        RegisterMany(kind, operation =>
        {
            var member = operation.EntityId ?? throw new ContractParseException($"'{kind}' requires 'entityId'.");
            return [new OperationSlot(Target(operation), field, atomic ? null : MemberKey(member)),
                new OperationSlot(member, OperationSlot.IdentityField)];
        });

    public static void RegisterEntityDeletion(string kind) =>
        Register(kind, operation => new OperationSlot(Target(operation), null));

    /// <summary>A deletion whose effect makes every earlier edit of the deleted entity moot.</summary>
    public static void RegisterSupersedingDeletion(string kind) =>
        Register(kind, operation => new OperationSlot(Target(operation), null, SupersedesEdits: true));

    public static CanonicalId Target(OperationEnvelope operation) => operation.Target ??
        throw new InvalidOperationException(
            $"Operation '{operation.OperationId.Value}' of kind '{operation.Kind}' requires 'target'.");

    public static JsonElement After(OperationEnvelope operation) => operation.After ??
        throw new ContractParseException($"'{operation.Kind}' requires 'after'.");

    private static void Add(string kind, Policy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (!Policies.TryAdd(kind, policy))
            throw new InvalidOperationException($"A slot policy is already registered for kind '{kind}'.");
    }
}
