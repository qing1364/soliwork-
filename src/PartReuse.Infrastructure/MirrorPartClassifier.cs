using PartReuse.Core;

namespace PartReuse.Infrastructure;

/// <summary>
/// Recognizes original/mirrored part pairs. CAD reflection detection remains the
/// primary geometric signal; normalized Chinese mirror markers cover symmetric
/// parts whose reflection can also be aligned by a proper rotation. Only the
/// tokens 镜向/镜像 are tolerated; the remaining base name must still match exactly.
/// </summary>
public static class MirrorPartClassifier
{
    private static readonly string[] MirrorMarkers = ["镜向", "镜像"];

    public static bool IsMirrorPair(SimilarityBreakdown match) =>
        match.IsMirrored || IsNameMirrorPair(match.Left, match.Right);

    public static bool HasMirrorMarker(PartVariant part) =>
        AnalyzeName(part.DisplayName).HasMirrorMarker;

    public static bool IsNameMirrorPair(PartVariant left, PartVariant right)
    {
        var leftName = AnalyzeName(left.DisplayName);
        var rightName = AnalyzeName(right.DisplayName);

        return leftName.HasMirrorMarker != rightName.HasMirrorMarker &&
               leftName.BaseName.Length > 0 &&
               string.Equals(leftName.BaseName, rightName.BaseName, StringComparison.Ordinal);
    }

    public static bool AreEquivalentPublicPartNames(PartVariant left, PartVariant right)
    {
        var leftRaw = Normalize(left.DisplayName);
        var rightRaw = Normalize(right.DisplayName);
        if (string.Equals(leftRaw, rightRaw, StringComparison.Ordinal)) return true;

        var leftName = AnalyzeName(leftRaw);
        var rightName = AnalyzeName(rightRaw);
        return leftName.HasMirrorMarker &&
               rightName.HasMirrorMarker &&
               leftName.BaseName.Length > 0 &&
               string.Equals(leftName.BaseName, rightName.BaseName, StringComparison.Ordinal);
    }

    public static SimilarityBreakdown MarkAndOrient(SimilarityBreakdown match)
    {
        var leftName = AnalyzeName(match.Left.DisplayName);
        var rightName = AnalyzeName(match.Right.DisplayName);

        var oriented = leftName.HasMirrorMarker && !rightName.HasMirrorMarker
            ? match with { Left = match.Right, Right = match.Left }
            : match;
        var reason = IsNameMirrorPair(match.Left, match.Right)
            ? "去除名称中重复或误放的“镜向/镜像”标记后基础名称一致，且仅一侧带镜像标记，已单独归入镜像件。"
            : "点云对齐检测到镜像关系，已单独归入镜像件。";
        return oriented with
        {
            IsMirrored = true,
            Reasons = oriented.Reasons.Append(reason).Distinct().ToArray()
        };
    }

    // SolidWorks document/configuration names can contain accidental leading or
    // trailing whitespace that is invisible in the UI. Ignore only that boundary
    // whitespace; characters inside the name remain part of the strict identity.
    private static string Normalize(string? value) => (value ?? string.Empty).Trim();

    private static MirrorNameInfo AnalyzeName(string? value)
    {
        var baseName = Normalize(value);
        var marked = false;
        foreach (var marker in MirrorMarkers)
        {
            if (!baseName.Contains(marker, StringComparison.Ordinal)) continue;
            marked = true;
            baseName = baseName.Replace(marker, string.Empty, StringComparison.Ordinal);
        }

        return new MirrorNameInfo(baseName, marked);
    }

    private sealed record MirrorNameInfo(string BaseName, bool HasMirrorMarker);
}
