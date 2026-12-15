using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Contract.Process;

public sealed class BannedSymbolTests
{
    /// <summary>
    /// One line per banned token: add a row to ban another. The reason says what to use instead, and an allowed file
    /// carries its own reason, because a ban with an unexplained exception is a ban nobody keeps.
    /// </summary>
    private static readonly BannedToken[] Bans =
    [
        new("SqliteConnection.ClearAllPools",
            "it empties every store's pool in the process, so one rebuild breaks another store's pooled connection; use StoreFiles.Quiesce(path)"),
    ];

    [Fact]
    public void NoSourceUsesABannedToken()
    {
        var root = RepositoryRoot();
        var violations = new List<string>();
        foreach (var directory in new[] { "src", "tests", "tools", "textediting" })
        {
            var folder = Path.Combine(root, directory);
            if (!Directory.Exists(folder)) continue;
            foreach (var path in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (relative.Contains("/obj/") || relative.Contains("/bin/") || relative.EndsWith("BannedSymbolTests.cs", StringComparison.Ordinal))
                    continue;
                var text = File.ReadAllText(path);
                foreach (var ban in Bans)
                    if (text.Contains(ban.Token, StringComparison.Ordinal) && !ban.Allowed.ContainsKey(relative))
                        violations.Add($"{relative}: {ban.Token} ({ban.Reason})");
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void EveryAllowedFileStillUsesItsToken()
    {
        var root = RepositoryRoot();
        var stale = Bans.SelectMany(ban => ban.Allowed.Keys
                .Where(file => !File.Exists(Path.Combine(root, file)) ||
                    !File.ReadAllText(Path.Combine(root, file)).Contains(ban.Token, StringComparison.Ordinal))
                .Select(file => $"{file}: {ban.Token}"))
            .ToArray();

        Assert.Empty(stale);
    }

    private static string RepositoryRoot() =>
        Path.GetFullPath(Path.Combine(BuildOutput.ProductDirectory, "..", ".."));

    private sealed record BannedToken(string Token, string Reason, Dictionary<string, string>? AllowedFiles = null)
    {
        public Dictionary<string, string> Allowed { get; } = AllowedFiles ?? new();
    }
}
