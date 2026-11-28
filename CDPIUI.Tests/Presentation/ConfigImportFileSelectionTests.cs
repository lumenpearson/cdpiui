using System.IO;
using CDPIUI.Helper.CreateConfigHelper;

namespace CDPIUI.Tests.Presentation;

public sealed class ConfigImportFileSelectionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"cdpiui-import-selection-{Guid.NewGuid():N}");

    [Fact]
    public void DiscardingAStagedChoiceDoesNotWriteToTheProposedFolder()
    {
        string picked = WriteSource("picked.txt", "picked contents");
        var selection = CreateSelection();
        string destination = selection.GetDestinationFolder("expected.txt");
        Directory.CreateDirectory(destination);

        selection.Stage(new("expected.txt", picked, IsAutomatic: false));

        Assert.Empty(Directory.EnumerateFileSystemEntries(destination));
    }

    [Fact]
    public void ConfirmCopiesThePickedLeafAndReturnsItsActualReference()
    {
        string picked = WriteSource("picked.txt", "picked contents");
        var selection = CreateSelection();
        string destination = selection.GetDestinationFolder("expected.txt");

        selection.Stage(new("expected.txt", picked, IsAutomatic: false));
        Assert.False(Directory.Exists(destination));
        Dictionary<string, string> references = selection.Commit();

        Assert.Equal("$GETCURRENTDIR()/List/example_converted_batch/picked.txt", references["expected.txt"]);
        Assert.Equal("picked contents", File.ReadAllText(Path.Combine(destination, "picked.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "expected.txt")));
    }

    [Fact]
    public void AutomaticCommitUsesTheRequestedLeafAndDefersGeneratedHostList()
    {
        string list = WriteSource("previous.txt", "automatic contents");
        var selection = CreateSelection();
        string destination = selection.GetDestinationFolder("%NAME%expected.txt");
        selection.Stage(new("%NAME%expected.txt", list, IsAutomatic: true));
        selection.Stage(new("autohostlist.txt", "autohostlist.txt", IsAutomatic: true));

        Dictionary<string, string> references = selection.Commit();

        Assert.Equal("$GETCURRENTDIR()/List/example_converted_batch/expected.txt", references["%NAME%expected.txt"]);
        Assert.Equal("$GETCURRENTDIR()/List/example_converted_batch/autohostlist.txt", references["autohostlist.txt"]);
        Assert.Equal("automatic contents", File.ReadAllText(Path.Combine(destination, "expected.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "autohostlist.txt")));
    }

    [Fact]
    public void CommitRefusesAnOccupiedDestinationAndPreservesItsContents()
    {
        string picked = WriteSource("picked.txt", "picked contents");
        var selection = CreateSelection();
        string destination = selection.GetDestinationFolder("expected.txt");
        Directory.CreateDirectory(destination);
        string existing = Path.Combine(destination, "picked.txt");
        File.WriteAllText(existing, "existing contents");
        selection.Stage(new("expected.txt", picked, IsAutomatic: false));

        Assert.Throws<IOException>(() => selection.Commit());

        Assert.Equal("existing contents", File.ReadAllText(existing));
    }

    [Fact]
    public void ConflictingOrdinaryFileNamesAreRejectedBeforeAnyDestinationIsCreated()
    {
        string picked = WriteSource("first/picked.txt", "first contents");
        string other = WriteSource("second/picked.txt", "second contents");
        var selection = CreateSelection();
        string destination = selection.GetDestinationFolder("expected.txt");
        selection.Stage(new("expected.txt", picked, IsAutomatic: false));
        selection.Stage(new("other.txt", other, IsAutomatic: false));

        Assert.Throws<IOException>(() => selection.Commit());

        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public void AnUnavailableLaterSourceLeavesNoDestinationFilesOrDirectory()
    {
        string picked = WriteSource("picked-first.txt", "first contents");
        string blocked = WriteSource("picked-second.txt", "second contents");
        var selection = CreateSelection();
        string destination = selection.GetDestinationFolder("first.txt");
        string unrelated = Path.Combine(Path.GetDirectoryName(destination)!, "unrelated.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(unrelated)!);
        File.WriteAllText(unrelated, "unrelated contents");
        selection.Stage(new("first.txt", picked, IsAutomatic: false));
        selection.Stage(new("second.txt", blocked, IsAutomatic: false));

        Dictionary<string, string>? references = null;
        using (FileStream locked = new(blocked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => references = selection.Commit());
        }

        Assert.Null(references);
        Assert.False(Directory.Exists(destination));
        Assert.False(File.Exists(Path.Combine(destination, "picked-first.txt")));
        Assert.False(File.Exists(Path.Combine(destination, "picked-second.txt")));
        Assert.Equal("unrelated contents", File.ReadAllText(unrelated));
        Assert.Equal("first contents", File.ReadAllText(picked));
        Assert.Equal("second contents", File.ReadAllText(blocked));
    }

    [Fact]
    public void LateDestinationFailureReportsOnlyTheOutputsItRetains()
    {
        string first = WriteSource("picked-first.txt", "first contents");
        string second = WriteSource("picked-second.bin", "second contents");
        var selection = CreateSelection();
        string firstOutput = Path.Combine(selection.GetDestinationFolder("first.txt"), "picked-first.txt");
        string secondFolder = selection.GetDestinationFolder("second.bin");
        string unavailableFolder = Path.GetDirectoryName(secondFolder)!;
        Directory.CreateDirectory(Path.GetDirectoryName(unavailableFolder)!);
        File.WriteAllText(unavailableFolder, "unrelated contents");
        selection.Stage(new("first.txt", first, IsAutomatic: false));
        selection.Stage(new("second.bin", second, IsAutomatic: false));

        Dictionary<string, string>? references = null;
        ConfigImportIncompleteException error = Assert.Throws<ConfigImportIncompleteException>(
            () => references = selection.Commit());

        Assert.Null(references);
        Assert.IsAssignableFrom<IOException>(error.InnerException);
        Assert.Contains(firstOutput, error.Message);
        Assert.DoesNotContain(Path.Combine(secondFolder, "picked-second.bin"), error.Message);
        Assert.Equal("first contents", File.ReadAllText(firstOutput));
        Assert.Equal("unrelated contents", File.ReadAllText(unavailableFolder));
        Assert.Equal("first contents", File.ReadAllText(first));
        Assert.Equal("second contents", File.ReadAllText(second));
    }

    private ConfigImportFileSelection CreateSelection() =>
        new(Path.Combine(_root, "User"), "List", "Bin", "example_converted_batch");

    private string WriteSource(string leaf, string content)
    {
        string path = Path.Combine(_root, "Sources", leaf);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
