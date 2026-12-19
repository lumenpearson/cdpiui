using System.Security.Cryptography;
using System.Text;
using CDPIUI.Core.Store.Repository;

namespace CDPIUI.Tests.Core.Store;

public sealed class StoreV2ArchiveInstallTests : IDisposable
{
    private const string ItemId = "CSBIHA024";
    private const string Catalog = """
        {"schemaVersion":2,"channel":"stable","collections":[],"packages":[{
            "id":"CSBIHA024","kind":"component","platforms":["windows-x64"],"dependencies":[],
            "license":{"review":"reviewed"},
            "actions":[{"kind":"register-component","executable":"ciadpi.exe"}],
            "assets":[{"slot":"primary","type":"archive","version":"v0.17.3","fileName":"byedpi.zip",
                "url":"https://github.com/hufrea/byedpi/releases/download/v0.17.3/byedpi.zip",
                "size":69809,"sha256":"70d2c94147193cb915f9c6eb5144b8d404dacbcfa90bda2383b6b211afafa456"}]
        }]}
        """;
    private static readonly byte[] CatalogBytes = Encoding.UTF8.GetBytes(Catalog);
    private static readonly string CatalogSha256 = Convert.ToHexString(SHA256.HashData(CatalogBytes)).ToLowerInvariant();
    private readonly string _profile = Directory.CreateTempSubdirectory("signed-store-stage-").FullName;

    [Fact]
    public void ReadsTheExactApprovedArchiveIdentity()
    {
        var selection = StoreV2ArchiveInstall.ReadSelection(CatalogBytes, ItemId);
        Assert.Equal(ItemId, selection.Pin.StoreId);
        Assert.Equal("v0.17.3", selection.Version);
        Assert.Equal(69809, selection.Pin.Size);
        Assert.StartsWith("70d2c941", selection.Pin.Sha256);
    }

    [Theory]
    [InlineData("\"stable\"", "\"test\"")]
    [InlineData("\"reviewed\"", "\"pending\"")]
    [InlineData("\"windows-x64\"", "\"windows-arm64\"")]
    [InlineData("\"register-component\"", "\"launch-component\"")]
    [InlineData("\"ciadpi.exe\"", "\"other.exe\"")]
    [InlineData("\"dependencies\":[]", "\"dependencies\":[\"OTHER123\"]")]
    [InlineData("\"type\":\"archive\"", "\"type\":\"archive\",\"archiveRoot\":\"folder\"")]
    public void RefusesAnUnqualifiedSelection(string original, string replacement)
    {
        byte[] other = Encoding.UTF8.GetBytes(Catalog.Replace(original, replacement, StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => StoreV2ArchiveInstall.ReadSelection(other, ItemId));
    }

    [Fact]
    public async Task PublishesOnlyTheApprovedContentsAndRefusesToReplaceThem()
    {
        var clock = new TestClock();
        var selection = StoreV2ArchiveInstall.ReadSelection(CatalogBytes, ItemId);
        DateTimeOffset expiry = clock.UtcNow.AddMinutes(1);
        string path = await StoreV2ArchiveInstall.StageAsync(_profile, CatalogSha256, CatalogBytes,
            selection, expiry, clock, CancellationToken.None, async (pin, files, cancellation) =>
            {
                Assert.Same(selection.Pin, pin);
                await File.WriteAllTextAsync(Path.Combine(files, "ciadpi.exe"), "fixture", cancellation);
                return true;
            });

        string destination = Path.Combine(_profile, path);
        Assert.Equal(CatalogBytes, await File.ReadAllBytesAsync(Path.Combine(destination, "catalog-v2.json")));
        string executable = Path.Combine(destination, "files", "ciadpi.exe");
        Assert.Equal("fixture", await File.ReadAllTextAsync(executable));
        await Assert.ThrowsAsync<IOException>(() => StoreV2ArchiveInstall.StageAsync(_profile,
            CatalogSha256, CatalogBytes, selection, expiry, clock, CancellationToken.None,
            (_, _, _) => throw new InvalidOperationException("An existing stage cannot download again.")));
        Assert.Equal("fixture", await File.ReadAllTextAsync(executable));
    }

    [Fact]
    public async Task ExpiryDuringTheTransferPreventsPublication()
    {
        var clock = new TestClock();
        var selection = StoreV2ArchiveInstall.ReadSelection(CatalogBytes, ItemId);
        DateTimeOffset expiry = clock.UtcNow.AddSeconds(1);
        await Assert.ThrowsAsync<InvalidDataException>(() => StoreV2ArchiveInstall.StageAsync(_profile,
            CatalogSha256, CatalogBytes, selection, expiry, clock, CancellationToken.None,
            async (_, files, cancellation) =>
            {
                await File.WriteAllTextAsync(Path.Combine(files, "ciadpi.exe"), "fixture", cancellation);
                clock.UtcNow = expiry;
                return true;
            }));
        Assert.Empty(Directory.GetFiles(_profile, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FailedTransferOrMissingExecutableNeverPublishes()
    {
        var clock = new TestClock();
        var selection = StoreV2ArchiveInstall.ReadSelection(CatalogBytes, ItemId);
        foreach (bool returnedSuccess in new[] { false, true })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => StoreV2ArchiveInstall.StageAsync(_profile,
                CatalogSha256, CatalogBytes, selection, clock.UtcNow.AddMinutes(1), clock, CancellationToken.None,
                (_, _, _) => Task.FromResult(returnedSuccess)));
            Assert.Empty(Directory.GetFiles(_profile, "*", SearchOption.AllDirectories));
        }
    }

    public void Dispose() => Directory.Delete(_profile, recursive: true);

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = new(2031, 5, 6, 1, 2, 3, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
