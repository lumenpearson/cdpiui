using CDPIUI.AddOns.GoodCheck;

namespace CDPIUI.Tests.AddOns;

public class GoodCheckOutputParserTests
{
    private const string Summary = "worst result for this strategy: 12/20";
    private const string StatusLine = "Checking the next entry in the selected configuration.";
    private const string Termination = "Terminating program...";

    [Fact]
    public void IncompleteSummaryKeepsAllocationSmallForOrdinaryLines()
    {
        var warmup = new GoodCheckOutputParser();
        warmup.Parse(Summary);
        warmup.Parse(StatusLine);

        var parser = new GoodCheckOutputParser();
        parser.Parse(Summary);
        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int index = 0; index < 256; index++)
            parser.Parse(StatusLine);

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated <= 512 * 1024, $"Ordinary status lines allocated {allocated} bytes.");
        Assert.Null(parser.Parse(Termination).StrategyResult);
    }

    [Fact]
    public void StrategyResultPreservesExistingLineGrammar()
    {
        var parser = new GoodCheckOutputParser();
        GoodCheckOutputLine progress = parser.Parse("Launching 'demo', strategy 2/4: [sample flags]");
        Assert.Equal(Tuple.Create("2", "4", "sample flags"), progress.Progress);
        Assert.False(progress.HasNoSuccesses);
        Assert.Null(progress.StrategyResult);

        Assert.Null(parser.Parse("Log prefix " + Summary).StrategyResult);
        Assert.Null(parser.Parse(string.Empty).StrategyResult);
        Assert.Null(parser.Parse(string.Empty).StrategyResult);
        Assert.Equal(Tuple.Create(12, 20), parser.Parse(Termination + " details").StrategyResult);
        Assert.Null(parser.Parse(Termination).StrategyResult);

        parser.Parse(Summary);
        GoodCheckOutputLine unsuccessful = parser.Parse("This strategy has no successes");
        Assert.True(unsuccessful.HasNoSuccesses);
        Assert.Null(unsuccessful.StrategyResult);
        Assert.Null(parser.Parse(Termination).StrategyResult);

        parser.Parse(Summary);
        parser.Parse("worst result for this strategy: 2147483648/30");
        Assert.Equal(Tuple.Create(0, 30), parser.Parse(Termination).StrategyResult);
    }
}
