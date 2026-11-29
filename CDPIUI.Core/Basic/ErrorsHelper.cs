using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Tasks;
using CDPIUI.Shared.Logger;
using CDPIUI.Shared.PrettyErrorConversionService;
using static System.Net.WebRequestMethods;
using static CDPIUI.Core.Basic.ErrorsHelper;

namespace CDPIUI.Core.Basic;

public static class ErrorsHelper
{
    private static CustomErrorConvertor? _convertor;
    private static readonly object SyncRoot = new object();

    public static CustomErrorConvertor Convertor
    {
        get
        {
            lock (SyncRoot)
            {
                _convertor ??= new CustomErrorConvertor();
                return _convertor;
            }
        }
    }

}

public class CustomErrorConvertor : ErrorConvertor
{
    public override PrettyErrorCode MapExceptionToCode(Exception ex, out uint? rawHResult, out int? statusCode)
    {
        statusCode = null;
        rawHResult = null;

        for (Exception current = ex; current != null; current = current.InnerException)
        {
            switch (current)
            {
                case HttpRequestException:
                    if (current is HttpRequestException httpEx && httpEx.StatusCode.HasValue)
                    {
                        statusCode = (int)httpEx.StatusCode.Value;
                        return PrettyErrorCode.UNEXPECTED_STATUS_CODE;
                    }
                    rawHResult = unchecked((uint)current.HResult);
                    return PrettyErrorCode.HTTP_REQUEST_EXCEPTION;
            }
        }
        return base.MapExceptionToCode(ex, out rawHResult, out statusCode);
    }

    public override string GetPrettyErrorCode(string prefix, int hcode, ILogger? _ = null)
    {
        return base.GetPrettyErrorCode(prefix, hcode, Logger.Instance);
    }

    public override string GetPrettyErrorCode(string prefix, Exception ex, ILogger? _ = null)
    {
        return base.GetPrettyErrorCode(prefix, ex, Logger.Instance);
    }

    internal string GetPrettyErrorCodeWithoutLogging(string prefix, Exception ex) =>
        base.GetPrettyErrorCode(prefix, ex, logger: null);

    public override ErrorModel GetErrorModel(string @object, Exception ex, ILogger? _ = null)
    {
        return base.GetErrorModel(@object, ex, null);
    }
}
