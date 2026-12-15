namespace Kleidouchos.Tests;

public class RuntimeTests
{
    // The run on the newest .NET names its major version, so a test host that ignored RollForward
    // and ran on .NET 10 would fail here instead of passing as a run on 11.
    [Fact]
    public void RunsOnTheMajorVersionTheRunNames()
    {
        var named = Environment.GetEnvironmentVariable("KLEIDOUCHOS_DOTNET_MAJOR");
        if (string.IsNullOrEmpty(named))
        {
            return;
        }

        Assert.Equal(int.Parse(named, System.Globalization.CultureInfo.InvariantCulture), Environment.Version.Major);
    }
}
