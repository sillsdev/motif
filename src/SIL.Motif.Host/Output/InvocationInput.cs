using System.Text;

namespace SIL.Motif.Host.Output;

/// <summary>Where a command reads standard input, so library and command code never opens the process console itself.</summary>
public static class InvocationInput
{
    /// <summary>Opens standard input for reading.</summary>
    public static Stream OpenStdin() => InvocationOutput.OpenStandardInput();

    /// <summary>Reads standard input to its end as UTF-8.</summary>
    public static string ReadAllStdin()
    {
        // The reader is left open so a stream a scope supplied is not closed under its owner.
        return new StreamReader(OpenStdin(), new UTF8Encoding(false), leaveOpen: true).ReadToEnd();
    }
}
