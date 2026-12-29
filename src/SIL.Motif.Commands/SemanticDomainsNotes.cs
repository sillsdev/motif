namespace SIL.Motif.Commands;

/// <summary>What Motif says about a project's semantic domain list.</summary>
internal static class SemanticDomainsNotes
{
    internal const string Licence = "The project holds SIL Global's semantic domain list, licensed CC BY-SA 4.0 " +
        "(https://creativecommons.org/licenses/by-sa/4.0/); keep that notice if you publish the project.";

    internal const string LeftAsItIs = "This project already has semantic domains; Motif left them as they are.";

    internal static string Missing(string fwDataPath) =>
        "This project has no semantic domains. To add SIL Global's list (CC BY-SA 4.0), run `motif project " +
        $"initialize --project \"{fwDataPath}\" --confirm \"{ProjectInitializationCommand.ConfirmationPhrase}\" " +
        "--add-semantic-domains`.";
}
