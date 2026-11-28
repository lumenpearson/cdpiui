using System.Text.RegularExpressions;

namespace CDPIUI.AddOns.GoodCheck;

/// <summary>
/// Reads the progress and the strategy results from the GoodCheck log, line by line. A strategy
/// result spans several lines, so the parser keeps the pending counts until the terminator.
/// </summary>
internal sealed class GoodCheckOutputParser
{
    private const string GetProgressRegex = @"Launching '[a-zA-Z]{1,}', strategy (\d{1,})/(\d{1,}): \[(.*?)\]";
    private const string StrategyCountPrefix = "worst result for this strategy:";
    private const string GetStrategyCountRegex = StrategyCountPrefix + @" (\d+)/(\d+)\z";
    private const string StrategyTerminator = "Terminating program...";

    private Tuple<int, int>? _pendingStrategyCount;

    public GoodCheckOutputLine Parse(string output)
    {
        Tuple<string, string, string>? progress = null;
        Match progressMatch = Regex.Match(output, GetProgressRegex);
        if (progressMatch.Success)
        {
            string current = progressMatch.Groups[1].Value;
            string all = progressMatch.Groups[2].Value;
            string strategy = progressMatch.Groups[3].Value;

            progress = Tuple.Create(current, all, strategy);
        }

        bool hasNoSuccesses = output.Contains("This strategy has no successes");

        Tuple<int, int>? strategyResult = null;
        if (output.Contains(StrategyCountPrefix, StringComparison.Ordinal))
        {
            _pendingStrategyCount = null;
            Match count = Regex.Match(output, GetStrategyCountRegex);
            if (count.Success)
            {
                int.TryParse(count.Groups[1].Value, out int current);
                int.TryParse(count.Groups[2].Value, out int all);
                _pendingStrategyCount = Tuple.Create(current, all);
            }
        }
        else if (output.Length > 0)
        {
            // Only empty lines can separate the summary and its terminator.
            if (output.StartsWith(StrategyTerminator, StringComparison.Ordinal))
                strategyResult = _pendingStrategyCount;

            _pendingStrategyCount = null;
        }

        return new GoodCheckOutputLine(progress, hasNoSuccesses, strategyResult);
    }
}
