using SIL.Motif.Host;
using System.Runtime.CompilerServices;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Installation;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.TestFixtures;

internal static class ProcessPanGlossQueueInitializer
{
    [ModuleInitializer]
    internal static void Install()
    {
        var processNamespace = ProcessIdentity.Name;
        Environment.SetEnvironmentVariable(MotifSettings.TestPanGlossSlotNamespace, processNamespace);
        Environment.SetEnvironmentVariable(MotifSettings.TestUpdateGateNamespace, processNamespace);
    }
}
