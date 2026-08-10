using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using PartReuse.Core;
using PartReuse.Infrastructure;
using PartReuse.SolidWorks;
using Xunit.Abstractions;

namespace PartReuse.IntegrationTests;

public sealed class SolidWorksExtractionTests(ITestOutputHelper output)
{
    [Fact]
    public void Assembly_locator_prioritizes_complete_product_assemblies_and_skips_lock_files()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-locator-{Guid.NewGuid():N}");
        var secondRoot = root + "-second";
        var nested = Path.Combine(root, "车身次焊接");
        var secondNested = Path.Combine(secondRoot, "内抽屉");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(secondNested);
        try
        {
            var top = Path.Combine(root, "QZ矿业拖车EBB款.SLDASM");
            var other = Path.Combine(root, "小总成.SLDASM");
            var parent = Path.Combine(nested, "爬梯组件.SLDASM");
            var temporary = Path.Combine(root, "~$QZ矿业拖车EBB款.SLDASM");
            File.WriteAllBytes(top, new byte[4096]);
            File.WriteAllBytes(other, new byte[512]);
            File.WriteAllBytes(parent, new byte[1024]);
            File.WriteAllBytes(temporary, new byte[2048]);
            var secondTop = Path.Combine(secondRoot, "QZ矿业拖车OGP款.SLDASM");
            var secondSubassembly = Path.Combine(secondNested, "抽屉组装.SLDASM");
            File.WriteAllBytes(secondTop, new byte[4096]);
            File.WriteAllBytes(secondSubassembly, new byte[2048]);

            var candidates = SolidWorksAssemblyLocator.EnumerateAssemblyCandidates(
                root,
                "QZ矿业拖车EBB款",
                ["爬梯组件"]);

            Assert.Equal(top, candidates[0], ignoreCase: true);
            Assert.Contains(parent, candidates, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain(temporary, candidates, StringComparer.OrdinalIgnoreCase);

            var acrossProducts = SolidWorksAssemblyLocator.EnumerateAssemblyCandidatesAcrossProducts(
                [
                    ProductFolder.Create(root),
                    ProductFolder.Create(secondRoot)
                ]);
            Assert.Equal(top, acrossProducts[0], ignoreCase: true);
            Assert.Equal(secondTop, acrossProducts[1], ignoreCase: true);
            Assert.True(Array.FindIndex(acrossProducts.ToArray(),
                path => path.Equals(parent, StringComparison.OrdinalIgnoreCase)) > 1);
            Assert.True(Array.FindIndex(acrossProducts.ToArray(),
                path => path.Equals(secondSubassembly, StringComparison.OrdinalIgnoreCase)) > 1);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(secondRoot)) Directory.Delete(secondRoot, true);
        }
    }

    [Fact]
    public void External_assembly_references_are_excluded_from_similarity_by_default()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-scope-{Guid.NewGuid():N}");
        var productRoot = Path.Combine(root, "ProductA");
        var siblingRoot = Path.Combine(root, "ProductB");
        Directory.CreateDirectory(Path.Combine(productRoot, "Parts"));
        Directory.CreateDirectory(Path.Combine(siblingRoot, "Parts"));
        try
        {
            var product = ProductFolder.Create(productRoot);
            var request = new ExtractionRequest([product], Path.Combine(root, "cache"));
            var internalPart = Path.Combine(productRoot, "Parts", "Inside.SLDPRT");
            var externalPart = Path.Combine(siblingRoot, "Parts", "Outside.SLDPRT");

            Assert.False(request.IncludeExternalReferences);
            Assert.True(SolidWorksCadExtractor.IsPathInsideProductFolder(product, internalPart));
            Assert.False(SolidWorksCadExtractor.IsPathInsideProductFolder(product, externalPart));
            Assert.Equal(
                ProductFolder.Create(siblingRoot).RootPath,
                SolidWorksCadExtractor.FindContainingOtherProduct(
                    product,
                    externalPart,
                    [product, ProductFolder.Create(siblingRoot)])?.RootPath);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ExtractsPdfDrawingEvidenceWhenSampleExists()
    {
        var path = Environment.GetEnvironmentVariable("PARTREUSE_TEST_PDF");
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var evidence = PdfDrawingEvidenceExtractor.Extract(path);

        Assert.Equal(4, evidence.PdfPageCount);
        Assert.True(evidence.PdfTextCharacterCount > 0);
        Assert.NotEmpty(evidence.PdfDimensionCandidates);
        Assert.True(evidence.GeneralToleranceTexts.Count > 0 ||
                    evidence.MaterialMentions.Count > 0 ||
                    evidence.SurfaceFinishTexts.Count > 0);
        Assert.Contains(path, evidence.DrawingPaths, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("PDF工程图", evidence.ConstraintTags);
        output.WriteLine(
            "PDF页={0}, 字符={1}, 尺寸候选={2}, 通用公差文字={3}, 材料线索={4}, 表面处理文字={5}, OCR={6}",
            evidence.PdfPageCount, evidence.PdfTextCharacterCount, evidence.PdfDimensionCandidates.Count,
            evidence.GeneralToleranceTexts.Count, evidence.MaterialMentions.Count,
            evidence.SurfaceFinishTexts.Count, evidence.PdfOcrRequired);
    }

    [Fact]
    public async Task User_product_files_extract_geometry_manufacturing_drawings_and_configuration_roles()
    {
        var productPaths = GetLocalTestProductPaths();
        if (productPaths.Any(path => !Directory.Exists(path))) return;

        var sourceFiles = productPaths
            .SelectMany(path => Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
            .Where(path => path.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".slddrw", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var before = sourceFiles.ToDictionary(path => path, Snapshot, StringComparer.OrdinalIgnoreCase);
        var cache = Path.Combine(Path.GetTempPath(), $"partreuse-user-sw-{Guid.NewGuid():N}");
        try
        {
            var extractor = new SolidWorksCadExtractor();
            var products = productPaths.Select(ProductFolder.Create).ToArray();
            var result = await extractor.ExtractAsync(new ExtractionRequest(products, cache));

            var designVariants = result.Variants.Where(x => x.IsComparisonEligible).ToArray();
            Assert.NotEmpty(designVariants);
            Assert.All(designVariants, x =>
            {
                Assert.True(x.Geometry.SolidBodyCount > 0, x.Alias);
                Assert.True(x.Geometry.VolumeCubicMeters > 0, x.Alias);
                Assert.NotEmpty(x.Geometry.PointCloud);
            });
            Assert.Contains(result.Variants, x => x.ConfigurationRole == ConfigurationRole.FlatPattern);
            Assert.Contains(designVariants, x =>
                x.Manufacturing.Kind == ManufacturingKind.SheetMetal &&
                x.Manufacturing.SheetThicknessMeters > 0 &&
                x.Manufacturing.BendCount > 0);
            Assert.DoesNotContain(designVariants, x => x.Drawing.IsAvailable);
            Assert.Contains(designVariants, x => x.AssemblyContext.OccurrenceCount > 0);
            Assert.DoesNotContain(designVariants, x =>
                x.MaterialName is null && x.MaterialEvidenceStatus == EvidenceValueStatus.ExtractionFailed);
            Assert.DoesNotContain(result.Issues, x => x.Code == "CONFIG_ACTIVATE_FAILED");

            output.WriteLine(
                "源CAD={0}, 提取配置={1}, 设计配置={2}, 展开配置={3}, 材料={4}, 钣金={5}, 有折弯={6}, 有图纸={7}, 工程图尺寸={8}, 有装配上下文={9}, 问题={10}",
                sourceFiles.Length,
                result.Variants.Count,
                designVariants.Length,
                result.Variants.Count(x => x.ConfigurationRole == ConfigurationRole.FlatPattern),
                designVariants.Count(x => !string.IsNullOrWhiteSpace(x.MaterialName)),
                designVariants.Count(x => x.Manufacturing.Kind == ManufacturingKind.SheetMetal),
                designVariants.Count(x => x.Manufacturing.BendCount > 0),
                designVariants.Count(x => x.Drawing.IsAvailable),
                designVariants.Sum(x => x.Drawing.Dimensions.Count),
                designVariants.Count(x => x.AssemblyContext.OccurrenceCount > 0),
                result.Issues.Count);
            foreach (var part in designVariants.OrderBy(x => x.ProductName).ThenBy(x => x.Alias))
                output.WriteLine(
                    "{0}/{1}: 材料={2}, 材料状态={3}, 材料来源={4}, 类型={5}, 厚度mm={6:F3}, 折弯={7}, 图纸尺寸={8}, 图纸备注={9}, 装配次数={10}",
                    part.ProductName, part.Alias, part.MaterialName ?? "未知",
                    part.MaterialEvidenceStatus, part.MaterialSource ?? "无",
                    part.Manufacturing.Kind, (part.Manufacturing.SheetThicknessMeters ?? 0) * 1000,
                    part.Manufacturing.BendCount, part.Drawing.DimensionCount, part.Drawing.NoteCount,
                    part.AssemblyContext.OccurrenceCount);

            var matches = new SimilarityEngine().FindMatches(result.Variants);
            Assert.NotEmpty(matches);
            Assert.All(matches, match =>
            {
                Assert.True(match.Left.IsComparisonEligible);
                Assert.True(match.Right.IsComparisonEligible);
                Assert.NotEqual(match.Left.ProductId, match.Right.ProductId);
            });
            output.WriteLine("跨产品候选={0}", matches.Count);
            foreach (var match in matches.Take(10))
                output.WriteLine(
                    "{0} <-> {1}: 综合={2:F1}, 几何={3:F1}, 尺寸={4:F1}, 工艺={5:F1}, 证据={6:F1}, 等级={7}",
                    match.Left.Alias, match.Right.Alias, match.TotalScore, match.GeometryScore,
                    match.DimensionScore, match.ManufacturingScore, match.EvidenceCoverage, match.Level);

            foreach (var file in sourceFiles) Assert.Equal(before[file], Snapshot(file));
        }
        finally
        {
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
        }
    }

    [Fact]
    public async Task Unified_folder_inputs_run_complete_global_analysis()
    {
        var productPaths = GetLocalTestProductPaths();
        if (productPaths.Any(path => !Directory.Exists(path))) return;

        var sourceFiles = productPaths
            .SelectMany(path => Directory.EnumerateFiles(path, "*.*", SearchOption.AllDirectories))
            .Where(path => path.EndsWith(".sldprt", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".sldasm", StringComparison.OrdinalIgnoreCase) ||
                           path.EndsWith(".slddrw", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var before = sourceFiles.ToDictionary(path => path, Snapshot, StringComparer.OrdinalIgnoreCase);
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-global-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var coordinator = new AnalysisCoordinator(
                new SolidWorksCadExtractor(),
                new SimilarityEngine(),
                new AnalysisStore(Path.Combine(root, "analysis.db")),
                new LocalNarrator());
            var report = await coordinator.AnalyzeInputsAsync(
                productPaths.Select(path => new AnalysisInput(ProductFolder.Create(path))).ToArray(),
                Path.Combine(root, "cache"));

            Assert.Equal(2, report.Products.Count);
            Assert.Equal(14, report.Variants.Count);
            Assert.InRange(report.Variants.Count(x => x.IsComparisonEligible), 1, report.Variants.Count);
            Assert.NotNull(report.Matches);
            Assert.NotNull(report.SharedMatches);
            Assert.DoesNotContain(report.Variants, x => x.Drawing.IsAvailable);
            Assert.Equal("本地全局工程报告", report.Narrative.ExecutiveSummary);

            var cachedReport = await coordinator.AnalyzeInputsAsync(
                productPaths.Select(path => new AnalysisInput(ProductFolder.Create(path))).ToArray(),
                Path.Combine(root, "cache"));
            Assert.Equal(report.Variants.Count, cachedReport.Variants.Count);
            Assert.Equal(report.Variants.Count(x => x.IsComparisonEligible),
                cachedReport.Variants.Count(x => x.IsComparisonEligible));
            Assert.Equal(report.Matches.Count, cachedReport.Matches.Count);

            var firstMetadata = report.Variants.OrderBy(x => x.Id)
                .Select(x => JsonSerializer.Serialize(x with
                {
                    Geometry = x.Geometry with { PointCloud = [] }
                })).ToArray();
            var cachedMetadata = cachedReport.Variants.OrderBy(x => x.Id)
                .Select(x => JsonSerializer.Serialize(x with
                {
                    Geometry = x.Geometry with { PointCloud = [] }
                })).ToArray();
            Assert.Equal(firstMetadata, cachedMetadata);

            var firstScores = report.Matches.OrderBy(x => x.Left.Id).ThenBy(x => x.Right.Id).ToArray();
            var cachedScores = cachedReport.Matches.OrderBy(x => x.Left.Id).ThenBy(x => x.Right.Id).ToArray();
            for (var index = 0; index < firstScores.Length; index++)
            {
                Assert.Equal(firstScores[index].Left.Id, cachedScores[index].Left.Id);
                Assert.Equal(firstScores[index].Right.Id, cachedScores[index].Right.Id);
                Assert.InRange(Math.Abs(firstScores[index].TotalScore - cachedScores[index].TotalScore), 0, 0.1);
                Assert.InRange(Math.Abs(firstScores[index].GeometryScore - cachedScores[index].GeometryScore), 0, 0.1);
                Assert.InRange(Math.Abs(firstScores[index].DimensionScore - cachedScores[index].DimensionScore), 0, 0.1);
            }
            output.WriteLine("首次提取与分析: {0}; 缓存后提取与分析: {1}", report.Elapsed, cachedReport.Elapsed);
            output.WriteLine("首次阶段: {0}", string.Join(", ", report.PerformanceSeconds.Select(x => $"{x.Key}={x.Value:F3}s")));
            output.WriteLine("缓存阶段: {0}", string.Join(", ", cachedReport.PerformanceSeconds.Select(x => $"{x.Key}={x.Value:F3}s")));
            foreach (var file in sourceFiles) Assert.Equal(before[file], Snapshot(file));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Installed_sample_parts_are_extracted_without_modifying_sources()
    {
        const string productAPath = @"D:\SOLIDWORKS\data\feature wizard";
        const string productBPath = @"D:\SOLIDWORKS\data\Structure System - Connection Elements\Sample";
        if (!Directory.Exists(productAPath) || !Directory.Exists(productBPath)) return;

        var sourceFiles = Directory.EnumerateFiles(productAPath, "*.sldprt", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(productBPath, "*.sldprt", SearchOption.TopDirectoryOnly))
            .ToArray();
        var before = sourceFiles.ToDictionary(path => path, Snapshot, StringComparer.OrdinalIgnoreCase);
        var cache = Path.Combine(Path.GetTempPath(), $"partreuse-sw-{Guid.NewGuid():N}");
        try
        {
            var extractor = new SolidWorksCadExtractor();
            var result = await extractor.ExtractAsync(new ExtractionRequest(
                [ProductFolder.Create(productAPath), ProductFolder.Create(productBPath)], cache));

            Assert.True(result.Variants.Count > 0,
                string.Join(Environment.NewLine, result.Issues.Select(x => $"{x.Code}: {x.Message} ({x.SourcePath})")));
            Assert.Contains(result.Variants, x => x.Geometry.SolidBodyCount > 0);
            Assert.DoesNotContain(result.Issues, x => x.Code == "SW_COM_FAILURE");
            Assert.DoesNotContain(result.Issues, x => x.Code == "CONFIG_ACTIVATE_FAILED");

            var cachedResult = await extractor.ExtractAsync(new ExtractionRequest(
                [ProductFolder.Create(productAPath), ProductFolder.Create(productBPath)], cache));
            Assert.Equal(result.Variants.Count, cachedResult.Variants.Count);
            Assert.All(cachedResult.Variants, x => Assert.NotEmpty(x.Geometry.PointCloud));

            foreach (var file in sourceFiles) Assert.Equal(before[file], Snapshot(file));
        }
        finally
        {
            if (Directory.Exists(cache)) Directory.Delete(cache, true);
        }
    }

    private static string[] GetLocalTestProductPaths()
    {
        var productA = Environment.GetEnvironmentVariable("PARTREUSE_TEST_PRODUCT_A");
        var productB = Environment.GetEnvironmentVariable("PARTREUSE_TEST_PRODUCT_B");
        return string.IsNullOrWhiteSpace(productA) || string.IsNullOrWhiteSpace(productB)
            ? [string.Empty, string.Empty]
            : [productA, productB];
    }

    private static string Snapshot(string path)
    {
        using var stream = File.OpenRead(path);
        return $"{File.GetLastWriteTimeUtc(path).Ticks}:{Convert.ToHexString(SHA256.HashData(stream))}";
    }

    private sealed class LocalNarrator : IBailianNarrator
    {
        public string BuildSanitizedPayload(AnalysisReport report) => "{}";
        public Task<ReportNarrative> SummarizeAsync(AnalysisReport report, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReportNarrative { ExecutiveSummary = "本地全局工程报告" });
        public Task<string> AskAsync(EngineeringQuestionRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult("仅依据证据回答");
    }
}
