using CDPIUI.Shared.ConditionalLaunch;

namespace CDPIUI.TrayIcon.ConditionalLaunch;

/// <summary>Publishes the next task snapshot only after the load returns successfully.</summary>
internal static class ConditionalTaskSnapshotReload
{
    internal static void Reload(
        Func<IReadOnlyList<ConditionalTask>> load,
        Action<IReadOnlyList<ConditionalTask>> publish,
        Action<Exception> onLoadError)
    {
        IReadOnlyList<ConditionalTask> loaded;
        try
        {
            loaded = load();
        }
        catch (Exception exception)
        {
            onLoadError(exception);
            return;
        }

        publish(loaded);
    }
}
