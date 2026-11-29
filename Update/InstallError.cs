namespace Update;

public enum InstallError
{
    None,
    PermissionDenied,
    FileNotFound,
    ExtractingFile,
    UnexpectedError,
    LaunchingApp,
    NoOldVersion,
    OK,
    RecoveryRequired,
    UpdateAlreadyRunning,
    UnsafeUpdatePath
}
