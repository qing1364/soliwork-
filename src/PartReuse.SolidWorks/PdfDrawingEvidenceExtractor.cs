using System.Text.RegularExpressions;
using PartReuse.Core;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace PartReuse.SolidWorks;

public static partial class PdfDrawingEvidenceExtractor
{
    public static DrawingEvidence Extract(string path)
    {
        var fullPath = Path.GetFullPath(path);
        using var document = PdfDocument.Open(fullPath);
        var lines = new List<string>();
        var totalCharacters = 0;
        var replacementCharacters = 0;

        foreach (var page in document.GetPages())
        {
            var text = ContentOrderTextExtractor.GetText(page) ?? string.Empty;
            totalCharacters += text.Count(c => !char.IsWhiteSpace(c));
            replacementCharacters += text.Count(c => c == '\uFFFD');
            foreach (var line in LineBreakRegex().Split(text))
            {
                var normalized = WhitespaceRegex().Replace(line, " ").Trim();
                if (normalized.Length > 0) lines.Add(normalized);
            }
        }

        var allDistinctLines = lines.Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).ToArray();
        var distinctLines = allDistinctLines.Take(1000).ToArray();
        var dimensionCandidates = allDistinctLines.Where(IsDimensionCandidate).Take(500).ToArray();
        var unreadableRatio = totalCharacters == 0 ? 1d : replacementCharacters / (double)totalCharacters;
        var ocrRequired = totalCharacters < Math.Max(20, document.NumberOfPages * 8) || unreadableRatio > 0.05;
        var combined = string.Join(" ", allDistinctLines);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "PDF工程图" };
        tags.Add(ocrRequired ? "PDF需要OCR" : "PDF含可提取文字");
        if (ContainsAny(combined, "公差", "tolerance", "GB/T 1804", "GB/T1804")) tags.Add("含通用公差说明");
        if (ContainsAny(combined, "形位", "geometric tolerance", "GB/T 1184", "GB/T1184")) tags.Add("含形位公差说明");
        if (ContainsAny(combined, "表面", "喷涂", "镀", "氧化", "roughness", "RAL")) tags.Add("含表面处理说明");
        if (ContainsAny(combined, "材料", "material", "5052", "6061", "Q235", "SUS")) tags.Add("含材料说明");
        if (ContainsAny(combined, "焊", "weld")) tags.Add("含焊接说明");
        var generalToleranceTexts = allDistinctLines
            .Where(line => ContainsAny(line, "公差", "未注", "tolerance", "GB/T 1804", "GB/T1804", "ISO 2768"))
            .Take(200).ToArray();
        var materialMentions = allDistinctLines
            .Where(line => ContainsAny(line, "材料", "材质", "material", "5052", "6061", "Q235", "SUS", "不锈钢", "铝", "钢"))
            .Take(200).ToArray();
        var surfaceFinishTexts = allDistinctLines
            .Where(line => ContainsAny(line, "表面", "喷涂", "镀", "氧化", "粗糙", "roughness", "RAL"))
            .Take(200).ToArray();

        return new DrawingEvidence
        {
            DrawingPath = fullPath,
            DrawingPaths = [fullPath],
            SheetNames = Enumerable.Range(1, document.NumberOfPages).Select(x => $"PDF 第{x}页").ToArray(),
            NoteCount = distinctLines.Length,
            NoteTexts = distinctLines,
            GeneralToleranceTexts = generalToleranceTexts,
            MaterialMentions = materialMentions,
            SurfaceFinishTexts = surfaceFinishTexts,
            ConstraintTags = tags.Order().ToArray(),
            PdfPageCount = document.NumberOfPages,
            PdfTextCharacterCount = totalCharacters,
            PdfOcrRequired = ocrRequired,
            PdfDimensionCandidates = dimensionCandidates
        };
    }

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static bool IsDimensionCandidate(string value) =>
        value.Length <= 64 && DimensionLineRegex().IsMatch(value);

    [GeneratedRegex(@"\r\n|\n|\r")]
    private static partial Regex LineBreakRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^(?:(?:[ØΦ⌀Rr]|M)\s*)?\d+(?:\.\d+)?(?:\s*(?:±|x|X|×)\s*\d+(?:\.\d+)?)*\s*(?:mm|°)?$")]
    private static partial Regex DimensionLineRegex();
}
