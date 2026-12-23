using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// A fact that reads the prepared portable package. <c>test.ps1</c> builds one only when <c>-Filter</c> names the test,
/// as the package workflow does; any other run sets <see cref="LeftToCiVariable"/> and the fact reports as skipped.
/// </summary>
public sealed class PortablePackageFactAttribute : FactAttribute
{
    /// <summary>Environment variable <c>test.ps1</c> sets when it leaves the package to CI.</summary>
    public const string LeftToCiVariable = "MOTIF_TEST_PACKAGE_LEFT_TO_CI";

    public PortablePackageFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(LeftToCiVariable) == "1")
            Skip = "not run here: the package workflow runs this; test.ps1 -Filter names it to run it.";
    }
}
