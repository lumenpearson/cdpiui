using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Forms;
using System.Windows.Input;
using CDPIUI.Core;
using CDPIUI.Core.System;
using CDPIUI.Helper.CreateConfigHelper;
using CDPIUI.Shared;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using WinUI3Localizer;
using UserControl = Microsoft.UI.Xaml.Controls.UserControl;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace CDPIUI.Controls;

public sealed partial class FileConfigInspectUserControl : UserControl
{
    public static readonly DependencyProperty ChangeFilePathCommandProperty =
        DependencyProperty.Register(
            nameof(ChangeFilePathCommand),
            typeof(ICommand),
            typeof(FileConfigInspectUserControl),
            new PropertyMetadata(null)
        );

    public ICommand ChangeFilePathCommand
    {
        get => (ICommand)GetValue(ChangeFilePathCommandProperty);
        set => SetValue(ChangeFilePathCommandProperty, value);
    }

    public static readonly DependencyProperty ChangeFilePathCommandParameterProperty =
        DependencyProperty.Register(
            nameof(ChangeFilePathCommandParameter),
            typeof(object),
            typeof(FileConfigInspectUserControl),
            new PropertyMetadata(null)
        );

    public object ChangeFilePathCommandParameter
    {
        get => GetValue(ChangeFilePathCommandParameterProperty);
        set => SetValue(ChangeFilePathCommandParameterProperty, value);
    }
    public FileConfigInspectUserControl()
    {
        InitializeComponent();
    }

    public string ConvertFolderPath
    {
        get { return (string)GetValue(ConvertFolderPathProperty); }
        set { SetValue(ConvertFolderPathProperty, value); }
    }

    public static readonly DependencyProperty ConvertFolderPathProperty =
        DependencyProperty.Register(
            nameof(ConvertFolderPath), typeof(string), typeof(FileConfigInspectUserControl), new PropertyMetadata(string.Empty)
        );

    public string FilePath
    {
        get { return (string)GetValue(FilePathProperty); }
        set { SetValue(FilePathProperty, value); }
    }

    public static readonly DependencyProperty FilePathProperty =
        DependencyProperty.Register(
            nameof(FilePath), typeof(string), typeof(FileConfigInspectUserControl), new PropertyMetadata(string.Empty)
        );

    public string AutoCorrectFilePath
    {
        get { return (string)GetValue(AutoCorrectFilePathProperty); }
        set
        {
            SetValue(AutoCorrectFilePathProperty, value);
            AutoCorrectStackPanel.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            ApplyAutoCorrectButton.IsEnabled = !string.IsNullOrEmpty(value);
        }
    }

    public static readonly DependencyProperty AutoCorrectFilePathProperty =
        DependencyProperty.Register(
            nameof(AutoCorrectFilePath), typeof(string), typeof(FileConfigInspectUserControl), new PropertyMetadata(string.Empty)
        );

    private void Hyperlink_Click(Microsoft.UI.Xaml.Documents.Hyperlink sender, Microsoft.UI.Xaml.Documents.HyperlinkClickEventArgs args)
    {
        ShellHelper.OpenFileInDefaultApp(AutoCorrectFilePath);
    }

    private readonly ILocalizer _localizer = Localizer.Get();

    private void ApplyAutoCorrectButton_Click(object sender, RoutedEventArgs e) =>
        StageFileChoice(AutoCorrectFilePath, isAutomatic: true);

    private void SelectNewFile_Click(object sender, RoutedEventArgs e)
    {
        using OpenFileDialog openFileDialog = new();
        openFileDialog.Title = _localizer.GetLocalizedString("FileDialogChooseFileTitle");
        openFileDialog.InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        openFileDialog.FilterIndex = 0;

        string extension = Path.GetExtension(FilePath);
        openFileDialog.Filter = string.Equals(extension, ".txt", StringComparison.OrdinalIgnoreCase) ? "TXT files (*.txt)|*.txt" :
            string.Equals(extension, ".bin", StringComparison.OrdinalIgnoreCase) ? "BIN files (*.bin)|*.bin" : "All files (*.*)|*.*";
        openFileDialog.RestoreDirectory = true;

        if (openFileDialog.ShowDialog() == DialogResult.OK)
        {
            StageFileChoice(openFileDialog.FileName, isAutomatic: false);
        }
    }

    private void StageFileChoice(string sourcePath, bool isAutomatic)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        var choice = new ConfigImportFileChoice(FilePath, sourcePath, isAutomatic);
        ChangeFilePathCommandParameter = choice;
        if (ChangeFilePathCommand?.CanExecute(choice) == true)
        {
            ChangeFilePathCommand.Execute(choice);
        }
    }
}
