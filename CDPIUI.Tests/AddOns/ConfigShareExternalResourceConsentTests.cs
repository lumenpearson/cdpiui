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
}
