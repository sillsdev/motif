using SIL.Motif.Host;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Commands.Catalog;

/// <summary>The catalog facts explaining a command's opt-in and independent agent eligibility.</summary>
public sealed record CommandAvailabilityFacts(
    string Command, CommandSurface Surface, AgentClass Agent, bool AgentEligible, string? Setting, string Remedy)
{
    /// <summary>Reads availability facts from the catalog entry, without changing settings.</summary>
    public static CommandAvailabilityFacts For(CommandDescriptor command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return command.Surface switch
        {
            CommandSurface.Developer => new(command.Name, command.Surface, command.Agent, command.IsAgentTool,
                MotifSettings.DeveloperCommands,
                $"Set {MotifSettings.DeveloperCommands}=1 to enable them."),
            CommandSurface.Autonomous => new(command.Name, command.Surface, command.Agent, command.IsAgentTool,
                CommandSurfacePolicy.AutonomousEnvironmentVariable,
                $"Set {CommandSurfacePolicy.AutonomousEnvironmentVariable}=1 or pass {CommandSurfacePolicy.AutonomousFlag}. " +
                "See 'motif help autonomous'."),
            CommandSurface.Released => new(command.Name, command.Surface, command.Agent, command.IsAgentTool, null, string.Empty),
            _ => throw new ArgumentOutOfRangeException(nameof(command)),
        };
    }

    /// <summary>The stable refusal code for a disabled opt-in surface.</summary>
    public string RefusalCode => Surface switch
    {
        CommandSurface.Developer => "command.developer-commands-required",
        CommandSurface.Autonomous => "command.autonomous-required",
        _ => throw new InvalidOperationException("Released commands do not require an opt-in."),
    };

    /// <summary>Projects the facts into the shared refusal-detail shape.</summary>
    public IReadOnlyDictionary<string, string> RefusalFacts()
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["command"] = Command,
            ["surface"] = Surface.ToString(),
            ["agentClass"] = Agent.ToString(),
            ["agentEligible"] = AgentEligible ? "true" : "false",
            ["remedy"] = Remedy,
        };
        if (Setting is not null) facts["setting"] = Setting;
        return facts;
    }
}

/// <summary>Human text for the same catalog facts used in structured command refusals.</summary>
public static class CommandAvailabilityText
{
    /// <summary>Names the opt-in remedy and, independently, any human-only restriction.</summary>
    public static string Render(CommandAvailabilityFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var message = facts.Surface switch
        {
            CommandSurface.Developer => $"Command '{facts.Command}' requires Developer commands. " + facts.Remedy,
            CommandSurface.Autonomous => $"'{facts.Command}' is an Autonomous-mode command. " + facts.Remedy,
            CommandSurface.Released => $"Command '{facts.Command}' is Released.",
            _ => throw new ArgumentOutOfRangeException(nameof(facts)),
        };
        return facts.Agent == AgentClass.HumanOnly
            ? message + " This command is human-only and is never exposed as an MCP tool."
            : message;
    }
}
