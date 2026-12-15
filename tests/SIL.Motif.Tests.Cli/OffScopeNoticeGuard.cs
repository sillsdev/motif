using System.Runtime.CompilerServices;
using SIL.Motif.Host.Output;

namespace SIL.Motif.Tests.Cli;

internal static class OffScopeNoticeGuard
{
    // A notice with no live scope inside a command would reach standard error instead of notices[].
    [ModuleInitializer]
    internal static void Install() => InvocationOutput.RequireScope = true;
}
