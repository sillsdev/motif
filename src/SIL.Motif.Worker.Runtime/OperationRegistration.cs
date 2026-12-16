using System.Runtime.CompilerServices;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Worker.Runtime;

internal static class OperationRegistration
{
#pragma warning disable CA2255 // The Worker parses stored Proposals, so the parser needs the registrations wired first.
    [ModuleInitializer]
    internal static void Register() => OperationRegistryBootstrap.WireParser();
#pragma warning restore CA2255
}
