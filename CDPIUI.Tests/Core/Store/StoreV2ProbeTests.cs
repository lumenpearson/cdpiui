using CDPIUI.Core.Store.Repository;

namespace CDPIUI.Tests.Core.Store;

public class StoreV2ProbeTests
{
    private static readonly Uri Primary = new("https://primary.example/store/");
    private static readonly Uri Mirror = new("https://mirror.example/store/");
    private static readonly string Digest = new('a', 64);
    private const string Expires = "2099-01-01T04:05:06Z";

    [Theory]
    [InlineData("http://primary.example/store/")]
    [InlineData("https://user@primary.example/store/")]
    [InlineData("https://primary.example/store")]
    [InlineData("https://primary.example/store/?a=1")]
    [InlineData("https://primary.example/store/#test")]
    public void TestOriginsRequirePlainHttpsDirectoryUris(string url)
    {
        Assert.False(StoreV2Probe.TryGetOrigin(url, out _));
    }

    [Fact]
    public void ReceiptMatchesOnlyTheTwoConfiguredSourcesAndExpectedDigest()
    {
        string Output(string origin, string hash) =>
            $$"""{"origin":"{{origin}}","catalogSha256":"{{hash}}","expiresUtc":"{{Expires}}"}""";

        var primaryReceipt = StoreV2Probe.ReadReceipt(Output(Primary.AbsoluteUri, Digest),
            Primary, Mirror, Digest);
        Assert.Equal(Primary, primaryReceipt.Origin);
        Assert.Equal(new DateTimeOffset(2099, 1, 1, 4, 5, 6, TimeSpan.Zero), primaryReceipt.ExpiresUtc);
        Assert.Equal(Mirror, StoreV2Probe.ReadReceipt(Output(Mirror.AbsoluteUri, Digest),
            Primary, Mirror, Digest).Origin);
        Assert.Throws<InvalidDataException>(() =>
            StoreV2Probe.ReadReceipt(Output("https://other.example/store/", Digest), Primary, Mirror, Digest));
        Assert.Throws<InvalidDataException>(() =>
            StoreV2Probe.ReadReceipt(Output(Primary.AbsoluteUri, new string('b', 64)), Primary, Mirror, Digest));
    }

    [Fact]
    public void ReceiptRejectsDuplicateFields()
    {
        string output = $$"""
            {"origin":"{{Primary}}","origin":"{{Mirror}}","catalogSha256":"{{Digest}}","expiresUtc":"{{Expires}}"}
            """;
        Assert.Throws<InvalidDataException>(() => StoreV2Probe.ReadReceipt(output, Primary, Mirror, Digest));
    }

    [Theory]
    [InlineData("")]
    [InlineData("2099-01-01T04:05:06+01:00")]
    [InlineData("2099-01-01T04:05:06.99Z")]
    public void ReceiptRequiresAnExplicitUtcExpiry(string expiry)
    {
        string output = $$"""
            {"origin":"{{Primary}}","catalogSha256":"{{Digest}}","expiresUtc":"{{expiry}}"}
            """;
        Assert.Throws<InvalidDataException>(() => StoreV2Probe.ReadReceipt(output, Primary, Mirror, Digest));
    }

    [Fact]
    public void RecognizesOnlyTheTwoExplicitTestCommands()
    {
        Assert.True(StoreV2Probe.IsCommand("--verify-store-v2"));
        Assert.True(StoreV2Probe.IsCommand("--stage-store-v2"));
        Assert.False(StoreV2Probe.IsCommand("--stage-store-v2-now"));
        Assert.False(StoreV2Probe.IsCommand("opened-from-store"));
    }

    [Fact]
    public void SwappingTheConfiguredOriginsKeepsTheSameTrustProfile()
    {
        string profile = StoreV2Probe.GetProfilePath(Digest, Primary, Mirror);
        Assert.NotEqual(profile, StoreV2Probe.GetProfilePath(new string('b', 64), Primary, Mirror));
        Assert.Equal(profile, StoreV2Probe.GetProfilePath(Digest, Mirror, Primary));
    }
}
