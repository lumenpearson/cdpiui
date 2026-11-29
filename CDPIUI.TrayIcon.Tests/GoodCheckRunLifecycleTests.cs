using CDPIUI.TrayIcon.Helper;
using static CDPIUI.TrayIcon.Helper.Basic.ConPTYNativeMethods;

namespace CDPIUI.TrayIcon.Tests;

public sealed class GoodCheckRunLifecycleTests
{
    [Fact]
    public async Task ParentHandleClosesBeforeAnEmptyJobCanReleaseTheRun()
    {
        var observations = new List<string>();

        await GoodCheckProcessRun.ConfirmQuiescenceAsync(
            readParentWait: () =>
            {
                observations.Add("parent signaled");
                return WAIT_OBJECT_0;
            },
            closeParent: () => observations.Add("parent handle closed"),
            readActiveMembers: () =>
            {
                observations.Add("job empty");
                return 0;
            },
            retryDelay: () => throw new InvalidOperationException("An already empty job needs no retry"));

        Assert.Equal(["parent signaled", "parent handle closed", "job empty"], observations);
    }

    [Fact]
    public async Task FailedWaitAndJobQueryKeepTheRunPendingUntilBothAreConfirmed()
    {
        const uint waitFailed = uint.MaxValue;
        var parentWaits = new Queue<uint>([WAIT_TIMEOUT, waitFailed, WAIT_OBJECT_0]);
        var members = new Queue<uint?>([null, 1, 0]);
        var allowFinalQuery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int parentCloses = 0;

        Task confirming = GoodCheckProcessRun.ConfirmQuiescenceAsync(
            readParentWait: () =>
            {
                Assert.Equal(0, parentCloses);
                return parentWaits.Dequeue();
            },
            closeParent: () => parentCloses++,
            readActiveMembers: () =>
            {
                Assert.Equal(1, parentCloses);
                return members.Dequeue();
            },
            retryDelay: () => parentWaits.Count == 0 && members.Count == 1
                ? allowFinalQuery.Task : Task.CompletedTask);

        Assert.Empty(parentWaits);
        Assert.Single(members);
        Assert.Equal(1, parentCloses);
        Assert.False(confirming.IsCompleted);

        allowFinalQuery.SetResult();
        await confirming.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(members);
        Assert.Equal(1, parentCloses);
    }
}
