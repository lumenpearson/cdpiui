using System.Text;
using CDPIUI.Shared.ConditionalLaunch;

namespace CDPIUI.Tests.Shared;

public sealed class ConditionalTaskFileServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cdpiui-tasks-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    private static ConditionalTask CreateTask(string name) => new()
    {
        Name = name,
        Triggers = [new ConditionalTrigger()],
        Actions = [new ConditionalAction()],
    };

    [Fact]
    public void MissingDirectoryStaysAbsentUntilSave()
    {
        Assert.Empty(ConditionalTaskFileService.LoadDirectory(_directory));
        Assert.False(Directory.Exists(_directory));

        var task = CreateTask("First");
        ConditionalTaskFileService.Save(task, _directory);

        var loaded = Assert.Single(ConditionalTaskFileService.LoadDirectory(_directory));
        Assert.Equal(task.Id, loaded.Id);
    }

    [Fact]
    public void SavedTaskLoadsBackWithoutTemporaryFiles()
    {
        ConditionalTask task = CreateTask("First");
        string path = ConditionalTaskFileService.Save(task, _directory);
        task.Name = "Renamed";
        ConditionalTaskFileService.Save(task, _directory);

        ConditionalTask loaded = ConditionalTaskFileService.Load(path);

        Assert.Equal("Renamed", loaded.Name);
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public void TaskSavedAtTheSerializedByteLimitCanBeReloaded()
    {
        ConditionalTask task = CreateTask("Проверка & статус");
        long byteLimit = MeasureSerializedSize(task);

        string path = ConditionalTaskFileService.Save(task, _directory, filePath: null, maximumFileBytes: byteLimit);
        ConditionalTask loaded = Assert.Single(ConditionalTaskFileService.LoadExecutionSnapshot(
            _directory, new ConditionalTaskLoadLimits(1, byteLimit, byteLimit, 3)));

        Assert.Equal(byteLimit, new FileInfo(path).Length);
        Assert.Equal(task.Name, loaded.Name);
        Assert.Equal(task.Id, loaded.Id);
    }

    [Fact]
    public void RejectedSaveKeepsTheOriginalLegacyFile()
    {
        AssertRejectedWritePreservesOriginal((task, path, byteLimit) =>
            ConditionalTaskFileService.Save(task, _directory, path, byteLimit));
    }

    [Fact]
    public void RejectedExportKeepsTheOriginalLegacyFile()
    {
        AssertRejectedWritePreservesOriginal((task, path, byteLimit) =>
            ConditionalTaskFileService.Export(task, path, byteLimit));
    }

    private void AssertRejectedWritePreservesOriginal(Action<ConditionalTask, string, long> write)
    {
        ConditionalTask replacement = CreateTask("Проверка & статус после изменения имени");
        long byteLimit = MeasureSerializedSize(replacement) - 1;
        string path = Path.Combine(_directory, "legacy.cdpitask");
        File.WriteAllText(path, $"""
            <ConditionalTask Version="1" Id="{replacement.Id}">
              <Name>Пример</Name>
              <Trigger Type="ProcessStarted" DelaySeconds="5" />
              <Actions><Action Type="ShowNotification" /></Actions>
            </ConditionalTask>
            """, Encoding.Unicode);
        byte[] original = File.ReadAllBytes(path);
        var limits = new ConditionalTaskLoadLimits(1, byteLimit, byteLimit, 3);
        Assert.Equal("Пример", Assert.Single(ConditionalTaskFileService.LoadExecutionSnapshot(_directory, limits)).Name);

        var error = Assert.Throws<ConditionalTaskLoadLimitException>(() => write(replacement, path, byteLimit));

        Assert.Contains("per-file byte limit", error.Message);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Equal(1, ConditionalTaskFileService.Load(path).Version);
        Assert.False(File.Exists(path + ".tmp"));
    }

    private long MeasureSerializedSize(ConditionalTask task)
    {
        string sizingDirectory = Path.Combine(_directory, "sizing");
        Directory.CreateDirectory(sizingDirectory);
        string sizingPath = Path.Combine(sizingDirectory, "sizing.cdpitask");
        ConditionalTaskFileService.Export(task, sizingPath);
        return new FileInfo(sizingPath).Length;
    }

    [Fact]
    public void CopiedTaskFileIsSkippedAndReported()
    {
        ConditionalTask task = CreateTask("Task");
        string path = ConditionalTaskFileService.Save(task, _directory);
        File.Copy(path, Path.Combine(_directory, "copy" + ConditionalTaskFileService.FileExtension));
        var errors = new List<string>();

        IReadOnlyList<ConditionalTask> tasks = ConditionalTaskFileService.LoadDirectory(_directory, (file, _) => errors.Add(file));

        Assert.Single(tasks);
        Assert.Single(errors);
    }

    [Fact]
    public void BrokenTaskFileIsReported()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, "broken" + ConditionalTaskFileService.FileExtension), "<ConditionalTask");
        var errors = new List<string>();

        IReadOnlyList<ConditionalTask> tasks = ConditionalTaskFileService.LoadDirectory(_directory, (file, _) => errors.Add(file));

        Assert.Empty(tasks);
        Assert.Single(errors);
    }

    [Fact]
    public void ExecutionSnapshotSkipsPrivilegedActionAndLoadsUsualTask()
    {
        ConditionalTask usualTask = CreateTask("Usual task");
        usualTask.Actions = [new ConditionalAction { Type = ConditionalActionType.ShowNotification }];
        ConditionalTaskFileService.Save(usualTask, _directory);

        ConditionalTask privilegedTask = CreateTask("Privileged task");
        privilegedTask.IsEnabled = true;
        privilegedTask.Actions =
        [
            new ConditionalAction { Type = ConditionalActionType.ShowNotification },
            new ConditionalAction { Type = ConditionalActionType.StopNetworkService }
        ];
        string privilegedPath = ConditionalTaskFileService.Save(privilegedTask, _directory);
        var errors = new List<(string FilePath, Exception Error)>();

        IReadOnlyList<ConditionalTask> tasks = ConditionalTaskFileService.LoadExecutionSnapshot(
            _directory,
            (file, error) => errors.Add((file, error)));

        Assert.Equal(usualTask.Id, Assert.Single(tasks).Id);
        var reported = Assert.Single(errors);
        Assert.Equal(privilegedPath, reported.FilePath);
        Assert.IsType<InvalidDataException>(reported.Error);
        Assert.Contains("not authorized for file-backed execution", reported.Error.Message);
    }

    [Fact]
    public void PrivilegedActionRemainsLoadableForEditorReview()
    {
        ConditionalTask task = CreateTask("Privileged task");
        task.Actions = [new ConditionalAction { Type = ConditionalActionType.StopNetworkService }];
        ConditionalTaskFileService.Save(task, _directory);

        ConditionalTask loaded = Assert.Single(ConditionalTaskFileService.LoadDirectory(_directory));

        Assert.Equal(ConditionalActionType.StopNetworkService, Assert.Single(loaded.Actions).Type);
    }

    [Fact]
    public void NullActionIsRejected()
    {
        ConditionalTask task = CreateTask("Task");
        task.Actions.Add(null!);

        Assert.Throws<InvalidDataException>(() => ConditionalTaskFileService.Validate(task));
    }

    [Fact]
    public void NullActionParameterIsRejected()
    {
        ConditionalTask task = CreateTask("Task");
        task.Actions[0].Parameters.Add(null!);

        Assert.Throws<InvalidDataException>(() => ConditionalTaskFileService.Validate(task));
    }

    [Fact]
    public void NullTriggerParameterIsRejected()
    {
        ConditionalTask task = CreateTask("Task");
        task.Triggers[0].Parameters.Add(null!);

        Assert.Throws<InvalidDataException>(() => ConditionalTaskFileService.Validate(task));
    }
}
