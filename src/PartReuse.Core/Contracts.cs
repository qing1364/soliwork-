namespace PartReuse.Core;

public interface ICadExtractor
{
    Task<ExtractionResult> ExtractAsync(
        ExtractionRequest request,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default);
}

public interface IAssemblyLocator
{
    Task<AssemblyLocationResult> OpenPartAsync(
        PartVariant part,
        CancellationToken cancellationToken = default);

    Task<AssemblyLocationResult> LocateAsync(
        PartVariant part,
        IReadOnlyList<ProductFolder> products,
        CancellationToken cancellationToken = default);
}

public sealed record AssemblyLocationResult(
    bool Success,
    string Message,
    string? AssemblyPath = null,
    int SelectedOccurrenceCount = 0);

public interface ISimilarityEngine
{
    IReadOnlyDictionary<string, double> LastPerformanceSeconds { get; }
    int LastCacheHitCount { get; }
    int LastCacheMissCount { get; }
    SimilarityBreakdown Compare(PartVariant left, PartVariant right, SimilarityOptions? options = null);
    IReadOnlyList<SimilarityBreakdown> FindMatches(
        IReadOnlyList<PartVariant> variants,
        SimilarityOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default);
    IReadOnlyList<SimilarityBreakdown> RefineMatches(
        IReadOnlyList<SimilarityBreakdown> matches,
        SimilarityOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SimilarityOptions();
        var refinedOptions = options with { PointSampleLimit = options.RefinedPointSampleLimit };
        var result = new List<SimilarityBreakdown>(matches.Count);
        for (var index = 0; index < matches.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = matches[index];
            var refined = Compare(source.Left, source.Right, refinedOptions) with
            {
                InitialPointCloudScore = source.PointCloudScore,
                Reasons = source.Reasons.Append(
                    $"点云形状分达到 {options.PointRefinementThreshold:F1}，已从 {options.PointSampleLimit} 点初筛升级为 {options.RefinedPointSampleLimit} 点复核。")
                    .Distinct().ToArray()
            };
            result.Add(refined);
            progress?.Report(new ProgressUpdate(
                "refinement",
                $"正在用 {options.RefinedPointSampleLimit} 点复核 {source.Left.DisplayName} 与 {source.Right.DisplayName}（{index + 1}/{matches.Count}）",
                (index + 1) * 100d / Math.Max(1, matches.Count)));
        }
        return result;
    }
    int ClearCachedScores(
        string databasePath,
        IReadOnlyCollection<Guid> productIds);
}

public interface IAnalysisStore
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task SaveExtractionAsync(ExtractionResult result, CancellationToken cancellationToken = default);
    Task SaveReportAsync(AnalysisReport report, CancellationToken cancellationToken = default);
    Task<AnalysisReport?> TryGetLatestReportAsync(
        bool includePointCloud = true,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AnalysisHistorySummary>> ListReportsAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AnalysisHistorySummary>>([]);
    Task<AnalysisReport?> TryGetReportAsync(
        Guid jobId,
        bool includePointCloud = true,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<AnalysisReport?>(null);
    Task<bool> DeleteReportAsync(
        Guid jobId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
    Task<PartVariant?> TryGetCachedVariantAsync(
        Guid productId,
        string sourceHash,
        string configurationName,
        CancellationToken cancellationToken = default);
    Task<StoredProductDataClearResult> ClearProductDataAsync(
        IReadOnlyCollection<Guid> productIds,
        CancellationToken cancellationToken = default);
}

public interface IExcelReportExporter
{
    Task ExportAsync(AnalysisReport report, string outputPath, CancellationToken cancellationToken = default);
}

public interface IBailianNarrator
{
    string BuildSanitizedPayload(AnalysisReport report);
    Task<ReportNarrative> SummarizeAsync(
        AnalysisReport report,
        CancellationToken cancellationToken = default);
    Task<string> AskAsync(
        EngineeringQuestionRequest request,
        CancellationToken cancellationToken = default);
}

public interface ICredentialStore
{
    void Save(string target, string secret);
    string? Read(string target);
    void Delete(string target);
}
