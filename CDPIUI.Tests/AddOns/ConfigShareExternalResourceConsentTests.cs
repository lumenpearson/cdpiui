using System.IO.Compression;
using CDPIUI.AddOns.ConfigShare;
using CDPIUI.Core.ComponentServices.Helpers.Configuration;

namespace CDPIUI.Tests.AddOns;

public sealed class ConfigShareExternalResourceConsentTests
{
    [Fact]
    public async Task ExportWithoutConsentRejectsAnExternalResource()
    {
        string scratch = Directory.CreateTempSubdirectory("cdpiui-share-consent-").FullName;
        try
        {
            string presetDirectory = Directory.CreateDirectory(Path.Combine(scratch, "Preset")).FullName;
            string componentDirectory = Directory.CreateDirectory(Path.Combine(scratch, "Component")).FullName;
            string resourcePath = Path.Combine(scratch, "notes.txt");
            await File.WriteAllTextAsync(resourcePath, "Owned test resource.");

            var config = new ConfigItem
            {
                packId = presetDirectory,
                target = ["TEST001"],
                startup_string = "--help",
                configMaker = new ConfigMakerPresetMetadata
                {
                    resources = [new ConfigMakerResourceMetadata { alias = "notes", path = resourcePath }],
                },
            };

            var error = await Assert.ThrowsAsync<ConfigShareException>(async () =>
            {
                using var package = await new ConfigShareService().ExportAsync(
                    config, "Sample preset", "Fixture author", componentDirectory);
            });

            Assert.Equal("SHARE_EXTERNAL_RESOURCE_CONSENT_REQUIRED", error.Code);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public async Task ApprovalWritesTheExactPreparedResourcePlan()
    {
        using var fixture = new ExportFixture();
        string source = fixture.CreateResource(fixture.Root, "notes.txt");
        string later = fixture.CreateResource(fixture.Root, "later.txt");
        var config = fixture.CreateConfig(source);
        int approvals = 0;

        using FileStream held = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None);
        using var package = await new ConfigShareService().ExportAsync(
            config, "Sample preset", "Fixture author", fixture.ComponentDirectory, paths =>
            {
                approvals++;
                Assert.Equal(source, Assert.Single(paths));
                Assert.Single(config.configMaker!.resources!).path = later;
                held.Dispose();
                return Task.FromResult(true);
            });

        Assert.Equal(1, approvals);
        var resource = Assert.Single(package.Manifest.Resources);
        Assert.EndsWith("/notes.txt", resource.Path);
        using var archive = ZipFile.OpenRead(package.ArchivePath);
        var entry = Assert.IsType<ZipArchiveEntry>(archive.GetEntry(resource.Path));
        using var reader = new StreamReader(entry.Open());
        Assert.Equal(ExportFixture.ResourceContents, await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task DecliningConsentCancelsBeforeReadingTheResource()
    {
        using var fixture = new ExportFixture();
        string source = fixture.CreateResource(fixture.Root, "notes.txt");
        int approvals = 0;

        using FileStream held = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var package = await new ConfigShareService().ExportAsync(
                fixture.CreateConfig(source), "Sample preset", "Fixture author", fixture.ComponentDirectory, paths =>
                {
                    approvals++;
                    Assert.Equal(source, Assert.Single(paths));
                    return Task.FromResult(false);
                });
        });

        Assert.Equal(1, approvals);
    }

    [Fact]
    public async Task PresetAndComponentFilesStillExportWithoutConsent()
    {
        using var fixture = new ExportFixture();
        string presetFile = fixture.CreateResource(fixture.PresetDirectory, "notes.txt");
        string componentFile = fixture.CreateResource(fixture.ComponentDirectory, "component.txt");

        using var package = await new ConfigShareService().ExportAsync(
            fixture.CreateConfig(presetFile, componentFile), "Sample preset", "Fixture author", fixture.ComponentDirectory);

        Assert.Equal(
            new[] { "resources/preset/notes.txt", "resources/component/component.txt" },
            package.Manifest.Resources.Select(resource => resource.Path));
    }

    private sealed class ExportFixture : IDisposable
    {
        public const string ResourceContents = "Owned test resource.";
        public string Root { get; } = Directory.CreateTempSubdirectory("cdpiui-share-consent-").FullName;
        public string PresetDirectory { get; }
        public string ComponentDirectory { get; }

        public ExportFixture()
        {
            PresetDirectory = Directory.CreateDirectory(Path.Combine(Root, "Preset")).FullName;
            ComponentDirectory = Directory.CreateDirectory(Path.Combine(Root, "Component")).FullName;
        }

        public string CreateResource(string directory, string name)
        {
            string resource = Path.Combine(directory, name);
            File.WriteAllText(resource, ResourceContents);
            return resource;
        }

        public ConfigItem CreateConfig(params string[] resources) => new()
        {
            packId = PresetDirectory,
            target = ["TEST001"],
            startup_string = "--help",
            configMaker = new ConfigMakerPresetMetadata
            {
                resources = resources.Select(path => new ConfigMakerResourceMetadata
                {
                    alias = Path.GetFileNameWithoutExtension(path),
                    path = path,
                }).ToList(),
            },
        };

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
