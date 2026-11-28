using CDPIUI.Core.ComponentServices.Helpers.Configuration;

namespace CDPIUI.Tests.Core;

public sealed class ConfigPackResourceCopyTests : IDisposable
{
    private readonly DirectoryInfo _scratch = Directory.CreateTempSubdirectory("cdpiui-pack-copy-");

    [Fact]
    public async Task CopyPreservesNestedPathsDuplicateSelectionAndExistingFiles()
    {
        string workspace = _scratch.FullName;
        string root = Path.Combine(workspace, "pack");
        Directory.CreateDirectory(root);
        string first = Path.Combine(workspace, "first.txt");
        string second = Path.Combine(workspace, "second.txt");
        string separate = Path.Combine(workspace, "separate.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        File.WriteAllText(separate, "separate");
        string shared = Path.Combine("resources", "lists", "shared.txt");
        string unique = Path.Combine("resources", "separate.txt");

        ConfigPackResourceCopy copy = new(root);
        Assert.True(copy.TryAdd(first, shared));
        Assert.True(copy.TryAdd(second, shared));
        Assert.True(copy.TryAdd(separate, unique));
        await copy.CopyAsync();

        Assert.Equal("second", File.ReadAllText(Path.Combine(root, shared)));
        Assert.Equal("separate", File.ReadAllText(Path.Combine(root, unique)));

        string retained = Path.Combine("resources", "lists", "existing.txt");
        string existing = Path.Combine(root, retained);
        File.WriteAllText(existing, "keep");
        ConfigPackResourceCopy conflict = new(root);
        Assert.True(conflict.TryAdd(first, retained));
        await Assert.ThrowsAsync<IOException>(conflict.CopyAsync);
        Assert.Equal("keep", File.ReadAllText(existing));
    }

    public void Dispose() => _scratch.Delete(recursive: true);
}
