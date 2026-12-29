using System.Text.RegularExpressions;

namespace SIL.Motif.LiveHost.Issues;

/// <summary>Finds the names of this machine and of home folders in the files of a copy that is about to be published.</summary>
public static class MotifPublicationNames
{
    // A home folder of anyone, written as a path or inside a link's escaped address.
    private static readonly Regex HomePath = new(
        @"(?:[A-Za-z]:[\\/]Users[\\/]|(?<![\w.])/(?:home|Users)/|%5[cC]Users%5[cC]|%2[fF](?:home|Users)%2[fF])",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// The reasons the files may not be published. The user name is looked for in file names and in the small settings
    /// files; the project file holds people's own words, where a name alone proves nothing.
    /// </summary>
    /// <param name="files">Each file's published relative path and where it lies now.</param>
    public static IReadOnlyList<string> Find(IReadOnlyList<(string Relative, string Path)> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var user = Token(Environment.UserName);
        var machine = Token(Environment.MachineName);
        var found = new List<string>();
        foreach (var (relative, path) in files)
        {
            var projectFile = relative.EndsWith(".fwdata", StringComparison.OrdinalIgnoreCase);
            if (user?.IsMatch(relative) == true || machine?.IsMatch(relative) == true)
                found.Add($"the name of the file '{relative}' holds the user or machine name");
            var line = 0;
            foreach (var text in File.ReadLines(path))
            {
                line++;
                var what = HomePath.IsMatch(text) ? "a home folder path"
                    : machine?.IsMatch(text) == true ? "this machine's name"
                    : !projectFile && user?.IsMatch(text) == true ? "the user name"
                    : null;
                if (what is null) continue;
                found.Add($"line {line} of '{relative}' holds {what}");
                break;
            }
        }
        return found;
    }

    private static Regex? Token(string name) => name.Length < 3
        ? null
        : new Regex($@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(name)}(?![\p{{L}}\p{{N}}])",
            RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
}
