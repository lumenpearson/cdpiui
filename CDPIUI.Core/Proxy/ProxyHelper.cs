using CDPIUI.Core.Store.Data;

namespace CDPIUI.Core.Proxy;

public enum ProxySetupTypes
{
    None,
    AllSystem,
    ProxiFyre,
    NoActions,
    AsInConfig,
}

public static class ProxyHelper
{
    public static List<string> Tokens = new() { "-p", "--port", "-i", "--ip", "-addr", "-port", "--host" };

    /// <summary>
    /// Removes the address and port arguments, which the application sets itself
    /// </summary>
    public static string ReplaceIp(string args)
    {
        List<string> tokens = SplitArguments(args);
        string finalArgs = string.Empty;
        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            int separator = token.IndexOf('=');
            string name = separator >= 0 ? token[..separator] : token;
            if (Tokens.Contains(name))
            {
                // "--port 8080" takes the next token as its value, "--port=8080" does not.
                if (separator < 0)
                    i++;
                continue;
            }

            // The token is kept whole: "--x=a=b" and quoted paths with spaces stay intact.
            finalArgs += $"{token} ";
        }
        return finalArgs;
    }

    // Whitespace separates arguments except inside double quotes, as on the command line.
    private static List<string> SplitArguments(string args)
    {
        var tokens = new List<string>();
        var current = new global::System.Text.StringBuilder();
        bool quoted = false;
        foreach (char c in args ?? string.Empty)
        {
            if (c == '"')
                quoted = !quoted;

            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0)
            tokens.Add(current.ToString());
        return tokens;
    }

    /// <summary>
    /// Whether a proxy component listening on <paramref name="ip"/> is reachable only from this computer.
    /// Any other address, including 0.0.0.0, opens the proxy to the network without authentication.
    /// </summary>
    public static bool IsLoopbackAddress(string? ip)
    {
        string value = (ip ?? "").Trim().Trim('[', ']');
        if (string.Equals(value, "localhost", StringComparison.OrdinalIgnoreCase))
            return true;
        return global::System.Net.IPAddress.TryParse(value, out var address)
            && global::System.Net.IPAddress.IsLoopback(address);
    }

    /// <summary>Whether the configured value is a TCP port in the supported range.</summary>
    public static bool IsValidPort(string? port) => TryNormalizePort(port, out _);

    /// <summary>Accepts surrounding whitespace and returns an invariant decimal port for consumers.</summary>
    public static bool TryNormalizePort(string? port, out string normalizedPort)
    {
        var culture = global::System.Globalization.CultureInfo.InvariantCulture;
        if (int.TryParse(port?.Trim(), global::System.Globalization.NumberStyles.None, culture, out int value)
            && value is >= 1 and <= 65535)
        {
            normalizedPort = value.ToString(culture);
            return true;
        }

        normalizedPort = string.Empty;
        return false;
    }

    /// <summary>Matches a stored endpoint to a canonical endpoint without changing how the address is compared.</summary>
    public static bool HasSameProxyEndpoint(string? storedEndpoint, string canonicalEndpoint)
    {
        int separator = canonicalEndpoint.LastIndexOf(':');
        if (separator < 0 || storedEndpoint == null
            || !storedEndpoint.StartsWith(canonicalEndpoint[..(separator + 1)], StringComparison.Ordinal))
        {
            return false;
        }

        return TryNormalizePort(storedEndpoint[(separator + 1)..], out string normalizedPort)
            && canonicalEndpoint.AsSpan(separator + 1).SequenceEqual(normalizedPort);
    }

    /// <summary>Prefers an exact match, then the group that supplied the current form.</summary>
    public static string? FindConfiguredProxyEndpoint(
        IEnumerable<string?> endpoints,
        string originalEndpoint,
        string canonicalEndpoint,
        string? selectedEndpoint)
    {
        if (endpoints.Contains(originalEndpoint, StringComparer.Ordinal))
            return originalEndpoint;
        if (HasSameProxyEndpoint(selectedEndpoint, canonicalEndpoint)
            && endpoints.Contains(selectedEndpoint, StringComparer.Ordinal))
        {
            return selectedEndpoint;
        }

        return endpoints.FirstOrDefault(endpoint => HasSameProxyEndpoint(endpoint, canonicalEndpoint));
    }

    public static List<string> ProxyLikeComponents = [
        HardcodedItemIds.ComponentIds[Components.ByeDPI],
        HardcodedItemIds.ComponentIds[Components.NoDPI],
        HardcodedItemIds.ComponentIds[Components.SpoofDPI]
            ];

    internal static string ReplaceArgsForProxy(
        string args,
        string? ip,
        string? port,
        string componentId)
    {
        if (!TryNormalizePort(port, out string normalizedPort))
            throw new ArgumentOutOfRangeException(nameof(port), "The proxy port must be in the range 1 to 65535.");

        string finalArgs = ReplaceIp(args);
        if (componentId == "CSSIXC048")
            finalArgs = $"-addr={ip} -port={normalizedPort} " + finalArgs;
        else if (componentId == "CSNIG9025")
            finalArgs = $"--host={ip} --port={normalizedPort} " + finalArgs;
        else
            finalArgs = $"--ip={ip} --port={normalizedPort} " + finalArgs;
        return finalArgs;

    }
}
