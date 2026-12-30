using System.IO.Compression;
using System.Text;
using Update;

namespace CDPIUI.Tests.Tools;

public class UpdateInstallHelperTests : IDisposable
{
    private const string ApplyMarkerName = ".update-in-progress";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cdpiui-update-tests", Guid.NewGuid().ToString("N"));
    private readonly string _target;
    private readonly string _archive;

    public UpdateInstallHelperTests()
    {
        _target = Path.Combine(_root, "install");
        _archive = Path.Combine(_root, "patch.cdpipatch");
        Directory.CreateDirectory(_target);
    }

    public void Dispose()
    {
        try
        { Directory.Delete(_root, true); }
        catch (IOException) { /* A file can stay locked for a moment; the folder is in the temp directory. */ }
    }

    private void WriteArchive(params (string Name, string Content)[] entries)
    {
        using var zip = ZipFile.Open(_archive, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    private InstallHelper CreateHelper()
    {
        var helper = new InstallHelper();
        helper.Init(_archive, _target, "CDPIUI_TrayIcon.exe");
        return helper;
    }

    [Theory]
    [InlineData(".update-backup", false)]
    [InlineData(".update-staging", true)]
    public async Task DeniedWorkDirectoryIsPreservedBeforeExtraction(string name, bool containsMarker)
    {
        string rejected = Directory.CreateDirectory(Path.Combine(_target, name)).FullName;
        string marker = Path.Combine(rejected, "prior.txt");
        if (containsMarker)
            File.WriteAllText(marker, "earlier working file");

        WriteArchive(("CDPIUI/readme.txt", "ordinary patch content"));
        var helper = new InstallHelper(enforceProtectedPaths: false,
            isProtectedWorkingTree: path => !string.Equals(path, rejected, StringComparison.OrdinalIgnoreCase));
        helper.Init(_archive, _target, "CDPIUI_TrayIcon.exe");

        Assert.Null(await helper.StageAsync());
        Assert.Equal(InstallError.UnsafeUpdatePath, helper.FinishStatus);
        Assert.True(Directory.Exists(rejected));
        if (containsMarker)
            Assert.Equal("earlier working file", File.ReadAllText(marker));
        else
            Assert.Empty(Directory.EnumerateFileSystemEntries(rejected));
        Assert.False(File.Exists(Staged("readme.txt")));
    }

    private string Staged(string relativePath) => Path.Combine(_target, ".update-staging", relativePath);

    private string ApplyMarker => Path.Combine(_target, ApplyMarkerName);

    [Theory]
    [InlineData("CDPIUI.exe")]
    [InlineData("Assets/Icons/app.ico")]
    [InlineData("Help/EN/../RU/index.md")]
    public void DestinationInsideTheRootIsAccepted(string relativePath)
    {
        Assert.True(InstallHelper.TryGetDestination(_target, relativePath, out string destination));
        Assert.StartsWith(Path.GetFullPath(_target), destination);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("../evil.exe")]
    [InlineData("Assets/../../evil.exe")]
    [InlineData("C:/Windows/evil.exe")]
    [InlineData("file.txt:stream")]
    public void DestinationOutsideTheRootIsRejected(string? relativePath)
    {
        Assert.False(InstallHelper.TryGetDestination(_target, relativePath!, out string destination));
        Assert.Null(destination);
    }

    [Fact]
    public void RootedDestinationIsRejected()
    {
        string rooted = Path.Combine(Path.GetTempPath(), "evil.exe");
        Assert.False(InstallHelper.TryGetDestination(_target, rooted, out _));
    }

    [Fact]
    public void LayersAreReadInNumericOrder()
    {
        WriteArchive(
            ("layers/10/CDPIUI.exe", "c"),
            ("layers/2/CDPIUI.exe", "b"),
            ("layers/0/CDPIUI.exe", "a"),
            ("requirements.json", "{}"));

        using var zip = ZipFile.OpenRead(_archive);
        Assert.Equal(new[] { "layers/0/", "layers/2/", "layers/10/" }, InstallHelper.GetLayerPrefixes(zip));
    }

    [Theory]
    // The tray checked the catalog of every folder under layers/, this tool installed only the
    // numeric ones, or CDPIUI/ when none was numeric: a package could pass the check with one
    // set of files and install another. Such packages are rejected on both sides now.
    [InlineData("layers/name/CDPIUI.exe", "CDPIUI/CDPIUI.exe")]
    [InlineData("layers/01/CDPIUI.exe", "layers/1/CDPIUI.exe")]
    [InlineData("layers/0/CDPIUI.exe", "CDPIUI/CDPIUI.exe")]
    [InlineData("layers/CDPIUI.exe", "layers/0/CDPIUI.exe")]
    public void PackageTheTrayCouldReadDifferentlyIsRejected(string first, string second)
    {
        WriteArchive((first, "a"), (second, "b"));

        using var zip = ZipFile.OpenRead(_archive);
        Assert.Throws<InvalidDataException>(() => InstallHelper.GetLayerPrefixes(zip));
    }

    [Fact]
    public void PublishedPatchWithoutLayersUsesTheApplicationFolder()
    {
        WriteArchive(("CDPIUI/CDPIUI.exe", "a"), ("requirements.json", "{}"));

        using var zip = ZipFile.OpenRead(_archive);
        Assert.Equal(new[] { "CDPIUI/" }, InstallHelper.GetLayerPrefixes(zip));
    }

    [Fact]
    public async Task LaterLayerReplacesTheFileOfAnEarlierLayer()
    {
        WriteArchive(
            ("layers/0/CDPIUI.exe", "old"),
            ("layers/0/Assets/a.txt", "a"),
            ("layers/1/CDPIUI.exe", "new"));

        var helper = CreateHelper();
        List<string> staged = await helper.StageAsync();

        Assert.NotNull(staged);
        Assert.Equal(new[] { "CDPIUI.exe", "Assets/a.txt" }, staged);
        Assert.Equal("new", File.ReadAllText(Staged("CDPIUI.exe")));
        Assert.Equal(InstallError.None, helper.FinishStatus);
    }

    [Fact]
    public async Task LayerManifestIsNotAnApplicationFile()
    {
        WriteArchive(
            ("layers/0/update-manifest.json", "first descriptor"),
            ("layers/0/Assets/update-manifest.json", "application data"),
            ("layers/1/./update-manifest.json", "normalized descriptor"),
            ("layers/1/UPDATE-MANIFEST.JSON", "main descriptor"),
            ("layers/1/CDPIUI.exe", "application"));

        List<string> staged = await CreateHelper().StageAsync();

        Assert.Equal(new[] { "Assets/update-manifest.json", "CDPIUI.exe" }, staged);
        Assert.False(File.Exists(Staged("update-manifest.json")));
        Assert.Equal("application data", File.ReadAllText(Staged("Assets/update-manifest.json")));
    }

    [Fact]
    public async Task CatalogIsNeverStaged()
    {
        WriteArchive(
            ("CDPIUI/catalog.cat", "catalog"),
            ("CDPIUI/Sub/catalog.cat", "catalog"),
            ("CDPIUI/CDPIUI.exe", "exe"));

        List<string> staged = await CreateHelper().StageAsync();

        Assert.Equal(new[] { "CDPIUI.exe" }, staged);
        Assert.False(File.Exists(Staged("catalog.cat")));
    }

    [Fact]
    public async Task InstalledUpdaterIsNotReplaced()
    {
        File.WriteAllText(Path.Combine(_target, "Update.exe"), "running updater");
        WriteArchive(("CDPIUI/Update.exe", "new updater"), ("CDPIUI/_Update.exe", "new updater"));

        List<string> staged = await CreateHelper().StageAsync();

        Assert.Equal(new[] { "_Update.exe" }, staged);
    }

    [Fact]
    public async Task UpdaterIsStagedWhenItIsNotInstalled()
    {
        WriteArchive(("CDPIUI/Update.exe", "updater"));

        List<string> staged = await CreateHelper().StageAsync();

        Assert.Equal(new[] { "Update.exe" }, staged);
    }

    [Fact]
    public async Task EntryOutsideTheTargetStopsTheUpdate()
    {
        WriteArchive(("CDPIUI/CDPIUI.exe", "exe"), ("CDPIUI/../../evil.exe", "evil"));

        var helper = CreateHelper();
        Assert.Null(await helper.StageAsync());
        Assert.Equal(InstallError.ExtractingFile, helper.FinishStatus);
        Assert.False(File.Exists(Path.Combine(_root, "evil.exe")));
    }

    [Fact]
    public async Task ArchiveOverTheLimitsStopsTheUpdate()
    {
        // A file that is compressed far more than a real one: the tray rejects such a package,
        // and the tool also rejects it before it extracts anything.
        WriteArchive(("CDPIUI/CDPIUI.exe", "exe"), ("CDPIUI/bomb.bin", new string('a', 4 * 1024 * 1024)));

        var helper = CreateHelper();
        Assert.Null(await helper.StageAsync());
        Assert.Equal(InstallError.ExtractingFile, helper.FinishStatus);
        Assert.False(File.Exists(Staged("CDPIUI.exe")));
        Assert.False(File.Exists(Staged("bomb.bin")));
    }

    [Fact]
    public async Task ArchiveWithoutFilesStopsTheUpdate()
    {
        WriteArchive(("requirements.json", "{}"));

        var helper = CreateHelper();
        Assert.Null(await helper.StageAsync());
        Assert.Equal(InstallError.ExtractingFile, helper.FinishStatus);
    }

    [Fact]
    public async Task MissingArchiveStopsTheUpdate()
    {
        var helper = CreateHelper();
        Assert.Null(await helper.StageAsync());
        Assert.Equal(InstallError.FileNotFound, helper.FinishStatus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetainedBackupStopsUpdateBeforeStoppingAppOrChangingRecoveryFiles(bool archiveExists)
    {
        if (archiveExists)
            WriteArchive(("CDPIUI/app.txt", "new application file"));

        string backup = Path.Combine(_target, ".update-backup");
        Directory.CreateDirectory(backup);
        Directory.CreateDirectory(Path.GetDirectoryName(Staged("staging.txt"))!);
        File.WriteAllText(Path.Combine(backup, "previous.txt"), "retained recovery bytes");
        File.WriteAllText(Staged("staging.txt"), "retained staging bytes");
        File.WriteAllText(Path.Combine(_target, "app.txt"), "installed application file");

        var helper = CreateHelper();
        var states = new List<InstallState>();
        helper.InstallationStateChanged = states.Add;
        string? reportedPath = null;
        helper.ErrorOccurred = (error, message) =>
        {
            Assert.Equal(InstallError.RecoveryRequired, error);
            reportedPath = message;
        };
        bool stopCalled = false;

        await helper.RunInstallAsync(() =>
        {
            stopCalled = true;
            return false;
        });

        Assert.False(stopCalled);
        Assert.Equal(new[] { InstallState.Prepare, InstallState.Error }, states);
        Assert.Equal(InstallError.RecoveryRequired, helper.FinishStatus);
        Assert.NotNull(reportedPath);
        Assert.Contains(backup, reportedPath);
        Assert.Equal("retained recovery bytes", File.ReadAllText(Path.Combine(backup, "previous.txt")));
        Assert.Equal("retained staging bytes", File.ReadAllText(Staged("staging.txt")));
        Assert.Equal("installed application file", File.ReadAllText(Path.Combine(_target, "app.txt")));
        Assert.Equal(archiveExists, File.Exists(_archive));
    }

    [Fact]
    public async Task RetainedApplyMarkerStopsBeforeStoppingAppWithoutABackup()
    {
        string addedFile = Path.Combine(_target, "added.txt");
        string remaining = Staged("remaining.txt");
        WriteArchive(("CDPIUI/remaining.txt", "next patch"));
        Directory.CreateDirectory(Path.GetDirectoryName(remaining)!);
        File.WriteAllText(remaining, "retained staging bytes");
        File.WriteAllText(addedFile, "partially applied file");
        File.WriteAllText(ApplyMarker, "retained marker");

        var helper = CreateHelper();
        var states = new List<InstallState>();
        helper.InstallationStateChanged = states.Add;
        string? reportedPath = null;
        helper.ErrorOccurred = (_, message) => reportedPath = message;
        bool stopCalled = false;

        await helper.RunInstallAsync(() =>
        {
            stopCalled = true;
            return false;
        });

        Assert.False(stopCalled);
        Assert.Equal(new[] { InstallState.Prepare, InstallState.Error }, states);
        Assert.Equal(InstallError.RecoveryRequired, helper.FinishStatus);
        Assert.NotNull(reportedPath);
        Assert.Contains(ApplyMarker, reportedPath);
        Assert.False(Directory.Exists(Path.Combine(_target, ".update-backup")));
        Assert.Equal("retained marker", File.ReadAllText(ApplyMarker));
        Assert.Equal("retained staging bytes", File.ReadAllText(remaining));
        Assert.Equal("partially applied file", File.ReadAllText(addedFile));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletedApplyOrRollbackClearsTheOwnedMarker(bool rollBack)
    {
        string first = Path.Combine(_target, "first.txt");
        string second = Path.Combine(_target, "second.txt");
        if (rollBack)
        {
            File.WriteAllText(first, "original");
            Directory.CreateDirectory(second);
        }
        WriteArchive(("CDPIUI/first.txt", "replacement"), ("CDPIUI/second.txt", "addition"));

        var helper = CreateHelper();
        List<string> staged = await helper.StageAsync();
        var markerDuringApply = new List<bool>();
        helper.ProgressChanged = _ => markerDuringApply.Add(File.Exists(ApplyMarker));

        // The file apply seam covers marker completion without initializing WinForms.
        Assert.Equal(!rollBack, helper.ApplyStaged(staged));

        Assert.NotEmpty(markerDuringApply);
        Assert.All(markerDuringApply, present => Assert.Equal(OperatingSystem.IsWindows(), present));
        Assert.False(File.Exists(ApplyMarker));
        Assert.False(Directory.Exists(ApplyMarker));
        Assert.False(Directory.Exists(Path.Combine(_target, ".update-staging")));
        Assert.False(Directory.Exists(Path.Combine(_target, ".update-backup")));
        Assert.Equal(rollBack ? "original" : "replacement", File.ReadAllText(first));
        if (rollBack)
            Assert.True(Directory.Exists(second));
        else
            Assert.Equal("addition", File.ReadAllText(second));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedStagingCleanupRetainsRecoveryState(bool rollBack)
    {
        string first = Path.Combine(_target, "first.txt");
        string second = Path.Combine(_target, "second.txt");
        string staging = Path.Combine(_target, ".update-staging");
        string backup = Path.Combine(_target, ".update-backup", "first.txt");
        File.WriteAllText(first, "original");
        if (rollBack)
            Directory.CreateDirectory(second);
        WriteArchive(("CDPIUI/first.txt", "replacement"), ("CDPIUI/second.txt", "addition"));

        bool applyFinished = false;
        bool? markerDuringCleanup = null;
        var helper = new InstallHelper(enforceProtectedPaths: false, isProtectedWorkingTree: path =>
        {
            if (!applyFinished || path != staging)
                return true;

            markerDuringCleanup = File.Exists(ApplyMarker);
            return false;
        });
        helper.Init(_archive, _target, "CDPIUI_TrayIcon.exe");
        List<string> staged = await helper.StageAsync();
        string? reportedRecovery = null;
        helper.ErrorOccurred = (_, message) => reportedRecovery = message;
        helper.ProgressChanged = progress => applyFinished |= progress == 1.0;
        helper.CurrentFileChanged = change => applyFinished |= change == "Restored first.txt";

        Assert.False(helper.ApplyStaged(staged));

        Assert.Equal(InstallError.RecoveryRequired, helper.FinishStatus);
        Assert.Equal(OperatingSystem.IsWindows(), markerDuringCleanup);
        Assert.Equal(OperatingSystem.IsWindows(), File.Exists(ApplyMarker));
        Assert.Contains(staging, reportedRecovery);
        Assert.True(Directory.Exists(staging));
        Assert.Equal(rollBack ? "original" : "replacement", File.ReadAllText(first));
        if (!rollBack)
            Assert.Equal("original", File.ReadAllText(backup));

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains(ApplyMarker, reportedRecovery);
            var nextRun = CreateHelper();
            await nextRun.RunInstallAsync(() => throw new InvalidOperationException("Recovery must precede application shutdown."));
            Assert.Equal(InstallError.RecoveryRequired, nextRun.FinishStatus);
        }
    }

    [Fact]
    public async Task FailedStagingCleanupRequiresRecoveryWhenNoFilesAreApplied()
    {
        string staging = Path.Combine(_target, ".update-staging");
        WriteArchive(("CDPIUI/catalog.cat", "catalog is skipped during extraction"));
        bool finalizing = false;
        string? reportedRecovery = null;
        var helper = new InstallHelper(enforceProtectedPaths: false,
            isProtectedWorkingTree: path => !finalizing || path != staging);
        helper.Init(_archive, _target, "CDPIUI_TrayIcon.exe");
        helper.InstallationStateChanged = state => finalizing |= state == InstallState.Finalize;
        helper.ErrorOccurred = (_, message) => reportedRecovery = message;

        await helper.RunInstallAsync(() => true);

        Assert.Equal(InstallError.RecoveryRequired, helper.FinishStatus);
        Assert.Contains(staging, reportedRecovery);
        Assert.True(Directory.Exists(staging));
        Assert.False(File.Exists(ApplyMarker));
    }

    [Fact]
    public async Task ApplyKeepsFilesThatAreNotInThePatch()
    {
        File.WriteAllText(Path.Combine(_target, "CDPIUI.exe"), "old exe");
        Directory.CreateDirectory(Path.Combine(_target, "Assets"));
        File.WriteAllText(Path.Combine(_target, "Assets", "kept.png"), "kept");
        WriteArchive(("CDPIUI/CDPIUI.exe", "new exe"), ("CDPIUI/Assets/new.png", "new"));

        var helper = CreateHelper();
        List<string> staged = await helper.StageAsync();
        string? backupBeforeCleanup = null;
        helper.InstallationStateChanged = state =>
        {
            if (state == InstallState.Finalize)
                backupBeforeCleanup = File.ReadAllText(Path.Combine(_target, ".update-backup", "CDPIUI.exe"));
        };
        Assert.True(helper.ApplyStaged(staged));

        Assert.Equal("new exe", File.ReadAllText(Path.Combine(_target, "CDPIUI.exe")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(_target, "Assets", "new.png")));
        Assert.Equal("kept", File.ReadAllText(Path.Combine(_target, "Assets", "kept.png")));
        Assert.Equal("old exe", backupBeforeCleanup);
    }

    [Fact]
    public async Task StagingResetFailureKeepsPreviouslyStagedFiles()
    {
        // Only Windows holds the file against deletion through this sharing mode.
        if (!OperatingSystem.IsWindows())
            return;

        WriteArchive(("CDPIUI/new.txt", "new stage"));
        string prior = Staged("prior.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(prior)!);
        File.WriteAllText(prior, "prior stage");
        using var held = File.OpenRead(prior);

        Assert.Null(await CreateHelper().StageAsync());

        Assert.Equal("prior stage", File.ReadAllText(prior));
        Assert.False(File.Exists(Staged("new.txt")));
    }

    [Fact]
    public async Task ApplyChecksAllPathsBeforeChangingAnOrdinaryFile()
    {
        string path = Path.Combine(_target, "report.txt");
        File.WriteAllText(path, "old report");
        WriteArchive(("CDPIUI/report.txt", "new report"));
        var helper = CreateHelper();
        List<string> staged = await helper.StageAsync();
        staged.Add(_target);

        Assert.False(helper.ApplyStaged(staged));

        Assert.Equal(InstallError.UnsafeUpdatePath, helper.FinishStatus);
        Assert.Equal("old report", File.ReadAllText(path));
        Assert.Equal("new report", File.ReadAllText(Staged("report.txt")));
        Assert.False(Directory.Exists(Path.Combine(_target, ".update-backup")));
    }

    [Theory]
    [InlineData(ApplyMarkerName)]
    [InlineData(".update-staging/item.txt")]
    [InlineData(".UPDATE-BACKUP/item.txt")]
    public async Task StagingRejectsAReservedPathBeforeResettingExistingStage(string reservedPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Staged("prior.txt"))!);
        File.WriteAllText(Staged("prior.txt"), "prior bytes");
        WriteArchive(("CDPIUI/ordinary.txt", "ordinary bytes"), ($"CDPIUI/{reservedPath}", "reserved"));

        var helper = CreateHelper();
        Assert.Null(await helper.StageAsync());

        Assert.Equal(InstallError.UnsafeUpdatePath, helper.FinishStatus);
        Assert.Equal("prior bytes", File.ReadAllText(Staged("prior.txt")));
        Assert.False(File.Exists(Staged("ordinary.txt")));
        Assert.False(File.Exists(ApplyMarker));
    }

    [Theory]
    [InlineData(ApplyMarkerName)]
    [InlineData("Assets/../.UPDATE-IN-PROGRESS")]
    [InlineData(ApplyMarkerName + "/item.txt")]
    [InlineData(".update-staging/item.txt")]
    [InlineData(".UPDATE-BACKUP/item.txt")]
    public async Task ApplyRejectsAReservedPathBeforeChangingInstalledFiles(string reservedPath)
    {
        string installed = Path.Combine(_target, "report.txt");
        File.WriteAllText(installed, "old report");
        WriteArchive(("CDPIUI/report.txt", "new report"));
        var helper = CreateHelper();
        List<string> staged = await helper.StageAsync();
        staged.Add(reservedPath);
        var changes = new List<string>();
        helper.CurrentFileChanged = changes.Add;

        Assert.False(helper.ApplyStaged(staged));

        Assert.Empty(changes);
        Assert.Equal("old report", File.ReadAllText(installed));
        Assert.Equal("new report", File.ReadAllText(Staged("report.txt")));
        Assert.False(File.Exists(ApplyMarker));
        Assert.False(Directory.Exists(ApplyMarker));
        Assert.False(Directory.Exists(Path.Combine(_target, ".update-backup")));
    }

    [Fact]
    public async Task RollbackKeepsTheCurrentFileWhenItsBackupIsUnavailable()
    {
        string first = Path.Combine(_target, "a.txt");
        File.WriteAllText(first, "old a");
        WriteArchive(("CDPIUI/a.txt", "new a"), ("CDPIUI/b.txt", "new b"));
        var helper = CreateHelper();
        List<string> staged = await helper.StageAsync();
        File.Move(Staged("b.txt"), Path.Combine(_root, "unused-staged.txt"));
        string retainedBackup = Path.Combine(_root, "retained-a.txt");
        helper.CurrentFileChanged = change =>
        {
            if (change == "Copying b.txt")
                File.Move(Path.Combine(_target, ".update-backup", "a.txt"), retainedBackup);
        };

        Assert.False(helper.ApplyStaged(staged));

        Assert.Equal(InstallError.NoOldVersion, helper.FinishStatus);
        Assert.Equal("new a", File.ReadAllText(first));
        Assert.Equal("old a", File.ReadAllText(retainedBackup));
    }

    [Fact]
    public async Task IncompleteRollbackRetainsRecoveryMaterial()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string first = Path.Combine(_target, "first.txt");
        string backup = Path.Combine(_target, ".update-backup", "first.txt");
        string blockedDestination = Path.Combine(_target, "blocked.txt");
        string manifest = Path.Combine(_target, ".update-manifest");
        File.WriteAllText(first, "original");
        File.WriteAllText(manifest, "previous update manifest");
        Directory.CreateDirectory(blockedDestination);
        WriteArchive(("CDPIUI/first.txt", "replacement"),
            ("CDPIUI/blocked.txt", "blocked replacement"), ("CDPIUI/remaining.txt", "unapplied"));

        var helper = CreateHelper();
        var states = new List<InstallState>();
        helper.InstallationStateChanged = states.Add;
        string? errorDetail = null;
        helper.ErrorOccurred = (error, detail) =>
        {
            Assert.Equal(InstallError.NoOldVersion, error);
            errorDetail = detail;
        };
        FileStream? heldBackup = null;
        helper.CurrentFileChanged = change =>
        {
            if (change == "Copying blocked.txt")
                heldBackup = File.OpenRead(backup);
        };

        try
        {
            await helper.RunInstallAsync(() => true);
        }
        finally
        {
            heldBackup?.Dispose();
        }

        Assert.Equal(InstallError.NoOldVersion, helper.FinishStatus);
        Assert.Equal(InstallState.Error, states[^1]);
        Assert.Equal("replacement", File.ReadAllText(first));
        Assert.Equal("original", File.ReadAllText(backup));
        Assert.Equal("blocked replacement", File.ReadAllText(Staged("blocked.txt")));
        Assert.Equal("unapplied", File.ReadAllText(Staged("remaining.txt")));
        Assert.Equal("previous update manifest", File.ReadAllText(manifest));
        Assert.True(File.Exists(ApplyMarker));
        Assert.Contains(Path.GetDirectoryName(backup)!, errorDetail);
        Assert.Contains(Path.GetDirectoryName(Staged("remaining.txt"))!, errorDetail);
    }

    [Fact]
    public async Task FailedApplyRestoresThePreviousFiles()
    {
        File.WriteAllText(Path.Combine(_target, "a.txt"), "old a");
        WriteArchive(("CDPIUI/a.txt", "new a"), ("CDPIUI/b.txt", "new b"));

        var helper = CreateHelper();
        List<string> staged = await helper.StageAsync();
        // The second staged file is missing, so its move fails after the first file was applied.
        File.Delete(Staged("b.txt"));

        Assert.False(helper.ApplyStaged(staged));
        Assert.Equal("old a", File.ReadAllText(Path.Combine(_target, "a.txt")));
        Assert.False(File.Exists(Path.Combine(_target, "b.txt")));
        Assert.Equal(InstallError.ExtractingFile, helper.FinishStatus);
    }
}
