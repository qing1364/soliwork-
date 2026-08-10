using PartReuse.Core;
using PartReuse.Infrastructure;
using Microsoft.Data.Sqlite;
using System.Diagnostics;
using System.Security.Cryptography;

namespace PartReuse.Tests;

public sealed class AnalysisCoordinatorTests
{
    [Fact]
    public async Task Analysis_returns_control_while_point_cloud_scoring_runs_in_background()
    {
        var engine = new BlockingSimilarityEngine();
        var coordinator = new AnalysisCoordinator(
            new RecordingExtractor(), engine, new ImmediateStore(), new LocalNarrator());
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-responsive-{Guid.NewGuid():N}");
        var productA = new ProductFolder(Guid.NewGuid(), "A", root);
        var productB = new ProductFolder(Guid.NewGuid(), "B", root);

        var started = Stopwatch.StartNew();
        var analysis = coordinator.AnalyzeInputsAsync(
        [
            new AnalysisInput(productA, [Path.Combine(root, "A.SLDPRT")]),
            new AnalysisInput(productB, [Path.Combine(root, "B.SLDPRT")])
        ], Path.Combine(root, "cache"));
        started.Stop();

        Assert.True(started.Elapsed < TimeSpan.FromMilliseconds(200),
            $"AnalyzeInputsAsync blocked its caller for {started.Elapsed.TotalMilliseconds:F0} ms.");
        Assert.True(engine.Started.Wait(TimeSpan.FromSeconds(2)), "Similarity scoring did not start.");
        Assert.False(analysis.IsCompleted);

        engine.Release();
        var report = await analysis.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, report.Variants.Count);
    }

    [Fact]
    public async Task Imported_sources_are_extracted_separately_and_compared_globally()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-inputs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "analysis.db");
        try
        {
            var extractor = new RecordingExtractor();
            var coordinator = new AnalysisCoordinator(
                extractor,
                new SimilarityEngine(),
                new AnalysisStore(database),
                new LocalNarrator());
            var productA = new ProductFolder(Guid.NewGuid(), "输入A", root);
            var productB = new ProductFolder(Guid.NewGuid(), "输入B", root);

            var report = await coordinator.AnalyzeInputsAsync(
            [
                new AnalysisInput(productA, [Path.Combine(root, "A.SLDPRT")]),
                new AnalysisInput(productB, [Path.Combine(root, "B.SLDPRT")])
            ], Path.Combine(root, "cache"));

            Assert.Single(extractor.Requests);
            Assert.Equal(2, extractor.Requests[0].Products.Count);
            Assert.Equal(2, extractor.Requests[0].Inputs!.Count);
            Assert.False(extractor.Requests[0].IncludeExternalReferences);
            Assert.All(extractor.Requests[0].Inputs!, input => Assert.Single(input.SourceFiles!));
            Assert.Equal(2, report.Products.Count);
            Assert.Equal(2, report.Variants.Count);
            var crossProductPairs = report.Matches.Concat(report.SharedMatches).ToArray();
            Assert.NotEmpty(crossProductPairs);
            Assert.All(crossProductPairs, match => Assert.NotEqual(match.Left.ProductId, match.Right.ProductId));
            Assert.All(crossProductPairs, match =>
            {
                Assert.Equal(productA.Id, match.Left.ProductId);
                Assert.Equal(productB.Id, match.Right.ProductId);
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Extraction_and_ai_narrative_are_two_independent_steps()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-two-step-{Guid.NewGuid():N}");
        var extractor = new RecordingExtractor();
        var narrator = new CountingNarrator();
        var coordinator = new AnalysisCoordinator(
            extractor,
            new SimilarityEngine(),
            new ImmediateStore(),
            narrator);
        var productA = new ProductFolder(Guid.NewGuid(), "A", root);
        var productB = new ProductFolder(Guid.NewGuid(), "B", root);
        var inputs = new[]
        {
            new AnalysisInput(productA, [Path.Combine(root, "A.SLDPRT")]),
            new AnalysisInput(productB, [Path.Combine(root, "B.SLDPRT")])
        };

        var extracted = await coordinator.ExtractAndScoreInputsAsync(
            inputs, Path.Combine(root, "cache"));

        Assert.Single(extractor.Requests);
        Assert.Equal(0, narrator.SummarizeCallCount);
        Assert.True(string.IsNullOrWhiteSpace(extracted.Narrative.ExecutiveSummary));

        var narrated = await coordinator.GenerateNarrativeAsync(extracted);

        Assert.Single(extractor.Requests);
        Assert.Equal(1, narrator.SummarizeCallCount);
        Assert.False(string.IsNullOrWhiteSpace(narrated.Narrative.ExecutiveSummary));
    }

    [Fact]
    public async Task Only_high_point_score_ordinary_candidates_receive_1024_point_refinement()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-refinement-{Guid.NewGuid():N}");
        var productA = new ProductFolder(Guid.NewGuid(), "A", Path.Combine(root, "A"));
        var productB = new ProductFolder(Guid.NewGuid(), "B", Path.Combine(root, "B"));
        var highA = TestData.Part("高分普通A", productA.Id) with { SourcePath = Path.Combine(productA.RootPath, "高分普通A.SLDPRT") };
        var highB = TestData.Part("高分普通B", productB.Id) with { SourcePath = Path.Combine(productB.RootPath, "高分普通B.SLDPRT") };
        var lowA = TestData.Part("低分普通A", productA.Id) with { SourcePath = Path.Combine(productA.RootPath, "低分普通A.SLDPRT") };
        var lowB = TestData.Part("低分普通B", productB.Id) with { SourcePath = Path.Combine(productB.RootPath, "低分普通B.SLDPRT") };
        var publicA = TestData.Part("公共件", productA.Id) with { SourcePath = Path.Combine(productA.RootPath, "公共件.SLDPRT") };
        var publicB = TestData.Part("公共件", productB.Id) with
        {
            SourcePath = Path.Combine(productB.RootPath, "公共件.SLDPRT"),
            SourceHash = new string('E', 64)
        };
        var original = TestData.Part("门板", productA.Id) with { SourcePath = Path.Combine(productA.RootPath, "门板.SLDPRT") };
        var mirror = TestData.Part("镜向门板", productB.Id) with { SourcePath = Path.Combine(productB.RootPath, "镜向门板.SLDPRT") };
        PartVariant[] variants = [highA, highB, lowA, lowB, publicA, publicB, original, mirror];
        var engine = new SimilarityEngine();
        SimilarityBreakdown[] initialMatches =
        [
            engine.Compare(highA, highB) with { PointCloudScore = 95, TotalScore = 95 },
            engine.Compare(lowA, lowB) with { PointCloudScore = 89, TotalScore = 95 },
            engine.Compare(publicA, publicB) with { PointCloudScore = 95 },
            engine.Compare(original, mirror) with { PointCloudScore = 95 }
        ];
        var recordingEngine = new RefinementRecordingEngine(initialMatches);
        var coordinator = new AnalysisCoordinator(
            new FixedExtractor(variants), recordingEngine, new ImmediateStore(), new LocalNarrator());

        var report = await coordinator.ExtractAndScoreInputsAsync(
        [
            new AnalysisInput(productA),
            new AnalysisInput(productB)
        ], Path.Combine(root, "cache"));

        var refinedInput = Assert.Single(recordingEngine.RefinementInputs);
        Assert.Equal("高分普通A", refinedInput.Left.DisplayName);
        Assert.Equal("高分普通B", refinedInput.Right.DisplayName);
        Assert.Single(report.SharedMatches);
        Assert.All(report.SharedMatches, match => Assert.Null(match.InitialPointCloudScore));
        Assert.Single(report.MirroredMatches);
        Assert.All(report.MirroredMatches, match => Assert.Null(match.InitialPointCloudScore));
        Assert.Contains(report.Matches, match => match.Left.DisplayName.Contains("高分普通") &&
                                                match.InitialPointCloudScore == 95);
        Assert.Contains(report.Matches, match => match.Left.DisplayName.Contains("低分普通") &&
                                                match.InitialPointCloudScore is null);
    }

    [Fact]
    public async Task Clearing_current_inputs_removes_caches_without_modifying_source_cad_files()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-clear-inputs-{Guid.NewGuid():N}");
        var productAPath = Path.Combine(root, "ProductA");
        var productBPath = Path.Combine(root, "ProductB");
        var cache = Path.Combine(root, "cache");
        Directory.CreateDirectory(productAPath);
        Directory.CreateDirectory(productBPath);
        Directory.CreateDirectory(cache);
        var partAPath = Path.Combine(productAPath, "A.SLDPRT");
        var partBPath = Path.Combine(productBPath, "B.SLDPRT");
        var assemblyPath = Path.Combine(productAPath, "A.SLDASM");
        await File.WriteAllTextAsync(partAPath, "part-a");
        await File.WriteAllTextAsync(partBPath, "part-b");
        await File.WriteAllTextAsync(assemblyPath, "assembly-a");
        var before = new[] { partAPath, partBPath, assemblyPath }
            .ToDictionary(x => x, x => (Hash: Hash(x), Time: File.GetLastWriteTimeUtc(x)));
        var database = Path.Combine(root, "analysis.db");
        try
        {
            var productA = ProductFolder.Create(productAPath);
            var productB = ProductFolder.Create(productBPath);
            var variantA = TestData.Part("A", productA.Id) with
            {
                ProductId = productA.Id,
                ProductName = productA.Name,
                SourcePath = partAPath,
                SourceHash = Hash(partAPath)
            };
            var variantB = TestData.Part("B", productB.Id) with
            {
                ProductId = productB.Id,
                ProductName = productB.Name,
                SourcePath = partBPath,
                SourceHash = Hash(partBPath)
            };
            var assemblyHash = Hash(assemblyPath);
            var partCache = Path.Combine(cache, "r7-3d-only", variantA.SourceHash, "Default");
            var otherCache = Path.Combine(cache, "r7-3d-only", new string('F', 64), "Default");
            var assemblyCache = Path.Combine(cache, "r7-3d-only", "assemblies", assemblyHash);
            Directory.CreateDirectory(partCache);
            Directory.CreateDirectory(otherCache);
            Directory.CreateDirectory(assemblyCache);
            await File.WriteAllTextAsync(Path.Combine(partCache, "features.v1.json"), "cached");
            await File.WriteAllTextAsync(Path.Combine(otherCache, "features.v1.json"), "keep");
            await File.WriteAllTextAsync(Path.Combine(assemblyCache, "assembly.v1.json"), "cached");

            var store = new AnalysisStore(database);
            await store.InitializeAsync();
            await store.SaveExtractionAsync(new ExtractionResult { Variants = [variantA, variantB] });
            await store.SaveReportAsync(new AnalysisReport
            {
                Products = [productA, productB],
                Variants = [variantA, variantB]
            });
            var similarity = new SimilarityEngine();
            similarity.FindMatches([variantA, variantB], new SimilarityOptions
            {
                ComparisonCachePath = Path.Combine(cache, "similarity-cache.v1.db")
            });
            var coordinator = new AnalysisCoordinator(
                new RecordingExtractor(), similarity, store, new LocalNarrator());

            var result = await coordinator.ClearAnalysisDataAsync(
                [new AnalysisInput(productA), new AnalysisInput(productB)],
                [variantA, variantB],
                cache);

            Assert.Equal(2, result.ProductCount);
            Assert.Equal(3, result.SourceFileCount);
            Assert.Equal(2, result.DeletedVariantCount);
            Assert.Equal(1, result.DeletedReportCount);
            Assert.False(Directory.Exists(Path.Combine(cache, "r7-3d-only", variantA.SourceHash)));
            Assert.False(Directory.Exists(Path.Combine(cache, "r7-3d-only", variantB.SourceHash)));
            Assert.False(Directory.Exists(assemblyCache));
            Assert.True(Directory.Exists(otherCache));
            Assert.True(result.DeletedSimilarityScoreCount > 0);
            foreach (var source in before)
            {
                Assert.True(File.Exists(source.Key));
                Assert.Equal(source.Value.Hash, Hash(source.Key));
                Assert.Equal(source.Value.Time, File.GetLastWriteTimeUtc(source.Key));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        static string Hash(string path) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Fact]
    public void Product_scope_excludes_a_variant_whose_label_and_physical_path_belong_to_different_products()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-owner-{Guid.NewGuid():N}");
        var productA = ProductFolder.Create(Path.Combine(root, "A"));
        var productB = ProductFolder.Create(Path.Combine(root, "B"));
        var local = TestData.Part("A本地件", productA.Id) with
        {
            ProductName = productA.Name,
            SourcePath = Path.Combine(productA.RootPath, "A本地件.SLDPRT")
        };
        var mislabeled = TestData.Part("错误归属", productA.Id) with
        {
            ProductName = productA.Name,
            SourcePath = Path.Combine(productB.RootPath, "错误归属.SLDPRT")
        };

        var result = ProductVariantScope.KeepLocallyOwnedVariants(
            [local, mislabeled],
            [productA, productB]);

        Assert.Single(result.Variants);
        Assert.Same(local, result.Variants[0]);
        var issue = Assert.Single(result.Issues);
        Assert.Equal("VARIANT_PRODUCT_PATH_MISMATCH_EXCLUDED", issue.Code);
        Assert.Contains(productB.Name, issue.Message);
    }

    [Fact]
    public async Task Point_cloud_hydration_preserves_the_selected_candidate_identity_and_path()
    {
        var detailedGeometry = TestData.Part("详细点云", Guid.NewGuid()).Geometry;
        var selected = TestData.Part("产品A零件", Guid.NewGuid()) with
        {
            Id = Guid.NewGuid(),
            ProductName = "产品A",
            SourcePath = @"C:\产品A\零件.SLDPRT",
            Geometry = detailedGeometry with { PointCloud = [] }
        };
        var staleCached = selected with
        {
            ProductId = Guid.NewGuid(),
            ProductName = "产品B",
            SourcePath = @"C:\产品B\零件.SLDPRT",
            DisplayName = "错误缓存零件",
            Geometry = detailedGeometry
        };
        var coordinator = new AnalysisCoordinator(
            new RecordingExtractor(),
            new SimilarityEngine(),
            new ImmediateStore(staleCached),
            new LocalNarrator());

        var hydrated = await coordinator.TryLoadVariantDetailsAsync(selected);

        Assert.NotNull(hydrated);
        Assert.Equal(selected.Id, hydrated!.Id);
        Assert.Equal(selected.ProductId, hydrated.ProductId);
        Assert.Equal(selected.ProductName, hydrated.ProductName);
        Assert.Equal(selected.SourcePath, hydrated.SourcePath);
        Assert.Equal(selected.DisplayName, hydrated.DisplayName);
        Assert.NotEmpty(hydrated.Geometry.PointCloud);
    }

    private sealed class RecordingExtractor : ICadExtractor
    {
        public List<ExtractionRequest> Requests { get; } = [];

        public Task<ExtractionResult> ExtractAsync(
            ExtractionRequest request,
            IProgress<ProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            var inputs = request.Inputs ?? request.Products.Select(x => new AnalysisInput(x, request.SourceFiles)).ToArray();
            var parts = inputs.Select(input => TestData.Part(input.Product.Name, input.Product.Id) with
            {
                ProductId = input.Product.Id,
                ProductName = input.Product.Name,
                SourcePath = input.SourceFiles?.SingleOrDefault() ??
                             Path.Combine(input.Product.RootPath, $"{input.Product.Name}.SLDPRT")
            }).ToArray();
            return Task.FromResult(new ExtractionResult { Variants = parts });
        }
    }

    private sealed class FixedExtractor(IReadOnlyList<PartVariant> variants) : ICadExtractor
    {
        public Task<ExtractionResult> ExtractAsync(
            ExtractionRequest request,
            IProgress<ProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExtractionResult { Variants = variants });
    }

    private sealed class RefinementRecordingEngine(
        IReadOnlyList<SimilarityBreakdown> initialMatches) : ISimilarityEngine
    {
        private readonly SimilarityEngine _inner = new();
        public List<SimilarityBreakdown> RefinementInputs { get; } = [];
        public IReadOnlyDictionary<string, double> LastPerformanceSeconds { get; private set; } =
            new Dictionary<string, double>();
        public int LastCacheHitCount => 0;
        public int LastCacheMissCount => 0;

        public SimilarityBreakdown Compare(
            PartVariant left,
            PartVariant right,
            SimilarityOptions? options = null) => _inner.Compare(left, right, options);

        public IReadOnlyList<SimilarityBreakdown> FindMatches(
            IReadOnlyList<PartVariant> variants,
            SimilarityOptions? options = null,
            IProgress<ProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default)
        {
            LastPerformanceSeconds = new Dictionary<string, double> { ["512点初筛"] = 0 };
            return initialMatches;
        }

        public IReadOnlyList<SimilarityBreakdown> RefineMatches(
            IReadOnlyList<SimilarityBreakdown> matches,
            SimilarityOptions? options = null,
            IProgress<ProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default)
        {
            RefinementInputs.AddRange(matches);
            LastPerformanceSeconds = new Dictionary<string, double> { ["1024点复核"] = 0 };
            return matches.Select(match => match with
            {
                InitialPointCloudScore = match.PointCloudScore,
                PointCloudScore = match.PointCloudScore - 0.5,
                PointSampleLimitUsed = 1024
            }).ToArray();
        }

        public int ClearCachedScores(string databasePath, IReadOnlyCollection<Guid> productIds) => 0;
    }

    private sealed class LocalNarrator : IBailianNarrator
    {
        public string BuildSanitizedPayload(AnalysisReport report) => "{}";
        public Task<ReportNarrative> SummarizeAsync(AnalysisReport report, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReportNarrative { ExecutiveSummary = "本地全局分析" });
        public Task<string> AskAsync(EngineeringQuestionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult("仅依据证据回答");
    }

    private sealed class CountingNarrator : IBailianNarrator
    {
        public int SummarizeCallCount { get; private set; }

        public string BuildSanitizedPayload(AnalysisReport report) => "{}";

        public Task<ReportNarrative> SummarizeAsync(
            AnalysisReport report,
            CancellationToken cancellationToken = default)
        {
            SummarizeCallCount++;
            return Task.FromResult(new ReportNarrative { ExecutiveSummary = "local report" });
        }

        public Task<string> AskAsync(
            EngineeringQuestionRequest request,
            CancellationToken cancellationToken = default) => Task.FromResult("local answer");
    }

    private sealed class ImmediateStore(PartVariant? cachedVariant = null) : IAnalysisStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveExtractionAsync(ExtractionResult result, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task SaveReportAsync(AnalysisReport report, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<AnalysisReport?> TryGetLatestReportAsync(
            bool includePointCloud = true,
            CancellationToken cancellationToken = default) => Task.FromResult<AnalysisReport?>(null);
        public Task<PartVariant?> TryGetCachedVariantAsync(
            Guid productId,
            string sourceHash,
            string configurationName,
            CancellationToken cancellationToken = default) => Task.FromResult(cachedVariant);
        public Task<StoredProductDataClearResult> ClearProductDataAsync(
            IReadOnlyCollection<Guid> productIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new StoredProductDataClearResult(0, 0));
    }

    private sealed class BlockingSimilarityEngine : ISimilarityEngine
    {
        private readonly ManualResetEventSlim _release = new(false);
        public ManualResetEventSlim Started { get; } = new(false);
        public IReadOnlyDictionary<string, double> LastPerformanceSeconds { get; } =
            new Dictionary<string, double>();
        public int LastCacheHitCount => 0;
        public int LastCacheMissCount => 0;

        public SimilarityBreakdown Compare(
            PartVariant left,
            PartVariant right,
            SimilarityOptions? options = null) => new() { Left = left, Right = right };

        public IReadOnlyList<SimilarityBreakdown> FindMatches(
            IReadOnlyList<PartVariant> variants,
            SimilarityOptions? options = null,
            IProgress<ProgressUpdate>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Started.Set();
            _release.Wait(cancellationToken);
            return [];
        }

        public int ClearCachedScores(string databasePath, IReadOnlyCollection<Guid> productIds) => 0;
        public void Release() => _release.Set();
    }
}
