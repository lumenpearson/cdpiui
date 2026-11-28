using CDPIUI.Shared.Pipe.Models;

namespace CDPIUI.Tests.Shared;

public class PipeScalarFieldsTests
{
    [Fact]
    public void PreservesCanonicalScalarFields()
    {
        const string label = "one,two & three";
        var fields = PipeScalarFields.Parse($"?label={Uri.EscapeDataString(label)}&note=&");

        Assert.NotNull(fields);
        Assert.Equal(2, fields!.Count);
        Assert.Equal(label, fields["label"]);
        Assert.Equal(string.Empty, fields["note"]);
        Assert.Null(fields["optional"]);
    }

    [Fact]
    public void AcceptsAbsentQuery()
    {
        Assert.Equal(0, PipeScalarFields.Parse(string.Empty)!.Count);
        Assert.Equal(0, PipeScalarFields.Parse("?")!.Count);
    }

    [Fact]
    public void RejectsRepeatedNamesAfterDecoding()
    {
        Assert.Null(PipeScalarFields.Parse("?label=first&label=second"));
        Assert.Null(PipeScalarFields.Parse("?label=first&%4Cabel=second"));
    }

    [Fact]
    public void RejectsUnnamedOrEmptyNames()
    {
        Assert.Null(PipeScalarFields.Parse("?standalone"));
        Assert.Null(PipeScalarFields.Parse("?=note"));
    }

    [Fact]
    public void RejectsExtraOrStandaloneSeparators()
    {
        Assert.Null(PipeScalarFields.Parse("?label=one&&"));
        Assert.Null(PipeScalarFields.Parse("?&"));
    }
}
