using System.Security.Cryptography;
using System.Text;

namespace SIL.Motif.Contract.Review;

/// <summary>The one FieldWorks agent the Motif assistant's Agent Approvals are recorded under, kept apart from a person's.</summary>
public static class MotifAssistantAgent
{
    /// <summary>The agent's name.</summary>
    public const string Name = "Motif assistant";

    /// <summary>The agent's fixed version.</summary>
    public const string Version = "1";

    /// <summary>One agent identity per project, name and version, so two Drafts agree on which agent decided.</summary>
    public static Guid IdentityOf(Guid project, string name, string version)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"motif-source-validation\n{project:D}\n{name}\n{version}"));
        return Guid.Parse(Convert.ToHexString(hash.AsSpan(0, 16)));
    }
}
