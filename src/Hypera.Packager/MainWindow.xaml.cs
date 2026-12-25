using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Hypera.Configuration;
using Hypera.Data;
using Microsoft.Win32;

namespace Hypera.Packager;

public partial class MainWindow : Window
{
    private readonly PackagerLaunchOptions _launchOptions;
    private string _currentLanguage;
    private string _currentStatusKey = "StatusReady";
    private string? _currentProgressStageKey;
    private PackResult? _lastResult;
    private bool _isPacking;
    private bool _updatingOutputInternally;
    private bool _outputPathManuallyEdited;
    private bool _isCopyFeedbackActive;
    private bool _suppressOverrideEvents;
    private CompilerOptionsOverride? _baseCompilerOptionsOverride;

    public MainWindow(PackagerLaunchOptions launchOptions)
    {
        ArgumentNullException.ThrowIfNull(launchOptions);
        _launchOptions = launchOptions;
        _currentLanguage = PackagerStrings.NormalizeLanguage(launchOptions.LanguageCode);

        InitializeComponent();

        VersionBadgeText.Text = $"v{Program.GetVersionString()}";
        ApplyInitialLaunchOptions();
        SyncLanguageRadioButtons();
        ApplyLocalization();
    }

    private void ApplyInitialLaunchOptions()
    {
        _suppressOverrideEvents = true;
        try
        {
            _baseCompilerOptionsOverride = _launchOptions.CompilerOptionsOverride;
            CompilerOptionsOverride? o = _baseCompilerOptionsOverride;

            CompiledOnlyCheckBox.IsChecked = _launchOptions.CompiledOnly;
            CompressCheckBox.IsChecked = _launchOptions.Compress;
            IncludeDotDirsCheckBox.IsChecked = _launchOptions.IncludeDotDirectories || (o?.IncludeDotDirectories == true);
            IncludePluginsCheckBox.IsChecked = _launchOptions.IncludePlugins;

            RandomModeComboBox.SelectedIndex = _launchOptions.RandomMode switch
            {
                RandomModeOverride.OldSfmt => 1,
                RandomModeOverride.NewRandom => 2,
                _ => o?.UseNewRandom switch
                {
                    false => 1,
                    true => 2,
                    null => 0,
                },
            };

            OptimizationProfileComboBox.SelectedIndex = o?.OptimizationProfile switch
            {
                BytecodeOptimizationProfile.DebugUnoptimized => 0,
                BytecodeOptimizationProfile.Release => 2,
                _ => 1,
            };

            SetTriStateBoolIndex(SkiaRealProfileComboBox, o?.SkiaRealNumericProfile);
            ReduceArgOnLoadComboBox.SelectedIndex = o?.ReduceArgumentOnLoad switch
            {
                ReduceArgumentOnLoadFlag.NO => 1,
                ReduceArgumentOnLoadFlag.ONCE => 2,
                ReduceArgumentOnLoadFlag.YES => 3,
                _ => 0,
            };
            FunctionNotFoundComboBox.SelectedIndex = o?.FunctionNotFoundWarning switch
            {
                DisplayWarningFlag.IGNORE => 1,
                DisplayWarningFlag.LATER => 2,
                DisplayWarningFlag.ONCE => 3,
                DisplayWarningFlag.DISPLAY => 4,
                _ => 0,
            };

            SetTriStateBoolIndex(CompatiErrorLineComboBox, o?.CompatiErrorLine);
            SetTriStateBoolIndex(IgnoreUncalledFunctionComboBox, o?.IgnoreUncalledFunction);
            SetTriStateBoolIndex(AllowFunctionOverloadingComboBox, o?.AllowFunctionOverloading);
            SetTriStateBoolIndex(CompatiFuncArgOptionalComboBox, o?.CompatiFuncArgOptional);
            SetTriStateBoolIndex(CompatiFuncArgAutoConvertComboBox, o?.CompatiFuncArgAutoConvert);
            SetTriStateBoolIndex(CompatiCallEventComboBox, o?.CompatiCallEvent);
            SetTriStateBoolIndex(UseErdComboBox, o?.UseERD);
            SetTriStateBoolIndex(UseScopedVarComboBox, o?.UseScopedVariableInstruction);
            SetTriStateBoolIndex(UseButtonFocusBgComboBox, o?.UseButtonFocusBackgroundColor);
            SetTriStateBoolIndex(IgnoreCaseComboBox, o?.IgnoreCase);
            SifBlankLineComboBox.SelectedIndex = o?.SifBlankLineBehavior switch
            {
                SifBlankLineBehavior.EmueraStandard => 1,
                SifBlankLineBehavior.EramakerBlankLineConsumesCondition => 2,
                _ => 0,
            };
            SetTriStateBoolIndex(CompactInstructionsComboBox, o?.CompactInstructions);
            SetTriStateBoolIndex(StripDebugStatementsComboBox, o?.StripDebugStatements);
            SetTriStateBoolIndex(AdceElideBoundsChecksComboBox, o?.AdceElideBoundsChecks);
            SetTriStateBoolIndex(ForceDiscardDeadArgParamsComboBox, o?.ForceDiscardDeadArgParams);

            if (_launchOptions.ExcludePaths is { Count: > 0 } excludes)
            {
                ExcludesTextBox.Text = string.Join("; ", excludes);
            }

            if (!string.IsNullOrWhiteSpace(_launchOptions.InitialSourceDirectory))
            {
                SourceDirTextBox.Text = _launchOptions.InitialSourceDirectory;
            }

            if (!string.IsNullOrWhiteSpace(_launchOptions.InitialOutputHepPath))
            {
                _updatingOutputInternally = true;
                OutputPathTextBox.Text = _launchOptions.InitialOutputHepPath;
                _updatingOutputInternally = false;
            }

            UpdateExcludesPlaceholderVisibility();
        }
        finally
        {
            _suppressOverrideEvents = false;
        }
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_launchOptions.AutoStartPack && !string.IsNullOrWhiteSpace(_launchOptions.InitialSourceDirectory))
        {
            _currentStatusKey = "StatusAutoStart";
            UpdateStatusDisplay();
            await StartPackAsync();
        }
    }

    private void SyncLanguageRadioButtons()
    {
        LangJaRadio.IsChecked = _currentLanguage == "ja";
        LangZhRadio.IsChecked = _currentLanguage == "zh-CN";
        LangEnRadio.IsChecked = _currentLanguage == "en";
    }

    private void LanguageRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string langCode } || !IsLoaded)
        {
            return;
        }

        string normalized = PackagerStrings.NormalizeLanguage(langCode);
        if (string.Equals(_currentLanguage, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _currentLanguage = normalized;
        ApplyLocalization();
    }

    private void ApplyLocalization()
    {
        string lang = _currentLanguage;

        Title = PackagerStrings.Get(lang, "WindowTitle");
        AppTitleText.Text = PackagerStrings.Get(lang, "AppTitle");
        AppSubtitleText.Text = PackagerStrings.Get(lang, "AppSubtitle");
        LanguageLabelText.Text = PackagerStrings.Get(lang, "LanguageLabel");

        DropZoneTitleText.Text = PackagerStrings.Get(lang, "DropZoneTitle");
        DropZoneSubtitleText.Text = PackagerStrings.Get(lang, "DropZoneSubtitle");

        SourceDirLabelText.Text = PackagerStrings.Get(lang, "SourceDirLabel");
        SourceDirTextBox.ToolTip = PackagerStrings.Get(lang, "SourceDirTooltip");
        OutputPathLabelText.Text = PackagerStrings.Get(lang, "OutputPathLabel");
        OutputPathTextBox.ToolTip = PackagerStrings.Get(lang, "OutputPathTooltip");
        BrowseButton.Content = PackagerStrings.Get(lang, "BrowseButton");
        BrowseButton.ToolTip = PackagerStrings.Get(lang, "BrowseButtonTooltip");
        SaveAsButton.Content = PackagerStrings.Get(lang, "SaveAsButton");
        SaveAsButton.ToolTip = PackagerStrings.Get(lang, "SaveAsButtonTooltip");

        OptionsTitleText.Text = PackagerStrings.Get(lang, "OptionsTitle");
        CompiledOnlyCheckBox.Content = PackagerStrings.Get(lang, "CompiledOnlyLabel");
        CompiledOnlyCheckBox.ToolTip = PackagerStrings.Get(lang, "CompiledOnlyTooltip");
        CompressCheckBox.Content = PackagerStrings.Get(lang, "CompressLabel");
        CompressCheckBox.ToolTip = PackagerStrings.Get(lang, "CompressTooltip");
        IncludeDotDirsCheckBox.Content = PackagerStrings.Get(lang, "IncludeDotDirsLabel");
        IncludeDotDirsCheckBox.ToolTip = PackagerStrings.Get(lang, "IncludeDotDirsTooltip");
        IncludePluginsCheckBox.Content = PackagerStrings.Get(lang, "IncludePluginsLabel");
        IncludePluginsCheckBox.ToolTip = PackagerStrings.Get(lang, "IncludePluginsTooltip");
        OptimizationProfileLabelText.Text = PackagerStrings.Get(lang, "OptimizationProfileLabel");
        OptimizationProfileComboBox.ToolTip = PackagerStrings.Get(lang, "OptimizationProfileTooltip");
        OptProfileDebugUnoptimizedItem.Content = PackagerStrings.Get(lang, "OptimizationProfileDebugUnoptimized");
        OptProfileDebugOptimizedItem.Content = PackagerStrings.Get(lang, "OptimizationProfileDebugOptimized");
        OptProfileReleaseItem.Content = PackagerStrings.Get(lang, "OptimizationProfileRelease");
        RandomModeLabelText.Text = PackagerStrings.Get(lang, "RandomModeLabel");
        RandomModeComboBox.ToolTip = PackagerStrings.Get(lang, "RandomModeTooltip");
        RandomFollowItem.Content = PackagerStrings.Get(lang, "RandomModeFollow");
        RandomOldSfmtItem.Content = PackagerStrings.Get(lang, "RandomModeOldSfmt");
        RandomNewItem.Content = PackagerStrings.Get(lang, "RandomModeNewRandom");

        SkiaRealProfileLabelText.Text = PackagerStrings.Get(lang, "SkiaRealProfileLabel");
        SkiaRealProfileComboBox.ToolTip = PackagerStrings.Get(lang, "SkiaRealProfileTooltip");
        LocalizeTriStateBoolComboBox(SkiaRealProfileComboBox, lang);

        ReduceArgOnLoadLabelText.Text = PackagerStrings.Get(lang, "ReduceArgOnLoadLabel");
        ReduceArgOnLoadComboBox.ToolTip = PackagerStrings.Get(lang, "ReduceArgOnLoadTooltip");
        ReduceArgFollowItem.Content = PackagerStrings.Get(lang, "CompilerFollowGame");
        ReduceArgNoItem.Content = PackagerStrings.Get(lang, "ReduceArgOnLoadNo");
        ReduceArgOnceItem.Content = PackagerStrings.Get(lang, "ReduceArgOnLoadOnce");
        ReduceArgYesItem.Content = PackagerStrings.Get(lang, "ReduceArgOnLoadYes");

        FunctionNotFoundLabelText.Text = PackagerStrings.Get(lang, "FunctionNotFoundLabel");
        FunctionNotFoundComboBox.ToolTip = PackagerStrings.Get(lang, "FunctionNotFoundTooltip");
        FnNotFoundFollowItem.Content = PackagerStrings.Get(lang, "CompilerFollowGame");
        FnNotFoundIgnoreItem.Content = PackagerStrings.Get(lang, "FunctionNotFoundIgnore");
        FnNotFoundLaterItem.Content = PackagerStrings.Get(lang, "FunctionNotFoundLater");
        FnNotFoundOnceItem.Content = PackagerStrings.Get(lang, "FunctionNotFoundOnce");
        FnNotFoundDisplayItem.Content = PackagerStrings.Get(lang, "FunctionNotFoundDisplay");

        OptCompatiErrorLineLabelText.Text = PackagerStrings.Get(lang, "OptCompatiErrorLineLabel");
        LocalizeTriStateBoolComboBox(CompatiErrorLineComboBox, lang);
        OptIgnoreUncalledFunctionLabelText.Text = PackagerStrings.Get(lang, "OptIgnoreUncalledFunctionLabel");
        LocalizeTriStateBoolComboBox(IgnoreUncalledFunctionComboBox, lang);
        OptAllowFunctionOverloadingLabelText.Text = PackagerStrings.Get(lang, "OptAllowFunctionOverloadingLabel");
        LocalizeTriStateBoolComboBox(AllowFunctionOverloadingComboBox, lang);
        OptCompatiFuncArgOptionalLabelText.Text = PackagerStrings.Get(lang, "OptCompatiFuncArgOptionalLabel");
        LocalizeTriStateBoolComboBox(CompatiFuncArgOptionalComboBox, lang);
        OptCompatiFuncArgAutoConvertLabelText.Text = PackagerStrings.Get(lang, "OptCompatiFuncArgAutoConvertLabel");
        LocalizeTriStateBoolComboBox(CompatiFuncArgAutoConvertComboBox, lang);
        OptCompatiCallEventLabelText.Text = PackagerStrings.Get(lang, "OptCompatiCallEventLabel");
        LocalizeTriStateBoolComboBox(CompatiCallEventComboBox, lang);
        OptUseErdLabelText.Text = PackagerStrings.Get(lang, "OptUseErdLabel");
        LocalizeTriStateBoolComboBox(UseErdComboBox, lang);
        OptUseScopedVarLabelText.Text = PackagerStrings.Get(lang, "OptUseScopedVarLabel");
        LocalizeTriStateBoolComboBox(UseScopedVarComboBox, lang);
        OptUseButtonFocusBgLabelText.Text = PackagerStrings.Get(lang, "OptUseButtonFocusBgLabel");
        LocalizeTriStateBoolComboBox(UseButtonFocusBgComboBox, lang);
        OptIgnoreCaseLabelText.Text = PackagerStrings.Get(lang, "OptIgnoreCaseLabel");
        LocalizeTriStateBoolComboBox(IgnoreCaseComboBox, lang);

        OptSifBlankLineLabelText.Text = PackagerStrings.Get(lang, "OptSifBlankLineLabel");
        SifFollowItem.Content = PackagerStrings.Get(lang, "CompilerFollowGame");
        SifStandardItem.Content = PackagerStrings.Get(lang, "OptSifBlankLineStandard");
        SifEramakerItem.Content = PackagerStrings.Get(lang, "OptSifBlankLineEramaker");

        OptCompactInstructionsLabelText.Text = PackagerStrings.Get(lang, "OptCompactInstructionsLabel");
        CompactInstructionsComboBox.ToolTip = PackagerStrings.Get(lang, "OptCompactInstructionsTooltip");
        CompactInstructionsAutoItem.Content = PackagerStrings.Get(lang, "CompilerAuto");
        CompactInstructionsOnItem.Content = PackagerStrings.Get(lang, "CompilerEnabled");
        CompactInstructionsOffItem.Content = PackagerStrings.Get(lang, "CompilerDisabled");

        OptStripDebugStatementsLabelText.Text = PackagerStrings.Get(lang, "OptStripDebugStatementsLabel");
        StripDebugStatementsComboBox.ToolTip = PackagerStrings.Get(lang, "OptStripDebugStatementsTooltip");
        LocalizeTriStateBoolComboBox(StripDebugStatementsComboBox, lang);

        OptAdceElideBoundsChecksLabelText.Text = PackagerStrings.Get(lang, "OptAdceElideBoundsChecksLabel");
        AdceElideBoundsChecksComboBox.ToolTip = PackagerStrings.Get(lang, "OptAdceElideBoundsChecksTooltip");
        LocalizeTriStateBoolComboBox(AdceElideBoundsChecksComboBox, lang);

        OptForceDiscardDeadArgParamsLabelText.Text = PackagerStrings.Get(lang, "OptForceDiscardDeadArgParamsLabel");
        ForceDiscardDeadArgParamsComboBox.ToolTip = PackagerStrings.Get(lang, "OptForceDiscardDeadArgParamsTooltip");
        LocalizeTriStateBoolComboBox(ForceDiscardDeadArgParamsComboBox, lang);

        ResetCompilerOverridesButton.Content = PackagerStrings.Get(lang, "ResetCompilerOverridesButton");
        ResetCompilerOverridesButton.ToolTip = PackagerStrings.Get(lang, "ResetCompilerOverridesTooltip");
        UpdateAdvancedCompilerHeader();

        ExcludesLabelText.Text = PackagerStrings.Get(lang, "ExcludesLabel");
        ExcludesTextBox.ToolTip = PackagerStrings.Get(lang, "ExcludesTooltip");
        ExcludesPlaceholderText.Text = PackagerStrings.Get(lang, "ExcludesPlaceholder");

        PackButton.Content = _isPacking
            ? PackagerStrings.Get(lang, "PackingButton")
            : PackagerStrings.Get(lang, "PackButton");
        PackButton.ToolTip = PackagerStrings.Get(lang, "PackButtonTooltip");
        OpenOutputButton.Content = PackagerStrings.Get(lang, "OpenOutputButton");
        OpenOutputButton.ToolTip = PackagerStrings.Get(lang, "OpenOutputButtonTooltip");
        CopyDetailsButton.Content = _isCopyFeedbackActive
            ? PackagerStrings.Get(lang, "CopiedButton")
            : PackagerStrings.Get(lang, "CopyDetailsButton");
        CopyDetailsButton.ToolTip = PackagerStrings.Get(lang, "CopyDetailsButtonTooltip");
        SaveLogButton.Content = PackagerStrings.Get(lang, "SaveLogButton");
        SaveLogButton.ToolTip = PackagerStrings.Get(lang, "SaveLogButtonTooltip");

        LogHeaderText.Text = PackagerStrings.Get(lang, "LogHeader");

        if (_lastResult is not null && !_isPacking)
        {
            LogTextBox.Text = DiagnosticFormatter.FormatResult(_lastResult, lang);
        }

        UpdateStatusDisplay();
    }

    private void UpdateStatusDisplay()
    {
        string lang = _currentLanguage;
        if (_isPacking && !string.IsNullOrEmpty(_currentProgressStageKey))
        {
            StatusTextBlock.Text = PackagerStrings.Get(lang, _currentProgressStageKey);
            StatusDot.Fill = (Brush)FindResource("BorderAccentBrush");
            return;
        }

        if (_lastResult is not null)
        {
            StatusTextBlock.Text = DiagnosticFormatter.FormatStatusLine(_lastResult, lang);
            StatusDot.Fill = (Brush)FindResource(_lastResult.Success ? "StatusSuccessBrush" : "StatusErrorBrush");
            return;
        }

        StatusTextBlock.Text = PackagerStrings.Get(lang, _currentStatusKey);
        StatusDot.Fill = (Brush)FindResource("TextMutedBrush");
    }

    private void Window_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (_isPacking)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        string? folder = TryExtractDroppedDirectory(e.Data);
        if (folder is not null)
        {
            e.Effects = DragDropEffects.Copy;
            SetDropHighlight(active: true);
        }
        else
        {
            e.Effects = DragDropEffects.None;
            SetDropHighlight(active: false);
        }

        e.Handled = true;
    }

    private void Window_PreviewDragLeave(object sender, DragEventArgs e)
    {
        SetDropHighlight(active: false);
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        SetDropHighlight(active: false);
        if (_isPacking)
        {
            return;
        }

        string? folder = TryExtractDroppedDirectory(e.Data);
        if (folder is null)
        {
            return;
        }

        SetSourceDirectoryAndDefaultOutput(folder);
        e.Handled = true;
    }

    private void SetDropHighlight(bool active)
    {
        if (active)
        {
            DropZoneBorder.BorderBrush = (Brush)FindResource("BorderAccentBrush");
            DropZoneBorder.Background = new SolidColorBrush(Color.FromRgb(26, 38, 61));
            DropZoneTitleText.Text = PackagerStrings.Get(_currentLanguage, "DropZoneActive");
        }
        else
        {
            DropZoneBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            DropZoneBorder.Background = new SolidColorBrush(Color.FromRgb(21, 25, 35));
            DropZoneTitleText.Text = PackagerStrings.Get(_currentLanguage, "DropZoneTitle");
        }
    }

    private static string? TryExtractDroppedDirectory(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop))
        {
            return null;
        }

        if (data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            return null;
        }

        foreach (string path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private void SetSourceDirectoryAndDefaultOutput(string directory)
    {
        _outputPathManuallyEdited = false;
        SourceDirTextBox.Text = directory;
        UpdateDefaultOutputFromSource(directory);
    }

    private void UpdateDefaultOutputFromSource(string sourceDir)
    {
        if (_outputPathManuallyEdited)
        {
            return;
        }

        string defaultOut = PackagerPathHelper.GetDefaultOutputHepPath(sourceDir);
        _updatingOutputInternally = true;
        OutputPathTextBox.Text = defaultOut;
        _updatingOutputInternally = false;
    }

    private void SourceDirTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        UpdateDefaultOutputFromSource(SourceDirTextBox.Text);
    }

    private void OutputPathTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _updatingOutputInternally)
        {
            return;
        }

        _outputPathManuallyEdited = !string.IsNullOrWhiteSpace(OutputPathTextBox.Text);
    }

    private void ExcludesTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateExcludesPlaceholderVisibility();
    }

    private void UpdateExcludesPlaceholderVisibility()
    {
        ExcludesPlaceholderText.Visibility = string.IsNullOrEmpty(ExcludesTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void LogTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        bool hasLog = !string.IsNullOrWhiteSpace(LogTextBox.Text);
        CopyDetailsButton.IsEnabled = hasLog;
        SaveLogButton.IsEnabled = hasLog;
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = PackagerStrings.Get(_currentLanguage, "BrowseFolderTitle"),
            Multiselect = false,
        };

        if (!string.IsNullOrWhiteSpace(SourceDirTextBox.Text) && Directory.Exists(SourceDirTextBox.Text))
        {
            dialog.InitialDirectory = SourceDirTextBox.Text;
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            SetSourceDirectoryAndDefaultOutput(dialog.FolderName);
        }
    }

    private void SaveAsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = PackagerStrings.Get(_currentLanguage, "SaveHepTitle"),
            Filter = PackagerStrings.Get(_currentLanguage, "SaveHepFilter"),
            DefaultExt = ".hep",
            AddExtension = true,
        };

        string currentOut = OutputPathTextBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(currentOut))
        {
            try
            {
                string? dir = Path.GetDirectoryName(currentOut);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    dialog.InitialDirectory = dir;
                }

                dialog.FileName = Path.GetFileName(currentOut);
            }
            catch
            {
                // Ignore malformed user path.
            }
        }

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            _updatingOutputInternally = true;
            OutputPathTextBox.Text = dialog.FileName;
            _updatingOutputInternally = false;
            _outputPathManuallyEdited = true;
        }
    }

    private async void PackButton_Click(object sender, RoutedEventArgs e)
    {
        await StartPackAsync();
    }

    private async Task StartPackAsync()
    {
        if (_isPacking)
        {
            return;
        }

        RandomModeOverride randomMode = RandomModeComboBox.SelectedIndex switch
        {
            1 => RandomModeOverride.OldSfmt,
            2 => RandomModeOverride.NewRandom,
            _ => RandomModeOverride.FollowSettingJson,
        };

        var request = new PackRequest(
            SourceDirectory: SourceDirTextBox.Text,
            OutputHepPath: OutputPathTextBox.Text,
            CompiledOnly: CompiledOnlyCheckBox.IsChecked == true,
            Compress: CompressCheckBox.IsChecked == true,
            RandomMode: randomMode,
            ExcludePaths: PackagerPathHelper.ParseExcludePaths(ExcludesTextBox.Text),
            IncludeDotDirectories: IncludeDotDirsCheckBox.IsChecked == true,
            CompilerOptionsOverride: BuildCompilerOptionsOverride(),
            IncludePlugins: IncludePluginsCheckBox.IsChecked == true);

        SetPackingState(true);
        _lastResult = null;
        LogTextBox.Clear();
        _currentProgressStageKey = "StageLoadingConfig";
        UpdateStatusDisplay();

        var progress = new Progress<PackProgress>(p =>
        {
            _currentProgressStageKey = p.StageKey;
            UpdateStatusDisplay();
        });

        try
        {
            PackResult result = await Task.Run(() => PackagerService.ExecutePack(request, progress));
            _lastResult = result;
            LogTextBox.Text = DiagnosticFormatter.FormatResult(result, _currentLanguage);

            PackProgressBar.IsIndeterminate = false;
            PackProgressBar.Value = 100;
            PackProgressBar.Foreground = (Brush)FindResource(result.Success ? "StatusSuccessBrush" : "StatusErrorBrush");

            OpenOutputButton.IsEnabled = result.Success && File.Exists(result.OutputHepPath);
        }
        finally
        {
            SetPackingState(false);
            _currentProgressStageKey = null;
            UpdateStatusDisplay();
        }
    }

    private void SetPackingState(bool packing)
    {
        _isPacking = packing;
        PackButton.IsEnabled = !packing;
        PackButton.Content = PackagerStrings.Get(_currentLanguage, packing ? "PackingButton" : "PackButton");
        SourceDirTextBox.IsEnabled = !packing;
        OutputPathTextBox.IsEnabled = !packing;
        BrowseButton.IsEnabled = !packing;
        SaveAsButton.IsEnabled = !packing;
        CompiledOnlyCheckBox.IsEnabled = !packing;
        CompressCheckBox.IsEnabled = !packing;
        IncludeDotDirsCheckBox.IsEnabled = !packing;
        IncludePluginsCheckBox.IsEnabled = !packing;
        OptimizationProfileComboBox.IsEnabled = !packing;
        RandomModeComboBox.IsEnabled = !packing;
        SkiaRealProfileComboBox.IsEnabled = !packing;
        ReduceArgOnLoadComboBox.IsEnabled = !packing;
        FunctionNotFoundComboBox.IsEnabled = !packing;
        AdvancedCompilerExpander.IsEnabled = !packing;
        CompatiErrorLineComboBox.IsEnabled = !packing;
        IgnoreUncalledFunctionComboBox.IsEnabled = !packing;
        AllowFunctionOverloadingComboBox.IsEnabled = !packing;
        CompatiFuncArgOptionalComboBox.IsEnabled = !packing;
        CompatiFuncArgAutoConvertComboBox.IsEnabled = !packing;
        CompatiCallEventComboBox.IsEnabled = !packing;
        UseErdComboBox.IsEnabled = !packing;
        UseScopedVarComboBox.IsEnabled = !packing;
        UseButtonFocusBgComboBox.IsEnabled = !packing;
        IgnoreCaseComboBox.IsEnabled = !packing;
        SifBlankLineComboBox.IsEnabled = !packing;
        CompactInstructionsComboBox.IsEnabled = !packing;
        StripDebugStatementsComboBox.IsEnabled = !packing;
        AdceElideBoundsChecksComboBox.IsEnabled = !packing;
        ForceDiscardDeadArgParamsComboBox.IsEnabled = !packing;
        ResetCompilerOverridesButton.IsEnabled = !packing;
        ExcludesTextBox.IsEnabled = !packing;

        if (packing)
        {
            OpenOutputButton.IsEnabled = false;
            PackProgressBar.IsIndeterminate = true;
            PackProgressBar.Foreground = (Brush)FindResource("AccentPrimaryBrush");
        }
    }

    private void CompilerOverrideComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _suppressOverrideEvents)
        {
            return;
        }

        UpdateAdvancedCompilerHeader();
    }

    private void ResetCompilerOverridesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isPacking)
        {
            return;
        }

        _suppressOverrideEvents = true;
        try
        {
            _baseCompilerOptionsOverride = null;
            IncludeDotDirsCheckBox.IsChecked = false;
            OptimizationProfileComboBox.SelectedIndex = 1;
            RandomModeComboBox.SelectedIndex = 0;
            SkiaRealProfileComboBox.SelectedIndex = 0;
            ReduceArgOnLoadComboBox.SelectedIndex = 0;
            FunctionNotFoundComboBox.SelectedIndex = 0;
            CompatiErrorLineComboBox.SelectedIndex = 0;
            IgnoreUncalledFunctionComboBox.SelectedIndex = 0;
            AllowFunctionOverloadingComboBox.SelectedIndex = 0;
            CompatiFuncArgOptionalComboBox.SelectedIndex = 0;
            CompatiFuncArgAutoConvertComboBox.SelectedIndex = 0;
            CompatiCallEventComboBox.SelectedIndex = 0;
            UseErdComboBox.SelectedIndex = 0;
            UseScopedVarComboBox.SelectedIndex = 0;
            UseButtonFocusBgComboBox.SelectedIndex = 0;
            IgnoreCaseComboBox.SelectedIndex = 0;
            SifBlankLineComboBox.SelectedIndex = 0;
            CompactInstructionsComboBox.SelectedIndex = 0;
            StripDebugStatementsComboBox.SelectedIndex = 0;
            AdceElideBoundsChecksComboBox.SelectedIndex = 0;
            ForceDiscardDeadArgParamsComboBox.SelectedIndex = 0;
        }
        finally
        {
            _suppressOverrideEvents = false;
        }

        UpdateAdvancedCompilerHeader();
    }

    private CompilerOptionsOverride? BuildCompilerOptionsOverride()
    {
        CompilerOptionsOverride baseObj = _baseCompilerOptionsOverride ?? new CompilerOptionsOverride();
        CompilerOptionsOverride combined = baseObj with
        {
            UseNewRandom = RandomModeComboBox.SelectedIndex switch
            {
                1 => false,
                2 => true,
                _ => null,
            },
            IncludeDotDirectories = IncludeDotDirsCheckBox.IsChecked == true ? true : null,
            SkiaRealNumericProfile = GetTriStateBoolValue(SkiaRealProfileComboBox),
            ReduceArgumentOnLoad = ReduceArgOnLoadComboBox.SelectedIndex switch
            {
                1 => ReduceArgumentOnLoadFlag.NO,
                2 => ReduceArgumentOnLoadFlag.ONCE,
                3 => ReduceArgumentOnLoadFlag.YES,
                _ => null,
            },
            FunctionNotFoundWarning = FunctionNotFoundComboBox.SelectedIndex switch
            {
                1 => DisplayWarningFlag.IGNORE,
                2 => DisplayWarningFlag.LATER,
                3 => DisplayWarningFlag.ONCE,
                4 => DisplayWarningFlag.DISPLAY,
                _ => null,
            },
            CompatiErrorLine = GetTriStateBoolValue(CompatiErrorLineComboBox),
            IgnoreUncalledFunction = GetTriStateBoolValue(IgnoreUncalledFunctionComboBox),
            AllowFunctionOverloading = GetTriStateBoolValue(AllowFunctionOverloadingComboBox),
            CompatiFuncArgOptional = GetTriStateBoolValue(CompatiFuncArgOptionalComboBox),
            CompatiFuncArgAutoConvert = GetTriStateBoolValue(CompatiFuncArgAutoConvertComboBox),
            CompatiCallEvent = GetTriStateBoolValue(CompatiCallEventComboBox),
            UseERD = GetTriStateBoolValue(UseErdComboBox),
            UseScopedVariableInstruction = GetTriStateBoolValue(UseScopedVarComboBox),
            UseButtonFocusBackgroundColor = GetTriStateBoolValue(UseButtonFocusBgComboBox),
            IgnoreCase = GetTriStateBoolValue(IgnoreCaseComboBox),
            SifBlankLineBehavior = SifBlankLineComboBox.SelectedIndex switch
            {
                1 => SifBlankLineBehavior.EmueraStandard,
                2 => SifBlankLineBehavior.EramakerBlankLineConsumesCondition,
                _ => null,
            },
            OptimizationProfile = OptimizationProfileComboBox.SelectedIndex switch
            {
                0 => BytecodeOptimizationProfile.DebugUnoptimized,
                2 => BytecodeOptimizationProfile.Release,
                _ => _baseCompilerOptionsOverride?.OptimizationProfile == BytecodeOptimizationProfile.DebugOptimized
                    ? BytecodeOptimizationProfile.DebugOptimized
                    : null,
            },
            CompactInstructions = GetTriStateBoolValue(CompactInstructionsComboBox),
            StripDebugStatements = GetTriStateBoolValue(StripDebugStatementsComboBox),
            AdceElideBoundsChecks = GetTriStateBoolValue(AdceElideBoundsChecksComboBox),
            ForceDiscardDeadArgParams = GetTriStateBoolValue(ForceDiscardDeadArgParamsComboBox),
        };

        return combined.HasAnyOverride ? combined : null;
    }

    private void UpdateAdvancedCompilerHeader()
    {
        int count = 0;
        if (GetTriStateBoolValue(CompatiErrorLineComboBox).HasValue) count++;
        if (GetTriStateBoolValue(IgnoreUncalledFunctionComboBox).HasValue) count++;
        if (GetTriStateBoolValue(AllowFunctionOverloadingComboBox).HasValue) count++;
        if (GetTriStateBoolValue(CompatiFuncArgOptionalComboBox).HasValue) count++;
        if (GetTriStateBoolValue(CompatiFuncArgAutoConvertComboBox).HasValue) count++;
        if (GetTriStateBoolValue(CompatiCallEventComboBox).HasValue) count++;
        if (GetTriStateBoolValue(UseErdComboBox).HasValue) count++;
        if (GetTriStateBoolValue(UseScopedVarComboBox).HasValue) count++;
        if (GetTriStateBoolValue(UseButtonFocusBgComboBox).HasValue) count++;
        if (GetTriStateBoolValue(IgnoreCaseComboBox).HasValue) count++;
        if (SifBlankLineComboBox.SelectedIndex > 0) count++;
        if (GetTriStateBoolValue(CompactInstructionsComboBox).HasValue) count++;
        if (GetTriStateBoolValue(StripDebugStatementsComboBox).HasValue) count++;
        if (GetTriStateBoolValue(AdceElideBoundsChecksComboBox).HasValue) count++;
        if (GetTriStateBoolValue(ForceDiscardDeadArgParamsComboBox).HasValue) count++;

        AdvancedCompilerExpander.Header = count > 0
            ? PackagerStrings.Format(_currentLanguage, "AdvancedCompilerHeaderCount", count)
            : PackagerStrings.Get(_currentLanguage, "AdvancedCompilerHeader");
    }

    private static void LocalizeTriStateBoolComboBox(ComboBox box, string lang)
    {
        if (box.Items.Count < 3)
        {
            return;
        }

        if (box.Items[0] is ComboBoxItem follow) follow.Content = PackagerStrings.Get(lang, "CompilerFollowGame");
        if (box.Items[1] is ComboBoxItem enabled) enabled.Content = PackagerStrings.Get(lang, "CompilerEnabled");
        if (box.Items[2] is ComboBoxItem disabled) disabled.Content = PackagerStrings.Get(lang, "CompilerDisabled");
    }

    private static void SetTriStateBoolIndex(ComboBox box, bool? value)
    {
        box.SelectedIndex = value switch
        {
            true => 1,
            false => 2,
            null => 0,
        };
    }

    private static bool? GetTriStateBoolValue(ComboBox box) => box.SelectedIndex switch
    {
        1 => true,
        2 => false,
        _ => null,
    };

    private void OpenOutputButton_Click(object sender, RoutedEventArgs e)
    {
        string targetPath = _lastResult?.Success == true
            ? _lastResult.OutputHepPath
            : OutputPathTextBox.Text.Trim();

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return;
        }

        try
        {
            string fullPath = Path.GetFullPath(targetPath);
            if (File.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
                {
                    UseShellExecute = true,
                });
                return;
            }

            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
                {
                    UseShellExecute = true,
                });
            }
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = PackagerStrings.Format(_currentLanguage, "StatusError", ex.Message);
            StatusDot.Fill = (Brush)FindResource("StatusErrorBrush");
        }
    }

    private async void CopyDetailsButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LogTextBox.Text))
        {
            return;
        }

        try
        {
            Clipboard.SetText(LogTextBox.Text);
            _isCopyFeedbackActive = true;
            CopyDetailsButton.Content = PackagerStrings.Get(_currentLanguage, "CopiedButton");
            await Task.Delay(1500);
            _isCopyFeedbackActive = false;
            CopyDetailsButton.Content = PackagerStrings.Get(_currentLanguage, "CopyDetailsButton");
        }
        catch
        {
            _isCopyFeedbackActive = false;
        }
    }

    private void SaveLogButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(LogTextBox.Text))
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = PackagerStrings.Get(_currentLanguage, "SaveLogTitle"),
            Filter = PackagerStrings.Get(_currentLanguage, "SaveLogFilter"),
            DefaultExt = ".log",
            AddExtension = true,
            FileName = "hypera-packager.log",
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
        {
            try
            {
                File.WriteAllText(dialog.FileName, LogTextBox.Text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                StatusTextBlock.Text = PackagerStrings.Format(_currentLanguage, "LogSavedStatus", dialog.FileName);
                StatusDot.Fill = (Brush)FindResource("StatusSuccessBrush");
            }
            catch (Exception ex)
            {
                StatusTextBlock.Text = PackagerStrings.Format(_currentLanguage, "StatusError", ex.Message);
                StatusDot.Fill = (Brush)FindResource("StatusErrorBrush");
            }
        }
    }
}
