using System;
using System.Linq;
using System.Runtime.CompilerServices;
using SIL.LCModel;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Model.Snapshot;

namespace SIL.Motif.Runner.Operations;

/// <summary>Creates a subsense with an authored identity inside a lexical sense.</summary>
public static class LexSenseSensesOperationKinds
{
    public const string Create = "lexical/lexSense/createSenses";

#pragma warning disable CA2255 // Load-time registration makes these kinds available before parsing and dispatch.
    [ModuleInitializer]
    internal static void Register()
    {
        OperationKindRegistry.Register(Create);
        OperationSlotRegistry.RegisterOwningCreate(Create, SnapshotFields.LexSenseSubsenses, false);
        var handler = new OwningCreateHandler<ILexSense>(
            Create, SnapshotFields.LexSenseSubsenses, owner => owner.SensesOS.Cast<ICmObject>().ToArray(),
            (cache, owner, guid, index, _) =>
            {
                var child = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create(guid);
                owner.SensesOS.Insert(index, child);
            }, true, false, Array.Empty<string>(), "LexSense", true);
        OperationHandlerRegistry.Register(Create, handler, handler.FieldWrite("LexSense", "Senses"));
    }
#pragma warning restore CA2255
}
