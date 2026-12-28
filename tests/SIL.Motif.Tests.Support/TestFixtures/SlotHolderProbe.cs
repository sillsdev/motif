using SIL.Motif.Host.PanGloss;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Reads what a command waiting for the parser slots is told about the run holding them.</summary>
public static class SlotHolderProbe
{
    /// <summary>
    /// Holds private slots with a run queued under the caller's ambient slot label, and returns the refusal a second
    /// command that will not wait gets while it does.
    /// </summary>
    public static async Task<string> WaiterMessageAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> slots = ["Local\\MotifHolderProbe-" + Guid.NewGuid().ToString("N")];
        using var holding = new MachinePanGlossQueue(slots);
        using var waiting = new MachinePanGlossQueue(slots);
        return await holding.RunAsync("assess:batch", async (_, token) =>
        {
            using var impatient = PanGlossSlotWait.Begin("check", "/work/other.fwdata", TimeSpan.Zero);
            try
            {
                await waiting.RunAsync("check", (_, _) => Task.FromResult(0), token).ConfigureAwait(false);
            }
            catch (PanGlossSlotsBusyException busy)
            {
                return busy.Message;
            }
            throw new InvalidOperationException("The second command got a slot the first still held.");
        }, cancellationToken).ConfigureAwait(false);
    }
}
