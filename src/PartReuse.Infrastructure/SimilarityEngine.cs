using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MathNet.Numerics.LinearAlgebra;
using Microsoft.Data.Sqlite;
using PartReuse.Core;

namespace PartReuse.Infrastructure;

public sealed class SimilarityEngine : ISimilarityEngine
{
    private static readonly JsonSerializerOptions CacheJson = new(JsonSerializerDefaults.Web);
    private IReadOnlyDictionary<string, double> _lastPerformanceSeconds =
        new Dictionary<string, double>();
    public IReadOnlyDictionary<string, double> LastPerformanceSeconds => _lastPerformanceSeconds;
    public int LastCacheHitCount { get; private set; }
    public int LastCacheMissCount { get; private set; }

    public SimilarityBreakdown Compare(PartVariant left, PartVariant right, SimilarityOptions? options = null)
    {
        options ??= new SimilarityOptions();
        return CompareCore(left, right, options, null, null);
    }

    internal static double CalculatePointCloudScore(
        PartVariant left,
        PartVariant right,
        int pointSampleLimit = 512) =>
        PointCloudScore(left.Geometry.PointCloud, right.Geometry.PointCloud, pointSampleLimit).Score;

    /// <summary>
    /// Rebuilds the dimension category from final body dimensions and hole
    /// interfaces only. This also migrates reports created before model-history
    /// dimensions were removed from comparison.
    /// </summary>
    internal static SimilarityBreakdown RecalculatePhysicalDimensionScore(SimilarityBreakdown match)
    {
        var dimension = Round(DimensionScore(match.Left.Geometry, match.Right.Geometry));
        var scaled = match.GeometryScore >= 75 && dimension < 82;
        var reasons = match.Reasons
            .Where(reason =>
                !reason.Contains("模型内部驱动尺寸", StringComparison.Ordinal) &&
                reason != "外形尺寸与接口尺度接近" &&
                reason != "形状相近但实际尺寸比例不同")
            .ToList();
        if (dimension >= 90) reasons.Add("外形尺寸与接口尺度接近");
        else if (scaled) reasons.Add("形状相近但实际尺寸比例不同");
        return match with
        {
            DimensionScore = dimension,
            IsScaled = scaled,
            Reasons = reasons.Distinct().ToArray()
        };
    }

    /// <summary>
    /// Rebuilds only the derived total, coverage and level from already calculated
    /// category scores. This lets historical reports adopt a new weighting policy
    /// without repeating expensive point-cloud alignment.
    /// </summary>
    public static SimilarityBreakdown RecalculateComposite(
        SimilarityBreakdown match,
        SimilarityOptions? options = null)
    {
        options ??= new SimilarityOptions();
        var values = new List<(double Score, double Weight, bool Available)>
        {
            (match.GeometryScore, options.Weights.Geometry, true),
            (match.DimensionScore, options.Weights.Dimensions, true),
            (match.ManufacturingScore, options.Weights.Manufacturing, true),
            (match.MaterialScore ?? 0, options.Weights.Material, match.MaterialScore.HasValue),
            // Retained for compatibility with explicitly configured historical
            // policies. The current default weight is zero (reference only).
            (match.AssemblyContextScore ?? 0, options.Weights.AssemblyContext,
                match.AssemblyContextScore.HasValue)
        };
        var availableWeight = values.Where(x => x.Available).Sum(x => x.Weight);
        var configuredWeight = values.Sum(x => x.Weight);
        var total = availableWeight <= 0
            ? 0
            : values.Where(x => x.Available).Sum(x => x.Score * x.Weight) / availableWeight;
        var coverage = configuredWeight <= 0 ? 0 : 100 * availableWeight / configuredWeight;
        var isMirrored = match.IsMirrored ||
                         MirrorPartClassifier.IsNameMirrorPair(match.Left, match.Right);
        if (isMirrored) total = Math.Min(total, 87.9);
        var level = Classify(total, match.GeometryScore, match.DimensionScore,
            coverage, false,
            false, isMirrored, options.Thresholds);
        return match with
        {
            TotalScore = Round(total),
            EvidenceCoverage = Round(coverage),
            Level = level,
            IsMirrored = isMirrored,
            HasDrawingConflict = false,
            AlgorithmVersion = options.AlgorithmVersion
        };
    }

    public SimilarityScoreExplanation ExplainScores(
        PartVariant left,
        PartVariant right,
        SimilarityOptions? options = null)
    {
        options ??= new SimilarityOptions();
        var samePhysicalFile = PartLevelMatchAggregator.IsSamePhysicalFile(left, right);
        var point = samePhysicalFile
            ? new PointScoreResult(100, false)
            : PointCloudScore(left.Geometry.PointCloud, right.Geometry.PointCloud, options.PointSampleLimit);

        var geometry = BuildCategory(
            "几何形状",
            options.Weights.Geometry * 100d,
            [
                Factor("点云形状（PCA/ICP/Chamfer）", point.Score, 0.55,
                    $"A {left.Geometry.PointCloud.Count} 点；B {right.Geometry.PointCloud.Count} 点；{(point.IsMirrored ? "检测到镜像关系" : "未检测到镜像关系")}"),
                Factor("拓扑结构", TopologyScore(left.Geometry.Topology, right.Geometry.Topology), 0.25,
                    $"面/边/顶点：A {left.Geometry.Topology.FaceCount}/{left.Geometry.Topology.EdgeCount}/{left.Geometry.Topology.VertexCount}，B {right.Geometry.Topology.FaceCount}/{right.Geometry.Topology.EdgeCount}/{right.Geometry.Topology.VertexCount}；平面/圆柱/圆锥/球面/环面：A {left.Geometry.Topology.PlanarFaceCount}/{left.Geometry.Topology.CylindricalFaceCount}/{left.Geometry.Topology.ConicalFaceCount}/{left.Geometry.Topology.SphericalFaceCount}/{left.Geometry.Topology.ToroidalFaceCount}，B {right.Geometry.Topology.PlanarFaceCount}/{right.Geometry.Topology.CylindricalFaceCount}/{right.Geometry.Topology.ConicalFaceCount}/{right.Geometry.Topology.SphericalFaceCount}/{right.Geometry.Topology.ToroidalFaceCount}"),
                Factor("体积", RatioScore(left.Geometry.VolumeCubicMeters, right.Geometry.VolumeCubicMeters), 0.10,
                    $"A {left.Geometry.VolumeCubicMeters * 1_000_000d:F6} cm³；B {right.Geometry.VolumeCubicMeters * 1_000_000d:F6} cm³"),
                Factor("表面积", RatioScore(left.Geometry.SurfaceAreaSquareMeters, right.Geometry.SurfaceAreaSquareMeters), 0.10,
                    $"A {left.Geometry.SurfaceAreaSquareMeters * 10_000d:F6} cm²；B {right.Geometry.SurfaceAreaSquareMeters * 10_000d:F6} cm²")
            ]);

        var dimensionFactors = BuildDimensionFactors(left, right);
        var dimensions = BuildCategory("尺寸接口", options.Weights.Dimensions * 100d, dimensionFactors);

        var manufacturing = BuildCategory(
            "制造工艺",
            options.Weights.Manufacturing * 100d,
            BuildManufacturingFactors(left.Manufacturing, right.Manufacturing));

        var materialScore = MaterialScore(left.MaterialName, right.MaterialName);
        var material = BuildCategory(
            "材料",
            options.Weights.Material * 100d,
            [Factor("材料牌号/族", materialScore, 1d,
                $"A {left.MaterialName ?? "未提取"}；B {right.MaterialName ?? "未提取"}")]);

        var contextScore = ContextScore(left.AssemblyContext, right.AssemblyContext);
        var context = BuildCategory(
            "装配上下文",
            options.Weights.AssemblyContext * 100d,
            [
                Factor("出现次数", contextScore.HasValue ? CountScore(left.AssemblyContext.OccurrenceCount, right.AssemblyContext.OccurrenceCount) : null, 0.45,
                    $"A {left.AssemblyContext.OccurrenceCount}；B {right.AssemblyContext.OccurrenceCount}"),
                Factor("配合数量", contextScore.HasValue ? CountScore(left.AssemblyContext.MateCount, right.AssemblyContext.MateCount) : null, 0.35,
                    $"A {left.AssemblyContext.MateCount}；B {right.AssemblyContext.MateCount}"),
                Factor("父装配体数量", contextScore.HasValue ? CountScore(left.AssemblyContext.ParentAssemblyCount, right.AssemblyContext.ParentAssemblyCount) : null, 0.10,
                    $"A {left.AssemblyContext.ParentAssemblyCount}；B {right.AssemblyContext.ParentAssemblyCount}"),
                Factor("配合类型分布", contextScore.HasValue ? DictionaryCosine(left.AssemblyContext.MateTypeCounts, right.AssemblyContext.MateTypeCounts) : null, 0.10,
                    $"A {left.AssemblyContext.MateTypeCounts.Count} 类；B {right.AssemblyContext.MateTypeCounts.Count} 类")
            ]);

        SimilarityScoreCategory[] categories = [geometry, dimensions, manufacturing, material, context];
        var configuredWeight = categories.Sum(category => category.ConfiguredOverallWeightPercent);
        var availableWeight = categories.Where(category => category.Score.HasValue)
            .Sum(category => category.ConfiguredOverallWeightPercent);
        categories = categories.Select(category => category with
        {
            EffectiveOverallWeightPercent = category.Score.HasValue && availableWeight > 0
                ? category.ConfiguredOverallWeightPercent / availableWeight * 100d
                : 0d
        }).ToArray();
        var total = availableWeight <= 0
            ? 0d
            : categories.Where(category => category.Score.HasValue)
                .Sum(category => category.Score!.Value * category.ConfiguredOverallWeightPercent) / availableWeight;
        var isMirrored = point.IsMirrored || MirrorPartClassifier.IsNameMirrorPair(left, right);
        if (isMirrored)
        {
            total = Math.Min(total, 87.9);
        }

        return new SimilarityScoreExplanation
        {
            TotalScore = Round(total),
            EvidenceCoverage = configuredWeight <= 0 ? 0 : Round(100d * availableWeight / configuredWeight),
            Categories = categories
        };
    }

