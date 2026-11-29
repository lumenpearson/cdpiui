using CDPIUI.Core.Store.Application;

namespace CDPIUI.Tests.Core;

public class PatchDependencyUrlTests
{
    [Fact]
    public void NoConfiguredDependenciesProducesAnEmptyList()
    {
        Assert.Empty(ApplicationUpdateService.PreflightDependencyUrls(null));
    }

    [Fact]
    public void SupportedDependenciesKeepTheirOrderAndOriginalValues()
    {
        const string first = "https://releases.example.test/patch-1.zip";
        const string second = "https://mirror.example.test/releases/patch-2.zip";

        Assert.Equal(
            new[] { first, second, first },
            ApplicationUpdateService.PreflightDependencyUrls([first, null, " ", second, first]));
    }

    [Theory]
    [InlineData("patch-2.zip")]
    [InlineData("http://mirror.example.test/releases/patch-2.zip")]
    public void AnUnsupportedLaterDependencyPreventsReturningAPartialPlan(string unsupported)
    {
        Assert.Throws<ArgumentException>(() =>
            ApplicationUpdateService.PreflightDependencyUrls(["https://releases.example.test/patch-1.zip", unsupported]));
    }
}
