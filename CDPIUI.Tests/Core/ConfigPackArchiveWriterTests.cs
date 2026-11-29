using System.IO.Compression;
using CDPIUI.Core.ComponentServices.Helpers.Configuration;

namespace CDPIUI.Tests.Core;

public sealed class ConfigPackArchiveWriterTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("cdpiui-config-pack-zip-").FullName;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublishesACompleteArchiveWithRelativeEntries(bool replaceExisting)
    {
        string source = CreateSource("new-source", "new archive contents");
        string destination = Path.Combine(_work, "presets.zip");
        if (replaceExisting)
            ZipFile.CreateFromDirectory(CreateSource("previous-source", "previous archive contents"), destination);

        ConfigPackArchiveWriter.Write(source, destination);

        using ZipArchive archive = ZipFile.OpenRead(destination);
        ZipArchiveEntry entry = Assert.Single(archive.Entries);
        Assert.Equal("lists/sample.txt", entry.FullName.Replace('\\', '/'));
        using StreamReader input = new(entry.Open());
        Assert.Equal("new archive contents", input.ReadToEnd());
        Assert.Equal(new[] { destination }, Directory.GetFiles(_work));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LeavesTheDestinationUnchangedWhenEncodingFails(bool replaceExisting)
    {
        string source = CreateSource("locked-source", "input contents");
        string destination = Path.Combine(_work, "presets.zip");
        byte[]? previous = null;
        if (replaceExisting)
        {
            ZipFile.CreateFromDirectory(CreateSource("previous-source", "previous archive contents"), destination);
            previous = File.ReadAllBytes(destination);
        }
        using FileStream locked = File.Open(Path.Combine(source, "lists", "sample.txt"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.ThrowsAny<IOException>(() => ConfigPackArchiveWriter.Write(source, destination));

        if (previous is null)
        {
            Assert.False(File.Exists(destination));
            Assert.Empty(Directory.GetFiles(_work));
        }
        else
        {
            Assert.Equal(previous, File.ReadAllBytes(destination));
            Assert.Equal(new[] { destination }, Directory.GetFiles(_work));
        }
    }

    private string CreateSource(string name, string content)
    {
        string directory = Path.Combine(_work, name);
        string nested = Directory.CreateDirectory(Path.Combine(directory, "lists")).FullName;
        File.WriteAllText(Path.Combine(nested, "sample.txt"), content);
        return directory;
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);
}
