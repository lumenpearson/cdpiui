using System.IO;
using CDPIUI.ViewModels.BlockCheck2;

namespace CDPIUI.Tests.Presentation;

public class BlockCheck2ReportWindowRequestsTests
{
    [Fact]
    public async Task LoadedWindowOpensAnotherReportAndIgnoresSupersededOrClosedReads()
    {
        List<string> effects = [];
        Dictionary<string, TaskCompletionSource<string>> imports = [];
        Dictionary<string, CancellationToken> tokens = [];

        var requests = new BlockCheck2ReportWindowRequests<string>(
            (path, token) =>
            {
                effects.Add($"import:{path}");
                tokens.Add(path, token);
                var completion = new TaskCompletionSource<string>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                imports.Add(path, completion);
                return completion.Task;
            },
            loading => effects.Add(loading ? "loading" : "ready"),
            (report, _) => effects.Add($"present:{report}"),
            exception => effects.Add($"error:{exception.Message}"));

        await requests.OpenFileAsync("replaced-before-load.json");
        await requests.OpenFileAsync("first.json");
        Assert.Empty(imports);

        Task first = requests.MarkReady()!;
        Assert.Null(requests.MarkReady());
        Assert.Equal(new[] { "loading", "loading", "import:first.json" }, effects);

        Task second = requests.OpenFileAsync("second.json");
        Assert.True(tokens["first.json"].IsCancellationRequested);
        imports["second.json"].SetResult("second");
        await second;
        imports["first.json"].SetException(new IOException("stale error"));
        await first;
        Assert.Equal(new[]
        {
            "loading", "loading", "import:first.json",
            "loading", "import:second.json", "ready", "present:second",
        }, effects);

        effects.Clear();
        Task failed = requests.OpenFileAsync("failed.json");
        imports["failed.json"].SetException(new IOException("active error"));
        await failed;
        Assert.Equal(new[] { "loading", "import:failed.json", "error:active error", "ready" }, effects);

        effects.Clear();
        Task superseded = requests.OpenFileAsync("superseded-by-live.json");
        long live = requests.BeginRequest();
        Assert.True(requests.IsCurrent(live));
        Assert.True(tokens["superseded-by-live.json"].IsCancellationRequested);
        imports["superseded-by-live.json"].SetResult("superseded");
        await superseded;
        Assert.Equal(new[] { "loading", "import:superseded-by-live.json" }, effects);

        effects.Clear();
        Task closed = requests.OpenFileAsync("closed.json");
        long last = requests.Current;
        Assert.False(requests.IsCurrent(live));
        requests.Close();
        Assert.False(requests.IsCurrent(last));
        Assert.True(tokens["closed.json"].IsCancellationRequested);
        imports["closed.json"].SetResult("closed");
        await closed;
        await requests.OpenFileAsync("after-close.json");
        Assert.Equal(new[] { "loading", "import:closed.json" }, effects);
    }
}
