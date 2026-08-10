using PartReuse.Core;

namespace PartReuse.Infrastructure;

public sealed record PartLevelMatchResult(
    IReadOnlyList<SimilarityBreakdown> Matches,
    IReadOnlyList<SimilarityBreakdown> SharedMatches,
    IReadOnlyList<SimilarityBreakdown> MirroredMatches,
    IReadOnlyList<PartVariant> UniqueParts);

public sealed record CandidateScoreBandCounts(
    int NinetyPlus,
    int EightyToNinety,
    int SeventyToEighty)
{
    public int Total => NinetyPlus + EightyToNinety + SeventyToEighty;
}

public static class PartLevelMatchAggregator
{
    public const double MinimumDisplayedCandidateScore = 70d;

    public static PartLevelMatchResult OrientByProductOrder(
        PartLevelMatchResult result,
        IReadOnlyList<Guid> productOrder)
    {
        var order = productOrder
            .Distinct()
            .Select((productId, index) => (productId, index))
            .ToDictionary(item => item.productId, item => item.index);
        SimilarityBreakdown Orient(SimilarityBreakdown match)
        {
            var leftOrder = order.GetValueOrDefault(match.Left.ProductId, int.MaxValue);
            var rightOrder = order.GetValueOrDefault(match.Right.ProductId, int.MaxValue);
            return leftOrder <= rightOrder
                ? match
                : match with { Left = match.Right, Right = match.Left };
        }

        return result with
        {
            Matches = result.Matches.Select(Orient).ToArray(),
            SharedMatches = result.SharedMatches.Select(Orient).ToArray(),
            MirroredMatches = result.MirroredMatches.Select(Orient).ToArray()
        };
    }

