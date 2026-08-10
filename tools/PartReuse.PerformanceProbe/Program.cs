using System.Diagnostics;
using PartReuse.Core;
using PartReuse.Infrastructure;

var appData = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "PartReuseStudio");
var summaryOnly = args.Contains("--summary", StringComparer.OrdinalIgnoreCase);
var auditHydratedPaths = args.Contains("--audit-hydrated-paths", StringComparer.OrdinalIgnoreCase);
var positional = args.Where(x => !x.StartsWith("--", StringComparison.Ordinal)).ToArray();
var database = positional.Length > 0 ? positional[0] : Path.Combine(appData, "partreuse.db");
var cache = positional.Length > 1 ? positional[1] : Path.Combine(appData, "cache", "similarity-cache.v1.db");
var output = positional.Length > 2 ? positional[2] : Path.Combine(appData, "performance-probe-result.txt");
File.WriteAllText(output, "");
void Write(string value)
{
    Console.WriteLine(value);
    File.AppendAllText(output, value + Environment.NewLine);
}

Write($"database={database}");
Write($"cache={cache}");
var loadTimer = Stopwatch.StartNew();
var store = new AnalysisStore(database);
await store.InitializeAsync();
var report = await store.TryGetLatestReportAsync(!summaryOnly || auditHydratedPaths) ??
             throw new InvalidOperationException("No report is available for benchmarking.");
