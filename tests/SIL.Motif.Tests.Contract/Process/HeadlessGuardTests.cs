using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace SIL.Motif.Tests.Contract.Process;

public sealed class HeadlessGuardTests
{
    private const string Guidance = "Use a faked seam.";
    [Fact]
    public void AutomatedTestsStayHeadless()
    {
        var root = FindRoot();
        var tests = Path.Combine(root, "tests");
        var violations = new List<string>();
        foreach (var path in Directory.EnumerateFiles(tests, "*", SearchOption.AllDirectories).Where(IsSource))
        {
            var source = File.ReadAllText(path);
            var relative = path.Substring(root.Length + 1);
            CheckSource(source, relative, violations);
        }
        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    [Theory]
    [InlineData("NativeMethods.SendInput()", true)]
    [InlineData("using System.Windows.Forms; Clipboard.SetText(\"hello\");", true)]
    [InlineData("using System.Windows; Clipboard.GetText();", true)]
    [InlineData("using static System.Windows.Forms.Clipboard; SetText(\"hello\");", true)]
    [InlineData("using static System.Windows.Clipboard; SetDataObject(value);", true)]
    [InlineData("System.Windows.Forms.Clipboard.GetText();", true)]
    [InlineData("fake.Clipboard.SetText(\"hello\");", false)]
    [InlineData("// Do not call SendInput(); use a fake input seam.\n", false)]
    [InlineData("var diagnostic = \"SendInput() is forbidden\";", false)]
    [InlineData("class Fake { void SendInput() { } void Test() { fake.SendInput(); } }", false)]
    [InlineData("fake.SendInput();", false)]
    public void GuardClassifiesCalls(string source, bool forbidden)
    {
        var violations = new List<string>();
        CheckSource(source, "test.cs", violations);
        Assert.Equal(forbidden, violations.Count > 0);
    }

    private static bool IsSource(string path)
    {
        var parts = path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return !parts.Any(part => part.Equals("obj", StringComparison.OrdinalIgnoreCase) || part.Equals("bin", StringComparison.OrdinalIgnoreCase))
            && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
    }

    private static void CheckSource(string source, string path, List<string> violations)
    {
        foreach (var offset in HeadlessSourceScanner.Find(source))
        {
            var line = 1 + source.Take(offset).Count(c => c == '\n');
            violations.Add(path + ":" + line + ": forbidden desktop access. " + Guidance);
        }
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Motif.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Cannot find Motif.sln.");
    }
}
