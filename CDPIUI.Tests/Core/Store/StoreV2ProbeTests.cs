using CDPIUI.Core.Store.Repository;

namespace CDPIUI.Tests.Core.Store;

public class StoreV2ProbeTests
{
    private static readonly Uri Primary = new("https://primary.example/store/");
    private static readonly Uri Mirror = new("https://mirror.example/store/");
    private static readonly string Digest = new('a', 64);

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
            $$"""{"origin":"{{origin}}","catalogSha256":"{{hash}}"}""";

        Assert.Equal(Primary, StoreV2Probe.ReadReceipt(Output(Primary.AbsoluteUri, Digest),
            Primary, Mirror, Digest));
        Assert.Equal(Mirror, StoreV2Probe.ReadReceipt(Output(Mirror.AbsoluteUri, Digest),
            Primary, Mirror, Digest));
        Assert.Throws<InvalidDataException>(() =>
            StoreV2Probe.ReadReceipt(Output("https://other.example/store/", Digest), Primary, Mirror, Digest));
        Assert.Throws<InvalidDataException>(() =>
            StoreV2Probe.ReadReceipt(Output(Primary.AbsoluteUri, new string('b', 64)), Primary, Mirror, Digest));
    }

    [Fact]
    public void ReceiptRejectsDuplicateFields()
    {
        string output = $$"""
            {"origin":"{{Primary}}","origin":"{{Mirror}}","catalogSha256":"{{Digest}}"}
            """;
        Assert.Throws<InvalidDataException>(() => StoreV2Probe.ReadReceipt(output, Primary, Mirror, Digest));
    }

    [Fact]
    public void SwappingTheConfiguredOriginsKeepsTheSameTrustProfile()
    {
        string profile = StoreV2Probe.GetProfilePath(Digest, Primary, Mirror);
        Assert.NotEqual(profile, StoreV2Probe.GetProfilePath(new string('b', 64), Primary, Mirror));
        Assert.Equal(profile, StoreV2Probe.GetProfilePath(Digest, Mirror, Primary));
    }
}
