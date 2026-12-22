using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.RecordStore;

public sealed class TemporaryStoreTests : IDisposable
{
    private readonly string root = MachineScope.UniqueScratch("motif-record-temp-store-");

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task TheStoreConnectionKeepsTemporaryDataInMemoryEachTimeItOpens()
    {
        Directory.CreateDirectory(root);
        await using var store = new SIL.Motif.RecordStore.RecordStore(Path.Combine(root, "records.sqlite"));
        var connection = store.EfConnection;

        for (var open = 0; open < 2; open++)
        {
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA temp_store;";
                Assert.Equal(2L, (long)command.ExecuteScalar()!);
            }
            connection.Close();
        }
    }
}
