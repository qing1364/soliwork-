using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows.Data;
using PartReuse.Core;
using PartReuse.Infrastructure;

namespace PartReuse.App;

public sealed record AiReportSection(string Title, string Accent, IReadOnlyList<string> Items);

public sealed class ProjectHistoryItem(AnalysisHistorySummary summary) : ObservableObject
{
    public AnalysisHistorySummary Summary { get; } = summary;
    public Guid JobId => Summary.JobId;
    public string CreatedText => Summary.CreatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");
    public string ProductNamesText => Summary.ProductNames.Count == 0
        ? "未命名项目"
        : string.Join("  ×  ", Summary.ProductNames);
    public string StatisticsText =>
        $"{Summary.ProductCount} 个产品　{Summary.VariantCount} 个配置　" +
        $"{Summary.CandidateCount} 组候选　{Summary.SharedPartCount} 个通用零件";
    public string AlgorithmText => $"算法 {Summary.AlgorithmVersion}";
}

public sealed class ChatMessageItem : ObservableObject
{
    private string _content;

    public ChatMessageItem(string role, string content, string scopeKey = "global")
    {
        Role = role;
        _content = content;
        ScopeKey = scopeKey;
        CreatedAt = DateTimeOffset.Now;
    }

    public string Role { get; }
    public string ScopeKey { get; }
    public bool IsUser => Role == "user";
    public DateTimeOffset CreatedAt { get; }
    public string Content { get => _content; set => SetProperty(ref _content, value); }
}

public sealed class ChatAttachmentItem : ObservableObject
{
    private string _status;

    public ChatAttachmentItem(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        IsFolder = Directory.Exists(Path);
        Name = IsFolder
            ? System.IO.Path.GetFileName(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar))
            : System.IO.Path.GetFileName(Path);
        if (string.IsNullOrWhiteSpace(Name)) Name = Path;
        _status = IsFolder ? "产品文件夹 · 等待提取" : "工程文件 · 等待提取";
    }

    public string Path { get; }
    public string Name { get; }
    public bool IsFolder { get; }
    public string SourceTypeText => IsFolder ? "文件夹" : System.IO.Path.GetExtension(Path).TrimStart('.').ToUpperInvariant();
    public string Status { get => _status; set => SetProperty(ref _status, value); }
}

public sealed class ProductListItem : ObservableObject
{
    private bool _isChecked;

    public ProductListItem(ProductFolder product) => Product = product;

