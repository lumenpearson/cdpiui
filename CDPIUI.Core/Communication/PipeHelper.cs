using System.Collections.Specialized;
using CDPIUI.Core.Data;
using CDPIUI.Shared.ConditionalLaunch;
using CDPIUI.Shared.Pipe;
using CDPIUI.Shared.Pipe.Models;

namespace CDPIUI.Core.Communication;

public static class PipeHelper
{
    public static async Task SendSettingsPacket(
        SettingsMessageIds messageId, NameValueCollection? data = null)
    {
        SettingsMessageModel model = new()
        {
            MessageType = messageId,
            MessageData = data ?? []
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendUpdatePacket(
        UpdateMessageIds messageId,
        string? filePath = null)
    {
        UpdateMessageModel model = new()
        {
            MessageType = messageId,
            MessageData = new()
        {
            { "filePath", filePath }
        }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendApplicationPacket(ApplicationMessageIds messageId)
    {
        ApplicationMessageModel model = new()
        {
            MessageType = messageId,
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendCompatibilityCheckPacket()
    {
        CompatibilityCheckMessageModel model = new()
        {
            MessageType = CompatibilityCheckMessageIds.Begin,
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendNotificationPacket(
        NotificationsMessageIds messageId,
        NameValueCollection? @params = null)
    {
        NotificationsMessageModel model = new()
        {
            MessageType = messageId,
            MessageData = @params ?? []
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendGoodCheckPacket(
        GoodCheckMessageIds messageId,
        string? operationId = null,
        string? exeFileName = null,
        string? args = null)
    {
        GoodCheckMessageModel model = new()
        {
            MessageType = messageId,
            MessageData = new()
        {
            { "operationId", operationId },
            { "exeFileName", exeFileName },
            { "args", args }
        }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendMSIPacket(
        MSIInstallationMessageIds messageId,
        string operationId,
        string? fileName = null)
    {
        MSIInstallationMessageModel model = new()
        {
            MessageType = messageId,
            MessageData = new()
        {
            { "operationId", operationId },
            { "fileName", fileName }
        }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendConPTYPacket(
        CONPTYMessageIds messageId,
        string? componentId = null,
        string? exePath = null,
        string? args = null)
    {
        CONPTYMessageModel model = new()
        {
            MessageType = messageId,
            MessageData = new()
        {
            { "componentId", componentId },
            { "exePath", exePath },
            { "args", args }
        }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendProxyPacket(
        ProxyMessageIds messageId,
        string componentId,
        string? proxyType = null,
        string? ip = null,
        string? port = null,
        string? proxyFirePath = null)
    {
        ProxyMessageModel model = new()
        {
            MessageType = messageId,
            MessageData = new()
        {
            { "componentId", componentId },
            { "proxyType", proxyType },
            { "ip", ip },
            { "port", port },
            { "proxyFirePath", proxyFirePath }
        }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendGrantAccessPacket(StoreDirectoryIds directory)
    {
        bool applicationDirectory = !State.IsApplicationBuildAsMsi && IsApplicationDataDirectory();
        StoreAccessTargetIds target = (applicationDirectory, directory) switch
        {
            (true, StoreDirectoryIds.Store) => StoreAccessTargetIds.ApplicationStore,
            (true, StoreDirectoryIds.Items) => StoreAccessTargetIds.ApplicationItems,
            (true, StoreDirectoryIds.LocalCache) => StoreAccessTargetIds.ApplicationLocalCache,
            (true, StoreDirectoryIds.RepoCache) => StoreAccessTargetIds.ApplicationRepoCache,
            (false, StoreDirectoryIds.Store) => StoreAccessTargetIds.ProfileStore,
            (false, StoreDirectoryIds.Items) => StoreAccessTargetIds.ProfileItems,
            (false, StoreDirectoryIds.LocalCache) => StoreAccessTargetIds.ProfileLocalCache,
            (false, StoreDirectoryIds.RepoCache) => StoreAccessTargetIds.ProfileRepoCache,
            _ => throw new ArgumentOutOfRangeException(nameof(directory)),
        };
        UtilsMessageModel model = new()
        {
            MessageType = UtilsMessageIds.GrantAccessRequest,
            MessageData = new()
        {
            { "target", target.ToString() }
        }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    private static bool IsApplicationDataDirectory()
    {
        try
        {
            string? applicationDirectory = Path.GetDirectoryName(Environment.ProcessPath);
            return applicationDirectory != null && string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Directories.DataDirectory)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationDirectory)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public static async Task<bool> SendConPTYHelpCaptureRequest(
        string componentId,
        string requestId,
        string executablePath)
    {
        CONPTYMessageModel model = new()
        {
            MessageType = CONPTYMessageIds.CaptureHelpOutput,
            MessageData = new()
            {
                { "componentId", componentId },
                { "requestId", requestId },
                { "exePath", PipePayloadCodec.Encode(executablePath) },
            },
        };

        return await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendConditionalLaunchResult(
        string operationId,
        bool success,
        string? error = null)
    {
        ConditionalLaunchMessageModel model = new()
        {
            MessageType = ConditionalLaunchMessageIds.ActionCompleted,
            MessageData = new()
            {
                { "operationId", operationId },
                { "success", success.ToString() },
                { "error", error }
            }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendConditionalTasksReloadPacket()
    {
        ConditionalLaunchMessageModel model = new()
        {
            MessageType = ConditionalLaunchMessageIds.ReloadTasks,
            MessageData = new()
            {
                {
                    "tasksDirectory",
                    ConditionalTaskFileService.GetTasksDirectoryFromSettingsFile(
                        SettingsManager.Instance.SettingsFilePath)
                }
            }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }

    public static async Task SendConditionalTaskExecutePacket(string taskId)
    {
        ConditionalLaunchMessageModel model = new()
        {
            MessageType = ConditionalLaunchMessageIds.ExecuteTask,
            MessageData = new()
            {
                { "taskId", taskId }
            }
        };

        await PipeClientService.Instance.SendMessageAsync(model.ToString());
    }
}