    public static PartLevelMatchResult Aggregate(
        IReadOnlyList<PartVariant> variants,
        IReadOnlyList<SimilarityBreakdown> configurationMatches,
        IReadOnlyList<SimilarityBreakdown>? sharedMatches = null,
        double uniquePartMatchThreshold = 60)
    {
        var suppliedShared = sharedMatches ?? configurationMatches.Where(IsSamePhysicalFile).ToArray();
        var mirrored = configurationMatches.Concat(suppliedShared)
            .Where(MirrorPartClassifier.IsMirrorPair)
            .GroupBy(LogicalPartPairKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => MirrorPartClassifier.MarkAndOrient(WithAggregationReason(
                Best(group), group.Count(), DistinctSourcePairCount(group), SharedClassification.None)))
            .OrderByDescending(x => x.GeometryScore)
            .ThenByDescending(x => x.DimensionScore)
            .ThenBy(x => x.Left.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Left.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Right.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Right.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var mirroredKeys = mirrored.Select(LogicalPartPairKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var mirrorNamedPartKeys = variants
            .Where(part => part.IsComparisonEligible && MirrorPartClassifier.HasMirrorMarker(part))
            .Select(ProductPartKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var confirmedShared = suppliedShared
            .Where(match => IsSamePhysicalFile(match) &&
                            !mirroredKeys.Contains(LogicalPartPairKey(match)))
            .GroupBy(LogicalPartPairKey, StringComparer.OrdinalIgnoreCase)
            .Select(group => WithAggregationReason(
                Best(group), group.Count(), DistinctSourcePairCount(group), SharedClassification.ConfirmedByHash))
            .ToArray();

        var confirmedSharedKeys = confirmedShared.Select(LogicalPartPairKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var aggregatedCandidates = configurationMatches
            .Where(x => !IsSamePhysicalFile(x) &&
                        !mirroredKeys.Contains(LogicalPartPairKey(x)))
            .GroupBy(LogicalPartPairKey, StringComparer.OrdinalIgnoreCase)
            .Where(group => !confirmedSharedKeys.Contains(group.Key))
            .Select(group => WithAggregationReason(
                Best(group), group.Count(), DistinctSourcePairCount(group), SharedClassification.None))
            .ToArray();

        var inferredShared = suppliedShared
            .Where(match => !IsSamePhysicalFile(match) && IsHighConfidencePublicCandidate(match) &&
                            !mirroredKeys.Contains(LogicalPartPairKey(match)))
            .Concat(aggregatedCandidates.Where(IsHighConfidencePublicCandidate))
            .GroupBy(LogicalPartPairKey, StringComparer.OrdinalIgnoreCase)
            .Where(group => !confirmedSharedKeys.Contains(group.Key))
            .Select(group => WithAggregationReason(
                Best(group), group.Count(), DistinctSourcePairCount(group), SharedClassification.HighConfidenceCandidate))
            .ToArray();
        var inferredSharedKeys = inferredShared.Select(LogicalPartPairKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var shared = confirmedShared.Concat(inferredShared)
            // Confirmed identical files are stronger evidence than inferred public
            // candidates, so keep them at the top of the public-parts view.
            .OrderBy(x => IsSamePhysicalFile(x) ? 0 : 1)
            .ThenBy(x => x.Left.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Left.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Right.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Right.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var matches = aggregatedCandidates
            .Where(match => !inferredSharedKeys.Contains(LogicalPartPairKey(match)) &&
                            !ContainsPartKey(match, mirrorNamedPartKeys) &&
                            match.TotalScore >= MinimumDisplayedCandidateScore)
            .OrderByDescending(x => x.TotalScore)
            .ThenByDescending(x => x.GeometryScore)
            .ThenBy(x => x.Left.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Left.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Right.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Right.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var matchedPartKeys = matches.Where(x =>
                x.TotalScore >= Math.Max(uniquePartMatchThreshold, MinimumDisplayedCandidateScore))
            .Concat(shared)
            .Concat(mirrored)
            .SelectMany(x => new[] { ProductPartKey(x.Left), ProductPartKey(x.Right) })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        matchedPartKeys.UnionWith(mirrorNamedPartKeys);
        var unique = variants
            .Where(x => x.IsComparisonEligible)
            .GroupBy(ProductPartKey, StringComparer.OrdinalIgnoreCase)
            .Where(group => !matchedPartKeys.Contains(group.Key))
            .Select(group => group
                .OrderByDescending(x => IsPreferredConfiguration(x.ConfigurationName))
                .ThenBy(x => x.ConfigurationName, StringComparer.OrdinalIgnoreCase)
                .First())
            .OrderBy(x => x.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new PartLevelMatchResult(matches, shared, mirrored, unique);
    }

    private static bool ContainsPartKey(
        SimilarityBreakdown match,
        IReadOnlySet<string> partKeys) =>
        partKeys.Contains(ProductPartKey(match.Left)) ||
        partKeys.Contains(ProductPartKey(match.Right));

    public static IReadOnlyList<SimilarityBreakdown> BuildSharedMatches(
        IReadOnlyList<PartVariant> variants,
        ISimilarityEngine similarityEngine,
        SimilarityOptions options,
        CancellationToken cancellationToken = default)
    {
        var result = new List<SimilarityBreakdown>();
        var eligible = variants.Where(x => x.IsComparisonEligible).ToArray();
        foreach (var source in eligible
                     .Where(x => !string.IsNullOrWhiteSpace(x.SourceHash))
                     .GroupBy(x => x.SourceHash, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var products = source.GroupBy(x => x.ProductId).OrderBy(x => x.Key).ToArray();
            if (products.Length < 2) continue;
            for (var leftIndex = 0; leftIndex < products.Length; leftIndex++)
            for (var rightIndex = leftIndex + 1; rightIndex < products.Length; rightIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var left = products[leftIndex].ToArray();
                var right = products[rightIndex].ToArray();
                var sameConfigurationPairs = left
                    .Join(right,
                        x => x.ConfigurationName,
                        x => x.ConfigurationName,
                        (a, b) => (Left: a, Right: b),
                        StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var pairs = sameConfigurationPairs.Length > 0
                    ? sameConfigurationPairs
                    : new[] { (Left: Preferred(left), Right: Preferred(right)) };
                var best = pairs
                    .Select(pair => similarityEngine.Compare(pair.Left, pair.Right, options))
                    .OrderByDescending(x => x.TotalScore)
                    .ThenByDescending(x => x.EvidenceCoverage)
                    .First();
                result.Add(best);
            }
        }
        return result;
    }

    public static bool IsSamePhysicalFile(PartVariant left, PartVariant right) =>
        !string.IsNullOrWhiteSpace(left.SourceHash) &&
        left.SourceHash.Equals(right.SourceHash, StringComparison.OrdinalIgnoreCase);

    public static bool IsHighConfidencePublicCandidate(SimilarityBreakdown match) =>
        !IsSamePhysicalFile(match) &&
        !MirrorPartClassifier.IsMirrorPair(match) &&
        (MeetsSameNameThreeScoresPublicRule(match) ||
         MeetsStrictGeometryPublicRule(match));

    private static bool MeetsSameNameThreeScoresPublicRule(SimilarityBreakdown match) =>
        HasSameDisplayName(match.Left, match.Right) &&
        match.TotalScore >= 98d &&
        match.GeometryScore >= 98d &&
        match.DimensionScore >= 98d;

    public static CandidateScoreBandCounts CountCandidateScoreBands(
        IEnumerable<SimilarityBreakdown> matches)
    {
        var ninetyPlus = 0;
        var eightyToNinety = 0;
        var seventyToEighty = 0;
        foreach (var match in matches)
        {
            if (match.TotalScore >= 90d) ninetyPlus++;
            else if (match.TotalScore >= 80d) eightyToNinety++;
            else if (match.TotalScore >= MinimumDisplayedCandidateScore) seventyToEighty++;
        }

        return new CandidateScoreBandCounts(ninetyPlus, eightyToNinety, seventyToEighty);
    }

    private static bool HasSameDisplayName(PartVariant left, PartVariant right) =>
        !string.IsNullOrWhiteSpace(left.DisplayName) &&
        string.Equals(
            left.DisplayName.Trim(),
            right.DisplayName.Trim(),
            StringComparison.Ordinal);

    private static bool MeetsStrictGeometryPublicRule(SimilarityBreakdown match) =>
        HasExactlyEqualTopologyCounts(match.Left.Geometry.Topology, match.Right.Geometry.Topology) &&
        WithinTwoDecimalUnitTolerance(
            match.Left.Geometry.VolumeCubicMeters * 1_000_000d,
            match.Right.Geometry.VolumeCubicMeters * 1_000_000d) &&
        WithinTwoDecimalUnitTolerance(
            match.Left.Geometry.SurfaceAreaSquareMeters * 10_000d,
            match.Right.Geometry.SurfaceAreaSquareMeters * 10_000d) &&
        HasPublicPointEvidence(match) &&
        match.DimensionScore == 100d;

    private static bool HasPublicPointEvidence(SimilarityBreakdown match)
    {
        var hasEquivalentName = !string.IsNullOrWhiteSpace(match.Left.DisplayName) &&
                                MirrorPartClassifier.AreEquivalentPublicPartNames(match.Left, match.Right);
        if (hasEquivalentName) return HasPointCloudScoreAboveNinety(match);

        return match.PointCloudScore.HasValue &&
               match.PointCloudScore.Value >= 99d &&
               match.PointSampleLimitUsed >= 1024;
    }

    private static bool HasPointCloudScoreAboveNinety(SimilarityBreakdown match)
    {
        if (match.PointCloudScore.HasValue) return match.PointCloudScore.Value > 90d;
        if (match.Left.Geometry.PointCloud.Count > 0 && match.Right.Geometry.PointCloud.Count > 0)
            return SimilarityEngine.CalculatePointCloudScore(match.Left, match.Right) > 90d;

        // Startup/history restore intentionally omits heavy point coordinates.
        // With the other three geometry factors proven exactly equal, their
        // fixed contribution is 45 points, so point-cloud > 90 is equivalent
        // to the stored geometry category being > 94.5.
        return match.GeometryScore > 94.5d;
    }

    private static bool HasExactlyEqualTopologyCounts(TopologyFeatures a, TopologyFeatures b) =>
        a.FaceCount == b.FaceCount &&
        a.EdgeCount == b.EdgeCount &&
        a.VertexCount == b.VertexCount &&
        a.PlanarFaceCount == b.PlanarFaceCount &&
        a.CylindricalFaceCount == b.CylindricalFaceCount &&
        a.ConicalFaceCount == b.ConicalFaceCount &&
        a.SphericalFaceCount == b.SphericalFaceCount &&
        a.ToroidalFaceCount == b.ToroidalFaceCount;

    private static bool WithinTwoDecimalUnitTolerance(double left, double right) =>
        Math.Abs(left - right) <= 0.01d + 1e-12d;

    private static bool IsSamePhysicalFile(SimilarityBreakdown match) =>
        IsSamePhysicalFile(match.Left, match.Right);

    private static SimilarityBreakdown Best(IEnumerable<SimilarityBreakdown> matches) => matches
        .OrderByDescending(x => x.TotalScore)
        .ThenByDescending(x => x.GeometryScore)
        .ThenByDescending(x => x.DimensionScore)
        .ThenByDescending(x => x.EvidenceCoverage)
        .ThenBy(x => x.Left.ConfigurationName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(x => x.Right.ConfigurationName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(x => x.Left.Id)
        .ThenBy(x => x.Right.Id)
        .First();

    private static SimilarityBreakdown WithAggregationReason(
        SimilarityBreakdown match,
        int configurationPairCount,
        int sourcePairCount,
        SharedClassification sharedClassification)
    {
        var reason = sharedClassification switch
        {
            SharedClassification.ConfirmedByHash =>
                "两侧源文件 SHA-256 一致，已归入通用零件（文件一致，已确认），不计入普通相似候选。",
            SharedClassification.HighConfidenceCandidate when MeetsSameNameThreeScoresPublicRule(match) =>
                "两侧零件名称一致，且综合分、几何分、尺寸分均不低于98，已按同名三项98分规则归入通用零件高置信候选。源文件并未证实相同，仍需工程师确认。",
            SharedClassification.HighConfidenceCandidate =>
                "两侧零件满足高置信相同件条件：拓扑计数逐项一致、体积差不超过0.01 cm³、表面积差不超过0.01 cm²且尺寸分为100；同名件要求点云形状分大于90，名称不一致时要求1024点复核分不低于99。源文件并未证实相同，仍需工程师确认。",
            _ when configurationPairCount > 1 =>
                $"已将 {configurationPairCount} 个配置组合聚合为一个零件对，当前显示得分最高的配置组合。",
            _ => "已按源零件文件聚合展示。"
        };
        var reasons = match.Reasons.Append(reason);
        if (sourcePairCount > 1)
            reasons = reasons.Append($"检测到 {sourcePairCount} 个同名源文件组合，当前显示最高分；请核对文件路径和版本一致性。");
        return match with { Reasons = reasons.Distinct().ToArray() };
    }

    private static string LogicalPartPairKey(SimilarityBreakdown match)
    {
        var parts = new[] { LogicalPartIdentity(match.Left), LogicalPartIdentity(match.Right) }
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return $"{ProductPairKey(match.Left.ProductId, match.Right.ProductId)}|{parts[0]}|{parts[1]}";
    }

    private static string ProductPairKey(Guid left, Guid right) =>
        left.CompareTo(right) <= 0 ? $"{left:N}|{right:N}" : $"{right:N}|{left:N}";

    private static string ProductPartKey(PartVariant variant) =>
        $"{variant.ProductId:N}|{LogicalPartIdentity(variant)}";

    public static string LogicalPartIdentity(PartVariant variant)
    {
        var name = (variant.DisplayName ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(name)) return name;
        var fileName = Path.GetFileNameWithoutExtension(variant.SourcePath);
        return string.IsNullOrWhiteSpace(fileName) ? SourceIdentity(variant) : fileName;
    }

    private static int DistinctSourcePairCount(IEnumerable<SimilarityBreakdown> matches) => matches
        .Select(match => string.Join("|", new[]
        {
            SourceIdentity(match.Left), SourceIdentity(match.Right)
        }.Order(StringComparer.OrdinalIgnoreCase)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Count();

    private static string SourceIdentity(PartVariant variant)
    {
        if (!string.IsNullOrWhiteSpace(variant.SourceHash)) return variant.SourceHash;
        try { return Path.GetFullPath(variant.SourcePath); }
        catch { return variant.SourcePath; }
    }

    private static PartVariant Preferred(IEnumerable<PartVariant> variants) => variants
        .OrderByDescending(x => IsPreferredConfiguration(x.ConfigurationName))
        .ThenBy(x => x.ConfigurationName, StringComparer.OrdinalIgnoreCase)
        .First();

    private static bool IsPreferredConfiguration(string name) =>
        name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("默认", StringComparison.OrdinalIgnoreCase);

    private enum SharedClassification
    {
        None,
        ConfirmedByHash,
        HighConfidenceCandidate
    }
}
