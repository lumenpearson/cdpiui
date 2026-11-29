using System.Text.Json;
using CDPIUI.Core.JSON;
using CDPIUI.Core.Store;

namespace CDPIUI.Tests.Core;

public class LocalPackPreviewIconTests
{
    [Theory]
    [InlineData("$DYNAMICIMAGE(images/preview.png)")]
    [InlineData("$DYNAMICIMAGE(images\\preview.png)")]
    public void PackImageUsesTheSelectedExtractionDirectory(string icon)
    {
        string packDirectory = Path.Combine(Path.GetTempPath(), "preview-pack");

        Assert.Equal(
            Path.GetFullPath(Path.Combine(packDirectory, "images", "preview.png")),
            LocalPackPreviewIcon.GetPackImagePath(packDirectory, icon));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("preview.png")]
    [InlineData("$DYNAMICIMAGE(description.txt)")]
    public void MissingOrUnsupportedIconUsesTheBundledDefault(string? icon)
    {
        Assert.Null(LocalPackPreviewIcon.GetPackImagePath(Path.GetTempPath(), icon));
        Assert.Equal(LocalPackPreviewIcon.DefaultUri, LocalPackPreviewIcon.GetBundledImageUri(icon));
    }

    [Theory]
    [InlineData("$STATICIMAGE(Store/Files/Pack.ico)")]
    [InlineData("$STATICIMAGE(./Store/Files/Pack.ico)")]
    [InlineData("ms-appx:///Assets/Store/Files/Pack.ico")]
    public void BundledPackImageKeepsItsAssetUri(string icon)
    {
        Assert.Equal("ms-appx:///Assets/Store/Files/Pack.ico", LocalPackPreviewIcon.GetBundledImageUri(icon));
    }

    [Fact]
    public void PackManifestContainsTheIconNameWithoutThePreparedPreview()
    {
        var manifest = new LocalItemInitModel { Icon = "$DYNAMICIMAGE(preview.png)" };

        string serialized = JSONConvertor.SerializeObject(manifest);
        using JsonDocument json = JsonDocument.Parse(serialized);

        Assert.Equal(manifest.Icon, json.RootElement.GetProperty(nameof(manifest.Icon)).GetString());
        Assert.False(json.RootElement.TryGetProperty(nameof(manifest.ReadyToUseIcon), out _));
        Assert.Equal(
            LocalPackPreviewIcon.DefaultUri,
            JSONConvertor.DeserializeObject<LocalItemInitModel>(serialized)?.ReadyToUseIcon);
    }
}
