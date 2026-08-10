using System.Windows;
using System.IO;
using System.Net.Http;
using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using PartReuse.Core;
using PartReuse.Infrastructure;
using PartReuse.SolidWorks;

namespace PartReuse.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly WindowsFileLocationService _fileLocationService = new();
    private Point _matchDragStart;
    private int _matchDragAnchorIndex = -1;
    private bool _isMatchDragSelecting;
    private bool _syncingMatchGridSelection;
    private bool _isSolidWorksActionRunning;
    private IReadOnlyList<object> _matchDragBaseSelection = [];

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(Mouse.PreviewMouseDownEvent,
            new MouseButtonEventHandler(MainWindow_PreviewMouseDown), true);
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PartReuseStudio");
        Directory.CreateDirectory(appData);
        var settingsStore = new BailianSettingsStore(Path.Combine(appData, "bailian-settings.json"));
        var bailianOptions = settingsStore.Load();
        var credentialStore = new EnvironmentApiKeyStore();
        var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        var narrator = new BailianNarrator(httpClient, credentialStore, bailianOptions);
        var store = new AnalysisStore(Path.Combine(appData, "partreuse.db"));
        var extractor = new ProcessIsolatedCadExtractor();
        var similarityEngine = new SimilarityEngine();
        var coordinator = new AnalysisCoordinator(
            extractor,
            similarityEngine,
            store,
            narrator);
        _viewModel = new MainViewModel(
            coordinator,
            extractor,
            similarityEngine,
            narrator,
            new ExcelReportExporter(),
            credentialStore,
            bailianOptions,
            settingsStore,
            new WpfDialogService(this),
            Path.Combine(appData, "cache"),
            httpClient,
            new SolidWorksAssemblyLocator(),
            store);
        DataContext = _viewModel;
        Loaded += async (_, _) => await _viewModel.InitializeAsync();
        _viewModel.PropertyChanged += ViewModelOnPropertyChanged;
        Closed += (_, _) => _viewModel.Dispose();
    }

    private void ViewModelOnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.AiStreamText))
            Dispatcher.InvokeAsync(() => AiScrollViewer.ScrollToEnd());
        if (e.PropertyName == nameof(MainViewModel.ChatScrollVersion))
            Dispatcher.InvokeAsync(() => ChatScrollViewer.ScrollToEnd());
    }

    private void ChatAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择需要全局分析的工程文件",
            Multiselect = true,
            Filter = "SolidWorks 3D 文件|*.SLDPRT;*.SLDASM|零件文件|*.SLDPRT|装配体文件|*.SLDASM"
        };
        if (dialog.ShowDialog(this) == true) _viewModel.AddChatFiles(dialog.FileNames);
    }

    private void ChatAddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择需要全局分析的产品文件夹",
            Multiselect = true
        };
        if (dialog.ShowDialog(this) == true) _viewModel.AddChatFiles(dialog.FolderNames);
    }

    private void ChatPanel_DragEnter(object sender, DragEventArgs e) => UpdateChatDropState(e);

    private void ChatPanel_DragOver(object sender, DragEventArgs e) => UpdateChatDropState(e);

    private void UpdateChatDropState(DragEventArgs e)
    {
        var supported = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effects = supported ? DragDropEffects.Copy : DragDropEffects.None;
        ChatDropOverlay.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
        e.Handled = true;
    }

    private void ChatPanel_DragLeave(object sender, DragEventArgs e)
    {
        ChatDropOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void ChatPanel_Drop(object sender, DragEventArgs e)
    {
        ChatDropOverlay.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) _viewModel.AddChatFiles(paths);
        e.Handled = true;
    }

    private void ChatInput_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        if (_viewModel.SendChatCommand.CanExecute(null)) _viewModel.SendChatCommand.Execute(null);
        e.Handled = true;
    }

    private void MatchesDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not DataGrid grid || _syncingMatchGridSelection) return;
        _syncingMatchGridSelection = true;
        try
        {
            if (ReferenceEquals(grid, MatchesDataGrid)) MirrorMatchesDataGrid.UnselectAll();
            else MatchesDataGrid.UnselectAll();
        }
        finally
        {
            _syncingMatchGridSelection = false;
        }
        _viewModel.SetSelectedMatches(grid.SelectedItems.OfType<SimilarityBreakdown>());
    }

    private void MainWindow_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.OriginalSource is not DependencyObject source) return;
        if (!ShouldClearGlobalSelection(source)) return;

        MatchesDataGrid.UnselectAll();
        MirrorMatchesDataGrid.UnselectAll();
        _viewModel.ClearMatchSelection();
    }

    internal static bool ShouldClearGlobalSelection(DependencyObject source) =>
        FindVisualParent<DataGridRow>(source) is null &&
        FindVisualParent<DataGridColumnHeader>(source) is null &&
        FindVisualParent<ScrollBar>(source) is null &&
        FindVisualParent<TextBoxBase>(source) is null &&
        FindVisualParent<PasswordBox>(source) is null &&
        FindVisualParent<ButtonBase>(source) is null &&
        FindVisualParent<TabItem>(source) is null &&
        FindVisualParent<ComboBox>(source) is null &&
        FindVisualParent<ComboBoxItem>(source) is null &&
        FindVisualParent<ListBoxItem>(source) is null &&
        FindVisualParent<ListViewItem>(source) is null &&
        FindVisualParent<TreeViewItem>(source) is null &&
        FindVisualParent<Slider>(source) is null &&
        FindVisualParent<MenuItem>(source) is null &&
        FindVisualParent<Expander>(source) is null;

    private void MatchesDataGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid || e.OriginalSource is not DependencyObject source) return;
        var row = FindVisualParent<DataGridRow>(source);
        if (row is null)
        {
            if (FindVisualParent<DataGridColumnHeader>(source) is not null ||
                FindVisualParent<ScrollBar>(source) is not null)
                return;
            grid.UnselectAll();
            grid.Focus();
            _matchDragAnchorIndex = -1;
            e.Handled = true;
            return;
        }

        _matchDragStart = e.GetPosition(grid);
        _matchDragAnchorIndex = grid.Items.IndexOf(row.Item);
        _isMatchDragSelecting = false;
        _matchDragBaseSelection = Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
            ? grid.SelectedItems.Cast<object>().ToArray()
            : [];
    }

    private void MatchesDataGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not DataGrid grid || e.LeftButton != MouseButtonState.Pressed || _matchDragAnchorIndex < 0)
            return;
        var position = e.GetPosition(grid);
        if (!_isMatchDragSelecting &&
            Math.Abs(position.X - _matchDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _matchDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _isMatchDragSelecting = true;
        if (!grid.IsMouseCaptured) grid.CaptureMouse();
        var hit = grid.InputHitTest(position) as DependencyObject;
        var row = hit is null ? null : FindVisualParent<DataGridRow>(hit);
        if (row is null) return;
        var currentIndex = grid.Items.IndexOf(row.Item);
        if (currentIndex < 0) return;

        grid.SelectedItems.Clear();
        foreach (var item in _matchDragBaseSelection)
            if (grid.Items.Contains(item)) grid.SelectedItems.Add(item);
        var start = Math.Min(_matchDragAnchorIndex, currentIndex);
        var end = Math.Max(_matchDragAnchorIndex, currentIndex);
        for (var index = start; index <= end; index++)
            grid.SelectedItems.Add(grid.Items[index]);
        grid.ScrollIntoView(row.Item);
        e.Handled = true;
    }

    private void MatchesDataGrid_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid grid && grid.IsMouseCaptured) grid.ReleaseMouseCapture();
        _matchDragAnchorIndex = -1;
        _isMatchDragSelecting = false;
        _matchDragBaseSelection = [];
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child is not null)
        {
            if (child is T match) return match;
            child = child is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(child)
                : LogicalTreeHelper.GetParent(child);
        }
        return null;
    }

    private void PartDataView_BackRequested(object? sender, EventArgs e)
    {
        var selected = _viewModel.SelectedMatch;
        _viewModel.ClosePartData();
        if (selected is null) return;
        Dispatcher.BeginInvoke(() => RestoreMatchSelection(selected));
    }

    private void RestoreMatchSelection(SimilarityBreakdown selected)
    {
        var grid = MatchesDataGrid.Items.Contains(selected)
            ? MatchesDataGrid
            : MirrorMatchesDataGrid.Items.Contains(selected)
                ? MirrorMatchesDataGrid
                : null;
        if (grid is null) return;

        _syncingMatchGridSelection = true;
        try
        {
            grid.SelectedItems.Clear();
            grid.SelectedItems.Add(selected);
            grid.SelectedItem = selected;
            grid.ScrollIntoView(selected);
        }
        finally
        {
            _syncingMatchGridSelection = false;
        }
    }

    private void PartDataView_RevealPartRequested(
        object? sender,
        LocatePartRequestedEventArgs e)
    {
        if (sender is not PartDataView view) return;
        var result = _fileLocationService.Reveal(e.Part.SourcePath);
        view.SetActionStatus(result.Message, !result.Success);
        if (!result.Success)
        {
            MessageBox.Show(
                this,
                result.Message,
                $"打开零件 {e.Side} 的文件位置",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void PartDataView_LocatePartRequested(
        object? sender,
        LocatePartRequestedEventArgs e)
    {
        if (sender is not PartDataView view) return;
        if (_isSolidWorksActionRunning)
        {
            view.SetActionStatus("已有一个 SolidWorks 操作正在执行，请稍候。", true);
            return;
        }

        _isSolidWorksActionRunning = true;
        try
        {
            view.SetActionStatus($"正在 SolidWorks 中定位零件 {e.Side}：{e.Part.DisplayName}…");
            var result = await _viewModel.LocatePartInSolidWorksAsync(e.Part);
            view.SetActionStatus(result.Message, !result.Success);
            if (!result.Success)
            {
                MessageBox.Show(
                    this,
                    result.Message,
                    $"定位零件 {e.Side}",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        finally
        {
            _isSolidWorksActionRunning = false;
        }
    }
}
