namespace SIL.Motif.Tests.Store;

/// <summary>Serialises tests that clear every SQLite pool in the process with tests that read a pooled connection's state.</summary>
public static class SqlitePoolClearingCollection
{
    public const string Name = "SqlitePoolClearing";
}

[Xunit.CollectionDefinition(SqlitePoolClearingCollection.Name)]
public sealed class SqlitePoolClearingDefinition;