    private static SimilarityBreakdown CompareCore(
        PartVariant left,
        PartVariant right,
        SimilarityOptions options,
        PreparedPointCloud? preparedLeft,
        PreparedPointCloud? preparedRight)
    {
        var reasons = new List<string>();

        var absoluteDimension = DimensionScore(left.Geometry, right.Geometry);
        var dimension = absoluteDimension;
        var samePhysicalFile = PartLevelMatchAggregator.IsSamePhysicalFile(left, right);
        var pointResult = samePhysicalFile
            ? new PointScoreResult(100, false)
            : preparedLeft is not null && preparedRight is not null
                ? PointCloudScore(preparedLeft, preparedRight)
                : PointCloudScore(left.Geometry.PointCloud, right.Geometry.PointCloud, options.PointSampleLimit);
        var topology = TopologyScore(left.Geometry.Topology, right.Geometry.Topology);
        var volume = RatioScore(left.Geometry.VolumeCubicMeters, right.Geometry.VolumeCubicMeters);
        var area = RatioScore(left.Geometry.SurfaceAreaSquareMeters, right.Geometry.SurfaceAreaSquareMeters);
        var geometry = Clamp(pointResult.Score * 0.55 + topology * 0.25 + volume * 0.10 + area * 0.10);

        var manufacturing = ManufacturingScore(left.Manufacturing, right.Manufacturing);
        var material = MaterialScore(left.MaterialName, right.MaterialName);
        var context = ContextScore(left.AssemblyContext, right.AssemblyContext);
        var materialConflict = material is < 35;
        const bool drawingConflict = false;
        var scaled = geometry >= 75 && dimension < 82;

        if (geometry >= 90) reasons.Add("主体几何高度接近");
        else if (geometry >= 75) reasons.Add("主体轮廓接近，但存在局部结构差异");
        else reasons.Add("主体几何差异明显");
        if (dimension >= 90) reasons.Add("外形尺寸与接口尺度接近");
        else if (scaled) reasons.Add("形状相近但实际尺寸比例不同");
        if (materialConflict) reasons.Add("材料信息存在冲突");
        if (pointResult.IsMirrored) reasons.Add("检测到可能的镜像关系");

        var raw = new SimilarityBreakdown
        {
            Left = left,
            Right = right,
            GeometryScore = Round(geometry),
            PointCloudScore = pointResult.Score,
            PointSampleLimitUsed = options.PointSampleLimit,
            DimensionScore = Round(dimension),
            ManufacturingScore = Round(manufacturing),
            MaterialScore = RoundNullable(material),
            DrawingScore = null,
            AssemblyContextScore = RoundNullable(context),
            TotalScore = 0,
            EvidenceCoverage = 0,
            Level = SimilarityLevel.Unique,
            IsMirrored = pointResult.IsMirrored,
            IsScaled = scaled,
            HasMaterialConflict = materialConflict,
            HasDrawingConflict = drawingConflict,
            Reasons = reasons,
            AlgorithmVersion = options.AlgorithmVersion
        };
        return RecalculateComposite(raw, options);
    }

    public IReadOnlyList<SimilarityBreakdown> FindMatches(
        IReadOnlyList<PartVariant> variants,
        SimilarityOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SimilarityOptions();
        LastCacheHitCount = 0;
        LastCacheMissCount = 0;
        var performance = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var totalTimer = Stopwatch.StartNew();
        var recallTimer = Stopwatch.StartNew();
        variants = variants.Where(x => x.IsComparisonEligible).ToArray();
        var candidates = new Dictionary<string, (PartVariant Left, PartVariant Right)>();
        var productCounts = variants.GroupBy(x => x.ProductId).Select(x => (long)x.Count()).ToArray();
        long theoreticalPairs = 0;
        for (var leftProduct = 0; leftProduct < productCounts.Length; leftProduct++)
        for (var rightProduct = leftProduct + 1; rightProduct < productCounts.Length; rightProduct++)
            theoreticalPairs += productCounts[leftProduct] * productCounts[rightProduct];

        var smallDataset = theoreticalPairs <= Math.Max(0, options.SmallDatasetPairThreshold);
        var usePointDescriptor = theoreticalPairs > Math.Max(
            options.SmallDatasetPairThreshold, options.LargeDatasetPairThreshold);
        var candidateLimit = Math.Max(1, smallDataset
            ? options.SmallDatasetCandidateLimitPerPart
            : options.CandidateLimitPerPart);
        var mode = smallDataset
            ? $"小数据集：每个零件召回 {candidateLimit} 名"
            : usePointDescriptor
                ? $"大数据集：每个零件召回 {candidateLimit} 名，粗筛包含轻量点云描述符"
                : $"中等数据集：每个零件召回 {candidateLimit} 名";
        progress?.Report(new ProgressUpdate("recall", mode, 0));

        var descriptors = usePointDescriptor
            ? variants.ToDictionary(x => x.Id, BuildLightweightPointDescriptor)
            : null;
        for (var i = 0; i < variants.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = variants[i];
            var nearest = variants
                .Where(other => other.ProductId != source.ProductId &&
                                !PartLevelMatchAggregator.IsSamePhysicalFile(source, other))
                .GroupBy(other =>
                        $"{other.ProductId:N}|{PartLevelMatchAggregator.LogicalPartIdentity(other)}",
                    StringComparer.OrdinalIgnoreCase)
                .Select(group => group
                    .Select(other => (Other: other, Score: CoarseScore(
                        source,
                        other,
                        descriptors is null ? null : DescriptorScore(descriptors[source.Id], descriptors[other.Id]),
                        options.LargeRecallPointDescriptorWeight)))
                    .OrderByDescending(x => x.Score)
                    .ThenBy(x => x.Other.ConfigurationName, StringComparer.OrdinalIgnoreCase)
                    .First())
                .OrderByDescending(x => x.Score)
                .Take(candidateLimit);
            foreach (var item in nearest)
                AddCandidate(candidates, source, item.Other);
        }
        recallTimer.Stop();
        performance["候选召回"] = recallTimer.Elapsed.TotalSeconds;

        var workItems = candidates.Values.Select((pair, index) => new CandidateWork(
            index,
            pair.Left,
            pair.Right,
            BuildComparisonCacheKey(pair.Left, pair.Right, options))).ToArray();
        if (workItems.Length == 0)
        {
            performance["相似度总计"] = totalTimer.Elapsed.TotalSeconds;
            _lastPerformanceSeconds = performance;
            return [];
        }

        var result = new SimilarityBreakdown[workItems.Length];
        var cacheTimer = Stopwatch.StartNew();
        var cached = LoadCachedScores(options.ComparisonCachePath, workItems.Select(x => x.CacheKey));
        cacheTimer.Stop();
        performance["相似度缓存读取"] = cacheTimer.Elapsed.TotalSeconds;
        var misses = new List<CandidateWork>(workItems.Length);
        foreach (var work in workItems)
        {
            if (cached.TryGetValue(work.CacheKey, out var cachedScore))
                result[work.Index] = cachedScore.ToDomain(work.Left, work.Right);
            else
                misses.Add(work);
        }
        LastCacheHitCount = workItems.Length - misses.Count;
        LastCacheMissCount = misses.Count;

        var degree = ResolveParallelism(options.MaxDegreeOfParallelism);
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = degree
        };
        var prepareTimer = Stopwatch.StartNew();
        var prepared = new ConcurrentDictionary<Guid, PreparedPointCloud>();
        var partsToPrepare = misses
            .SelectMany(x => new[] { x.Left, x.Right })
            .DistinctBy(x => x.Id)
            .ToArray();
        Parallel.ForEach(partsToPrepare, parallelOptions, part =>
            prepared[part.Id] = PreparePointCloud(part.Geometry.PointCloud, options.PointSampleLimit));
        prepareTimer.Stop();
        performance["点云预计算"] = prepareTimer.Elapsed.TotalSeconds;

