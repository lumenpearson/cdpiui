using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading.Tasks;
using System.Windows.Input;
using CDPIUI.Core;
using CDPIUI.Core.Basic;
using CDPIUI.Core.ComponentServices.Configuration;
using CDPIUI.Core.ComponentServices.Helpers.Configuration;
using CDPIUI.Core.ComponentServices.Helpers.Configuration.Helpers;
using CDPIUI.Helper.CreateConfigHelper;
using CDPIUI.Shared;
using CDPIUI.ViewModels;
using CDPIUI.Views.CreateConfigHelper;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Unidecode.NET;
using Windows.ApplicationModel.Chat;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.UI.Popups;
using WinRT.Interop;
using WinUI3Localizer;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace CDPIUI.Controls.Dialogs.CreateConfigHelper;

public enum CreateConfigResult
{
    Selected,
    Canceled,
    Nothing,
    ImportIncomplete
}
public class FileSelectModel
{
    public string ConvertDirectoryPath { get; set; }
    public string FilePath { get; set; }
    public string AutoCorrectFilePath { get; set; }
}
public sealed partial class SelectUsedFilesForConfigContentDialog : ContentDialog
{
    public ICommand ChangeFilePathCommand { get; }

    public Dictionary<string, string> Files = [];

    private readonly ConfigImportFileSelection _selection;
    private string _configPath;
    private AskAutoFillMode _askAutoFillMode;
    private ConfigItem _configItem;

    public CreateConfigResult Result { get; private set; } = CreateConfigResult.Nothing;

    private ObservableCollection<FileSelectModel> _models = [];

    public SelectUsedFilesForConfigContentDialog(List<string> files, string configName, string configPath, ConfigItem configItem, AskAutoFillMode askAutoFillMode)
    {
        InitializeComponent();
        this.DataContext = this;
        this.Loaded += SelectUsedFilesForConfigContentDialog_Loaded;

        _askAutoFillMode = askAutoFillMode;
        _configPath = configPath;
        _configItem = configItem;

        _selection = new ConfigImportFileSelection(
            ConfigurationService.GetItemFolderFromPackId(SharedConstants.LocalUserItemsId),
            SharedConstants.LocalUserItemSiteListsFolder,
            SharedConstants.LocalUserItemBinsFolder,
            $"converted_{GetSafeFolderName(configName)}_{Guid.NewGuid():N}");
        ChangeFilePathCommand = new RelayCommand(p =>
        {
            if (p is ConfigImportFileChoice choice)
            {
                StageFileChoice(choice);
            }
        });

        CreateModels(files);
        FilesListView.ItemsSource = _models;


    }

    private void SelectUsedFilesForConfigContentDialog_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= SelectUsedFilesForConfigContentDialog_Loaded;
        if (_askAutoFillMode == AskAutoFillMode.Quiet)
        {
            CommitSelections();
            Hide();
        }
    }

    // ':', '/', '?' and the like in a config name threw or produced nested folders.
    private static string GetSafeFolderName(string name)
    {
        string value = (name ?? string.Empty).Unidecode().Replace(" ", "_");
        char[] invalid = Path.GetInvalidFileNameChars();
        value = new string(value.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim('.', '_');
        if (value.Length > 64)
            value = value[..64];
        return value.Length == 0 ? "config" : value;
    }

    private void CreateModels(IEnumerable<string> files)
    {
        foreach (string file in files)
        {
            _models.Add(new FileSelectModel
            {
                ConvertDirectoryPath = _selection.GetDestinationFolder(file),
                FilePath = file,
                AutoCorrectFilePath = FindAutoCorrectPath(file),
            });
        }

        UpdatePrimaryAvailability();
    }

    private string FindAutoCorrectPath(string filePath)
    {
        return Autocorrector.FindAutoCorrectPath(filePath, _configItem, _configPath);
    }

    private void StageFileChoice(ConfigImportFileChoice choice)
    {
        var model = _models.FirstOrDefault(m => m.FilePath == choice.OriginalPath);
        if (model == null)
        {
            return;
        }

        _selection.Stage(choice);
        _models.Remove(model);
        UpdatePrimaryAvailability();
    }

    private void UpdatePrimaryAvailability() =>
        IsPrimaryButtonEnabled = _models.All(model => !string.IsNullOrEmpty(model.AutoCorrectFilePath));

    private void RootDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args) =>
        CommitSelections();

    private ILocalizer _localizer = Localizer.Get();
    private async Task ShowDialog(string message)
    {
        try
        {
            var dlg = new MessageDialog(message, _localizer.GetLocalizedString("AutoCorrectError"));
            InitializeWithWindow.Initialize(dlg, WindowNative.GetWindowHandle(await ((App)Application.Current).SafeCreateNewWindow<CreateConfigHelperWindow>()));
            await dlg.ShowAsync();
        }
        catch (Exception exception)
        {
            Logger.Instance.CreateWarningLog(nameof(SelectUsedFilesForConfigContentDialog), exception.ToString());
        }
    }

    private void CommitSelections()
    {
        try
        {
            foreach (FileSelectModel model in _models)
            {
                _selection.Stage(new ConfigImportFileChoice(
                    model.FilePath, model.AutoCorrectFilePath, IsAutomatic: true));
            }

            Files = _selection.Commit();
            Result = CreateConfigResult.Selected;
        }
        catch (Exception ex)
        {
            bool incomplete = ex is ConfigImportIncompleteException;
            Result = incomplete ? CreateConfigResult.ImportIncomplete : CreateConfigResult.Canceled;
            string operation = incomplete ? "AUTOCORRECT_INCOMPLETE" : "AUTOCORRECT";
            // ShowDialog catches and logs its own errors.
            _ = ShowDialog($"{ErrorsHelper.Convertor.GetPrettyErrorCode(operation, ex)}:\n" + ex.Message);
        }
    }
}
