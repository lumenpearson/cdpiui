namespace CDPIUI.AddOns.ConfigImport;

/// <summary>Reports a configuration preview that reached its input budget.</summary>
public sealed class ConfigImportInputLimitException : Exception
{
    public const string ErrorCode = "INPUT_LIMIT_EXCEEDED";

    internal ConfigImportInputLimitException(string inputPath)
        : base("The selected configuration inputs exceed the preview limit. Select fewer files or choose a smaller configuration and related files.")
    {
        InputPath = inputPath;
    }

    public string InputPath { get; }
}
