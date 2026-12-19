using System.Net;
using System.Security.Cryptography;
using System.Text;
using CDPIUI.Core.Store.Repository;

namespace CDPIUI.Tests.Core.Store;

public class StoreV2AssetVerificationTests
{
    private const string AssetUrl = "https://github.com/owner/tool/releases/download/v1/tool.zip";
    private const string Commit = "0123456789012345678901234567890123456789";
    private const string AnnotationUrl = "https://raw.githubusercontent.com/owner/tool/" + Commit + "/latest.xml";
    private const string ReleaseDownload = "https://release-assets.githubusercontent.com/github-production-release-asset/test?signature=temporary";
    private static readonly byte[] Body = [1, 2, 3];
    private static readonly string Digest = Convert.ToHexString(SHA256.HashData(Body)).ToLowerInvariant();

    [Fact]
    public async Task ReadsAndVerifiesEveryPinIncludingAnnotations()
    {
        var pins = StoreV2AssetVerification.ReadPins(Catalog(Asset() + "," + Asset("annotation", "xml", AnnotationUrl, "latest.xml")));
        using var client = Client(request =>
        {
            if (request.RequestUri!.AbsoluteUri == AssetUrl)
                return Redirect(ReleaseDownload);

            Assert.Contains(request.RequestUri!.AbsoluteUri, new[] { ReleaseDownload, AnnotationUrl });
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) };
        });

        Assert.Equal(new[] { "primary", "annotation" }, pins.Select(pin => pin.Slot));
        Assert.All(pins, pin => Assert.Equal("TEST01", pin.StoreId));
        foreach (var pin in pins)
            await StoreV2AssetVerification.VerifyAsync(client, pin, CancellationToken.None);
    }

    [Fact]
    public void MissingPinIsRejected()
    {
        string missing = Asset().Replace($",\"sha256\":\"{Digest}\"", "", StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => StoreV2AssetVerification.ReadPins(Catalog(missing)));
    }

    [Theory]
    [InlineData("\"size\":-1")]
    [InlineData("\"size\":3.0")]
    [InlineData("\"size\":3,\"Size\":3")]
    public void InvalidOrAmbiguousSizeIsRejected(string replacement)
    {
        string invalid = Asset().Replace("\"size\":3", replacement, StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => StoreV2AssetVerification.ReadPins(Catalog(invalid)));
    }

    [Fact]
    public void MutableSourceIsRejected()
    {
        string url = AssetUrl.Replace("/releases/download/v1/", "/releases/latest/download/", StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => StoreV2AssetVerification.ReadPins(Catalog(Asset(url: url))));
    }

    [Fact]
    public async Task IncorrectHashIsRejected()
    {
        var pin = Assert.Single(StoreV2AssetVerification.ReadPins(Catalog(Asset())));
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 9]) });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoreV2AssetVerification.VerifyAsync(client, pin, CancellationToken.None));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task WrongLengthWithoutAContentLengthHeaderIsRejected(int length)
    {
        var pin = Assert.Single(StoreV2AssetVerification.ReadPins(Catalog(Asset())));
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new StreamContent(new ChunkedStream(length)) });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoreV2AssetVerification.VerifyAsync(client, pin, CancellationToken.None));
    }

    [Theory]
    [InlineData("http://release-assets.githubusercontent.com/github-production-release-asset/test")]
    [InlineData("https://unexpected.example/archive.zip")]
    public async Task UnapprovedRedirectIsNeverFollowed(string redirectUrl)
    {
        var pin = Assert.Single(StoreV2AssetVerification.ReadPins(Catalog(Asset())));
        int requests = 0;
        using var client = Client(_ =>
        {
            requests++;
            return Redirect(redirectUrl);
        });

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            StoreV2AssetVerification.VerifyAsync(client, pin, CancellationToken.None));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(Commit, true)]
    [InlineData("1111111111111111111111111111111111111111", false)]
    public async Task GitHubArchiveRedirectMustKeepThePinnedCommit(string redirectedCommit, bool allowed)
    {
        string source = $"https://github.com/owner/tool/archive/{Commit}.zip";
        string redirect = $"https://codeload.github.com/owner/tool/zip/{redirectedCommit}";
        var pin = Assert.Single(StoreV2AssetVerification.ReadPins(Catalog(Asset(url: source, fileName: Commit + ".zip"))));
        int requests = 0;
        using var client = Client(request =>
        {
            requests++;
            if (request.RequestUri!.AbsoluteUri == source)
                return Redirect(redirect);

            Assert.Equal(redirect, request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) };
        });

        Task verify = StoreV2AssetVerification.VerifyAsync(client, pin, CancellationToken.None);
        if (allowed)
            await verify;
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => verify);

        Assert.Equal(allowed ? 2 : 1, requests);
    }

    private static string Asset(string slot = "primary", string type = "archive", string url = AssetUrl, string fileName = "tool.zip") =>
        $$"""{"slot":"{{slot}}","type":"{{type}}","version":"v1","url":"{{url}}","fileName":"{{fileName}}","size":3,"sha256":"{{Digest}}"}""";

    private static byte[] Catalog(string assets) => Encoding.UTF8.GetBytes(
        $$"""{"schemaVersion":2,"channel":"test","packages":[{"id":"TEST01","assets":[{{assets}}]}],"collections":[]}""");

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) => new(new TestHandler(respond));

    private static HttpResponseMessage Redirect(string target) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(target) } };

    private sealed class TestHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class ChunkedStream(int length) : MemoryStream(new byte[length])
    {
        public override bool CanSeek => false;
    }
}
