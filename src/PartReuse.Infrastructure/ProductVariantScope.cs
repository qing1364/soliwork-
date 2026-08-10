using PartReuse.Core;

namespace PartReuse.Infrastructure;

public sealed record ProductVariantScopeResult(
    IReadOnlyList<PartVariant> Variants,
    IReadOnlyList<ExtractionIssue> Issues);

public static class ProductVariantScope
{
    public static IReadOnlyList<ProductFolder> EnsureDistinctProductNames(
        IReadOnlyList<ProductFolder> products)
    {
        var result = products.ToArray();
        var duplicateIds = products
            .GroupBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .SelectMany(group => group.Select(product => product.Id))
            .ToHashSet();
        for (var index = 0; index < result.Length; index++)
        {
            if (!duplicateIds.Contains(result[index].Id)) continue;
            var parent = Path.GetFileName(Path.GetDirectoryName(
                result[index].RootPath.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar))) ?? "";
            var sourceLabel = string.IsNullOrWhiteSpace(parent)
                ? result[index].Name
                : $"{parent} / {result[index].Name}";
            var orderLabel = index is >= 0 and < 26
                ? ((char)('A' + index)).ToString()
                : (index + 1).ToString();
            result[index] = result[index] with { Name = $"产品{orderLabel} · {sourceLabel}" };
        }
        return result;
    }

    public static ProductVariantScopeResult KeepLocallyOwnedVariants(
        IReadOnlyList<PartVariant> variants,
        IReadOnlyList<ProductFolder> products)
    {
        var productsById = products.ToDictionary(product => product.Id);
        var kept = new List<PartVariant>(variants.Count);
        var issues = new List<ExtractionIssue>();
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var variant in variants)
        {
            if (productsById.TryGetValue(variant.ProductId, out var assignedProduct) &&
                IsPathWithin(variant.SourcePath, assignedProduct.RootPath))
            {
                kept.Add(variant);
                continue;
            }

            var actualOwner = products
                .Where(product => IsPathWithin(variant.SourcePath, product.RootPath))
                .OrderByDescending(product => product.RootPath.Length)
                .FirstOrDefault();
            var key = $"{variant.ProductId:N}|{variant.SourcePath}";
            if (!reported.Add(key)) continue;
            var actualText = actualOwner is null
                ? "该文件不属于任何当前导入的产品文件夹"
                : $"该文件实际位于产品“{actualOwner.Name}”文件夹";
            issues.Add(new ExtractionIssue(
                IssueSeverity.Warning,
                "VARIANT_PRODUCT_PATH_MISMATCH_EXCLUDED",
                $"产品归属与源路径不一致：候选标签为“{variant.ProductName}”，{actualText}；" +
                "已从相似度和通用零件统计中排除。",
                variant.SourcePath,
                variant.ConfigurationName));
        }

        return new ProductVariantScopeResult(kept, issues);
    }

    public static bool IsPathWithin(string candidatePath, string rootPath)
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
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }
}
