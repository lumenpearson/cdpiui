using System;
using System.Collections.Specialized;
using System.Web;

namespace CDPIUI.Shared.Pipe.Models;

internal static class PipeScalarFields
{
    public static NameValueCollection? Parse(string query)
    {
        // The message serializer appends one separator after its final named field.
        if (query.EndsWith("&", StringComparison.Ordinal))
        {
            query = query[..^1];
            if (query is "" or "?")
                return null;
        }

        NameValueCollection fields = HttpUtility.ParseQueryString(query);
        foreach (string? name in fields.AllKeys)
        {
            if (string.IsNullOrEmpty(name) || fields.GetValues(name) is not { Length: 1 })
                return null;
        }

        return fields;
    }
}
