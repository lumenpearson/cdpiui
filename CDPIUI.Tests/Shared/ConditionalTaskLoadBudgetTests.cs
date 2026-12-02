using System.Text;
using CDPIUI.Shared.ConditionalLaunch;

namespace CDPIUI.Tests.Shared;

public sealed class ConditionalTaskLoadBudgetTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("cdpiui-task-budget-").FullName;

    [Fact]
    public void LoadsOrdinaryTasksAtEveryLimit()
    {
        long first = WriteTask("first", Guid.NewGuid());
        long second = WriteTask("second", Guid.NewGuid());
        var limits = new ConditionalTaskLoadLimits(2, Math.Max(first, second), first + second, 10);

        IReadOnlyList<ConditionalTask> tasks = ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits);

        Assert.Collection(tasks, task => AssertTask("first", task), task => AssertTask("second", task));
    }

    [Fact]
    public void RejectsSnapshotAboveTheTaskFileCount()
    {
        long first = WriteTask("first", Guid.NewGuid());
        long second = WriteTask("second", Guid.NewGuid());
        var limits = new ConditionalTaskLoadLimits(1, Math.Max(first, second), first + second, 10);

        var exception = Assert.Throws<ConditionalTaskLoadLimitException>(
            () => ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits));

        Assert.Contains("task files", exception.Message);
    }

    [Fact]
    public void RejectsTaskFileAboveThePerFileByteLimit()
    {
        long size = WriteTask("first", Guid.NewGuid());
        var limits = new ConditionalTaskLoadLimits(1, size - 1, size * 2, 5);

        var exception = Assert.Throws<ConditionalTaskLoadLimitException>(
            () => ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits));

        Assert.Contains("first.cdpitask", exception.Message);
        Assert.Contains("per-file byte limit", exception.Message);
    }

    [Fact]
    public void CountsDuplicateTaskFilesAgainstCumulativeBytes()
    {
        Guid id = Guid.NewGuid();
        long first = WriteTask("first", id);
        long second = WriteTask("second", id);
        var limits = new ConditionalTaskLoadLimits(2, Math.Max(first, second), first + second - 1, 10);

        var exception = Assert.Throws<ConditionalTaskLoadLimitException>(
            () => ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits));

        Assert.Contains("total byte limit", exception.Message);
    }

    [Fact]
    public void RejectsSnapshotAboveTheTaskObjectLimit()
    {
        long first = WriteTask("first", Guid.NewGuid());
        long second = WriteTask("second", Guid.NewGuid());
        var limits = new ConditionalTaskLoadLimits(2, Math.Max(first, second), first + second, 9);

        var exception = Assert.Throws<ConditionalTaskLoadLimitException>(
            () => ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits));

        Assert.Contains("task objects", exception.Message);
    }

    [Fact]
    public void NextLoadGetsAFreshBudgetAfterRejection()
    {
        long first = WriteTask("first", Guid.NewGuid());
        long second = WriteTask("second", Guid.NewGuid());
        var limits = new ConditionalTaskLoadLimits(2, Math.Max(first, second), first + second - 1, 10);

        Assert.Throws<ConditionalTaskLoadLimitException>(
            () => ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits));
        File.Delete(Path.Combine(_directory, "second.cdpitask"));

        AssertTask("first", Assert.Single(ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits)));
    }

    [Fact]
    public void RejectedExecutionSnapshotStillAllowsDeterministicEditorLookup()
    {
        Guid id = Guid.NewGuid();
        long duplicate = WriteTask("z-copy", id);
        long accepted = WriteTask("a-first", id);
        long other = WriteTask("other", Guid.NewGuid());
        var limits = new ConditionalTaskLoadLimits(2, Math.Max(duplicate, Math.Max(accepted, other)),
            duplicate + accepted + other, 15);

        Assert.Throws<ConditionalTaskLoadLimitException>(
            () => ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits));

        var skipped = new List<string>();
        IReadOnlyList<ConditionalTask> metadata = ConditionalTaskFileService.LoadDirectory(
            _directory, (file, _) => skipped.Add(Path.GetFileName(file)));

        Assert.Collection(metadata, task =>
        {
            AssertTask("a-first", task);
            Assert.Equal(id.ToString("D"), task.Id);
        }, task => AssertTask("other", task));
        Assert.Equal("z-copy.cdpitask", Assert.Single(skipped));
    }

    [Fact]
    public void ReadsAVersionOneTaskInUtf16()
    {
        string path = Path.Combine(_directory, "legacy.cdpitask");
        File.WriteAllText(path, $"""
            <ConditionalTask Version="1" Id="{Guid.NewGuid():D}">
              <Name>Пример</Name>
              <Trigger Type="ProcessStarted" DelaySeconds="5" />
              <Actions><Action Type="ShowNotification" /></Actions>
            </ConditionalTask>
            """, Encoding.Unicode);
        long bytes = new FileInfo(path).Length;

        ConditionalTask task = Assert.Single(ConditionalTaskFileService.LoadExecutionSnapshot(
            _directory, new ConditionalTaskLoadLimits(1, bytes, bytes, 3)));

        Assert.Equal("Пример", task.Name);
        Assert.Equal(5, Assert.Single(task.Triggers).DelaySeconds);
        Assert.Null(task.LegacyTrigger);
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private long WriteTask(string name, Guid id)
    {
        string path = Path.Combine(_directory, name + ConditionalTaskFileService.FileExtension);
        File.WriteAllText(path, $"""
            <ConditionalTask Version="3" Id="{id:D}">
              <Name>{name}</Name>
              <Triggers>
                <Trigger Type="ProcessStarted" DelaySeconds="5">
                  <Parameter Name="processName" Value="example" />
                </Trigger>
              </Triggers>
              <Actions>
                <Action Type="ShowNotification">
                  <Parameter Name="message" Value="Ready" />
                </Action>
              </Actions>
            </ConditionalTask>
            """);
        return new FileInfo(path).Length;
    }

    private static void AssertTask(string name, ConditionalTask task)
    {
        Assert.Equal(name, task.Name);
        Assert.True(task.IsEnabled);
        ConditionalTrigger trigger = Assert.Single(task.Triggers);
        Assert.Equal(ConditionalTriggerType.ProcessStarted, trigger.Type);
        Assert.Equal(5, trigger.DelaySeconds);
        Assert.Equal("example", trigger.GetParameter("processName"));
        ConditionalAction action = Assert.Single(task.Actions);
        Assert.Equal(ConditionalActionType.ShowNotification, action.Type);
        Assert.Equal("Ready", action.GetParameter("message"));
    }
}
