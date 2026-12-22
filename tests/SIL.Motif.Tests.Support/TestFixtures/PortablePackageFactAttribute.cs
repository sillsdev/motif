using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// A fact that reads the prepared portable package. A developer's <c>test.ps1</c> run does not build one, so it sets
/// <see cref="LeftToCiVariable"/> and the fact reports as skipped.
/// </summary>
public sealed class PortablePackageFactAttribute : FactAttribute
{
    /// <summary>Environment variable <c>test.ps1</c> sets when it leaves the package to CI.</summary>
    public const string LeftToCiVariable = "MOTIF_TEST_PACKAGE_LEFT_TO_CI";

    public PortablePackageFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(LeftToCiVariable) == "1")
            Skip = "not run here: CI builds the portable package and runs this; test.ps1 -Filter names it to run it.";
    }
}