        var completed = LastCacheHitCount;
        long lastProgressTimestamp = 0;
        void ReportProgress(CandidateWork work)
        {
            var done = Interlocked.Increment(ref completed);
            var now = Stopwatch.GetTimestamp();
            var previous = Volatile.Read(ref lastProgressTimestamp);
            var shouldReport = done == workItems.Length ||
                               Stopwatch.GetElapsedTime(previous, now) >= TimeSpan.FromMilliseconds(200);
            if (!shouldReport || Interlocked.CompareExchange(ref lastProgressTimestamp, now, previous) != previous)
                return;
            progress?.Report(new ProgressUpdate("similarity",
                $"正在精确比较 {work.Left.DisplayName} 与 {work.Right.DisplayName}（{done}/{workItems.Length}）",
                done * 100d / workItems.Length));
        }
        if (LastCacheHitCount > 0)
            progress?.Report(new ProgressUpdate("similarity",
                $"已使用 {LastCacheHitCount} 组确定性评分缓存",
                LastCacheHitCount * 100d / workItems.Length));

        var scoringTimer = Stopwatch.StartNew();
        Parallel.ForEach(misses, parallelOptions, work =>
        {
            result[work.Index] = CompareCore(
                work.Left,
                work.Right,
                options,
                prepared[work.Left.Id],
                prepared[work.Right.Id]);
            ReportProgress(work);
        });
        scoringTimer.Stop();
        performance["精确评分"] = scoringTimer.Elapsed.TotalSeconds;

        var saveCacheTimer = Stopwatch.StartNew();
        SaveCachedScores(options.ComparisonCachePath,
            misses.Select(work => (
                work.CacheKey,
                CachedSimilarityScore.FromDomain(result[work.Index]),
                work.Left.ProductId,
                work.Right.ProductId)));
        saveCacheTimer.Stop();
        performance["相似度缓存写入"] = saveCacheTimer.Elapsed.TotalSeconds;
        performance["评分缓存命中数"] = LastCacheHitCount;
        performance["评分缓存未命中数"] = LastCacheMissCount;
        totalTimer.Stop();
        performance["相似度总计"] = totalTimer.Elapsed.TotalSeconds;
        _lastPerformanceSeconds = performance;

