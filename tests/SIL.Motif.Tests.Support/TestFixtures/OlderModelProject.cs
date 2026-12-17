using System.Text;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Makes a project file look as an older FieldWorks model saved it, so opening it would have to migrate it.</summary>
public static class OlderModelProject
{
    private const string Current = "version=\"7000072\"";

    /// <summary>Stamps the project as one model older, and returns its bytes so a test can prove an open left them alone.</summary>
    public static byte[] Downgrade(string fwDataPath)
    {
        var text = File.ReadAllText(fwDataPath, Encoding.UTF8);
        var at = text.IndexOf(Current, StringComparison.Ordinal);
        if (at < 0 || at > 200) throw new InvalidOperationException("The project is not at model 7000072, so the fixture needs updating.");
        File.WriteAllText(fwDataPath, text.Remove(at, Current.Length).Insert(at, "version=\"7000071\""), new UTF8Encoding(false));
        return File.ReadAllBytes(fwDataPath);
    }
}
