namespace SIL.Motif.Host.Timing;

/// <summary>The production lane: every watch and blocking call owns a named background thread for as long as it runs.</summary>
internal sealed class RealLane : ITimingLane
{
    internal static RealLane Instance { get; } = new();

    private RealLane()
    {
    }

    public TimeProvider Clock => TimeProvider.System;

    public Task Watch(string name, TimeSpan interval, Func<bool> tick, CancellationToken stop, bool tickFirst = true,
        Action? last = null) =>
        Run(name, () =>
        {
            var wait = !tickFirst;
            while (true)
            {
                if (wait && stop.WaitHandle.WaitOne(interval)) break;
                wait = true;
                if (stop.IsCancellationRequested || !tick()) break;
            }
            last?.Invoke();
            return true;
        });

    public Task<T> Block<T>(string name, Func<T> call) => Run(name, call);

    public IDisposable After(TimeSpan delay, Action fire) => Timers.Add(delay, fire);

    private static Task<T> Run<T>(string name, Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Linux cuts thread names at 15 characters, so the prefix is short.
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception exception) { done.SetException(exception); }
        })
        { IsBackground = true, Name = "mt-" + name };
        thread.Start();
        return done.Task;
    }
}
