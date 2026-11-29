using CDPIUI.Core.Store.Network;
using CDPIUI.Core.Store.Repository;

namespace CDPIUI.Tests.Core;

public class ReleaseApiUrlTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void MissingTagKeepsLatestReleaseRoutes(string? tag)
    {
        Assert.Equal("https://api.github.com/repos/team/tool/releases/latest",
            APIWorker.GetApiUrlForVersion("team", "tool", tag, SupportedVersionControls.GitHub));
        Assert.Equal("https://gitlab.com/api/v4/projects/team%2Fgroup%2Ftool/releases/permalink/latest",
            APIWorker.GetApiUrlForVersion("team/group", "tool", tag, SupportedVersionControls.GitLab));
    }

    [Fact]
    public void HierarchicalTagStaysInOneReleasePathSegment()
    {
        var github = new Uri(APIWorker.GetApiUrlForVersion("team", "tool", "stable/v1.2.3",
            SupportedVersionControls.GitHub));
        var gitlab = new Uri(APIWorker.GetApiUrlForVersion("team/group", "tool", "stable/v1.2.3",
            SupportedVersionControls.GitLab));

        Assert.Equal("/repos/team/tool/releases/tags/stable%2Fv1.2.3", github.AbsolutePath);
        Assert.Equal("/api/v4/projects/team%2Fgroup%2Ftool/releases/stable%2Fv1.2.3", gitlab.AbsolutePath);
    }

    [Theory]
    [InlineData(SupportedVersionControls.GitHub, ".")]
    [InlineData(SupportedVersionControls.GitHub, "..")]
    [InlineData(SupportedVersionControls.GitLab, ".")]
    [InlineData(SupportedVersionControls.GitLab, "..")]
    public void ReservedPathSegmentsAreRejectedAsTags(SupportedVersionControls provider, string tag)
    {
        Assert.Throws<ArgumentException>("version", () => APIWorker.GetApiUrlForVersion("team", "tool", tag, provider));
    }
}