    public ProductFolder Product { get; }
    public Guid Id => Product.Id;
    public string Name => Product.Name;
    public string RootPath => Product.RootPath;
    public event EventHandler? CheckedChanged;

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (!SetProperty(ref _isChecked, value)) return;
            CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AnalysisCoordinator _coordinator;
    private readonly ICadExtractor _extractor;
    private readonly ISimilarityEngine _similarityEngine;
    private readonly IBailianNarrator _narrator;
    private readonly IExcelReportExporter _exporter;
    private readonly ICredentialStore _credentialStore;
    private readonly BailianOptions _bailianOptions;
    private readonly BailianSettingsStore _settingsStore;
    private readonly IUiDialogService _dialogs;
    private readonly string _cacheDirectory;
    private readonly IDisposable _httpClient;
    private readonly IAssemblyLocator? _assemblyLocator;
    private readonly IAnalysisStore? _analysisStore;
    private CancellationTokenSource? _cancellation;
    private CancellationTokenSource? _chatCancellation;
    private readonly Dictionary<string, IReadOnlyList<PartVariant>> _chatEvidence =
        new(StringComparer.OrdinalIgnoreCase);
    private ProductListItem? _selectedProduct;
    private bool _areAllProductsChecked;
    private bool _updatingProductChecks;
    private SimilarityBreakdown? _selectedMatch;
    private IReadOnlyList<SimilarityBreakdown> _selectedMatches = [];
    private PartVariant? _selectedVariant;
    private PartDataDialogViewModel? _partDataView;
    private bool _isPartDataOpen;
    private bool _isHistoryOpen;
    private ProjectHistoryItem? _selectedHistory;
    private AnalysisReport? _report;
    private readonly List<ReportSnapshot> _reportHistory = [];
    private IReadOnlyList<string> _currentReportSourcePaths = [];
    private bool _isBusy;
    private bool _isAiStreaming;
    private string _statusText = "就绪。请导入工程文件或产品文件夹，然后先点击“提取数据”。";
    private string _elapsedText = "";
    private double _progressValue;
    private string _searchText = "";
    private string _sharedSearchText = "";
    private string _mirrorSearchText = "";
    private string _uniqueSearchText = "";
    private string _variantSearchText = "";
    private string _assemblyReferenceSearchText = "";
    private string _aiStreamText = "请先提取数据；完成后再点击“AI分析”生成全局报告。";
    private string _chatDraft = "";
    private bool _isChatExpanded;
    private bool _isChatBusy;
    private bool _isExtractionCurrent;
    private int _chatScrollVersion;
    private static readonly HashSet<string> ChatFileExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".SLDPRT", ".SLDASM" };

    public MainViewModel(
        AnalysisCoordinator coordinator,
        ICadExtractor extractor,
        ISimilarityEngine similarityEngine,
        IBailianNarrator narrator,
        IExcelReportExporter exporter,
        ICredentialStore credentialStore,
        BailianOptions bailianOptions,
        BailianSettingsStore settingsStore,
        IUiDialogService dialogs,
        string cacheDirectory,
        IDisposable httpClient,
        IAssemblyLocator? assemblyLocator = null,
        IAnalysisStore? analysisStore = null)
    {
        _coordinator = coordinator;
        _extractor = extractor;
        _similarityEngine = similarityEngine;
        _narrator = narrator;
        _exporter = exporter;
        _credentialStore = credentialStore;
        _bailianOptions = bailianOptions;
        _settingsStore = settingsStore;
        _dialogs = dialogs;
        _cacheDirectory = cacheDirectory;
        _httpClient = httpClient;
        _assemblyLocator = assemblyLocator;
        _analysisStore = analysisStore;
        MatchesView = CollectionViewSource.GetDefaultView(Matches);
        MatchesView.Filter = FilterMatch;
        SharedMatchesView = CollectionViewSource.GetDefaultView(SharedMatches);
        SharedMatchesView.Filter = FilterSharedMatch;
        MirroredMatchesView = CollectionViewSource.GetDefaultView(MirroredMatches);
        MirroredMatchesView.Filter = FilterMirroredMatch;
        UniquePartsView = CollectionViewSource.GetDefaultView(UniqueParts);
        UniquePartsView.Filter = FilterUniquePart;
        VariantsView = CollectionViewSource.GetDefaultView(Variants);
        VariantsView.Filter = FilterVariant;
        AssemblyReferencesView = CollectionViewSource.GetDefaultView(AssemblyReferences);
        AssemblyReferencesView.Filter = FilterAssemblyReference;
        AddProductCommand = new RelayCommand(AddProduct, () => !IsBusy);
        RemoveProductCommand = new RelayCommand(RemoveProduct, () => Products.Any(x => x.IsChecked) && !IsBusy);
        AnalyzeCommand = new AsyncRelayCommand(AnalyzeAsync, () => Products.Count >= 2 && !IsBusy);
        CancelCommand = new RelayCommand(Cancel, () => IsBusy);
        ExportCommand = new AsyncRelayCommand(ExportAsync, () => _report is not null && !IsBusy);
        PreviewPayloadCommand = new RelayCommand(PreviewPayload, () => _report is not null);
        ConfigureBailianCommand = new RelayCommand(ConfigureBailian, () => !IsBusy);
        ClearCurrentDataCommand = new AsyncRelayCommand(
            ClearCurrentDataAsync,
            () => !IsBusy && !IsChatBusy && HasCurrentData);
        ExtractDataCommand = new AsyncRelayCommand(
            ExtractDataAsync, () => ChatAttachments.Count > 0 && !IsBusy);
        RunAiCommand = new AsyncRelayCommand(
            RunAiAsync, () => _isExtractionCurrent && _report is not null &&
                              _report.Variants.Count > 0 && !IsBusy);
        ShowMatchDataCommand = new AsyncRelayCommand(ShowMatchDataAsync, () => SelectedMatch is not null);
        ShowVariantDataCommand = new AsyncRelayCommand(ShowVariantDataAsync, () => SelectedVariant is not null);
        ToggleChatPanelCommand = new RelayCommand(ToggleChatPanel);
        SendChatCommand = new AsyncRelayCommand(SendChatAsync, CanSendChat);
        ClearChatCommand = new RelayCommand(ClearChat, () => !IsChatBusy && ChatMessages.Count > 1);
        ShowHistoryCommand = new AsyncRelayCommand(ShowHistoryAsync, () => !IsBusy);
        CloseHistoryCommand = new RelayCommand(CloseHistory);
        RestoreHistoryCommand = new AsyncRelayCommand(
            RestoreSelectedHistoryAsync, () => SelectedHistory is not null && !IsBusy);
        DeleteHistoryCommand = new AsyncRelayCommand(
            DeleteSelectedHistoryAsync,
            () => SelectedHistory is not null && SelectedHistory.JobId != _report?.JobId && !IsBusy);
        RemoveChatAttachmentCommand = new RelayCommand<ChatAttachmentItem>(RemoveChatAttachment);
        ChatMessages.Add(new ChatMessageItem("assistant",
            "请导入 SLDPRT、SLDASM 或产品文件夹，先点击“提取数据”，再点击“AI分析”。完成后可继续追问零件和候选差异。"));
    }

    public ObservableCollection<ProductListItem> Products { get; } = [];
    public ObservableCollection<SimilarityBreakdown> Matches { get; } = [];
    public ObservableCollection<SimilarityBreakdown> SharedMatches { get; } = [];
    public ObservableCollection<SimilarityBreakdown> MirroredMatches { get; } = [];
    public ObservableCollection<PartVariant> Variants { get; } = [];
    public ObservableCollection<PartVariant> UniqueParts { get; } = [];
    public ObservableCollection<ExtractionIssue> Issues { get; } = [];
    public ObservableCollection<ExtractionIssue> AssemblyReferences { get; } = [];
    public ObservableCollection<AiReportSection> AiSections { get; } = [];
    public ObservableCollection<ChatMessageItem> ChatMessages { get; } = [];
    public ObservableCollection<ChatAttachmentItem> ChatAttachments { get; } = [];
    public ObservableCollection<ProjectHistoryItem> ProjectHistory { get; } = [];
    public ICollectionView MatchesView { get; }
    public ICollectionView SharedMatchesView { get; }
    public ICollectionView MirroredMatchesView { get; }
    public ICollectionView UniquePartsView { get; }
    public ICollectionView VariantsView { get; }
    public ICollectionView AssemblyReferencesView { get; }
    public RelayCommand AddProductCommand { get; }
    public RelayCommand RemoveProductCommand { get; }
    public AsyncRelayCommand AnalyzeCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncRelayCommand ExportCommand { get; }
    public RelayCommand PreviewPayloadCommand { get; }
    public RelayCommand ConfigureBailianCommand { get; }
    public AsyncRelayCommand ClearCurrentDataCommand { get; }
    public AsyncRelayCommand ExtractDataCommand { get; }
    public AsyncRelayCommand RunAiCommand { get; }
    public AsyncRelayCommand ShowMatchDataCommand { get; }
    public AsyncRelayCommand ShowVariantDataCommand { get; }
    public RelayCommand ToggleChatPanelCommand { get; }
    public AsyncRelayCommand SendChatCommand { get; }
    public RelayCommand ClearChatCommand { get; }
    public RelayCommand<ChatAttachmentItem> RemoveChatAttachmentCommand { get; }
    public AsyncRelayCommand ShowHistoryCommand { get; }
    public RelayCommand CloseHistoryCommand { get; }
    public AsyncRelayCommand RestoreHistoryCommand { get; }
    public AsyncRelayCommand DeleteHistoryCommand { get; }

    public ProjectHistoryItem? SelectedHistory
    {
        get => _selectedHistory;
        set
        {
            if (!SetProperty(ref _selectedHistory, value)) return;
            RestoreHistoryCommand.RaiseCanExecuteChanged();
            DeleteHistoryCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsHistoryOpen
    {
        get => _isHistoryOpen;
        private set => SetProperty(ref _isHistoryOpen, value);
    }

    public string ChatDraft
    {
        get => _chatDraft;
        set
        {
            if (!SetProperty(ref _chatDraft, value)) return;
            SendChatCommand.RaiseCanExecuteChanged();
        }
    }

    public string AssemblyReferenceSearchText
    {
        get => _assemblyReferenceSearchText;
        set
        {
            if (SetProperty(ref _assemblyReferenceSearchText, value))
                AssemblyReferencesView.Refresh();
        }
    }

    public bool IsChatExpanded
    {
        get => _isChatExpanded;
        private set
        {
            if (!SetProperty(ref _isChatExpanded, value)) return;
            OnPropertyChanged(nameof(ChatPanelWidth));
            OnPropertyChanged(nameof(ChatExpandButtonText));
        }
    }

    public bool IsChatBusy
    {
        get => _isChatBusy;
        private set
        {
            if (!SetProperty(ref _isChatBusy, value)) return;
            SendChatCommand.RaiseCanExecuteChanged();
            ClearChatCommand.RaiseCanExecuteChanged();
        }
    }

    public double ChatPanelWidth => IsChatExpanded ? 660d : 270d;
    public string ChatExpandButtonText => IsChatExpanded ? "收起" : "展开";
    public int ChatScrollVersion { get => _chatScrollVersion; private set => SetProperty(ref _chatScrollVersion, value); }

    public ProductListItem? SelectedProduct
    {
        get => _selectedProduct;
        set { if (SetProperty(ref _selectedProduct, value)) RemoveProductCommand.RaiseCanExecuteChanged(); }
    }

    public bool AreAllProductsChecked
    {
        get => _areAllProductsChecked;
        set
        {
            if (!SetProperty(ref _areAllProductsChecked, value)) return;
            _updatingProductChecks = true;
            foreach (var item in Products) item.IsChecked = value;
            _updatingProductChecks = false;
            RemoveProductCommand.RaiseCanExecuteChanged();
        }
    }

    public SimilarityBreakdown? SelectedMatch
    {
        get => _selectedMatch;
        set
        {
            if (SetProperty(ref _selectedMatch, value)) ShowMatchDataCommand.RaiseCanExecuteChanged();
        }
    }

    public string ChatScopeText => _selectedMatches.Count switch
    {
        0 => "当前问答范围：全局分析（点击候选可指定范围）",
        1 => $"当前问答范围：{_selectedMatches[0].Left.Alias} ↔ {_selectedMatches[0].Right.Alias}",
        _ => $"当前问答范围：已选择 {_selectedMatches.Count} 组候选"
    };

    public void SetSelectedMatches(IEnumerable<SimilarityBreakdown> matches)
    {
        _selectedMatches = matches.DistinctBy(x =>
                x.Left.Id.CompareTo(x.Right.Id) <= 0
                    ? $"{x.Left.Id:N}:{x.Right.Id:N}"
                    : $"{x.Right.Id:N}:{x.Left.Id:N}")
            .ToArray();
        SelectedMatch = _selectedMatches.FirstOrDefault();
        OnPropertyChanged(nameof(ChatScopeText));
        SendChatCommand.RaiseCanExecuteChanged();
    }

    public void ClearMatchSelection() => SetSelectedMatches([]);

    public PartVariant? SelectedVariant
    {
        get => _selectedVariant;
        set
        {
            if (SetProperty(ref _selectedVariant, value)) ShowVariantDataCommand.RaiseCanExecuteChanged();
        }
    }

    public PartDataDialogViewModel? PartDataView
    {
        get => _partDataView;
        private set => SetProperty(ref _partDataView, value);
    }

    public bool IsPartDataOpen
    {
        get => _isPartDataOpen;
        private set => SetProperty(ref _isPartDataOpen, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(AnalyzeButtonText));
            RaiseCommands();
        }
    }

    public bool IsAiStreaming
    {
        get => _isAiStreaming;
        private set => SetProperty(ref _isAiStreaming, value);
    }

    public string AnalyzeButtonText => IsBusy ? "分析进行中…" : "开始分析";
    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string ElapsedText { get => _elapsedText; private set => SetProperty(ref _elapsedText, value); }
    public double ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }

    public string SearchText
    {
        get => _searchText;
        set { if (SetProperty(ref _searchText, value)) MatchesView.Refresh(); }
    }

    public string SharedSearchText
    {
        get => _sharedSearchText;
        set { if (SetProperty(ref _sharedSearchText, value)) SharedMatchesView.Refresh(); }
    }

    public string MirrorSearchText
    {
        get => _mirrorSearchText;
        set { if (SetProperty(ref _mirrorSearchText, value)) MirroredMatchesView.Refresh(); }
    }

    public string UniqueSearchText
    {
        get => _uniqueSearchText;
        set { if (SetProperty(ref _uniqueSearchText, value)) UniquePartsView.Refresh(); }
    }

    public string VariantSearchText
    {
        get => _variantSearchText;
        set { if (SetProperty(ref _variantSearchText, value)) VariantsView.Refresh(); }
    }

    public string CloudStatus => _credentialStore.Read(_bailianOptions.ApiKeyEnvironmentVariable) is { Length: > 0 }
        ? $"目标：{_bailianOptions.Model}"
        : "目标：本地模板";
    private bool HasCurrentData => ChatAttachments.Count > 0 || Products.Count > 0 || _report is not null;

    public ReportNarrative? AiNarrative => _report?.Narrative;
    public string AiSource => _report?.Narrative.Source ?? "尚未生成";
    public string AiReportMeta => _report is null
        ? "尚未生成工程报告"
        : $"报告时间：{_report.CreatedAt:yyyy-MM-dd HH:mm:ss}　｜　来源：{_report.Narrative.Source}";
    public bool AiUsedCloud => _report?.Narrative.UsedCloudModel ?? false;
    public string AiStreamText { get => _aiStreamText; private set => SetProperty(ref _aiStreamText, value); }
    public bool HasAiReport => _report?.Narrative.ExecutiveSummary.Length > 0;
    public string AiVerdict => _report is null ? "" : BuildVerdictLine(_report);
    public string AiExecutiveSummary => _report?.Narrative.ExecutiveSummary ?? "";
    public string AiBestCandidate
    {
        get
        {
            var best = _report?.Matches.FirstOrDefault();
            return best is null
                ? "未发现跨产品相似候选"
                : $"{best.Left.ProductName} / {best.Left.Alias}  ↔  {best.Right.ProductName} / {best.Right.Alias}";
        }
    }
    public string AiScoreEvidence
    {
        get
        {
            var best = _report?.Matches.FirstOrDefault();
            return best is null
                ? "没有可展示的分项评分证据。"
                : $"综合 {best.TotalScore:F1}　几何 {best.GeometryScore:F1}　尺寸 {best.DimensionScore:F1}　证据覆盖 {best.EvidenceCoverage:F0}%";
        }
    }
    public string AiReportFooter => _report is null ? "" :
        $"来源：{_report.Narrative.Source}　｜　AI 仅解释 CAD 算法证据，不修改分数和等级；所有结论均需工程师确认。";
    public double AiTotalScore => AverageMatch(x => x.TotalScore);
    public double AiGeometryScore => AverageMatch(x => x.GeometryScore);
    public double AiDimensionScore => AverageMatch(x => x.DimensionScore);
    public int AiHighReuseCount => _report?.Matches.Count(x => x.Level == SimilarityLevel.HighReuse) ?? 0;
    public double AiEvidenceCoverage => AverageMatch(x => x.EvidenceCoverage);
    public string AiLevelText => _report?.Matches.Count > 0
        ? $"{_report.Matches.Count} 组候选总体"
        : "无候选";
    public double AiBestTotalScore => _report?.Matches.FirstOrDefault()?.TotalScore ?? 0d;
    public double AiBestGeometryScore => _report?.Matches.FirstOrDefault()?.GeometryScore ?? 0d;
    public double AiBestDimensionScore => _report?.Matches.FirstOrDefault()?.DimensionScore ?? 0d;
    public double AiBestEvidenceCoverage => _report?.Matches.FirstOrDefault()?.EvidenceCoverage ?? 0d;
    public string AiLeftPartLabel => _report?.Matches.FirstOrDefault() is { } best
        ? $"{best.Left.ProductName} / {best.Left.Alias}"
        : "产品 A / 无候选";
    public string AiRightPartLabel => _report?.Matches.FirstOrDefault() is { } best
        ? $"{best.Right.ProductName} / {best.Right.Alias}"
        : "产品 B / 无候选";
    public int VariantCount => _report?.Variants.Count(x => x.IsComparisonEligible) ?? 0;
    public int ComparablePartCount => _report?.Variants
        .Where(x => x.IsComparisonEligible)
        .DistinctBy(x => $"{x.ProductId:N}|{PartLevelMatchAggregator.LogicalPartIdentity(x)}",
            StringComparer.OrdinalIgnoreCase)
        .Count() ?? 0;
    public int ExtractedVariantCount => _report?.Variants.Count ?? 0;
    public int SharedPartCount => _report?.SharedMatches.Count ?? 0;
    public int MirroredPartCount => _report?.MirroredMatches.Count ?? 0;
    public int AssemblyReferenceCount => AssemblyReferences.Count;
    public int ConfirmedPublicPartCount => _report?.SharedMatches.Count(match =>
        PartLevelMatchAggregator.IsSamePhysicalFile(match.Left, match.Right)) ?? 0;
    public int HighConfidencePublicPartCount => _report?.SharedMatches.Count(
        PartLevelMatchAggregator.IsHighConfidencePublicCandidate) ?? 0;
    public string ProductPartCountSummary => _report is null
        ? "尚无产品统计"
        : string.Join("　", _report.Products.Select((product, index) =>
        {
            var logicalPartCount = _report.Variants
                .Where(variant => variant.ProductId == product.Id)
                .Where(variant => variant.IsComparisonEligible)
                .DistinctBy(PartLevelMatchAggregator.LogicalPartIdentity, StringComparer.OrdinalIgnoreCase)
                .Count();
            var productLabel = index < 26 ? ((char)('A' + index)).ToString() : (index + 1).ToString();
            return $"{productLabel}：{logicalPartCount} 件";
        }));
    public int HighReuseCount => _report?.Matches.Count(x => x.Level == SimilarityLevel.HighReuse) ?? 0;
    public int AdaptationCount => _report?.Matches.Count(x => x.Level == SimilarityLevel.AdaptationReuse) ?? 0;
    private CandidateScoreBandCounts CandidateScoreBands =>
        PartLevelMatchAggregator.CountCandidateScoreBands(_report?.Matches ?? []);
    public int Candidate90PlusCount => CandidateScoreBands.NinetyPlus;
    public int Candidate80To90Count => CandidateScoreBands.EightyToNinety;
    public int Candidate70To80Count => CandidateScoreBands.SeventyToEighty;
    public int UniqueCount => _report?.UniqueParts.Count ?? 0;

    private double AverageMatch(Func<SimilarityBreakdown, double> selector) =>
        _report?.Matches.Count > 0 ? _report.Matches.Average(selector) : 0d;

    public async Task InitializeAsync()
    {
        try
        {
            StatusText = "正在恢复上次分析结果…";
            var latest = await Task.Run(() => _coordinator.TryLoadLatestReportAsync());
            if (latest is null)
            {
                StatusText = "就绪。请导入工程文件或产品文件夹，然后先点击“提取数据”。";
                return;
            }

            ApplyReport(latest, streamAi: false);
            await RefreshHistoryAsync();
            StatusText = $"已恢复上次报告：{latest.CreatedAt:yyyy-MM-dd HH:mm}，{latest.Matches.Count} 组候选。导入新数据后可重新执行全局分析。";
            ElapsedText = $"上次耗时 {latest.Elapsed:hh\\:mm\\:ss}";
            ProgressValue = 100;
        }
        catch (Exception ex)
        {
            StatusText = "上次结果恢复失败，可重新分析。";
            _dialogs.ShowError($"读取上次分析结果失败：{ex.Message}");
        }
    }

    private async Task ShowHistoryAsync()
    {
        await RefreshHistoryAsync();
        IsHistoryOpen = true;
    }

    private void CloseHistory() => IsHistoryOpen = false;

    private async Task RefreshHistoryAsync()
    {
        if (_analysisStore is null) return;
        var selectedId = SelectedHistory?.JobId;
        var summaries = await _analysisStore.ListReportsAsync();
        Replace(ProjectHistory, summaries.Select(summary => new ProjectHistoryItem(summary)));
        SelectedHistory = ProjectHistory.FirstOrDefault(x => x.JobId == selectedId)
                          ?? ProjectHistory.FirstOrDefault();
    }

    private async Task RestoreSelectedHistoryAsync()
    {
        if (_analysisStore is null || SelectedHistory is null) return;
        IsBusy = true;
        try
        {
            StatusText = "正在恢复历史项目…";
            var report = await _analysisStore.TryGetReportAsync(SelectedHistory.JobId);
            if (report is null)
            {
                _dialogs.ShowError("该历史报告不存在或已损坏。");
                await RefreshHistoryAsync();
                return;
            }
            ChatAttachments.Clear();
            foreach (var path in report.Products.Select(x => x.RootPath)
                         .Where(path => Directory.Exists(path) || File.Exists(path))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
                ChatAttachments.Add(new ChatAttachmentItem(path));
            ApplyReport(
                report,
                streamAi: false,
                sourcePaths: report.Products.Select(x => x.RootPath).ToArray());
            IsHistoryOpen = false;
            StatusText =
                $"已恢复历史项目：{report.CreatedAt:yyyy-MM-dd HH:mm}，{report.Matches.Count} 组候选。";
            ProgressValue = 100;
        }
        catch (Exception ex)
        {
            _dialogs.ShowError($"恢复历史项目失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeleteSelectedHistoryAsync()
    {
        if (_analysisStore is null || SelectedHistory is null) return;
        var item = SelectedHistory;
        if (!_dialogs.ConfirmDeleteHistory(item.ProductNamesText)) return;
        try
        {
            if (await _analysisStore.DeleteReportAsync(item.JobId))
            {
                await RefreshHistoryAsync();
                StatusText = "已删除所选历史报告；源 CAD 文件未受影响。";
            }
        }
        catch (Exception ex)
        {
            _dialogs.ShowError($"删除历史报告失败：{ex.Message}");
        }
    }

    private void AddProduct()
    {
        var path = _dialogs.SelectProductFolder();
        if (string.IsNullOrWhiteSpace(path)) return;
        var product = ProductFolder.Create(path);
        if (Products.Any(x => x.Id == product.Id))
        {
            _dialogs.ShowInformation("该产品文件夹已经添加。");
            return;
        }
        var item = CreateProductItem(product);
        Products.Add(item);
        SelectedProduct = item;
        SynchronizeAllProductsCheck();
        StatusText = $"已添加 {Products.Count} 个产品文件夹。";
        RaiseCommands();
    }

    private void RemoveProduct()
    {
        var selected = Products.Where(x => x.IsChecked).ToArray();
        if (selected.Length == 0) return;
        foreach (var item in selected) Products.Remove(item);
        SelectedProduct = Products.LastOrDefault();
        SynchronizeAllProductsCheck();
        StatusText = $"已移除 {selected.Length} 个产品文件夹，当前剩余 {Products.Count} 个。";
        RaiseCommands();
    }

    private async Task AnalyzeAsync()
    {
        IsBusy = true;
        ProgressValue = 0;
        _cancellation = new CancellationTokenSource();
        var started = DateTimeOffset.Now;
        var progress = new Progress<ProgressUpdate>(update =>
        {
            StatusText = update.Message;
            ProgressValue = update.Percent;
            ElapsedText = $"已用时 {(DateTimeOffset.Now - started):hh\\:mm\\:ss}";
        });
        try
        {
            var report = await _coordinator.AnalyzeAsync(
                Products.Select(x => x.Product).ToArray(), _cacheDirectory,
                new SimilarityOptions(), progress, _cancellation.Token);
            ApplyReport(report, streamAi: false);
            if (report.Narrative.ExecutiveSummary.Length > 0)
            {
                IsAiStreaming = true;
                await StreamAiTextAsync(FormatNarrative(report), _cancellation.Token);
                IsAiStreaming = false;
            }
            StatusText = $"分析完成：{report.Narrative.ExecutiveSummary}";
            ElapsedText = $"总耗时 {report.Elapsed:hh\\:mm\\:ss}";
            ProgressValue = 100;
            MatchesView.Refresh();
        }
        catch (OperationCanceledException)
        {
            StatusText = "分析已取消。";
        }
        catch (Exception ex)
        {
            StatusText = "分析失败。";
            _dialogs.ShowError($"分析未完成：{ex.Message}");
        }
        finally
        {
            IsAiStreaming = false;
            _cancellation.Dispose();
            _cancellation = null;
            IsBusy = false;
        }
    }

    private void Cancel()
    {
        _cancellation?.Cancel();
    }

    private async Task ExportAsync()
    {
        if (_report is null) return;
        var path = _dialogs.SelectExcelPath($"零件通用性分析_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            IsBusy = true;
            StatusText = "正在导出 Excel 报告…";
            await _exporter.ExportAsync(_report, path);
            StatusText = $"报告已导出：{path}";
            _dialogs.ShowInformation("Excel 报告导出完成。");
        }
        catch (Exception ex) { _dialogs.ShowError($"导出失败：{ex.Message}"); }
        finally { IsBusy = false; }
    }

    private void PreviewPayload()
    {
        if (_report is null) return;
        _dialogs.ShowPayload(_narrator.BuildSanitizedPayload(_report));
    }

    private async Task ShowMatchDataAsync()
    {
        var selected = SelectedMatch;
        if (selected is null) return;
        try
        {
            StatusText = "正在按需读取候选零件详细数据…";
            var leftTask = Task.Run(() => _coordinator.TryLoadVariantDetailsAsync(selected.Left));
            var rightTask = Task.Run(() => _coordinator.TryLoadVariantDetailsAsync(selected.Right));
            await Task.WhenAll(leftTask, rightTask);
            var hydrated = selected with
            {
                Left = leftTask.Result ?? selected.Left,
                Right = rightTask.Result ?? selected.Right
            };
            PartDataView = PartDataDialogViewModel.ForComparison(hydrated);
            IsPartDataOpen = true;
            StatusText = "候选零件详细数据已加载。";
        }
        catch (Exception ex)
        {
            _dialogs.ShowError($"读取候选详细数据失败：{ex.Message}");
            PartDataView = PartDataDialogViewModel.ForComparison(selected);
            IsPartDataOpen = true;
        }
    }

    private async Task ShowVariantDataAsync()
    {
        var selected = SelectedVariant;
        if (selected is null) return;
        try
        {
            StatusText = "正在按需读取零件详细数据…";
            var hydrated = await Task.Run(() => _coordinator.TryLoadVariantDetailsAsync(selected));
            PartDataView = PartDataDialogViewModel.ForVariant(hydrated ?? selected);
            IsPartDataOpen = true;
            StatusText = "零件详细数据已加载。";
        }
        catch (Exception ex)
        {
            _dialogs.ShowError($"读取零件详细数据失败：{ex.Message}");
            PartDataView = PartDataDialogViewModel.ForVariant(selected);
            IsPartDataOpen = true;
        }
    }

    public void ClosePartData()
    {
        IsPartDataOpen = false;
        PartDataView = null;
    }

    public async Task<AssemblyLocationResult> LocatePartInSolidWorksAsync(PartVariant part)
    {
        if (_assemblyLocator is null)
            return new AssemblyLocationResult(false, "当前程序未配置 SolidWorks 装配定位服务。");

        var products = (_report?.Products ?? Products.Select(item => item.Product).ToArray())
            .DistinctBy(item => item.Id)
            .ToList();
        var owner = products.FirstOrDefault(item => item.Id == part.ProductId);
        if (owner is null)
        {
            var fallbackRoot = Path.GetDirectoryName(part.SourcePath);
            if (string.IsNullOrWhiteSpace(fallbackRoot))
                return new AssemblyLocationResult(false, "无法确定该零件所属的产品文件夹。");
            owner = new ProductFolder(part.ProductId, part.ProductName, fallbackRoot);
            products.Insert(0, owner);
        }
        else
        {
            // Check the nominal product first, but also search the other
            // imported products because copied assemblies often keep a
            // cross-product reference to the original part path.
            products.Remove(owner);
            products.Insert(0, owner);
        }

        try
        {
            StatusText = $"正在 SolidWorks 中定位 {part.DisplayName}…";
            var result = await _assemblyLocator.LocateAsync(part, products);
            StatusText = result.Message;
            return result;
        }
        catch (Exception ex)
        {
            var result = new AssemblyLocationResult(false, $"SolidWorks 定位失败：{ex.Message}");
            StatusText = result.Message;
            return result;
        }
    }

    public async Task<AssemblyLocationResult> OpenPartInSolidWorksAsync(PartVariant part)
    {
        if (_assemblyLocator is null)
            return new AssemblyLocationResult(false, "当前程序未配置 SolidWorks 零件打开服务。");

        try
        {
            StatusText = $"正在 SolidWorks 中打开 {part.DisplayName}…";
            var result = await _assemblyLocator.OpenPartAsync(part);
            StatusText = result.Message;
            return result;
        }
        catch (Exception ex)
        {
            var result = new AssemblyLocationResult(false, $"SolidWorks 打开零件失败：{ex.Message}");
            StatusText = result.Message;
            return result;
        }
    }

    private void ConfigureBailian()
    {
        var result = _dialogs.ConfigureBailian(
            _credentialStore.Read(_bailianOptions.ApiKeyEnvironmentVariable) is { Length: > 0 },
            _bailianOptions.Model,
            _bailianOptions.Endpoint);
        if (!result.Accepted) return;
        if (result.DeleteExisting) _credentialStore.Delete(_bailianOptions.ApiKeyEnvironmentVariable);
        else if (!string.IsNullOrWhiteSpace(result.ApiKey))
            _credentialStore.Save(_bailianOptions.ApiKeyEnvironmentVariable, result.ApiKey);
        if (!string.IsNullOrWhiteSpace(result.Model)) _bailianOptions.Model = result.Model.Trim();
        if (!string.IsNullOrWhiteSpace(result.Endpoint)) _bailianOptions.Endpoint = result.Endpoint.Trim();
        _settingsStore.Save(_bailianOptions);
        OnPropertyChanged(nameof(CloudStatus));
        StatusText = result.DeleteExisting
            ? "已清除 DASHSCOPE_API_KEY，将使用本地模板。"
            : $"百炼设置已保存：模型 {_bailianOptions.Model}，API Key 已写入用户环境变量。";
    }

    private async Task ClearCurrentDataAsync()
    {
        var inputs = ChatAttachments.Count > 0
            ? CreateAnalysisInputs(ChatAttachments)
            : _report?.Products.Select(x => new AnalysisInput(x)).ToArray()
              ?? Products.Select(x => new AnalysisInput(x.Product)).ToArray();
        if (inputs.Count == 0) return;
        var sourceNames = ChatAttachments.Count > 0
            ? ChatAttachments.Select(x => x.Name).ToArray()
            : inputs.Select(x => x.Product.Name).ToArray();
        if (!_dialogs.ConfirmClearCurrentData(sourceNames)) return;

        var knownVariants = _report?.Variants ?? Variants.ToArray();
        var started = DateTimeOffset.Now;
        try
        {
            IsBusy = true;
            ProgressValue = 0;
            StatusText = "正在清除当前产品数据与缓存…";
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            var progress = new Progress<ProgressUpdate>(update =>
            {
                StatusText = update.Message;
                ProgressValue = update.Percent;
                ElapsedText = $"清理用时 {(DateTimeOffset.Now - started):hh\\:mm\\:ss}";
            });
            var result = await Task.Run(
                () => _coordinator.ClearAnalysisDataAsync(
                    inputs,
                    knownVariants,
                    _cacheDirectory,
                    progress,
                    _cancellation.Token),
                _cancellation.Token);

            ResetCurrentAnalysisState();
            var restoredPreviousReport = TryRestorePreviousReport();
            StatusText = restoredPreviousReport
                ? "当前数据已删除，已恢复上一组产品分析结果。"
                : result.Warnings.Count == 0
                    ? $"已清除 {result.ProductCount} 个当前数据源；重新导入后将按首次分析重新提取。"
                    : $"当前数据已清除，但有 {result.Warnings.Count} 项缓存未能删除，请查看提示。";
            _dialogs.ShowInformation(
                $"清理完成。\n\n" +
                $"数据源：{result.ProductCount} 个\n" +
                $"数据库配置记录：{result.DeletedVariantCount} 条\n" +
                $"历史报告：{result.DeletedReportCount} 份\n" +
                $"特征/点云缓存目录：{result.DeletedFeatureCacheDirectoryCount} 个\n" +
                $"相似度评分缓存：{result.DeletedSimilarityScoreCount} 条\n\n" +
                "源 SolidWorks 文件、百炼 API Key 和模型设置均未删除。" +
                (result.Warnings.Count == 0
                    ? ""
                    : $"\n\n未完成项：\n{string.Join("\n", result.Warnings.Take(5))}"));
        }
        catch (OperationCanceledException)
        {
            StatusText = "清理已取消；部分缓存可能已经删除。";
        }
        catch (Exception ex)
        {
            StatusText = "当前数据清理未完整完成。";
            _dialogs.ShowError($"清理未完整完成：{ex.Message}\n\n源 SolidWorks 文件未被修改。请关闭 SolidWorks 后重试。");
        }
        finally
        {
            _cancellation?.Dispose();
            _cancellation = null;
            IsBusy = false;
            RaiseCommands();
        }
    }

    private void ResetCurrentAnalysisState()
    {
        ClosePartData();
        _report = null;
        _currentReportSourcePaths = [];
        _isExtractionCurrent = false;
        _chatEvidence.Clear();
        ChatAttachments.Clear();
        Products.Clear();
        Matches.Clear();
        SharedMatches.Clear();
        MirroredMatches.Clear();
        Variants.Clear();
        UniqueParts.Clear();
        Issues.Clear();
        AssemblyReferences.Clear();
        AiSections.Clear();
        SelectedProduct = null;
        SelectedVariant = null;
        SetSelectedMatches([]);
        AreAllProductsChecked = false;
        SearchText = "";
        SharedSearchText = "";
        MirrorSearchText = "";
        UniqueSearchText = "";
        VariantSearchText = "";
        AssemblyReferenceSearchText = "";
        ProgressValue = 0;
        ElapsedText = "";
        AiStreamText = "请先提取数据；完成后再点击“AI分析”生成全局报告。";
        ChatDraft = "";
        ChatMessages.Clear();
        ChatMessages.Add(new ChatMessageItem("assistant",
            "当前数据与缓存已清除。请重新导入文件，先点击“提取数据”，再点击“AI分析”。"));
        ChatScrollVersion++;
        NotifySummary();
        NotifyAi();
        MatchesView.Refresh();
        SharedMatchesView.Refresh();
        MirroredMatchesView.Refresh();
        UniquePartsView.Refresh();
        VariantsView.Refresh();
        AssemblyReferencesView.Refresh();
    }

    private async Task ExtractDataAsync()
    {
        if (ChatAttachments.Count == 0) return;
        var started = DateTimeOffset.Now;
        try
        {
            IsBusy = true;
            IsAiStreaming = true;
            ProgressValue = 0;
            AiStreamText = "正在调用 SolidWorks 提取3D数据并计算相似度…\n\n此阶段不调用大模型。";
            StatusText = $"正在提取数据：共 {ChatAttachments.Count} 个数据源…";
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            _chatEvidence.Clear();
            foreach (var source in ChatAttachments) source.Status = "正在提取数据…";

            var progress = new Progress<ProgressUpdate>(update =>
            {
                StatusText = update.Message;
                ProgressValue = update.Percent;
                ElapsedText = $"已用时 {(DateTimeOffset.Now - started):hh\\:mm\\:ss}";
            });
            var inputs = CreateAnalysisInputs(ChatAttachments);
            var report = await _coordinator.ExtractAndScoreInputsAsync(
                inputs, _cacheDirectory, new SimilarityOptions(), progress, _cancellation.Token);
            ApplyReport(report, streamAi: false);
            AiStreamText = "数据提取和相似度计算已完成。\n\n现在可以点击“AI分析”生成全局工程报告。";
            StatusText = $"数据提取完成：{report.Variants.Count} 个配置，{report.Matches.Count} 组候选";
            ElapsedText = $"总耗时 {report.Elapsed:hh\\:mm\\:ss}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText = "数据提取已取消。";
        }
        catch (Exception ex)
        {
            StatusText = "数据提取失败。";
            _dialogs.ShowError($"数据提取未完成：{ex.Message}");
        }
        finally
        {
            IsAiStreaming = false;
            _cancellation?.Dispose();
            _cancellation = null;
            IsBusy = false;
        }
    }

    private async Task RunAiAsync()
    {
        if (_report is null) return;
        var started = DateTimeOffset.Now;
        try
        {
            IsBusy = true;
            IsAiStreaming = true;
            ProgressValue = 0;
            AiStreamText = "正在根据已提取数据生成 AI 全局报告…";
            StatusText = "正在生成 AI 全局报告；不会重新打开 SolidWorks…";
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            var progress = new Progress<ProgressUpdate>(update =>
            {
                StatusText = update.Message;
                ProgressValue = update.Percent;
                ElapsedText = $"AI用时 {(DateTimeOffset.Now - started):hh\\:mm\\:ss}";
            });
            var report = await _coordinator.GenerateNarrativeAsync(
                _report, progress, _cancellation.Token);
            _report = report;
            NotifyAi();
            await StreamAiTextAsync(FormatNarrative(report), _cancellation.Token);
            StatusText = report.Narrative.UsedCloudModel
                ? $"AI分析完成：{report.Narrative.Source}"
                : "AI服务不可用，已生成本地模板报告";
            ElapsedText = $"AI用时 {(DateTimeOffset.Now - started):hh\\:mm\\:ss}";
            ProgressValue = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText = "AI分析已取消。";
        }
        catch (Exception ex)
        {
            StatusText = "AI分析失败。";
            _dialogs.ShowError($"AI分析未完成：{ex.Message}");
        }
        finally
        {
            IsAiStreaming = false;
            _cancellation?.Dispose();
            _cancellation = null;
            IsBusy = false;
        }
    }

    internal static IReadOnlyList<AnalysisInput> CreateAnalysisInputs(IEnumerable<ChatAttachmentItem> sources)
    {
        var result = new List<AnalysisInput>();
        var folderProductIds = new HashSet<Guid>();
        foreach (var source in sources)
        {
            var input = CreateAnalysisInput(source);
            if (source.IsFolder && !folderProductIds.Add(input.Product.Id))
                continue;
            result.Add(input);
        }
        var products = ProductVariantScope.EnsureDistinctProductNames(
            result.Select(input => input.Product).ToArray());
        for (var index = 0; index < result.Count; index++)
            result[index] = result[index] with { Product = products[index] };
        return result;
    }

    internal static AnalysisInput CreateAnalysisInput(ChatAttachmentItem source)
    {
        if (source.IsFolder)
            return new AnalysisInput(ProductFolder.Create(ResolveProductBundleRoot(source.Path)));
        var seed = ProductFolder.Create(source.Path);
        var parent = Path.GetDirectoryName(source.Path) ?? Environment.CurrentDirectory;
        var product = seed with
        {
            Name = Path.GetFileNameWithoutExtension(source.Path),
            RootPath = parent
        };
        return new AnalysisInput(product, [source.Path]);
    }

    internal static string ResolveProductBundleRoot(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);
        return fullPath;
    }

    private static bool ContainsFileType(string rootPath, Func<string, bool> acceptsExtension)
    {
        try
        {
            return Directory.EnumerateFiles(rootPath, "*.*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })
                .Any(path => acceptsExtension(Path.GetExtension(path).ToUpperInvariant()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool CanSendChat()
    {
        if (IsBusy || IsChatBusy || string.IsNullOrWhiteSpace(ChatDraft)) return false;
        return _report is not null &&
               (_selectedMatches.Count > 0 || _report.Variants.Count > 0 || _report.Matches.Count > 0);
    }

    private void ApplyReport(
        AnalysisReport report,
        bool streamAi,
        bool rememberCurrent = true,
        IReadOnlyList<string>? sourcePaths = null)
    {
        ClosePartData();
        if (rememberCurrent && _report is not null && _report.JobId != report.JobId)
        {
            _reportHistory.Add(new ReportSnapshot(_report, _currentReportSourcePaths));
            if (_reportHistory.Count > 5) _reportHistory.RemoveAt(0);
        }
        _report = report;
        DeleteHistoryCommand.RaiseCanExecuteChanged();
        _currentReportSourcePaths = sourcePaths ??
            (ChatAttachments.Count > 0
                ? ChatAttachments.Select(x => x.Path).ToArray()
                : report.Products.Select(x => x.RootPath).ToArray());
        _isExtractionCurrent = true;
        Replace(Products, report.Products.Select(CreateProductItem));
        Replace(Matches, report.Matches);
        Replace(SharedMatches, report.SharedMatches);
        Replace(MirroredMatches, report.MirroredMatches);
        Replace(Variants, report.Variants);
        Replace(UniqueParts, report.UniqueParts);
        Replace(Issues, report.Issues);
        Replace(AssemblyReferences, report.Issues.Where(IsAssemblyReferenceIssue));
        foreach (var attachment in ChatAttachments)
        {
            var evidence = FindReportEvidenceForSource(attachment);
            if (evidence.Length == 0)
            {
                attachment.Status = "已处理 · 未获得可分析零件";
                continue;
            }
            _chatEvidence[attachment.Path] = evidence;
            attachment.Status = $"提取完成 · {evidence.Length} 配置";
        }
        SelectedProduct = Products.FirstOrDefault();
        SynchronizeAllProductsCheck();
        SetSelectedMatches([]);
        SelectedVariant = Variants.FirstOrDefault(x => x.IsComparisonEligible) ?? Variants.FirstOrDefault();
        NotifySummary();
        NotifyAi();
        MatchesView.Refresh();
        SharedMatchesView.Refresh();
        MirroredMatchesView.Refresh();
        UniquePartsView.Refresh();
        VariantsView.Refresh();
        AssemblyReferencesView.Refresh();
        AiStreamText = report.Narrative.ExecutiveSummary.Length == 0
            ? "数据已提取。点击“AI分析”后在这里生成全局报告。"
            : FormatNarrative(report);
        if (streamAi && report.Narrative.ExecutiveSummary.Length > 0)
            _ = StreamAiTextAsync(FormatNarrative(report), CancellationToken.None);
        if (_analysisStore is not null) _ = RefreshHistoryAsync();
    }

    private async Task StreamAiTextAsync(string text, CancellationToken cancellationToken)
    {
        AiStreamText = "";
        var step = text.Length > 2200 ? 12 : 6;
        for (var i = 0; i < text.Length; i += step)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AiStreamText += text.Substring(i, Math.Min(step, text.Length - i));
            await Task.Delay(12, cancellationToken);
        }
    }

    private static string FormatNarrative(AnalysisReport report)
    {
        var narrative = report.Narrative;
        var builder = new StringBuilder();
        builder.AppendLine("01  全局结论");
        builder.AppendLine($"- {Emphasize(BuildVerdictLine(report))}");
        builder.AppendLine($"- {Emphasize(narrative.ExecutiveSummary)}");
        AppendSection(builder, "02  数据范围与可信度",
            narrative.SimilarityExplanations.Concat(narrative.Risks).ToArray());
        AppendSection(builder, "03  通用零件分析", narrative.Differences);
        AppendSection(builder, "04  通用性分布", narrative.ProcessReuseAssessments);
        AppendSection(builder, "05  优先行动清单", narrative.Recommendations);
        builder.AppendLine();
        builder.AppendLine($"来源：{narrative.Source}");
        builder.AppendLine("说明：AI 只解释算法证据，不修改分数和等级；所有结论均需工程师确认。");
        return builder.ToString().TrimEnd();
    }

    private static string BuildVerdictLine(AnalysisReport report)
    {
        if (report.Matches.Count == 0)
            return report.SharedMatches.Count > 0
                ? $"【已有通用基础】发现 {report.SharedMatches.Count} 个通用零件，但没有新的跨产品相似候选。"
                : "【不通用】未发现跨产品候选；请核对导入范围或补充样本。";
        var high = report.Matches.Count(x => x.Level == SimilarityLevel.HighReuse);
        var adaptation = report.Matches.Count(x => x.Level == SimilarityLevel.AdaptationReuse);
        var reference = report.Matches.Count(x => x.Level == SimilarityLevel.ProcessReference);
        var low = report.Matches.Count(x => x.Level == SimilarityLevel.Unique);
        if (high > 0)
            return $"【存在高度通用候选】全部 {report.Matches.Count} 个零件级候选中，高度通用 {high}、改型通用 {adaptation}、不通用 {reference + low}；另有 {report.SharedMatches.Count} 个通用零件。";
        if (adaptation > 0)
            return $"【以改型通用为主】全部 {report.Matches.Count} 个零件级候选中，改型通用 {adaptation}、不通用 {reference + low}；另有 {report.SharedMatches.Count} 个通用零件。";
        if (reference > 0)
            return $"【不通用】全部 {report.Matches.Count} 个零件级候选均未达到通用条件；另有 {report.SharedMatches.Count} 个通用零件。";
        return $"【不通用】全部 {report.Matches.Count} 组均未达到通用条件。";
    }

    private static void AppendSection(StringBuilder builder, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        builder.AppendLine();
        builder.AppendLine(title);
        foreach (var item in items) builder.AppendLine($"- {Emphasize(item)}");
    }

    private static string Emphasize(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;
        var result = text;
        var replacements = new Dictionary<string, string>
        {
            ["不可直接复用"] = "【不通用】",
            ["不能直接复用"] = "【不通用】",
            ["不能视为直接互换"] = "【不通用】",
            ["仅作结构参考"] = "【不通用】",
            ["结构参考"] = "【不通用】",
            ["尺寸不匹配"] = "【尺寸不匹配】",
            ["尺寸差异"] = "【尺寸差异】",
            ["材料未知"] = "【材料未知】",
            ["材料冲突"] = "【材料冲突】",
            ["公差缺失"] = "【公差缺失】",
            ["工程图约束差异"] = "【工程图约束差异】",
            ["需工程师确认"] = "【需工程师确认】"
        };
        foreach (var (needle, replacement) in replacements)
        {
            if (result.Contains(replacement, StringComparison.OrdinalIgnoreCase)) continue;
            result = result.Replace(needle, replacement, StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }

    public void AddChatFiles(IEnumerable<string> paths)
    {
        var sources = new List<string>();
        foreach (var candidate in paths)
        {
            if (File.Exists(candidate))
            {
                if (ChatFileExtensions.Contains(Path.GetExtension(candidate)))
                    sources.Add(Path.GetFullPath(candidate));
            }
            else if (Directory.Exists(candidate))
            {
                try
                {
                    if (Directory.EnumerateFiles(candidate, "*.*", SearchOption.AllDirectories)
                        .Any(x => ChatFileExtensions.Contains(Path.GetExtension(x))))
                        sources.Add(Path.GetFullPath(candidate));
                    else
                        StatusText = $"文件夹中没有支持的工程文件：{candidate}";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StatusText = $"无法读取拖入文件夹：{ex.Message}";
                }
            }
        }

        var added = 0;
        foreach (var source in sources
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .Take(20))
        {
            if (ChatAttachments.Any(x => x.Path.Equals(source, StringComparison.OrdinalIgnoreCase))) continue;
            var attachment = new ChatAttachmentItem(source);
            if (ChatAttachments.Any(existing => existing.IsFolder && IsPathWithin(source, existing.Path))) continue;
            if (attachment.IsFolder)
            {
                foreach (var covered in ChatAttachments.Where(existing => IsPathWithin(existing.Path, source)).ToArray())
                    ChatAttachments.Remove(covered);
            }
            ChatAttachments.Add(attachment);
            added++;
        }
        if (added > 0)
        {
            _isExtractionCurrent = false;
            _chatEvidence.Clear();
            foreach (var source in ChatAttachments) source.Status = source.IsFolder
                ? "产品文件夹 · 等待提取"
                : "工程文件 · 等待提取";
            IsChatExpanded = true;
            StatusText = $"已导入 {added} 个数据源；请先点击右侧“提取数据”。";
            ExtractDataCommand.RaiseCanExecuteChanged();
            RunAiCommand.RaiseCanExecuteChanged();
            SendChatCommand.RaiseCanExecuteChanged();
            ClearCurrentDataCommand.RaiseCanExecuteChanged();
        }
        else
        {
            StatusText = "没有新增支持的数据源。可拖入工程文件或包含工程文件的产品文件夹。";
        }
    }

    private void ToggleChatPanel() => IsChatExpanded = !IsChatExpanded;

    private void ClearChat()
    {
        ChatMessages.Clear();
        ChatMessages.Add(new ChatMessageItem("assistant",
            "新会话已开始。当前导入的数据源和全局分析结果保持不变，可以继续询问零件、差异、风险或通用性问题。"));
        ChatScrollVersion++;
        ClearChatCommand.RaiseCanExecuteChanged();
        ShowHistoryCommand.RaiseCanExecuteChanged();
        RestoreHistoryCommand.RaiseCanExecuteChanged();
        DeleteHistoryCommand.RaiseCanExecuteChanged();
    }

    private void RemoveChatAttachment(ChatAttachmentItem attachment)
    {
        ChatAttachments.Remove(attachment);
        var remainingPaths = ChatAttachments.Select(x => x.Path).ToArray();
        if (TryRestorePreviousReport(remainingPaths))
        {
            StatusText = $"已移除当前数据源：{attachment.Name}；已恢复上一组产品分析结果。";
            return;
        }
        _isExtractionCurrent = false;
        _chatEvidence.Clear();
        foreach (var source in ChatAttachments) source.Status = source.IsFolder
            ? "产品文件夹 · 等待重新提取"
            : "工程文件 · 等待重新提取";
        StatusText = $"已移除数据源：{attachment.Name}";
        ExtractDataCommand.RaiseCanExecuteChanged();
        RunAiCommand.RaiseCanExecuteChanged();
        SendChatCommand.RaiseCanExecuteChanged();
        ClearCurrentDataCommand.RaiseCanExecuteChanged();
    }

    private bool TryRestorePreviousReport(IReadOnlyCollection<string>? desiredSourcePaths = null)
    {
        if (_reportHistory.Count == 0) return false;
        var desired = desiredSourcePaths?
            .Select(Path.GetFullPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var index = -1;
        for (var candidate = _reportHistory.Count - 1; candidate >= 0; candidate--)
        {
            if (desired is null || desired.Count == 0)
            {
                index = candidate;
                break;
            }
            var snapshotPaths = _reportHistory[candidate].SourcePaths
                .Select(Path.GetFullPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (snapshotPaths.SetEquals(desired))
            {
                index = candidate;
                break;
            }
        }
        if (index < 0) return false;

        var snapshot = _reportHistory[index];
        _reportHistory.RemoveRange(index, _reportHistory.Count - index);
        ChatAttachments.Clear();
        foreach (var path in snapshot.SourcePaths.Where(path => File.Exists(path) || Directory.Exists(path)))
            ChatAttachments.Add(new ChatAttachmentItem(path));
        _chatEvidence.Clear();
        ApplyReport(
            snapshot.Report,
            streamAi: false,
            rememberCurrent: false,
            sourcePaths: snapshot.SourcePaths);
        return true;
    }

    private PartVariant[] FindReportEvidenceForSource(ChatAttachmentItem source)
    {
        if (_report is null) return [];
        var productId = CreateAnalysisInput(source).Product.Id;
        return _report.Variants.Where(variant => variant.ProductId == productId)
            .ToArray();
    }

    private static bool IsPathWithin(string filePath, string folderPath)
    {
        try
        {
            var file = Path.GetFullPath(filePath);
            var folder = Path.GetFullPath(folderPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return file.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private async Task SendChatAsync()
    {
        var question = ChatDraft.Trim();
        if (question.Length == 0) return;
        var scopeKey = CurrentChatScopeKey();
        var history = ChatMessages.Where(x => x.ScopeKey == scopeKey).TakeLast(8)
            .Select(x => new EngineeringChatTurn(x.Role, x.Content))
            .ToArray();
        ChatDraft = "";
        IsChatBusy = true;
        IsChatExpanded = true;
        _chatCancellation?.Cancel();
        _chatCancellation?.Dispose();
        _chatCancellation = new CancellationTokenSource();

        ChatMessages.Add(new ChatMessageItem("user", question, scopeKey));
        var assistant = new ChatMessageItem("assistant", "正在读取本地工程证据…", scopeKey);
        ChatMessages.Add(assistant);
        ChatScrollVersion++;
        ClearChatCommand.RaiseCanExecuteChanged();

        try
        {
            var (parts, comparisons, evidenceNotice, selectionScoped) =
                await ResolveChatEvidenceAsync(_chatCancellation.Token);
            if (parts.Count == 0 && comparisons.Count == 0)
            {
                assistant.Content = evidenceNotice.Length > 0
                    ? evidenceNotice
                    : "没有可用于回答的 CAD 证据。请先运行产品分析，或拖入能够正常打开的 SLDPRT/SLDASM 文件。";
                ChatScrollVersion++;
                return;
            }

            var answer = await _narrator.AskAsync(
                new EngineeringQuestionRequest(
                    question,
                    parts,
                    comparisons,
                    history,
                    selectionScoped ? null : _report,
                    selectionScoped ? "selected-comparisons" : "global"),
                _chatCancellation.Token);
            assistant.Content = "";
            var output = answer.Length > 6000 ? answer[..6000] + "…" : answer;
            for (var i = 0; i < output.Length; i += 8)
            {
                _chatCancellation.Token.ThrowIfCancellationRequested();
                assistant.Content += output.Substring(i, Math.Min(8, output.Length - i));
                ChatScrollVersion++;
                await Task.Delay(10, _chatCancellation.Token);
            }
            StatusText = $"工程问答完成：{_bailianOptions.Model}";
        }
        catch (OperationCanceledException)
        {
            assistant.Content = "本次问答已取消。";
        }
        catch (Exception ex)
        {
            assistant.Content = $"问答未完成：{ex.Message}\n\n没有足够证据时系统不会生成推测性结论。";
        }
        finally
        {
            IsChatBusy = false;
            ChatScrollVersion++;
        }
    }

    private async Task<(IReadOnlyList<PartVariant> Parts, IReadOnlyList<SimilarityBreakdown> Comparisons, string Notice, bool SelectionScoped)>
        ResolveChatEvidenceAsync(CancellationToken cancellationToken)
    {
        if (_selectedMatches.Count > 0)
        {
            var selected = _selectedMatches.ToArray();
            var selectedParts = selected.SelectMany(x => new[] { x.Left, x.Right })
                .DistinctBy(x => x.Id).ToArray();
            return (selectedParts, selected, "", true);
        }

        if (_report is not null &&
            (ChatAttachments.Count == 0 || ChatAttachments.All(x => _chatEvidence.ContainsKey(x.Path))))
        {
            return (_report.Variants.Where(x => x.IsComparisonEligible).ToArray(),
                _report.Matches, "", false);
        }

        if (ChatAttachments.Count == 0)
            return ([], [], "当前没有分析结果或问答附件。请先添加证据。", false);

        var allParts = new List<PartVariant>();
        var notices = new List<string>();
        foreach (var attachment in ChatAttachments.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_chatEvidence.TryGetValue(attachment.Path, out var cached))
            {
                allParts.AddRange(cached);
                continue;
            }

            attachment.Status = "正在本机提取…";
            var input = CreateAnalysisInput(attachment);
            var extraction = await _extractor.ExtractAsync(
                new ExtractionRequest([input.Product], _cacheDirectory, false, input.SourceFiles),
                null,
                cancellationToken);
            var eligible = extraction.Variants.Where(x => x.IsComparisonEligible).ToArray();
            if (eligible.Length > 0)
            {
                _chatEvidence[attachment.Path] = eligible;
                allParts.AddRange(eligible);
                attachment.Status = $"已提取 · {eligible.Length} 个零件配置";
            }
            else
            {
                attachment.Status = "没有获得可分析零件";
                var issue = extraction.Issues.FirstOrDefault();
                notices.Add(issue is null
                    ? $"{attachment.Name} 没有提取到可分析零件。"
                    : $"{attachment.Name}：{issue.Message}");
            }
        }

        var parts = allParts
            .DistinctBy(x => x.Id)
            .ToArray();
        var comparisons = parts.Select(x => x.ProductId).Distinct().Count() >= 2
            ? await Task.Run(
                () => _similarityEngine.FindMatches(
                    parts, new SimilarityOptions(), null, cancellationToken),
                cancellationToken)
            : [];
        return (parts, comparisons, string.Join("\n", notices), false);
    }

    private string CurrentChatScopeKey()
    {
        if (_selectedMatches.Count == 0) return "global";
        var ids = _selectedMatches
            .Select(x => string.CompareOrdinal(x.Left.Id.ToString("N"), x.Right.Id.ToString("N")) <= 0
                ? $"{x.Left.Id:N}-{x.Right.Id:N}"
                : $"{x.Right.Id:N}-{x.Left.Id:N}")
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        return "selected:" + string.Join("|", ids);
    }

    private bool FilterMatch(object value)
    {
        if (value is not SimilarityBreakdown match || string.IsNullOrWhiteSpace(SearchText)) return true;
        var term = SearchText.Trim();
        return match.Left.Alias.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               match.Right.Alias.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               match.Left.ProductName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               match.Right.ProductName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               BailianNarrator.LevelText(match.Level).Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private bool FilterSharedMatch(object value)
    {
        if (value is not SimilarityBreakdown match || string.IsNullOrWhiteSpace(SharedSearchText)) return true;
        var term = SharedSearchText.Trim();
        var status = PartLevelMatchAggregator.IsSamePhysicalFile(match.Left, match.Right)
            ? "文件一致 已确认"
            : "高置信候选 需确认";
        return Contains(match.Left.ProductName, term) ||
               Contains(match.Right.ProductName, term) ||
               Contains(match.Left.Alias, term) ||
               Contains(match.Right.Alias, term) ||
               Contains(match.Left.ConfigurationName, term) ||
               Contains(match.Right.ConfigurationName, term) ||
               Contains(status, term);
    }

    private bool FilterMirroredMatch(object value)
    {
        if (value is not SimilarityBreakdown match || string.IsNullOrWhiteSpace(MirrorSearchText)) return true;
        var term = MirrorSearchText.Trim();
        return Contains(match.Left.ProductName, term) ||
               Contains(match.Right.ProductName, term) ||
               Contains(match.Left.Alias, term) ||
               Contains(match.Right.Alias, term) ||
               Contains(match.Left.ConfigurationName, term) ||
               Contains(match.Right.ConfigurationName, term) ||
               Contains("镜像件", term);
    }

    private bool FilterUniquePart(object value)
    {
        if (value is not PartVariant part || string.IsNullOrWhiteSpace(UniqueSearchText)) return true;
        var term = UniqueSearchText.Trim();
        return MatchesPartSearch(part, term);
    }

    private bool FilterVariant(object value)
    {
        if (value is not PartVariant part || string.IsNullOrWhiteSpace(VariantSearchText)) return true;
        var term = VariantSearchText.Trim();
        return MatchesPartSearch(part, term) || Contains(part.SourcePath, term);
    }

    private bool FilterAssemblyReference(object value)
    {
        if (value is not ExtractionIssue issue ||
            string.IsNullOrWhiteSpace(AssemblyReferenceSearchText))
            return true;
        var term = AssemblyReferenceSearchText.Trim();
        return Contains(issue.Code, term) ||
               Contains(issue.Message, term) ||
               Contains(issue.SourcePath, term) ||
               Contains(issue.SourceAssemblyPath, term) ||
               Contains(issue.ConfigurationName, term);
    }

    private static bool IsAssemblyReferenceIssue(ExtractionIssue issue) =>
        issue.Code is "ASSEMBLY_REFERENCE_MISSING" or
            "ASSEMBLY_EXTERNAL_REFERENCE_EXCLUDED" or
            "ASSEMBLY_CROSS_PRODUCT_REFERENCE_EXCLUDED" or
            "VARIANT_PRODUCT_PATH_MISMATCH_EXCLUDED";

    private static bool MatchesPartSearch(PartVariant part, string term) =>
        Contains(part.ProductName, term) ||
        Contains(part.DisplayName, term) ||
        Contains(part.Alias, term) ||
        Contains(part.ConfigurationName, term) ||
        Contains(part.MaterialName, term) ||
        Contains(ManufacturingText(part.Manufacturing.Kind), term) ||
        Contains(ConfigurationRoleText(part.ConfigurationRole), term);

    private static string ManufacturingText(ManufacturingKind kind) => kind switch
    {
        ManufacturingKind.Machined => "机加工件",
        ManufacturingKind.SheetMetal => "钣金件",
        _ => "未知"
    };

    private static string ConfigurationRoleText(ConfigurationRole role) => role switch
    {
        ConfigurationRole.Design => "设计配置",
        ConfigurationRole.FlatPattern => "展开图",
        ConfigurationRole.Preview => "预览配置",
        _ => role.ToString()
    };

    private static bool Contains(string? value, string term) =>
        !string.IsNullOrWhiteSpace(value) && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source) target.Add(item);
    }

    private void NotifySummary()
    {
        OnPropertyChanged(nameof(VariantCount));
        OnPropertyChanged(nameof(ComparablePartCount));
        OnPropertyChanged(nameof(ExtractedVariantCount));
        OnPropertyChanged(nameof(SharedPartCount));
        OnPropertyChanged(nameof(MirroredPartCount));
        OnPropertyChanged(nameof(AssemblyReferenceCount));
        OnPropertyChanged(nameof(ConfirmedPublicPartCount));
        OnPropertyChanged(nameof(HighConfidencePublicPartCount));
        OnPropertyChanged(nameof(ProductPartCountSummary));
        OnPropertyChanged(nameof(HighReuseCount));
        OnPropertyChanged(nameof(AdaptationCount));
        OnPropertyChanged(nameof(Candidate90PlusCount));
        OnPropertyChanged(nameof(Candidate80To90Count));
        OnPropertyChanged(nameof(Candidate70To80Count));
        OnPropertyChanged(nameof(UniqueCount));
        ExportCommand.RaiseCanExecuteChanged();
        PreviewPayloadCommand.RaiseCanExecuteChanged();
        RunAiCommand.RaiseCanExecuteChanged();
        ShowMatchDataCommand.RaiseCanExecuteChanged();
        ShowVariantDataCommand.RaiseCanExecuteChanged();
        RaiseCommands();
    }

    private void NotifyAi()
    {
        RefreshAiSections();
        OnPropertyChanged(nameof(AiNarrative));
        OnPropertyChanged(nameof(AiSource));
        OnPropertyChanged(nameof(AiReportMeta));
        OnPropertyChanged(nameof(AiUsedCloud));
        OnPropertyChanged(nameof(HasAiReport));
        OnPropertyChanged(nameof(AiVerdict));
        OnPropertyChanged(nameof(AiExecutiveSummary));
        OnPropertyChanged(nameof(AiBestCandidate));
        OnPropertyChanged(nameof(AiScoreEvidence));
        OnPropertyChanged(nameof(AiReportFooter));
        OnPropertyChanged(nameof(AiTotalScore));
        OnPropertyChanged(nameof(AiGeometryScore));
        OnPropertyChanged(nameof(AiDimensionScore));
        OnPropertyChanged(nameof(AiHighReuseCount));
        OnPropertyChanged(nameof(AiEvidenceCoverage));
        OnPropertyChanged(nameof(AiLevelText));
        OnPropertyChanged(nameof(AiBestTotalScore));
        OnPropertyChanged(nameof(AiBestGeometryScore));
        OnPropertyChanged(nameof(AiBestDimensionScore));
        OnPropertyChanged(nameof(AiBestEvidenceCoverage));
        OnPropertyChanged(nameof(AiLeftPartLabel));
        OnPropertyChanged(nameof(AiRightPartLabel));
        RunAiCommand.RaiseCanExecuteChanged();
        ShowMatchDataCommand.RaiseCanExecuteChanged();
        ShowVariantDataCommand.RaiseCanExecuteChanged();
    }

    private void RefreshAiSections()
    {
        AiSections.Clear();
        if (_report is null || string.IsNullOrWhiteSpace(_report.Narrative.ExecutiveSummary)) return;

        var narrative = _report.Narrative;
        AddAiSection("二、数据范围与可信度", "#2563EB",
            narrative.SimilarityExplanations.Concat(narrative.Risks), 7,
            "当前没有足够数据判断分析范围与可信度。");
        AddAiSection("三、通用零件分析", "#059669", narrative.Differences, 6,
            "当前没有识别到通用零件统计。");
        AddAiSection("四、通用性分布", "#D97706", narrative.ProcessReuseAssessments, 6,
            "当前没有形成可统计的跨产品通用候选。");
        AddAiSection("五、优先行动清单", "#7C3AED", narrative.Recommendations, 6,
            "补齐关键几何和尺寸证据后重新生成全局报告。");
    }

    private void AddAiSection(
        string title,
        string accent,
        IEnumerable<string> source,
        int maximum,
        string fallback)
    {
        var items = source
            .Select(CleanAiItem)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maximum)
            .ToArray();
        AiSections.Add(new AiReportSection(title, accent, items.Length == 0 ? [fallback] : items));
    }

    private static string CleanAiItem(string text)
    {
        var cleaned = text.Trim();
        while (cleaned.StartsWith('-') || cleaned.StartsWith('•') || cleaned.StartsWith('*'))
            cleaned = cleaned[1..].TrimStart();
        return Emphasize(cleaned);
    }

    private void RaiseCommands()
    {
        AddProductCommand.RaiseCanExecuteChanged();
        RemoveProductCommand.RaiseCanExecuteChanged();
        AnalyzeCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        ExportCommand.RaiseCanExecuteChanged();
        PreviewPayloadCommand.RaiseCanExecuteChanged();
        ConfigureBailianCommand.RaiseCanExecuteChanged();
        ClearCurrentDataCommand.RaiseCanExecuteChanged();
        ExtractDataCommand.RaiseCanExecuteChanged();
        RunAiCommand.RaiseCanExecuteChanged();
        SendChatCommand.RaiseCanExecuteChanged();
        ClearChatCommand.RaiseCanExecuteChanged();
    }

    private ProductListItem CreateProductItem(ProductFolder product)
    {
        var item = new ProductListItem(product);
        item.CheckedChanged += ProductItemOnCheckedChanged;
        return item;
    }

    private void ProductItemOnCheckedChanged(object? sender, EventArgs e)
    {
        if (!_updatingProductChecks) SynchronizeAllProductsCheck();
        RemoveProductCommand.RaiseCanExecuteChanged();
    }

    private void SynchronizeAllProductsCheck()
    {
        _updatingProductChecks = true;
        var allChecked = Products.Count > 0 && Products.All(x => x.IsChecked);
        SetProperty(ref _areAllProductsChecked, allChecked, nameof(AreAllProductsChecked));
        _updatingProductChecks = false;
        RemoveProductCommand.RaiseCanExecuteChanged();
    }

    private sealed record ReportSnapshot(
        AnalysisReport Report,
        IReadOnlyList<string> SourcePaths);

    public void Dispose()
    {
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _chatCancellation?.Cancel();
        _chatCancellation?.Dispose();
        _httpClient.Dispose();
    }
}
