using System.Runtime.CompilerServices;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Operations;

/// <summary>Registers the Runner's operation kinds, handlers and slot policies on first use.</summary>
public static partial class OperationRegistryBootstrap
{
    private static readonly object Gate = new();
    private static volatile bool registered;
    [ThreadStatic] private static bool registering;

#pragma warning disable CA2255 // Hooks the Contract parser to the registrations, so `--help` and `--version` never run them.
    [ModuleInitializer]
    internal static void Hook() => WireParser();
#pragma warning restore CA2255

    /// <summary>Points the Contract parser at <see cref="Initialize"/>; callers that only parse Proposal JSON use it so the kinds exist by the first lookup.</summary>
    public static void WireParser() => OperationKindRegistry.SetPopulator(Initialize);

    /// <summary>
    /// Registers every kind once, before a caller parses Proposal JSON through the Contract registry or looks up a handler or slot policy.
    /// </summary>
    public static void Initialize()
    {
        if (registered || registering) return;
        lock (Gate)
        {
            if (registered) return;
            registering = true;
            try { RegisterAll(); }
            finally { registering = false; }
            registered = true;
        }
    }
}
