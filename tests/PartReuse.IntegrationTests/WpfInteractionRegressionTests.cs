using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PartReuse.App;
using PartReuse.Core;
using PartReuse.Infrastructure;

namespace PartReuse.IntegrationTests;

public sealed class WpfInteractionRegressionTests
{
    [Fact]
    public async Task SolidWorks_extraction_worker_runs_in_a_separate_application_process()
    {
        var solutionRoot = new DirectoryInfo(AppContext.BaseDirectory);
        while (solutionRoot is not null && !File.Exists(Path.Combine(solutionRoot.FullName, "PartReuse.sln")))
            solutionRoot = solutionRoot.Parent;
        Assert.NotNull(solutionRoot);
        var applicationPath = Path.Combine(
            solutionRoot!.FullName,
            "src", "PartReuse.App", "bin", "Release",
            "net8.0-windows", "win-x64", "PartReuse.App.exe");
        Assert.True(File.Exists(applicationPath), applicationPath);
        var extractor = new ProcessIsolatedCadExtractor(
            applicationPath, TimeSpan.FromSeconds(30));

        var result = await extractor.ExtractAsync(
            new ExtractionRequest([], Path.Combine(Path.GetTempPath(), "partreuse-worker-test")));

        Assert.Empty(result.Variants);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void File_location_action_builds_an_exact_explorer_selection_and_rejects_missing_files()
    {
        var path = @"C:\含空格的产品\3D\车身焊接\侧面加强筋.SLDPRT";

        Assert.Equal(
            $"/select,\"{path}\"",
            WindowsFileLocationService.BuildSelectArguments(path));

        var result = new WindowsFileLocationService().Reveal(
            Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.SLDPRT"));
        Assert.False(result.Success);
        Assert.Contains("文件不存在", result.Message);
    }

    [Fact]
    public void Comparison_page_excludes_model_history_from_dimension_scoring()
    {
        var left = Part("产品A", Guid.NewGuid());
        var right = Part("产品B", Guid.NewGuid());
        var comparison = new SimilarityEngine().Compare(left, right);

        Assert.Equal(100, comparison.DimensionScore);
        var viewModel = PartDataDialogViewModel.ForComparison(comparison);
        Assert.True(viewModel.CanLocatePair);
        Assert.Same(left, viewModel.LeftVariant);
        Assert.Same(right, viewModel.RightVariant);
        var summaryPage = Assert.Single(viewModel.Pages.Where(page => page.Title == "对比摘要"));
        Assert.Equal("评分总览：分数是怎样得到的", summaryPage.Sections[0].Title);
        Assert.Contains(summaryPage.Sections, section => section.Title == "几何形状原始证据（参与几何评分）");
        Assert.Contains(summaryPage.Sections, section => section.Title == "辅助属性和孔位明细（当前不参与评分）");
        var dimensionSection = Assert.Single(summaryPage.Sections.Where(section => section.Title == "尺寸接口原始证据（参与尺寸评分）"));
        Assert.DoesNotContain(dimensionSection.Fields, field =>
            field.Label.Contains("模型", StringComparison.Ordinal) ||
            field.Value.Contains("模型驱动", StringComparison.Ordinal));
        var scoreSection = Assert.Single(summaryPage.Sections.Where(section => section.Title.StartsWith("尺寸接口评分：")));
        Assert.DoesNotContain(scoreSection.Fields, field =>
            field.Label.Contains("模型", StringComparison.Ordinal) ||
            field.Value.Contains("模型驱动", StringComparison.Ordinal));
        Assert.DoesNotContain(scoreSection.Fields, field => field.Label.Contains("占比") || field.Label == "综合权重");
        Assert.DoesNotContain(scoreSection.Fields, field => field.Value.Contains("维度内实际占比"));
        Assert.DoesNotContain(summaryPage.Sections[0].Fields, field => field.Label == "加权计算");
        var identitySection = Assert.Single(summaryPage.Sections.Where(section => section.Title == "文件与配置对比"));
        var partIdentity = Assert.Single(identitySection.Fields.Where(field => field.Label == "零件名称/图号"));
        Assert.DoesNotContain("差异", partIdentity.Value);
    }

    [Fact]
    public async Task SolidWorks_requests_use_the_selected_part_and_all_imported_product_roots()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-locate-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var product = ProductFolder.Create(root);
            var part = Part("定位测试件", product.Id) with
            {
                ProductName = product.Name,
                SourcePath = Path.Combine(root, "定位测试件.SLDPRT")
            };
            var otherProduct = new ProductFolder(Guid.NewGuid(), "另一个产品", Path.Combine(root, "other"));
            var report = new AnalysisReport { Products = [product, otherProduct], Variants = [part] };
            var locator = new RecordingAssemblyLocator();
            var credentials = new MemoryCredentialStore();
            var options = new BailianOptions();
            var httpClient = new HttpClient();
            var narrator = new LocalNarrator();
            var coordinator = new AnalysisCoordinator(
                new EmptyExtractor(), new SimilarityEngine(),
                new AnalysisStore(Path.Combine(root, "analysis.db")), narrator);
            using var viewModel = new MainViewModel(
                coordinator, new EmptyExtractor(), new SimilarityEngine(), narrator,
                new ExcelReportExporter(), credentials, options,
                new BailianSettingsStore(Path.Combine(root, "settings.json")),
                new NullDialogs(), Path.Combine(root, "cache"), httpClient, locator);
            typeof(MainViewModel).GetField("_report", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(viewModel, report);

            var result = await viewModel.LocatePartInSolidWorksAsync(part);

            Assert.True(result.Success);
            Assert.Same(part, locator.Part);
            Assert.Equal([product, otherProduct], locator.Products);
            Assert.Contains("已定位", viewModel.StatusText);

            var openResult = await viewModel.OpenPartInSolidWorksAsync(part);
            Assert.True(openResult.Success);
            Assert.Same(part, locator.OpenedPart);
            Assert.Contains("已打开", viewModel.StatusText);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Restored_report_enables_send_without_attachments_and_blank_targets_clear_scope()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var root = Path.Combine(Path.GetTempPath(), $"partreuse-wpf-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var left = Part("A", Guid.NewGuid());
                var right = Part("B", Guid.NewGuid());
                var match = new SimilarityBreakdown { Left = left, Right = right, EvidenceCoverage = 80 };
                var report = new AnalysisReport
                {
                    Products =
                    [
                        new ProductFolder(left.ProductId, "产品A", @"C:\A"),
                        new ProductFolder(right.ProductId, "产品B", @"C:\B")
                    ],
                    Variants = [left, right],
                    Matches = [match]
                };
                var credentials = new MemoryCredentialStore();
                var options = new BailianOptions();
                var httpClient = new HttpClient();
                var narrator = new LocalNarrator();
                var coordinator = new AnalysisCoordinator(
                    new EmptyExtractor(), new SimilarityEngine(),
                    new AnalysisStore(Path.Combine(root, "analysis.db")), narrator);
                using var viewModel = new MainViewModel(
                    coordinator, new EmptyExtractor(), new SimilarityEngine(), narrator,
                    new ExcelReportExporter(), credentials, options,
                    new BailianSettingsStore(Path.Combine(root, "settings.json")),
                    new NullDialogs(), Path.Combine(root, "cache"), httpClient);

                typeof(MainViewModel).GetField("_report", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(viewModel, report);
                Assert.Contains("A：1 件", viewModel.ProductPartCountSummary);
                Assert.Contains("B：1 件", viewModel.ProductPartCountSummary);
                Assert.Empty(viewModel.ChatAttachments);
                Assert.False(viewModel.SendChatCommand.CanExecute(null));
                viewModel.ChatDraft = "为什么证据不是100？";
                Assert.True(viewModel.SendChatCommand.CanExecute(null));

                viewModel.SharedMatches.Add(match);
                viewModel.SharedSearchText = "A [Default]";
                Assert.Single(viewModel.SharedMatchesView.Cast<object>());
                viewModel.SharedSearchText = "不存在的公共零件";
                Assert.Empty(viewModel.SharedMatchesView.Cast<object>());
                viewModel.SharedSearchText = "";

                viewModel.MirroredMatches.Add(match);
                viewModel.MirrorSearchText = "A [Default]";
                Assert.Single(viewModel.MirroredMatchesView.Cast<object>());
                viewModel.MirrorSearchText = "不存在的镜像件";
                Assert.Empty(viewModel.MirroredMatchesView.Cast<object>());
                viewModel.MirrorSearchText = "";

                viewModel.UniqueParts.Add(left);
                viewModel.UniqueSearchText = "A [Default]";
                Assert.Single(viewModel.UniquePartsView.Cast<object>());
                viewModel.UniqueSearchText = "不存在的独特零件";
                Assert.Empty(viewModel.UniquePartsView.Cast<object>());
                viewModel.UniqueSearchText = "";

                viewModel.Variants.Add(left);
                viewModel.Variants.Add(right);
                viewModel.VariantSearchText = "B [Default]";
                Assert.Single(viewModel.VariantsView.Cast<object>());
                viewModel.VariantSearchText = "不存在的实际数据";
                Assert.Empty(viewModel.VariantsView.Cast<object>());
                viewModel.VariantSearchText = "";

                viewModel.AssemblyReferences.Add(new ExtractionIssue(
                    IssueSeverity.Information,
                    "ASSEMBLY_CROSS_PRODUCT_REFERENCE_EXCLUDED",
                    "跨产品装配引用：产品A 使用了产品B目录中的文件。",
                    @"C:\B\引用零件.SLDPRT",
                    "Default",
                    @"C:\A\总装.SLDASM"));
                viewModel.AssemblyReferenceSearchText = "引用零件";
                Assert.Single(viewModel.AssemblyReferencesView.Cast<object>());
                viewModel.AssemblyReferenceSearchText = "不存在的装配引用";
                Assert.Empty(viewModel.AssemblyReferencesView.Cast<object>());
                viewModel.AssemblyReferenceSearchText = "";

                viewModel.SetSelectedMatches([match]);
                Assert.Contains("A [Default]", viewModel.ChatScopeText);
                viewModel.ClearMatchSelection();
                Assert.Contains("全局分析", viewModel.ChatScopeText);

                Assert.False(MainWindow.ShouldClearGlobalSelection(new TextBox()));
                Assert.True(MainWindow.ShouldClearGlobalSelection(new Grid()));
                Assert.True(MainWindow.ShouldClearGlobalSelection(new Border()));
                Assert.True(MainWindow.ShouldClearGlobalSelection(new TextBlock()));
                Assert.False(MainWindow.ShouldClearGlobalSelection(new DataGridRow()));
                Assert.False(MainWindow.ShouldClearGlobalSelection(new Button()));
                Assert.False(MainWindow.ShouldClearGlobalSelection(new ScrollBar()));
                Assert.False(MainWindow.ShouldClearGlobalSelection(new TabItem()));
                Assert.False(MainWindow.ShouldClearGlobalSelection(new ComboBox()));
                Assert.False(MainWindow.ShouldClearGlobalSelection(new Slider()));

                var application = Application.Current as PartReuse.App.App ?? new PartReuse.App.App();
                application.InitializeComponent();
                var window = new MainWindow();
                var windowViewModel = (MainViewModel)window.DataContext;
                typeof(MainViewModel).GetField("_report", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(windowViewModel, report);
                windowViewModel.SetSelectedMatches([match]);
                Assert.Contains("A [Default]", windowViewModel.ChatScopeText);

                var rootContent = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                rootContent.RaiseEvent(new MouseButtonEventArgs(
                    Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                {
                    RoutedEvent = Mouse.PreviewMouseDownEvent,
                    Source = rootContent
                });
                Assert.Contains("全局分析", windowViewModel.ChatScopeText);

                var candidateArea = (Border)typeof(MainWindow)
                    .GetField("CandidateArea", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(window)!;
                Assert.NotNull(candidateArea.Background);
                Assert.Equal(10, candidateArea.Padding.Left);

                var chatScroll = (ScrollViewer)window.FindName("ChatScrollViewer");
                var chatItems = Assert.IsType<ItemsControl>(chatScroll.Content);
                var chatBubble = Assert.IsType<Border>(chatItems.ItemTemplate.LoadContent());
                var chatStack = Assert.IsType<StackPanel>(chatBubble.Child);
                var selectableMessage = Assert.Single(chatStack.Children.OfType<TextBox>());
                Assert.True(selectableMessage.IsReadOnly);
                Assert.True(selectableMessage.AcceptsReturn);
                Assert.Equal(0, selectableMessage.BorderThickness.Left);
                Assert.Equal(0, selectableMessage.Padding.Left);
                var clearData = Assert.IsType<Button>(window.FindName("ClearCurrentDataButton"));
                var clearBinding = System.Windows.Data.BindingOperations.GetBinding(
                    clearData, Button.CommandProperty);
                Assert.NotNull(clearBinding);
                Assert.Equal(nameof(MainViewModel.ClearCurrentDataCommand), clearBinding!.Path.Path);
                Assert.Contains("不会删除源 CAD 文件", clearData.ToolTip?.ToString());
                Assert.IsType<TextBox>(window.FindName("SharedSearchBox"));
                Assert.IsType<TextBox>(window.FindName("MirrorSearchBox"));
                Assert.IsType<DataGrid>(window.FindName("MirrorMatchesDataGrid"));
                Assert.Null(window.FindName("UniqueSearchBox"));
                Assert.IsType<TextBox>(window.FindName("VariantSearchBox"));
                var candidateScoreBands = Assert.IsType<UniformGrid>(
                    window.FindName("CandidateScoreBands"));
                Assert.Equal(3, candidateScoreBands.Children.Count);
                Assert.Null(window.FindName("UniqueSummaryCard"));
                Assert.Null(window.FindName("UniquePartsTab"));
                var inactiveSelection = Assert.IsType<System.Windows.Media.SolidColorBrush>(
                    application.Resources[SystemColors.InactiveSelectionHighlightBrushKey]);
                Assert.Equal(System.Windows.Media.Color.FromRgb(0xE8, 0xF1, 0xFF), inactiveSelection.Color);

                var matchesGrid = Assert.IsType<DataGrid>(window.FindName("MatchesDataGrid"));
                matchesGrid.ItemsSource = new[] { match };
                matchesGrid.UnselectAll();
                typeof(MainWindow).GetMethod(
                        "RestoreMatchSelection",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(window, [match]);
                Assert.Same(match, matchesGrid.SelectedItem);
                Assert.Contains(match, matchesGrid.SelectedItems.Cast<object>());

                var previousRoot = Path.Combine(root, "previous-product");
                var currentRoot = Path.Combine(root, "current-product");
                Directory.CreateDirectory(previousRoot);
                Directory.CreateDirectory(currentRoot);
                File.WriteAllText(Path.Combine(previousRoot, "previous.SLDPRT"), "previous");
                File.WriteAllText(Path.Combine(currentRoot, "current.SLDPRT"), "current");
                var previousProduct = ProductFolder.Create(previousRoot);
                var currentProduct = ProductFolder.Create(currentRoot);
                var previousPart = Part("previous", previousProduct.Id) with
                {
                    ProductName = previousProduct.Name,
                    SourcePath = Path.Combine(previousRoot, "previous.SLDPRT")
                };
                var currentPart = Part("current", currentProduct.Id) with
                {
                    ProductName = currentProduct.Name,
                    SourcePath = Path.Combine(currentRoot, "current.SLDPRT")
                };
                var previousReport = new AnalysisReport
                {
                    Products = [previousProduct],
                    Variants = [previousPart]
                };
                var currentReport = new AnalysisReport
                {
                    Products = [previousProduct, currentProduct],
                    Variants = [previousPart, currentPart]
                };
                var applyReport = typeof(MainViewModel).GetMethod(
                    "ApplyReport",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                windowViewModel.AddChatFiles([previousRoot]);
                applyReport.Invoke(windowViewModel, [previousReport, false, true, null]);
                windowViewModel.AddChatFiles([currentRoot]);
                applyReport.Invoke(windowViewModel, [currentReport, false, true, null]);
                var currentAttachment = Assert.Single(
                    windowViewModel.ChatAttachments.Where(x => x.Path == currentRoot));
                windowViewModel.RemoveChatAttachmentCommand.Execute(currentAttachment);
                Assert.Single(windowViewModel.Products);
                Assert.Equal(previousProduct.Id, windowViewModel.Products[0].Id);
                Assert.Single(windowViewModel.ChatAttachments);
                Assert.Equal(previousRoot, windowViewModel.ChatAttachments[0].Path);
                Assert.Contains("已恢复上一组产品分析结果", windowViewModel.StatusText);
                window.Close();
                application.Shutdown();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task;
    }

    private static PartVariant Part(string name, Guid productId) => new()
    {
        ProductId = productId,
        ProductName = name,
        SourcePath = $@"C:\{name}.SLDPRT",
        SourceHash = new string(name[0], 64),
        DisplayName = name,
        ConfigurationName = "Default"
    };

    private sealed class EmptyExtractor : ICadExtractor
    {
        public Task<ExtractionResult> ExtractAsync(
            ExtractionRequest request, IProgress<ProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default) => Task.FromResult(new ExtractionResult());
    }

    private sealed class LocalNarrator : IBailianNarrator
    {
        public string BuildSanitizedPayload(AnalysisReport report) => "{}";
        public Task<ReportNarrative> SummarizeAsync(
            AnalysisReport report, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReportNarrative());
        public Task<string> AskAsync(
            EngineeringQuestionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult("local");
    }

    private sealed class MemoryCredentialStore : ICredentialStore
    {
        public void Save(string target, string secret) { }
        public string? Read(string target) => null;
        public void Delete(string target) { }
    }

    private sealed class RecordingAssemblyLocator : IAssemblyLocator
    {
        public PartVariant? Part { get; private set; }
        public PartVariant? OpenedPart { get; private set; }
        public IReadOnlyList<ProductFolder>? Products { get; private set; }

        public Task<AssemblyLocationResult> OpenPartAsync(
            PartVariant part,
            CancellationToken cancellationToken = default)
        {
            OpenedPart = part;
            return Task.FromResult(new AssemblyLocationResult(true, "已打开测试零件"));
        }

        public Task<AssemblyLocationResult> LocateAsync(
            PartVariant part,
            IReadOnlyList<ProductFolder> products,
            CancellationToken cancellationToken = default)
        {
            Part = part;
            Products = products;
            return Task.FromResult(new AssemblyLocationResult(
                true, "已定位测试零件", @"C:\测试装配体.SLDASM", 1));
        }
    }

    private sealed class NullDialogs : IUiDialogService
    {
        public string? SelectProductFolder() => null;
        public string? SelectExcelPath(string suggestedName) => null;
        public void ShowError(string message) { }
        public void ShowInformation(string message) { }
        public void ShowPayload(string json) { }
        public void ShowPartData(PartVariant variant) { }
        public void ShowComparisonData(SimilarityBreakdown comparison) { }
        public bool ConfirmClearCurrentData(IReadOnlyList<string> sourceNames) => false;
        public ApiKeyDialogResult ConfigureBailian(
            bool hasExistingKey, string currentModel, string currentEndpoint) => new(false);
    }
}
