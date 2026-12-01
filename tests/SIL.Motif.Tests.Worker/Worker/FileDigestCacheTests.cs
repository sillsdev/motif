using SIL.Motif.Worker.Parsimony;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class FileDigestCacheTests
{
    [Fact]
    public void RememberedSourceDigestsStayAtTheCapAndTheOldestIsForgotten()
    {
        var directory = Path.Combine(Path.GetTempPath(), "fdc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var hashes = 0;
            var cache = new FileDigestCache(null, _ => "sha256:" + hashes++);
            var first = Path.Combine(directory, "p0.fwdata");
            for (var i = 0; i < FileDigestCache.SourceCapacity + 10; i++)
            {
                var path = Path.Combine(directory, "p" + i + ".fwdata");
                File.WriteAllText(path, "x");
                cache.OfSource(path);
            }

            Assert.Equal(FileDigestCache.SourceCapacity, cache.RememberedSources);
            var before = hashes;
            cache.OfSource(first);
            Assert.Equal(before + 1, hashes);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
