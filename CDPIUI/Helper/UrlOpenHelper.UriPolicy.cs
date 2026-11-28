using System;
using System.Diagnostics.CodeAnalysis;

namespace CDPIUI.Helper;

public static partial class UrlOpenHelper
{
    public static bool TryGetWebUri(string? uri, [NotNullWhen(true)] out Uri? webUri)
    {
        return Uri.TryCreate(uri?.Trim(), UriKind.Absolute, out webUri) &&
            (webUri.Scheme == Uri.UriSchemeHttps || webUri.Scheme == Uri.UriSchemeHttp ||
             webUri.Scheme == Uri.UriSchemeMailto || webUri.Scheme == "tg");
    }
}
