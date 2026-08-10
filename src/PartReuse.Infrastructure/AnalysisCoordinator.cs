using System.Diagnostics;
using System.Security.Cryptography;
using PartReuse.Core;

namespace PartReuse.Infrastructure;

public sealed class AnalysisCoordinator(
    ICadExtractor extractor,
    ISimilarityEngine similarityEngine,
    IAnalysisStore store,
    IBailianNarrator narrator)
{
    public async Task<AnalysisReport?> TryLoadLatestReportAsync(CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken);
        return await store.TryGetLatestReportAsync(false, cancellationToken);
    }

    public async Task<PartVariant?> TryLoadVariantDetailsAsync(
        PartVariant variant,
        CancellationToken cancellationToken = default)
    {
        if (variant.Geometry.PointCloud.Count > 0) return variant;
        var cached = await store.TryGetCachedVariantAsync(
            variant.ProductId,
            variant.SourceHash,
            variant.ConfigurationName,
            cancellationToken);
        if (cached is null) return null;

        // The point-cloud store is keyed by product/hash/configuration. Multiple
        // byte-identical files can share that key, and historical rows may carry
        // an older path. Hydration may supplement heavy geometry only; it must
        // never replace the identity shown by the selected candidate.
        return cached with
        {
            Id = variant.Id,
            ProductId = variant.ProductId,
            ProductName = variant.ProductName,
            SourcePath = variant.SourcePath,
            SourceHash = variant.SourceHash,
            DisplayName = variant.DisplayName,
            ConfigurationName = variant.ConfigurationName,
            ConfigurationRole = variant.ConfigurationRole,
            SourceLastWriteUtc = variant.SourceLastWriteUtc
        };
    }

    public async Task SaveReportAsync(AnalysisReport report, CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken);
        await store.SaveReportAsync(report, cancellationToken);
    }

    public async Task<AnalysisDataClearResult> ClearAnalysisDataAsync(
        IReadOnlyList<AnalysisInput> inputs,
        IReadOnlyList<PartVariant> knownVariants,
        string cacheDirectory,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var productIds = inputs.Select(x => x.Product.Id).Distinct().ToArray();
        if (productIds.Length == 0) return new AnalysisDataClearResult();

        var warnings = new List<string>();
        progress?.Report(new ProgressUpdate("clear", "正在定位当前产品的本地缓存…", 0));
        var knownHashesByPath = knownVariants
            .Where(x => productIds.Contains(x.ProductId) && !string.IsNullOrWhiteSpace(x.SourcePath))
            .GroupBy(x => Path.GetFullPath(x.SourcePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.First().SourceHash, StringComparer.OrdinalIgnoreCase);
        var sourceFiles = EnumerateInputCadFiles(inputs, warnings);
        var sourceHashes = knownVariants
            .Where(x => productIds.Contains(x.ProductId))
            .Select(x => x.SourceHash)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var index = 0; index < sourceFiles.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sourcePath = sourceFiles[index];
            if (knownHashesByPath.TryGetValue(sourcePath, out var knownHash))
            {
                sourceHashes.Add(knownHash);
            }
            else
            {
                try
                {
                    await using var stream = new FileStream(sourcePath, new FileStreamOptions
                    {
                        Mode = FileMode.Open,
                        Access = FileAccess.Read,
                        Share = FileShare.ReadWrite | FileShare.Delete,
                        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                    });
                    sourceHashes.Add(Convert.ToHexString(
                        await SHA256.HashDataAsync(stream, cancellationToken)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings.Add($"无法计算缓存标识：{Path.GetFileName(sourcePath)}（{ex.Message}）");
                }
            }
            progress?.Report(new ProgressUpdate(
                "clear",
                $"正在定位缓存文件（{index + 1}/{sourceFiles.Count}）",
                sourceFiles.Count == 0 ? 55 : (index + 1d) / sourceFiles.Count * 55d));
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(new ProgressUpdate("clear", "正在删除当前产品的特征与点云缓存…", 60));
        var deletedFeatureDirectories = DeleteFeatureCacheDirectories(
            cacheDirectory, sourceHashes, warnings, cancellationToken);

        progress?.Report(new ProgressUpdate("clear", "正在清除提取记录和历史报告…", 78));
        var stored = await store.ClearProductDataAsync(productIds, cancellationToken);

        progress?.Report(new ProgressUpdate("clear", "正在清除相似度评分缓存…", 92));
        var deletedScores = similarityEngine.ClearCachedScores(
            Path.Combine(cacheDirectory, "similarity-cache.v1.db"), productIds);
        progress?.Report(new ProgressUpdate("clear", "当前产品数据与缓存已清除。", 100));

        return new AnalysisDataClearResult
        {
            ProductCount = productIds.Length,
            SourceFileCount = sourceFiles.Count,
            DeletedVariantCount = stored.DeletedVariantCount,
            DeletedReportCount = stored.DeletedReportCount,
            DeletedFeatureCacheDirectoryCount = deletedFeatureDirectories,
            DeletedSimilarityScoreCount = deletedScores,
            Warnings = warnings
        };
    }

    private static IReadOnlyList<string> EnumerateInputCadFiles(
        IReadOnlyList<AnalysisInput> inputs,
        ICollection<string> warnings)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            if (input.SourceFiles is { Count: > 0 })
            {
                foreach (var source in input.SourceFiles.Where(IsSupportedCadFile))
                    if (File.Exists(source)) files.Add(Path.GetFullPath(source));
                continue;
            }

            if (File.Exists(input.Product.RootPath) && IsSupportedCadFile(input.Product.RootPath))
            {
                files.Add(Path.GetFullPath(input.Product.RootPath));
                continue;
            }
            if (!Directory.Exists(input.Product.RootPath)) continue;
            try
            {
                foreach (var source in Directory.EnumerateFiles(
                             input.Product.RootPath,
                             "*.*",
                             new EnumerationOptions
                             {
                                 RecurseSubdirectories = true,
                                 IgnoreInaccessible = true,
                                 AttributesToSkip = FileAttributes.ReparsePoint
                             }).Where(IsSupportedCadFile))
                    files.Add(Path.GetFullPath(source));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"无法完整扫描 {input.Product.Name}：{ex.Message}");
            }
        }
        return files.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsSupportedCadFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".SLDPRT", StringComparison.OrdinalIgnoreCase) ||
               extension.Equals(".SLDASM", StringComparison.OrdinalIgnoreCase);
    }

    private static int DeleteFeatureCacheDirectories(
        string cacheDirectory,
        IReadOnlyCollection<string> sourceHashes,
        ICollection<string> warnings,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(cacheDirectory) || sourceHashes.Count == 0) return 0;
        var cacheRoot = Path.GetFullPath(cacheDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var roots = Directory.EnumerateDirectories(cacheRoot, "*", SearchOption.TopDirectoryOnly)
            .Prepend(cacheRoot)
            .ToArray();
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        foreach (var hash in sourceHashes)
        {
            targets.Add(Path.Combine(root, hash));
            targets.Add(Path.Combine(root, "assemblies", hash));
            targets.Add(Path.Combine(root, "drawings", hash));
            targets.Add(Path.Combine(root, "pdf", hash));
        }

        var deleted = 0;
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullTarget = Path.GetFullPath(target);
            if (!fullTarget.StartsWith(cacheRoot + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(fullTarget))
                continue;
            try
            {
                Directory.Delete(fullTarget, true);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"缓存目录删除失败：{fullTarget}（{ex.Message}）");
            }
        }
        return deleted;
    }

    public async Task<AnalysisReport> AnalyzeAsync(
        IReadOnlyList<ProductFolder> products,
        string cacheDirectory,
        SimilarityOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (products.Count < 2) throw new ArgumentException("至少需要选择两个产品文件夹。", nameof(products));
        return await AnalyzeInputsAsync(
            products.Select(product => new AnalysisInput(product)).ToArray(),
            cacheDirectory, options, progress, cancellationToken);
    }

    public Task<AnalysisReport> AnalyzeInputsAsync(
        IReadOnlyList<AnalysisInput> inputs,
        string cacheDirectory,
        SimilarityOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        // SolidWorks extraction already owns a dedicated STA thread, but the stages after
        // extraction (persistence, candidate recall, point-cloud alignment and report
        // serialization) contain substantial synchronous CPU work. Run the complete
        // orchestration on the default scheduler so a WPF caller can always keep pumping
        // its dispatcher, including when every async dependency completes synchronously
        // because the extraction cache is warm.
        return Task.Run(
            () => AnalyzeInputsCoreAsync(
                inputs, cacheDirectory, options, progress, true, cancellationToken),
            cancellationToken);
    }

    public Task<AnalysisReport> ExtractAndScoreInputsAsync(
        IReadOnlyList<AnalysisInput> inputs,
        string cacheDirectory,
        SimilarityOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(
            () => AnalyzeInputsCoreAsync(
                inputs, cacheDirectory, options, progress, false, cancellationToken),
            cancellationToken);
    }

    public async Task<AnalysisReport> GenerateNarrativeAsync(
        AnalysisReport report,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken);
        progress?.Report(new ProgressUpdate("narrative", "正在生成 AI 全局报告", 10));
        var timer = Stopwatch.StartNew();
        var narrative = await narrator.SummarizeAsync(report, cancellationToken);
        timer.Stop();
        var performance = report.PerformanceSeconds
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        performance["AI报告生成"] = timer.Elapsed.TotalSeconds;
        var updated = report with
        {
            Narrative = narrative,
            PerformanceSeconds = performance
        };
        await store.SaveReportAsync(updated, cancellationToken);
        progress?.Report(new ProgressUpdate("complete", "AI 全局报告生成完成", 100));
        return updated;
    }

    private async Task<AnalysisReport> AnalyzeInputsCoreAsync(
        IReadOnlyList<AnalysisInput> inputs,
        string cacheDirectory,
        SimilarityOptions? options,
        IProgress<ProgressUpdate>? progress,
        bool generateNarrative,
        CancellationToken cancellationToken)
    {
        if (inputs.Count == 0) throw new ArgumentException("至少需要导入一个工程文件或产品文件夹。", nameof(inputs));
        options ??= new SimilarityOptions();
        options = options with
        {
            ComparisonCachePath = Path.Combine(cacheDirectory, "similarity-cache.v1.db")
        };
        var started = DateTimeOffset.UtcNow;
        await store.InitializeAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var extractionProgress = new Progress<ProgressUpdate>(update =>
            progress?.Report(new ProgressUpdate(
                update.Stage,
                update.Message,
                Math.Clamp(update.Percent, 0, 100) * 0.78d)));
        var item = await extractor.ExtractAsync(
            new ExtractionRequest(
                inputs.Select(x => x.Product).ToArray(),
                cacheDirectory,
                false,
                Inputs: inputs),
            extractionProgress,
            cancellationToken);
        var scoped = ProductVariantScope.KeepLocallyOwnedVariants(
            item.Variants.DistinctBy(x => x.Id).ToArray(),
            inputs.Select(x => x.Product).ToArray());
        var extraction = new ExtractionResult
        {
            Variants = scoped.Variants,
            Assemblies = item.Assemblies,
            Issues = item.Issues.Concat(scoped.Issues).ToArray(),
            PerformanceSeconds = item.PerformanceSeconds,
            Elapsed = DateTimeOffset.UtcNow - started
        };
        var performance = extraction.PerformanceSeconds
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);
        var extractionStoreTimer = Stopwatch.StartNew();
        await store.SaveExtractionAsync(extraction, cancellationToken);
        extractionStoreTimer.Stop();
        performance["提取结果入库"] = extractionStoreTimer.Elapsed.TotalSeconds;

        progress?.Report(new ProgressUpdate("similarity", "正在生成跨产品候选", 0));
        var similarityProgress = new Progress<ProgressUpdate>(update =>
            progress?.Report(new ProgressUpdate(
                update.Stage,
                update.Message,
                78d + Math.Clamp(update.Percent, 0, 100) * 0.12d)));
        var configurationMatches = similarityEngine.FindMatches(
            extraction.Variants, options, similarityProgress, cancellationToken);
        foreach (var stage in similarityEngine.LastPerformanceSeconds)
            performance[stage.Key] = stage.Value;
        progress?.Report(new ProgressUpdate("aggregation", "正在按源零件文件合并配置候选", 89));
        var aggregationTimer = Stopwatch.StartNew();
        var sharedMatches = PartLevelMatchAggregator.BuildSharedMatches(
            extraction.Variants, similarityEngine, options, cancellationToken);
        var partLevel = PartLevelMatchAggregator.Aggregate(
            extraction.Variants,
            configurationMatches,
            sharedMatches,
            options.Thresholds.ReferenceGeometry);
        partLevel = PartLevelMatchAggregator.OrientByProductOrder(
            partLevel,
            inputs.Select(input => input.Product.Id).ToArray());
        aggregationTimer.Stop();
        performance["零件级聚合"] = aggregationTimer.Elapsed.TotalSeconds;

        // Public parts and mirror parts have already reached their terminal
        // classifications at the 512-point stage. Only remaining ordinary
        // candidates with a high point-cloud score receive the more expensive
        // 1024-point PCA/ICP/Chamfer pass.
        var refinementTargets = partLevel.Matches
            .Where(match => match.PointCloudScore is not null &&
                            match.PointCloudScore.Value >= options.PointRefinementThreshold)
            .ToArray();
        if (refinementTargets.Length > 0)
        {
            progress?.Report(new ProgressUpdate(
                "refinement",
                $"正在用 {options.RefinedPointSampleLimit} 点复核 {refinementTargets.Length} 组高分相似候选",
                89));
            var refinementProgress = new Progress<ProgressUpdate>(update =>
                progress?.Report(new ProgressUpdate(
                    update.Stage,
                    update.Message,
                    89d + Math.Clamp(update.Percent, 0, 100) * 0.08d)));
            var refined = similarityEngine.RefineMatches(
                refinementTargets,
                options,
                refinementProgress,
                cancellationToken);
            foreach (var stage in similarityEngine.LastPerformanceSeconds)
                performance[stage.Key] = stage.Value;
            var refinedByPair = refinementTargets.Zip(refined)
                .ToDictionary(
                    item => MatchPairKey(item.First),
                    item => item.Second,
                    StringComparer.OrdinalIgnoreCase);
            var finalCandidates = partLevel.Matches
                .Select(match => refinedByPair.GetValueOrDefault(MatchPairKey(match), match))
                .Concat(partLevel.MirroredMatches)
                .ToArray();
            partLevel = PartLevelMatchAggregator.Aggregate(
                extraction.Variants,
                finalCandidates,
                partLevel.SharedMatches,
                options.Thresholds.ReferenceGeometry);
            partLevel = PartLevelMatchAggregator.OrientByProductOrder(
                partLevel,
                inputs.Select(input => input.Product.Id).ToArray());
            performance["1024点复核候选数"] = refinementTargets.Length;
        }

        var report = new AnalysisReport
        {
            Products = inputs.Select(x => x.Product).ToArray(),
            Variants = extraction.Variants,
            Matches = partLevel.Matches,
            SharedMatches = partLevel.SharedMatches,
            MirroredMatches = partLevel.MirroredMatches,
            UniqueParts = partLevel.UniqueParts,
            Issues = extraction.Issues,
            Options = options,
            PerformanceSeconds = performance,
            Elapsed = DateTimeOffset.UtcNow - started
        };
        if (generateNarrative)
        {
            progress?.Report(new ProgressUpdate("narrative", "正在生成通用性摘要", 90));
            var narrativeTimer = Stopwatch.StartNew();
            var narrative = await narrator.SummarizeAsync(report, cancellationToken);
            narrativeTimer.Stop();
            performance["AI报告生成"] = narrativeTimer.Elapsed.TotalSeconds;
            report = report with
            {
                Narrative = narrative,
                PerformanceSeconds = performance,
                Elapsed = DateTimeOffset.UtcNow - started
            };
        }
        var reportStoreTimer = Stopwatch.StartNew();
        await store.SaveReportAsync(report, cancellationToken);
        reportStoreTimer.Stop();
        performance["报告入库"] = reportStoreTimer.Elapsed.TotalSeconds;
        performance["分析总计"] = (DateTimeOffset.UtcNow - started).TotalSeconds;
        report = report with
        {
            PerformanceSeconds = performance,
            Elapsed = DateTimeOffset.UtcNow - started
        };
        progress?.Report(new ProgressUpdate(
            "complete",
            generateNarrative ? "分析完成" : "数据提取和相似度计算完成",
            100));
        return report;
    }

    private static string MatchPairKey(SimilarityBreakdown match)
    {
        var ids = new[] { match.Left.Id, match.Right.Id }.Order().ToArray();
        return $"{ids[0]:N}|{ids[1]:N}";
    }
}