        return result
            .OrderByDescending(x => x.TotalScore)
            .ThenBy(x => StablePairKey(x.Left, x.Right), StringComparer.Ordinal)
            .ToArray();
    }

    public IReadOnlyList<SimilarityBreakdown> RefineMatches(
        IReadOnlyList<SimilarityBreakdown> matches,
        SimilarityOptions? options = null,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new SimilarityOptions();
        var refinedOptions = options with { PointSampleLimit = options.RefinedPointSampleLimit };
        LastCacheHitCount = 0;
        LastCacheMissCount = 0;
        var performance = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var totalTimer = Stopwatch.StartNew();
        var workItems = matches.Select((match, index) => new CandidateWork(
            index,
            match.Left,
            match.Right,
            BuildComparisonCacheKey(match.Left, match.Right, refinedOptions))).ToArray();
        if (workItems.Length == 0)
        {
            _lastPerformanceSeconds = performance;
            return [];
        }

        var result = new SimilarityBreakdown[workItems.Length];
        var cacheTimer = Stopwatch.StartNew();
        var cached = LoadCachedScores(refinedOptions.ComparisonCachePath, workItems.Select(x => x.CacheKey));
        cacheTimer.Stop();
        performance["1024点复核缓存读取"] = cacheTimer.Elapsed.TotalSeconds;
        var misses = new List<CandidateWork>(workItems.Length);
        foreach (var work in workItems)
        {
            if (cached.TryGetValue(work.CacheKey, out var cachedScore))
                result[work.Index] = cachedScore.ToDomain(work.Left, work.Right);
            else
                misses.Add(work);
        }
        LastCacheHitCount = workItems.Length - misses.Count;
        LastCacheMissCount = misses.Count;

        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = ResolveParallelism(refinedOptions.MaxDegreeOfParallelism)
        };
        var prepareTimer = Stopwatch.StartNew();
        var prepared = new ConcurrentDictionary<Guid, PreparedPointCloud>();
        Parallel.ForEach(misses.SelectMany(x => new[] { x.Left, x.Right }).DistinctBy(x => x.Id),
            parallelOptions,
            part => prepared[part.Id] = PreparePointCloud(
                part.Geometry.PointCloud, refinedOptions.PointSampleLimit));
        prepareTimer.Stop();
        performance["1024点复核预计算"] = prepareTimer.Elapsed.TotalSeconds;

        var completed = LastCacheHitCount;
        long lastProgressTimestamp = 0;
        if (LastCacheHitCount > 0)
            progress?.Report(new ProgressUpdate(
                "refinement",
                $"已使用 {LastCacheHitCount} 组1024点评分缓存",
                LastCacheHitCount * 100d / workItems.Length));
        var scoringTimer = Stopwatch.StartNew();
        Parallel.ForEach(misses, parallelOptions, work =>
        {
            result[work.Index] = CompareCore(
                work.Left,
                work.Right,
                refinedOptions,
                prepared[work.Left.Id],
                prepared[work.Right.Id]);
            var done = Interlocked.Increment(ref completed);
            var now = Stopwatch.GetTimestamp();
            var previous = Volatile.Read(ref lastProgressTimestamp);
            var shouldReport = done == workItems.Length ||
                               Stopwatch.GetElapsedTime(previous, now) >= TimeSpan.FromMilliseconds(200);
            if (!shouldReport || Interlocked.CompareExchange(
                    ref lastProgressTimestamp, now, previous) != previous)
                return;
            progress?.Report(new ProgressUpdate(
                "refinement",
                $"正在用 {refinedOptions.PointSampleLimit} 点复核 {work.Left.DisplayName} 与 {work.Right.DisplayName}（{done}/{workItems.Length}）",
                done * 100d / workItems.Length));
        });
        scoringTimer.Stop();
        performance["1024点精细评分"] = scoringTimer.Elapsed.TotalSeconds;

        for (var index = 0; index < result.Length; index++)
        {
            var source = matches[index];
            result[index] = result[index] with
            {
                InitialPointCloudScore = source.PointCloudScore,
                Reasons = result[index].Reasons.Append(
                    $"512点云形状分 {source.PointCloudScore:F1} 达到复核阈值 {options.PointRefinementThreshold:F1}，最终采用1024点复核分 {result[index].PointCloudScore:F1}。")
                    .Distinct().ToArray()
            };
        }

        var saveTimer = Stopwatch.StartNew();
        SaveCachedScores(refinedOptions.ComparisonCachePath,
            misses.Select(work => (
                work.CacheKey,
                CachedSimilarityScore.FromDomain(result[work.Index]),
                work.Left.ProductId,
                work.Right.ProductId)));
        saveTimer.Stop();
        performance["1024点复核缓存写入"] = saveTimer.Elapsed.TotalSeconds;
        performance["1024点复核缓存命中数"] = LastCacheHitCount;
        performance["1024点复核缓存未命中数"] = LastCacheMissCount;
        totalTimer.Stop();
        performance["1024点复核总计"] = totalTimer.Elapsed.TotalSeconds;
        _lastPerformanceSeconds = performance;
        return result;
    }

    private static void AddCandidate(
        IDictionary<string, (PartVariant Left, PartVariant Right)> candidates,
        PartVariant left,
        PartVariant right)
    {
        var ids = new[] { left.Id, right.Id }.Order().ToArray();
        candidates[$"{ids[0]:N}:{ids[1]:N}"] = (left, right);
    }

    private static double CoarseScore(
        PartVariant a,
        PartVariant b,
        double? pointDescriptorScore = null,
        double pointDescriptorWeight = 0)
    {
        var conventional = DimensionScore(a.Geometry, b.Geometry) * 0.5 +
                           RatioScore(a.Geometry.VolumeCubicMeters, b.Geometry.VolumeCubicMeters) * 0.25 +
                           TopologyScore(a.Geometry.Topology, b.Geometry.Topology) * 0.25;
        if (!pointDescriptorScore.HasValue) return conventional;
        var weight = Math.Clamp(pointDescriptorWeight, 0, 0.5);
        return conventional * (1 - weight) + pointDescriptorScore.Value * weight;
    }

    private static LightweightPointDescriptor BuildLightweightPointDescriptor(PartVariant variant)
    {
        const int binCount = 16;
        var points = Sample(variant.Geometry.PointCloud, 64);
        if (points.Length < 4) return new(false, new double[binCount]);
        var scale = variant.Geometry.BoundingBox.Diagonal;
        if (scale < 1e-12) return new(false, new double[binCount]);
        var histogram = new double[binCount];
        var pairCount = 0;
        for (var left = 0; left < points.Length; left++)
        for (var right = left + 1; right < points.Length; right++)
        {
            var dx = points[left].X - points[right].X;
            var dy = points[left].Y - points[right].Y;
            var dz = points[left].Z - points[right].Z;
            var normalized = Math.Sqrt(dx * dx + dy * dy + dz * dz) / scale;
            var bin = Math.Clamp((int)Math.Floor(normalized * binCount), 0, binCount - 1);
            histogram[bin]++;
            pairCount++;
        }
        if (pairCount == 0) return new(false, histogram);
        for (var index = 0; index < histogram.Length; index++) histogram[index] /= pairCount;
        return new(true, histogram);
    }

    private static double? DescriptorScore(
        LightweightPointDescriptor left,
        LightweightPointDescriptor right)
    {
        if (!left.Available || !right.Available) return null;
        var distance = left.DistanceHistogram.Zip(right.DistanceHistogram)
            .Sum(x => Math.Abs(x.First - x.Second));
        return Clamp(100 * (1 - distance / 2));
    }

    private static SimilarityScoreCategory BuildCategory(
        string name,
        double configuredOverallWeightPercent,
        IReadOnlyList<FactorInput> factors)
    {
        var availableWeight = factors.Where(factor => factor.Score.HasValue).Sum(factor => factor.Weight);
        var score = availableWeight <= 0
            ? (double?)null
            : factors.Where(factor => factor.Score.HasValue)
                .Sum(factor => factor.Score!.Value * factor.Weight) / availableWeight;
        return new SimilarityScoreCategory
        {
            Name = name,
            Score = score is null ? null : Round(score.Value),
            ConfiguredOverallWeightPercent = configuredOverallWeightPercent,
            Factors = factors.Select(factor => new SimilarityScoreFactor
            {
                Name = factor.Name,
                Score = factor.Score is null ? null : Round(factor.Score.Value),
                NominalWeightPercent = factor.Weight * 100d,
                EffectiveWeightPercent = factor.Score.HasValue && availableWeight > 0
                    ? factor.Weight / availableWeight * 100d
                    : 0d,
                Evidence = factor.Evidence
            }).ToArray()
        };
    }

    private static FactorInput Factor(string name, double? score, double weight, string evidence) =>
        new(name, score, weight, evidence);

    private static IReadOnlyList<FactorInput> BuildDimensionFactors(PartVariant left, PartVariant right)
    {
        var leftSorted = left.Geometry.BoundingBox.SortedDimensions;
        var rightSorted = right.Geometry.BoundingBox.SortedDimensions;
        var boundingScore = leftSorted.Zip(rightSorted)
            .Average(pair => RatioScore(pair.First, pair.Second));
        var holeRadius = SequenceRatioScore(
            left.Geometry.Topology.HoleRadiiMeters,
            right.Geometry.Topology.HoleRadiiMeters);
        var holeDepth = SequenceRatioScore(
            left.Geometry.Topology.HoleSignatures.Select(signature => signature.DepthMeters).ToArray(),
            right.Geometry.Topology.HoleSignatures.Select(signature => signature.DepthMeters).ToArray());
        double boundingWeight;
        double holeRadiusWeight;
        double holeDepthWeight;
        if (holeRadius.HasValue && holeDepth.HasValue)
        {
            boundingWeight = 0.65;
            holeRadiusWeight = 0.25;
            holeDepthWeight = 0.10;
        }
        else if (holeRadius.HasValue)
        {
            boundingWeight = 0.70;
            holeRadiusWeight = 0.30;
            holeDepthWeight = 0d;
        }
        else
        {
            boundingWeight = 1d;
            holeRadiusWeight = 0d;
            holeDepthWeight = 0d;
        }

        var factors = new List<FactorInput>
        {
            Factor("包围盒三边（忽略摆放方向）", boundingScore, boundingWeight,
                $"A {DimensionListMm(leftSorted)}；B {DimensionListMm(rightSorted)}"),
            Factor("孔径序列", holeRadius, holeRadiusWeight,
                $"A {RadiusListMm(left.Geometry.Topology.HoleRadiiMeters)}；B {RadiusListMm(right.Geometry.Topology.HoleRadiiMeters)}"),
            Factor("孔深序列", holeDepth, holeDepthWeight,
                $"A {RadiusListMm(left.Geometry.Topology.HoleSignatures.Select(signature => signature.DepthMeters).ToArray())}；B {RadiusListMm(right.Geometry.Topology.HoleSignatures.Select(signature => signature.DepthMeters).ToArray())}")
        };
        return factors;
    }

    private static IReadOnlyList<FactorInput> BuildManufacturingFactors(
        ManufacturingFeatures left,
        ManufacturingFeatures right)
    {
        var kindScore = left.Kind == right.Kind
            ? 100d
            : left.Kind == ManufacturingKind.Unknown || right.Kind == ManufacturingKind.Unknown ? 65d : 25d;
        var factors = new List<FactorInput>
        {
            Factor("制造类型", kindScore, 0.30, $"A {left.Kind}；B {right.Kind}")
        };
        if (left.SheetThicknessMeters.HasValue && right.SheetThicknessMeters.HasValue)
        {
            factors.Add(Factor("钣金厚度", RatioScore(left.SheetThicknessMeters.Value, right.SheetThicknessMeters.Value), 0.25,
                $"A {left.SheetThicknessMeters.Value * 1000d:F6} mm；B {right.SheetThicknessMeters.Value * 1000d:F6} mm"));
        }
        else
        {
            factors.Add(Factor("钣金厚度", null, 0.25,
                $"A {(left.SheetThicknessMeters.HasValue ? $"{left.SheetThicknessMeters.Value * 1000d:F6} mm" : "未提取")}；B {(right.SheetThicknessMeters.HasValue ? $"{right.SheetThicknessMeters.Value * 1000d:F6} mm" : "未提取")}"));
        }

        if (left.Kind == ManufacturingKind.SheetMetal && right.Kind == ManufacturingKind.SheetMetal)
        {
            factors.Add(Factor("折弯数量", CountScore(left.BendCount, right.BendCount), 0.20,
                $"A {left.BendCount}；B {right.BendCount}"));
            factors.Add(Factor("折弯半径序列", SequenceRatioScore(left.BendRadiiMeters, right.BendRadiiMeters), 0.10,
                $"A {RadiusListMm(left.BendRadiiMeters)}；B {RadiusListMm(right.BendRadiiMeters)}"));
            factors.Add(Factor("折弯角度序列", SequenceRatioScore(left.BendAnglesDegrees, right.BendAnglesDegrees), 0.10,
                $"A {NumberList(left.BendAnglesDegrees, "°")}；B {NumberList(right.BendAnglesDegrees, "°")}"));
            double? flatPatternScore = null;
            var flatEvidence = "A/B 至少一侧未提取";
            if (left.FlatPatternBoundingBox is not null && right.FlatPatternBoundingBox is not null)
            {
                flatPatternScore = DimensionScore(
                    new GeometryFeatures { BoundingBox = left.FlatPatternBoundingBox },
                    new GeometryFeatures { BoundingBox = right.FlatPatternBoundingBox });
                flatEvidence = $"A {DimensionListMm(left.FlatPatternBoundingBox.SortedDimensions)}；B {DimensionListMm(right.FlatPatternBoundingBox.SortedDimensions)}";
            }
            factors.Add(Factor("平板尺寸", flatPatternScore, 0.15, flatEvidence));
        }

        factors.Add(Factor("特征树类型分布", DictionaryCosine(left.FeatureTypeCounts, right.FeatureTypeCounts), 0.25,
            $"A {left.FeatureTypeCounts.Count} 类；B {right.FeatureTypeCounts.Count} 类"));
        return factors;
    }

    private static string DimensionListMm(IReadOnlyList<double> values) =>
        string.Join(" × ", values.Select(value => $"{value * 1000d:F6} mm"));

    private static string RadiusListMm(IReadOnlyList<double> values) =>
        values.Count == 0 ? "未提取" : string.Join(", ", values.Order().Select(value => $"{value * 1000d:F6} mm"));

    private static string NumberList(IReadOnlyList<double> values, string unit) =>
        values.Count == 0 ? "未提取" : string.Join(", ", values.Order().Select(value => $"{value:F6}{unit}"));

    private static double DimensionScore(GeometryFeatures a, GeometryFeatures b)
    {
        var da = a.BoundingBox.SortedDimensions;
        var db = b.BoundingBox.SortedDimensions;
        var scores = da.Zip(db).Select(x => RatioScore(x.First, x.Second)).ToArray();
        var hole = SequenceRatioScore(a.Topology.HoleRadiiMeters, b.Topology.HoleRadiiMeters);
        var holeDepth = SequenceRatioScore(
            a.Topology.HoleSignatures.Select(x => x.DepthMeters).ToArray(),
            b.Topology.HoleSignatures.Select(x => x.DepthMeters).ToArray());
        if (hole.HasValue && holeDepth.HasValue)
            return scores.Average() * 0.65 + hole.Value * 0.25 + holeDepth.Value * 0.10;
        return hole.HasValue ? scores.Average() * 0.70 + hole.Value * 0.30 : scores.Average();
    }

    private static double TopologyScore(TopologyFeatures a, TopologyFeatures b)
    {
        double[] left =
        [
            a.FaceCount, a.EdgeCount, a.VertexCount, a.PlanarFaceCount,
            a.CylindricalFaceCount, a.ConicalFaceCount, a.SphericalFaceCount, a.ToroidalFaceCount
        ];
        double[] right =
        [
            b.FaceCount, b.EdgeCount, b.VertexCount, b.PlanarFaceCount,
            b.CylindricalFaceCount, b.ConicalFaceCount, b.SphericalFaceCount, b.ToroidalFaceCount
        ];
        var normA = Math.Sqrt(left.Sum(x => x * x));
        var normB = Math.Sqrt(right.Sum(x => x * x));
        if (normA == 0 && normB == 0) return 100;
        if (normA == 0 || normB == 0) return 0;
        if (left.SequenceEqual(right)) return 100;

        // Cosine similarity can be 99.999... for different integer counts and
        // would otherwise round to 100.0 in the report. Reserve 100 strictly
        // for identical extracted topology counts.
        return Math.Min(99.9,
            Clamp(100 * left.Zip(right).Sum(x => x.First * x.Second) / (normA * normB)));
    }

    private static double ManufacturingScore(ManufacturingFeatures a, ManufacturingFeatures b)
    {
        var kind = a.Kind == b.Kind ? 100 : a.Kind == ManufacturingKind.Unknown || b.Kind == ManufacturingKind.Unknown ? 65 : 25;
        var values = new List<(double Score, double Weight)> { (kind, 0.30) };
        if (a.SheetThicknessMeters.HasValue && b.SheetThicknessMeters.HasValue)
            values.Add((RatioScore(a.SheetThicknessMeters.Value, b.SheetThicknessMeters.Value), 0.25));
        if (a.Kind == ManufacturingKind.SheetMetal && b.Kind == ManufacturingKind.SheetMetal)
        {
            values.Add((CountScore(a.BendCount, b.BendCount), 0.20));
            var radius = SequenceRatioScore(a.BendRadiiMeters, b.BendRadiiMeters);
            if (radius.HasValue) values.Add((radius.Value, 0.10));
            var angle = SequenceRatioScore(a.BendAnglesDegrees, b.BendAnglesDegrees);
            if (angle.HasValue) values.Add((angle.Value, 0.10));
            if (a.FlatPatternBoundingBox is not null && b.FlatPatternBoundingBox is not null)
            {
                var flatA = new GeometryFeatures { BoundingBox = a.FlatPatternBoundingBox };
                var flatB = new GeometryFeatures { BoundingBox = b.FlatPatternBoundingBox };
                values.Add((DimensionScore(flatA, flatB), 0.15));
            }
        }
        var featureScore = DictionaryCosine(a.FeatureTypeCounts, b.FeatureTypeCounts);
        values.Add((featureScore, 0.25));
        var weight = values.Sum(x => x.Weight);
        return values.Sum(x => x.Score * x.Weight) / weight;
    }

    private static double? MaterialScore(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return null;
        var na = NormalizeMaterial(a);
        var nb = NormalizeMaterial(b);
        if (na == nb) return 100;
        if (MaterialFamily(na) == MaterialFamily(nb)) return 65;
        return 15;
    }

    private static string NormalizeMaterial(string value) =>
        new(value.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    private static string MaterialFamily(string value)
    {
        if (value.Contains("AL") || value.Contains("铝")) return "aluminium";
        if (value.Contains("SUS") || value.Contains("STAINLESS") || value.Contains("不锈钢")) return "stainless";
        if (value.Contains("STEEL") || value.Contains("Q235") || value.Contains("45") || value.Contains("钢")) return "steel";
        if (value.Contains("ABS") || value.Contains("PA") || value.Contains("POM") || value.Contains("塑")) return "plastic";
        return value;
    }

    private static double? DrawingScore(DrawingEvidence a, DrawingEvidence b, out bool conflict)
    {
        conflict = false;
        if (!a.HasScorableEvidence || !b.HasScorableEvidence) return null;
        var dimension = CountScore(a.DimensionCount, b.DimensionCount);
        var gtol = CountScore(a.GeometricToleranceCount, b.GeometricToleranceCount);
        var annotations = CountScore(
            a.NoteCount + a.SurfaceFinishCount + a.TableCount,
            b.NoteCount + b.SurfaceFinishCount + b.TableCount);
        var dimensionValues = DrawingDimensionValueScore(a.Dimensions, b.Dimensions);
        var constraintText = EngineeringTextScore(a, b);
        List<(double Score, double Weight, bool Available)> values;
        if (a.ToleranceValuesMeters.Count > 0 && b.ToleranceValuesMeters.Count > 0)
        {
            var tol = SequenceRatioScore(a.ToleranceValuesMeters, b.ToleranceValuesMeters) ?? 0;
            conflict = tol < 55;
            values =
            [
                (dimension, 0.15, true),
                (gtol, 0.10, true),
                (annotations, 0.05, true),
                (dimensionValues ?? 0, 0.20, dimensionValues.HasValue),
                (constraintText ?? 0, 0.15, constraintText.HasValue),
                (tol, 0.35, true)
            ];
        }
        else
        {
            conflict = Math.Abs(a.GeometricToleranceCount - b.GeometricToleranceCount) > 2;
            values =
            [
                (dimension, 0.20, true),
                (gtol, 0.15, true),
                (annotations, 0.10, true),
                (dimensionValues ?? 0, 0.35, dimensionValues.HasValue),
                (constraintText ?? 0, 0.20, constraintText.HasValue)
            ];
        }
        if (constraintText is < 25 && a.GeneralToleranceTexts.Count > 0 && b.GeneralToleranceTexts.Count > 0)
            conflict = true;
        var availableWeight = values.Where(x => x.Available).Sum(x => x.Weight);
        return availableWeight <= 0 ? null : values.Where(x => x.Available).Sum(x => x.Score * x.Weight) / availableWeight;
    }

    private static double? EngineeringTextScore(DrawingEvidence a, DrawingEvidence b)
    {
        var left = a.GeneralToleranceTexts
            .Concat(a.GeometricToleranceTexts)
            .Concat(a.SurfaceFinishTexts).ToArray();
        var right = b.GeneralToleranceTexts
            .Concat(b.GeometricToleranceTexts)
            .Concat(b.SurfaceFinishTexts).ToArray();
        if (left.Length == 0 || right.Length == 0) return null;
        var leftGrams = CharacterNGrams(string.Join("|", left));
        var rightGrams = CharacterNGrams(string.Join("|", right));
        if (leftGrams.Count == 0 || rightGrams.Count == 0) return null;
        var intersection = leftGrams.Intersect(rightGrams, StringComparer.OrdinalIgnoreCase).Count();
        var union = leftGrams.Union(rightGrams, StringComparer.OrdinalIgnoreCase).Count();
        return union == 0 ? null : 100d * intersection / union;
    }

    private static IReadOnlySet<string> CharacterNGrams(string value)
    {
        var normalized = new string(value.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (normalized.Length < 3)
        {
            if (normalized.Length > 0) result.Add(normalized);
            return result;
        }
        for (var i = 0; i <= normalized.Length - 3; i++) result.Add(normalized.Substring(i, 3));
        return result;
    }

    private static double? DrawingDimensionValueScore(
        IReadOnlyList<DrawingDimensionEvidence> a,
        IReadOnlyList<DrawingDimensionEvidence> b)
    {
        if (a.Count == 0 || b.Count == 0) return null;
        var types = a.Select(x => x.Type)
            .Intersect(b.Select(x => x.Type), StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var scores = new List<double>();
        foreach (var type in types)
        {
            var score = SequenceRatioScore(
                a.Where(x => x.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.SystemValue).ToArray(),
                b.Where(x => x.Type.Equals(type, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.SystemValue).ToArray());
            if (score.HasValue) scores.Add(score.Value);
        }
        return scores.Count == 0 ? null : scores.Average();
    }

    private static double? ContextScore(AssemblyContext a, AssemblyContext b)
    {
        if (!a.IsAvailable || !b.IsAvailable) return null;
        return CountScore(a.OccurrenceCount, b.OccurrenceCount) * 0.45 +
               CountScore(a.MateCount, b.MateCount) * 0.35 +
               CountScore(a.ParentAssemblyCount, b.ParentAssemblyCount) * 0.10 +
               DictionaryCosine(a.MateTypeCounts, b.MateTypeCounts) * 0.10;
    }

    private static SimilarityLevel Classify(
        double total, double geometry, double dimension, double coverage,
        bool materialConflict, bool drawingConflict, bool mirrored, SimilarityThresholds t)
    {
        if (total >= t.HighReuseTotal && geometry >= t.HighReuseGeometry &&
            dimension >= t.HighReuseDimensions && coverage >= t.HighReuseCoverage &&
            !materialConflict && !drawingConflict && !mirrored)
            return SimilarityLevel.HighReuse;
        if (total >= t.AdaptationTotal && geometry >= t.AdaptationGeometry)
            return SimilarityLevel.AdaptationReuse;
        if (geometry >= t.ReferenceGeometry)
            return SimilarityLevel.ProcessReference;
        return SimilarityLevel.Unique;
    }

    private static double RatioScore(double a, double b)
    {
        a = Math.Abs(a); b = Math.Abs(b);
        if (a < 1e-12 && b < 1e-12) return 100;
        if (a < 1e-12 || b < 1e-12) return 0;
        return Clamp(100 * Math.Exp(-2.5 * Math.Abs(Math.Log(a / b))));
    }

    private static double CountScore(int a, int b) => RatioScore(a + 1, b + 1);

    private static double? SequenceRatioScore(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        if (a.Count == 0 || b.Count == 0) return null;
        var left = a.Order().ToArray();
        var right = b.Order().ToArray();
        var count = Math.Min(left.Length, right.Length);
        var paired = Enumerable.Range(0, count).Average(i =>
        {
            var li = count == 1 ? 0 : (int)Math.Round(i * (left.Length - 1d) / (count - 1));
            var ri = count == 1 ? 0 : (int)Math.Round(i * (right.Length - 1d) / (count - 1));
            return RatioScore(left[li], right[ri]);
        });
        var countPenalty = 100 * Math.Min(left.Length, right.Length) / Math.Max(left.Length, right.Length);
        return paired * 0.75 + countPenalty * 0.25;
    }

    private static double DictionaryCosine(IReadOnlyDictionary<string, int> a, IReadOnlyDictionary<string, int> b)
    {
        if (a.Count == 0 && b.Count == 0) return 100;
        var keys = a.Keys.Union(b.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
        var dot = keys.Sum(k => a.GetValueOrDefault(k) * b.GetValueOrDefault(k));
        var na = Math.Sqrt(keys.Sum(k => Math.Pow(a.GetValueOrDefault(k), 2)));
        var nb = Math.Sqrt(keys.Sum(k => Math.Pow(b.GetValueOrDefault(k), 2)));
        return na == 0 || nb == 0 ? 0 : 100 * dot / (na * nb);
    }

    private static PointScoreResult PointCloudScore(
        IReadOnlyList<Point3D> left,
        IReadOnlyList<Point3D> right,
        int limit)
    {
        return PointCloudScore(PreparePointCloud(left, limit), PreparePointCloud(right, limit));
    }

    private static PreparedPointCloud PreparePointCloud(IReadOnlyList<Point3D> points, int limit)
    {
        if (points.Count < 4) return new(false, [], 1d);
        var normalized = PcaNormalize(Sample(points, limit), out var determinant);
        return new(true, normalized, determinant);
    }

    private static PointScoreResult PointCloudScore(
        PreparedPointCloud left,
        PreparedPointCloud right)
    {
        if (!left.Available || !right.Available) return new(50, false);
        var a = left.Points;
        var bBase = right.Points;
        var properBest = double.PositiveInfinity;
        var anyBest = double.PositiveInfinity;
        double[] bestSigns = [1, 1, 1];
        foreach (var sx in new[] { -1d, 1d })
        foreach (var sy in new[] { -1d, 1d })
        foreach (var sz in new[] { -1d, 1d })
        {
            var candidate = bBase.Select(p => new Point3D(p.X * sx, p.Y * sy, p.Z * sz)).ToArray();
            var distance = SymmetricChamfer(a, candidate);
            if (distance < anyBest) anyBest = distance;
            var isProper = left.Determinant * right.Determinant * sx * sy * sz > 0;
            if (isProper && distance < properBest)
            {
                properBest = distance;
                bestSigns = [sx, sy, sz];
            }
        }

        var proper = bBase.Select(p => new Point3D(
            p.X * bestSigns[0], p.Y * bestSigns[1], p.Z * bestSigns[2])).ToArray();
        proper = RefineIcp(proper, a, 3);
        properBest = Math.Min(properBest, SymmetricChamfer(a, proper));
        var mirrored = anyBest < properBest * 0.72 && properBest - anyBest > 0.0004;
        var chosen = mirrored ? anyBest : properBest;
        var score = 100 * Math.Exp(-5.5 * Math.Sqrt(Math.Max(0, chosen)));
        return new(Clamp(score), mirrored);
    }

    private static Point3D[] Sample(IReadOnlyList<Point3D> points, int limit)
    {
        if (points.Count <= limit) return points.ToArray();
        return Enumerable.Range(0, limit)
            .Select(i => points[(int)Math.Floor(i * points.Count / (double)limit)])
            .ToArray();
    }

    private static Point3D[] PcaNormalize(Point3D[] points, out double determinant)
    {
        var cx = points.Average(p => p.X);
        var cy = points.Average(p => p.Y);
        var cz = points.Average(p => p.Z);
        var centered = points.Select(p => new Point3D(p.X - cx, p.Y - cy, p.Z - cz)).ToArray();
        var minX = centered.Min(p => p.X); var maxX = centered.Max(p => p.X);
        var minY = centered.Min(p => p.Y); var maxY = centered.Max(p => p.Y);
        var minZ = centered.Min(p => p.Z); var maxZ = centered.Max(p => p.Z);
        var scale = Math.Sqrt(Math.Pow(maxX - minX, 2) + Math.Pow(maxY - minY, 2) + Math.Pow(maxZ - minZ, 2));
        if (scale < 1e-12) scale = 1;
        centered = centered.Select(p => new Point3D(p.X / scale, p.Y / scale, p.Z / scale)).ToArray();

        var matrix = Matrix<double>.Build.Dense(centered.Length, 3);
        for (var i = 0; i < centered.Length; i++)
        {
            matrix[i, 0] = centered[i].X;
            matrix[i, 1] = centered[i].Y;
            matrix[i, 2] = centered[i].Z;
        }
        var covariance = matrix.TransposeThisAndMultiply(matrix) / Math.Max(1, centered.Length - 1);
        var evd = covariance.Evd(Symmetricity.Symmetric);
        var order = Enumerable.Range(0, 3).OrderByDescending(i => evd.EigenValues[i].Real).ToArray();
        var basis = Matrix<double>.Build.Dense(3, 3);
        for (var c = 0; c < 3; c++) basis.SetColumn(c, evd.EigenVectors.Column(order[c]));
        determinant = basis.Determinant();
        var transformed = matrix * basis;
        return Enumerable.Range(0, transformed.RowCount)
            .Select(i => new Point3D(transformed[i, 0], transformed[i, 1], transformed[i, 2]))
            .ToArray();
    }

    private static Point3D[] RefineIcp(Point3D[] moving, Point3D[] target, int iterations)
    {
        var current = moving.ToArray();
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var pairs = current.Select(p => target[NearestIndex(p, target)]).ToArray();
            var movingCenter = Center(current);
            var targetCenter = Center(pairs);
            var h = Matrix<double>.Build.Dense(3, 3);
            for (var i = 0; i < current.Length; i++)
            {
                var p = Vector<double>.Build.Dense([current[i].X - movingCenter.X, current[i].Y - movingCenter.Y, current[i].Z - movingCenter.Z]);
                var q = Vector<double>.Build.Dense([pairs[i].X - targetCenter.X, pairs[i].Y - targetCenter.Y, pairs[i].Z - targetCenter.Z]);
                h += p.OuterProduct(q);
            }
            var svd = h.Svd();
            var v = svd.VT.Transpose();
            var u = svd.U;
            var rotation = v * u.Transpose();
            if (rotation.Determinant() < 0)
            {
                v.SetColumn(2, v.Column(2).Multiply(-1));
                rotation = v * u.Transpose();
            }
            current = current.Select(p =>
            {
                var vector = Vector<double>.Build.Dense([p.X - movingCenter.X, p.Y - movingCenter.Y, p.Z - movingCenter.Z]);
                var transformed = rotation * vector;
                return new Point3D(transformed[0] + targetCenter.X, transformed[1] + targetCenter.Y, transformed[2] + targetCenter.Z);
            }).ToArray();
        }
        return current;
    }

    private static Point3D Center(IReadOnlyList<Point3D> points) =>
        new(points.Average(p => p.X), points.Average(p => p.Y), points.Average(p => p.Z));

    private static int NearestIndex(Point3D p, IReadOnlyList<Point3D> points)
    {
        var best = 0;
        var bestDistance = double.PositiveInfinity;
        for (var i = 0; i < points.Count; i++)
        {
            var dx = p.X - points[i].X; var dy = p.Y - points[i].Y; var dz = p.Z - points[i].Z;
            var distance = dx * dx + dy * dy + dz * dz;
            if (distance < bestDistance) { bestDistance = distance; best = i; }
        }
        return best;
    }

    private static double SymmetricChamfer(IReadOnlyList<Point3D> a, IReadOnlyList<Point3D> b) =>
        (MeanNearestSquared(a, b) + MeanNearestSquared(b, a)) / 2;

    private static double MeanNearestSquared(IReadOnlyList<Point3D> from, IReadOnlyList<Point3D> to) =>
        from.Average(p =>
        {
            var q = to[NearestIndex(p, to)];
            return Math.Pow(p.X - q.X, 2) + Math.Pow(p.Y - q.Y, 2) + Math.Pow(p.Z - q.Z, 2);
        });

    private static int ResolveParallelism(int configured)
    {
        if (configured > 0) return Math.Clamp(configured, 1, Environment.ProcessorCount);
        return Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
    }

    private static string StablePairKey(PartVariant left, PartVariant right)
    {
        var a = $"{left.ProductId:N}:{left.Id:N}";
        var b = $"{right.ProductId:N}:{right.Id:N}";
        return string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";
    }

    private static string BuildComparisonCacheKey(
        PartVariant left,
        PartVariant right,
        SimilarityOptions options)
    {
        var sides = new[] { BuildSideFingerprint(left), BuildSideFingerprint(right) }
            .Order(StringComparer.Ordinal)
            .ToArray();
        var w = options.Weights;
        var t = options.Thresholds;
        var raw = string.Join("|",
            "similarity-cache.v1",
            options.AlgorithmVersion,
            options.PointSampleLimit.ToString(CultureInfo.InvariantCulture),
            Number(w.Geometry), Number(w.Dimensions), Number(w.Manufacturing),
            Number(w.Material), Number(w.Drawing), Number(w.AssemblyContext),
            Number(t.HighReuseTotal), Number(t.HighReuseGeometry), Number(t.HighReuseDimensions),
            Number(t.HighReuseCoverage), Number(t.AdaptationTotal), Number(t.AdaptationGeometry),
            Number(t.ReferenceGeometry), Number(t.ReferenceManufacturing),
            sides[0], sides[1]);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private static string BuildSideFingerprint(PartVariant part)
    {
        var context = part.AssemblyContext;
        var mateTypes = string.Join(",", context.MateTypeCounts
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => $"{x.Key}={x.Value}"));
        return string.Join(";",
            part.ProductId.ToString("N"),
            part.Id.ToString("N"),
            part.SourceHash,
            part.ConfigurationName,
            context.OccurrenceCount.ToString(CultureInfo.InvariantCulture),
            context.MateCount.ToString(CultureInfo.InvariantCulture),
            context.ParentAssemblyCount.ToString(CultureInfo.InvariantCulture),
            mateTypes);
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static IReadOnlyDictionary<string, CachedSimilarityScore> LoadCachedScores(
        string? databasePath,
        IEnumerable<string> cacheKeys)
    {
        var result = new Dictionary<string, CachedSimilarityScore>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(databasePath)) return result;
        try
        {
            EnsureComparisonCache(databasePath);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString());
            connection.Open();
            var keys = cacheKeys.Distinct(StringComparer.Ordinal).ToArray();
            foreach (var chunk in keys.Chunk(400))
            {
                using var command = connection.CreateCommand();
                var names = new string[chunk.Length];
                for (var index = 0; index < chunk.Length; index++)
                {
                    names[index] = $"$key{index}";
                    command.Parameters.AddWithValue(names[index], chunk[index]);
                }
                command.CommandText = $"SELECT cache_key, json FROM scores WHERE cache_key IN ({string.Join(",", names)});";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var score = JsonSerializer.Deserialize<CachedSimilarityScore>(reader.GetString(1), CacheJson);
                    if (score is not null) result[reader.GetString(0)] = score;
                }
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            result.Clear();
        }
        return result;
    }

    private static void SaveCachedScores(
        string? databasePath,
        IEnumerable<(string CacheKey, CachedSimilarityScore Score, Guid LeftProductId, Guid RightProductId)> scores)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) return;
        try
        {
            var entries = scores.ToArray();
            if (entries.Length == 0) return;
            EnsureComparisonCache(databasePath);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString());
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO scores(cache_key, json, updated_utc, left_product_id, right_product_id)
                VALUES($key, $json, $updated, $leftProduct, $rightProduct)
                ON CONFLICT(cache_key) DO UPDATE SET
                    json=$json,
                    updated_utc=$updated,
                    left_product_id=$leftProduct,
                    right_product_id=$rightProduct;
                """;
            var key = command.Parameters.Add("$key", SqliteType.Text);
            var json = command.Parameters.Add("$json", SqliteType.Text);
            var updated = command.Parameters.Add("$updated", SqliteType.Text);
            var leftProduct = command.Parameters.Add("$leftProduct", SqliteType.Text);
            var rightProduct = command.Parameters.Add("$rightProduct", SqliteType.Text);
            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            foreach (var entry in entries)
            {
                key.Value = entry.CacheKey;
                json.Value = JsonSerializer.Serialize(entry.Score, CacheJson);
                updated.Value = now;
                leftProduct.Value = entry.LeftProductId.ToString("N");
                rightProduct.Value = entry.RightProductId.ToString("N");
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // A cache failure must never prevent deterministic scoring.
        }
    }

    public int ClearCachedScores(string databasePath, IReadOnlyCollection<Guid> productIds)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || productIds.Count == 0 || !File.Exists(databasePath))
            return 0;
        try
        {
            EnsureComparisonCache(databasePath);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            var parameters = productIds.Distinct().Select((id, index) =>
            {
                var name = $"$product{index}";
                command.Parameters.AddWithValue(name, id.ToString("N"));
                return name;
            }).ToArray();
            var list = string.Join(",", parameters);
            command.CommandText = $"""
                DELETE FROM scores
                WHERE left_product_id IN ({list})
                   OR right_product_id IN ({list})
                   OR left_product_id IS NULL
                   OR right_product_id IS NULL;
                """;
            return command.ExecuteNonQuery();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            throw new IOException("相似度评分缓存无法清除，请确认没有其他分析任务正在使用该缓存。", ex);
        }
    }

    private static void EnsureComparisonCache(string databasePath)
    {
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            CREATE TABLE IF NOT EXISTS scores (
                cache_key TEXT PRIMARY KEY,
                json TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                left_product_id TEXT,
                right_product_id TEXT
            );
            """;
        command.ExecuteNonQuery();
        EnsureComparisonCacheColumn(connection, "left_product_id");
        EnsureComparisonCacheColumn(connection, "right_product_id");
    }

    private static void EnsureComparisonCacheColumn(SqliteConnection connection, string columnName)
    {
        using var info = connection.CreateCommand();
        info.CommandText = "PRAGMA table_info(scores);";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var reader = info.ExecuteReader())
        {
            while (reader.Read()) columns.Add(reader.GetString(1));
        }
        if (columns.Contains(columnName)) return;
        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE scores ADD COLUMN {columnName} TEXT;";
        alter.ExecuteNonQuery();
    }

    private static double Clamp(double value) => Math.Clamp(value, 0, 100);
    private static double Round(double value) => Math.Round(value, 1, MidpointRounding.AwayFromZero);
    private static double? RoundNullable(double? value) => value.HasValue ? Round(value.Value) : null;
    private sealed record FactorInput(string Name, double? Score, double Weight, string Evidence);
    private sealed record CandidateWork(
        int Index,
        PartVariant Left,
        PartVariant Right,
        string CacheKey);
    private sealed record PreparedPointCloud(bool Available, Point3D[] Points, double Determinant);
    private sealed record CachedSimilarityScore(
        double GeometryScore,
        double DimensionScore,
        double ManufacturingScore,
        double? MaterialScore,
        double? DrawingScore,
        double? AssemblyContextScore,
        double TotalScore,
        double EvidenceCoverage,
        SimilarityLevel Level,
        bool IsMirrored,
        bool IsScaled,
        bool HasMaterialConflict,
        bool HasDrawingConflict,
        IReadOnlyList<string> Reasons,
        string AlgorithmVersion,
        double? PointCloudScore = null,
        double? InitialPointCloudScore = null,
        int PointSampleLimitUsed = 0)
    {
        public static CachedSimilarityScore FromDomain(SimilarityBreakdown value) => new(
            value.GeometryScore,
            value.DimensionScore,
            value.ManufacturingScore,
            value.MaterialScore,
            value.DrawingScore,
            value.AssemblyContextScore,
            value.TotalScore,
            value.EvidenceCoverage,
            value.Level,
            value.IsMirrored,
            value.IsScaled,
            value.HasMaterialConflict,
            value.HasDrawingConflict,
            value.Reasons,
            value.AlgorithmVersion,
            value.PointCloudScore,
            value.InitialPointCloudScore,
            value.PointSampleLimitUsed);

        public SimilarityBreakdown ToDomain(PartVariant left, PartVariant right) => new()
        {
            Left = left,
            Right = right,
            GeometryScore = GeometryScore,
            PointCloudScore = PointCloudScore,
            InitialPointCloudScore = InitialPointCloudScore,
            PointSampleLimitUsed = PointSampleLimitUsed,
            DimensionScore = DimensionScore,
            ManufacturingScore = ManufacturingScore,
            MaterialScore = MaterialScore,
            DrawingScore = DrawingScore,
            AssemblyContextScore = AssemblyContextScore,
            TotalScore = TotalScore,
            EvidenceCoverage = EvidenceCoverage,
            Level = Level,
            IsMirrored = IsMirrored,
            IsScaled = IsScaled,
            HasMaterialConflict = HasMaterialConflict,
            HasDrawingConflict = HasDrawingConflict,
            Reasons = Reasons,
            AlgorithmVersion = AlgorithmVersion
        };
    }
    private sealed record PointScoreResult(double Score, bool IsMirrored);
    private sealed record LightweightPointDescriptor(bool Available, double[] DistanceHistogram);
}
