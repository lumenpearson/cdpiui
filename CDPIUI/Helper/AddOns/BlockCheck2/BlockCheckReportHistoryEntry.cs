using System;
using CDPIUI.AddOns.BlockCheck2.Reporting;

namespace CDPIUI.Helper.AddOns.BlockCheck2;

public sealed record BlockCheckReportHistoryEntry(
    string FilePath,
    BlockCheckReport Report,
    long FileSize,
    DateTimeOffset LastWriteTimeUtc);