loadTimer.Stop();
Write($"loaded variants={report.Variants.Count}, previousMatches={report.Matches.Count}, seconds={loadTimer.Elapsed.TotalSeconds:F3}");
Write($"part-level matches={report.Matches.Count}, sharedParts={report.SharedMatches.Count}, uniqueParts={report.UniqueParts.Count}");
if (summaryOnly)
{
    foreach (var product in report.Products)
        Write($"product id={product.Id:N}, name={product.Name}, root={product.RootPath}");
    var productOrder = report.Products
        .Select((product, index) => (product.Id, index))
        .ToDictionary(item => item.Id, item => item.index);
    var reversedPairs = report.Matches
        .Concat(report.SharedMatches)
        .Concat(report.MirroredMatches)
        .Count(match =>
            productOrder.GetValueOrDefault(match.Left.ProductId, int.MaxValue) >
            productOrder.GetValueOrDefault(match.Right.ProductId, int.MaxValue));
    Write($"reversed A/B pairs={reversedPairs}");
    var atLeastNinety = report.Matches.Count(match => match.TotalScore >= 90d);
    var eightyToNinety = report.Matches.Count(match => match.TotalScore >= 80d && match.TotalScore < 90d);
    var seventyToEighty = report.Matches.Count(match => match.TotalScore >= 70d && match.TotalScore < 80d);
    var belowSeventy = report.Matches.Count(match => match.TotalScore < 70d);
    Write($"score bands >=90={atLeastNinety}, 80-<90={eightyToNinety}, 70-<80={seventyToEighty}, <70={belowSeventy}");
    if (atLeastNinety + eightyToNinety + seventyToEighty != report.Matches.Count || belowSeventy != 0)
        throw new InvalidOperationException("Candidate score bands do not cover the visible candidate set.");

    var ownershipMismatches = report.Variants
        .Select(variant => new
        {
            Variant = variant,
            PathOwner = report.Products
                .Where(product => IsPathWithin(variant.SourcePath, product.RootPath))
                .OrderByDescending(product => product.RootPath.Length)
                .FirstOrDefault()
        })
        .Where(item => item.PathOwner is not null && item.PathOwner.Id != item.Variant.ProductId)
        .ToArray();
    Write($"product-path ownership mismatches={ownershipMismatches.Length}");
    foreach (var mismatch in ownershipMismatches.Take(30))
        Write($"ownership label={mismatch.Variant.ProductName}, actual={mismatch.PathOwner!.Name}, path={mismatch.Variant.SourcePath}");

    var duplicateDisplayPairs = report.Matches
        .GroupBy(x => string.Join("|", new[]
        {
            $"{x.Left.ProductName}:{x.Left.DisplayName}",
            $"{x.Right.ProductName}:{x.Right.DisplayName}"
        }.Order(StringComparer.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase)
        .Where(x => x.Count() > 1)
        .OrderByDescending(x => x.Count())
        .ToArray();
    Write($"duplicate display-name pairs={duplicateDisplayPairs.Length}");
    foreach (var duplicate in duplicateDisplayPairs.Take(10))
        Write($"duplicate {duplicate.Key} count={duplicate.Count()}");
    Write("summary=PASS");
    return;
}

static bool IsPathWithin(string candidatePath, string rootPath)
{
    if (string.IsNullOrWhiteSpace(candidatePath) || string.IsNullOrWhiteSpace(rootPath)) return false;
    try
    {
        var root = Path.GetFullPath(rootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var candidate = Path.GetFullPath(candidatePath);
        var relative = Path.GetRelativePath(root, candidate);
        return !Path.IsPathRooted(relative) &&
               !relative.Equals("..", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
               !relative.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }
    catch
    {
        return false;
    }
}

var options = report.Options with
{
    ComparisonCachePath = cache,
    MaxDegreeOfParallelism = 8
};

var coldEngine = new SimilarityEngine();
var coldTimer = Stopwatch.StartNew();
var cold = coldEngine.FindMatches(report.Variants, options);
coldTimer.Stop();
Write($"cold matches={cold.Count}, hits={coldEngine.LastCacheHitCount}, misses={coldEngine.LastCacheMissCount}, seconds={coldTimer.Elapsed.TotalSeconds:F3}");
foreach (var stage in coldEngine.LastPerformanceSeconds.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
    Write($"cold-stage {stage.Key}={stage.Value:F3}");

static string PairKey(SimilarityBreakdown value)
{
    var left = value.Left.Id.ToString("N");
    var right = value.Right.Id.ToString("N");
    return string.CompareOrdinal(left, right) <= 0 ? $"{left}|{right}" : $"{right}|{left}";
}
var previousByPair = report.Matches.ToDictionary(PairKey);
var previousMismatchCount = cold.Count(value =>
    !previousByPair.TryGetValue(PairKey(value), out var previous) ||
    value.TotalScore != previous.TotalScore ||
    value.GeometryScore != previous.GeometryScore ||
    value.DimensionScore != previous.DimensionScore ||
    value.ManufacturingScore != previous.ManufacturingScore ||
    value.MaterialScore != previous.MaterialScore ||
    value.AssemblyContextScore != previous.AssemblyContextScore ||
    value.EvidenceCoverage != previous.EvidenceCoverage ||
    value.Level != previous.Level ||
    value.IsMirrored != previous.IsMirrored ||
    value.IsScaled != previous.IsScaled);
Write($"previous-result mismatches={previousMismatchCount}, previousPairs={previousByPair.Count}");
if (previousMismatchCount != 0 || previousByPair.Count != cold.Count)
    throw new InvalidOperationException("Optimized results differ from the previous production report.");

var hotEngine = new SimilarityEngine();
var hotTimer = Stopwatch.StartNew();
var hot = hotEngine.FindMatches(report.Variants, options);
hotTimer.Stop();
Write($"hot matches={hot.Count}, hits={hotEngine.LastCacheHitCount}, misses={hotEngine.LastCacheMissCount}, seconds={hotTimer.Elapsed.TotalSeconds:F3}");
foreach (var stage in hotEngine.LastPerformanceSeconds.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
    Write($"hot-stage {stage.Key}={stage.Value:F3}");

if (cold.Count != hot.Count) throw new InvalidOperationException("Cold/hot match counts differ.");
for (var index = 0; index < cold.Count; index++)
{
    if (cold[index].TotalScore != hot[index].TotalScore ||
        cold[index].GeometryScore != hot[index].GeometryScore ||
        cold[index].Level != hot[index].Level)
        throw new InvalidOperationException($"Cold/hot result mismatch at {index}.");
}
Write("verification=PASS");
