using System;
using System.IO;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection("BusyRetryBackoff")]
public sealed class BusyRetryTests
{
    private static IDisposable ShortBackoff() => BusyRetry.BackoffMilliseconds.Set([1, 1, 1]);

    [Fact]
    public void ALockThatClearsWithinTheBoundLetsTheStepFinish()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        BusyRetry.Run(() => { if (++calls < 3) throw new SqliteException("database is locked", 5); });
        Assert.Equal(3, calls);
    }

    [Fact]
    public void ALockWrappedInAnIoExceptionIsRetriedToo()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        BusyRetry.Run(() =>
        {
            if (++calls < 2) throw new IOException("store", new SqliteException("database is locked", 5));
        });
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ALockThatOutlastsTheBoundIsRethrownAfterTheRetries()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        Assert.Throws<SqliteException>(() =>
            BusyRetry.Run(() => { calls++; throw new SqliteException("database is locked", 5); }));
        Assert.Equal(4, calls);
    }

    [Fact]
    public void AnotherFailureIsNotRetried()
    {
        using var backoff = ShortBackoff();
        var calls = 0;
        Assert.Throws<IOException>(() => BusyRetry.Run(() => { calls++; throw new IOException("disk"); }));
        Assert.Equal(1, calls);
    }
}
