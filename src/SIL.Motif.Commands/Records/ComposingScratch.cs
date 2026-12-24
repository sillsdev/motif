using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Records;

/// <summary>
/// A second copy of the project on which the operations lowered so far are run, so that a composer can read a
/// new entry, or the form before the one it adds, as <c>compose-batch</c> does. Opened on first use.
/// </summary>
public sealed class ComposingScratch(string fwDataPath) : IDisposable
{
    private readonly HashSet<CanonicalId> _run = [];
    private SavedProjectRead? _read;

    /// <summary>Runs those of <paramref name="operations"/> not yet run, then reads the copy.</summary>
    internal T After<T>(IEnumerable<OperationEnvelope> operations, Func<LcmCache, T> read)
    {
        _read ??= new SavedProjectRead(new ProjectLocator(fwDataPath, Path.GetFileNameWithoutExtension(fwDataPath)));
        return _read.Read((_, cache) =>
        {
            foreach (var operation in operations.Where(item => _run.Add(item.OperationId))) Run(cache, operation);
            return read(cache);
        });
    }

    // Refused operations are reported when validating the full lowering, not here.
    private static void Run(LcmCache cache, OperationEnvelope operation)
    {
        using var unit = new NonUndoableUnitOfWorkHelper(cache.ServiceLocator.GetInstance<IActionHandler>());
        using var writes = DeferredWrites.Begin(cache);
        try
        {
            OperationHandlerRegistry.Resolve(operation.Kind, "Draft composer preparation")
                .ApplyAndCaptureEffect(cache, operation, new List<CanonicalId>());
            writes.Complete();
            unit.RollBack = false;
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or KeyNotFoundException
            or FormatException or InvalidCastException or OverflowException or System.Text.Json.JsonException
            or SIL.Motif.Contract.Parsing.ContractParseException)
        {
        }
    }

    public void Dispose() => _read?.Dispose();
}
