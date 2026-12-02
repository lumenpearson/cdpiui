using CDPIUI.Shared.ConditionalLaunch;
using CDPIUI.TrayIcon.ConditionalLaunch;

namespace CDPIUI.TrayIcon.Tests;

public sealed class ConditionalTaskSnapshotReloadTests
{
    [Fact]
    public void FailedLoadPreservesThePublishedTasksAndAValidReloadPublishesOnce()
    {
        var previous = new ConditionalTask { Name = "Previous" };
        var replacement = new ConditionalTask { Name = "Replacement" };
        IReadOnlyList<ConditionalTask> active = [previous];
        int publications = 0;
        var errors = new List<Exception>();
        var rejection = new IOException("The conditional task input exceeds the total byte limit.");

        ConditionalTaskSnapshotReload.Reload(() => throw rejection, Publish, errors.Add);

        Assert.Same(previous, Assert.Single(active));
        Assert.Equal(0, publications);
        Assert.Same(rejection, Assert.Single(errors));

        ConditionalTaskSnapshotReload.Reload(() => [replacement], Publish, errors.Add);

        Assert.Same(replacement, Assert.Single(active));
        Assert.Equal(1, publications);
        Assert.Single(errors);

        void Publish(IReadOnlyList<ConditionalTask> tasks)
        {
            active = tasks;
            publications++;
        }
    }
}
