using ClosedXML.Excel;
using PartReuse.Core;

namespace PartReuse.Infrastructure;

public sealed class ExcelReportExporter : IExcelReportExporter
{
    public Task ExportAsync(AnalysisReport report, string outputPath, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var workbook = new XLWorkbook();
            BuildSummary(workbook, report);
            BuildMatches(workbook, report);
            BuildShared(workbook, report);
            BuildMirrored(workbook, report);
            BuildClusters(workbook, report);
            BuildIssues(workbook, report);
            BuildAiAnalysis(workbook, report);
            foreach (var worksheet in workbook.Worksheets)
            {
                worksheet.SheetView.FreezeRows(1);
                var range = worksheet.RangeUsed();
                if (range is null) continue;
                range.CreateTable();
                worksheet.Columns().AdjustToContents(8, 42);
                worksheet.Row(1).Style.Font.Bold = true;
                worksheet.Row(1).Style.Fill.BackgroundColor = XLColor.FromHtml("#334155");
                worksheet.Row(1).Style.Font.FontColor = XLColor.White;
            }
            var directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            workbook.SaveAs(outputPath);
        }, cancellationToken);
    }

    private static void BuildSummary(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("任务摘要");
        var rows = new (string Item, object? Value)[]
        {
            ("任务ID", report.JobId),
            ("生成时间", report.CreatedAt.LocalDateTime),
            ("产品数量", report.Products.Count),
            ("提取配置数量", report.Variants.Count),
            ("参与比较配置数量", report.Variants.Count(x => x.IsComparisonEligible)),
            ("参与比较零件数量", report.Variants.Where(x => x.IsComparisonEligible)
                .DistinctBy(x => $"{x.ProductId:N}|{PartLevelMatchAggregator.LogicalPartIdentity(x)}",
                    StringComparer.OrdinalIgnoreCase).Count()),
            ("零件级候选数量", report.Matches.Count),
            ("通用零件数量", report.SharedMatches.Count),
            ("镜像件组数", report.MirroredMatches.Count),
            ("文件一致通用零件", report.SharedMatches.Count(x =>
                PartLevelMatchAggregator.IsSamePhysicalFile(x.Left, x.Right))),
            ("高置信通用候选", report.SharedMatches.Count(
                PartLevelMatchAggregator.IsHighConfidencePublicCandidate)),
            ("高度通用候选", report.Matches.Count(x => x.Level == SimilarityLevel.HighReuse)),
            ("改型通用候选", report.Matches.Count(x => x.Level == SimilarityLevel.AdaptationReuse)),
            ("提取问题", report.Issues.Count),
            ("算法版本", report.Options.AlgorithmVersion),
            ("报告来源", report.Narrative.Source),
            ("耗时", report.Elapsed.ToString(@"hh\:mm\:ss")),
            ("综合摘要", report.Narrative.ExecutiveSummary)
        };
        ws.Cell(1, 1).Value = "项目"; ws.Cell(1, 2).Value = "值";
        for (var i = 0; i < rows.Length; i++)
        {
            ws.Cell(i + 2, 1).Value = rows[i].Item;
            ws.Cell(i + 2, 2).Value = XLCellValue.FromObject(rows[i].Value);
        }
        var performanceRow = rows.Length + 2;
        foreach (var stage in report.PerformanceSeconds.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase))
        {
            ws.Cell(performanceRow, 1).Value = $"阶段耗时 - {stage.Key}";
            ws.Cell(performanceRow, 2).Value = TimeSpan.FromSeconds(stage.Value).ToString(@"hh\:mm\:ss\.fff");
            performanceRow++;
        }
    }

    private static void BuildMatches(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("相似候选");
        string[] headers = ["产品A", "零件A", "产品B", "零件B", "综合", "几何", "512点初筛", "最终点云", "点云采样上限", "尺寸接口", "材料", "装配上下文", "证据覆盖", "等级", "镜像", "缩放", "冲突与原因"];
        SetHeaders(ws, headers);
        for (var i = 0; i < report.Matches.Count; i++)
        {
            var x = report.Matches[i]; var row = i + 2;
            object?[] values =
            [
                x.Left.ProductName, x.Left.Alias, x.Right.ProductName, x.Right.Alias,
                x.TotalScore, x.GeometryScore, x.InitialPointCloudScore ?? x.PointCloudScore,
                x.PointCloudScore, x.PointSampleLimitUsed, x.DimensionScore, x.MaterialScore,
                x.AssemblyContextScore, x.EvidenceCoverage,
                BailianNarrator.LevelText(x.Level), x.IsMirrored ? "是" : "否", x.IsScaled ? "是" : "否",
                string.Join("；", x.Reasons)
            ];
            SetRow(ws, row, values);
        }
    }

    private static void BuildShared(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("通用零件");
        SetHeaders(ws, ["产品A", "零件A", "配置A", "产品B", "零件B", "配置B", "SHA256-A", "SHA256-B", "证据覆盖", "状态", "说明"]);
        for (var i = 0; i < report.SharedMatches.Count; i++)
        {
            var x = report.SharedMatches[i];
            var confirmed = PartLevelMatchAggregator.IsSamePhysicalFile(x.Left, x.Right);
            SetRow(ws, i + 2,
            [
                x.Left.ProductName, x.Left.DisplayName, x.Left.ConfigurationName,
                x.Right.ProductName, x.Right.DisplayName, x.Right.ConfigurationName,
                x.Left.SourceHash, x.Right.SourceHash, x.EvidenceCoverage,
                confirmed ? "文件一致（已确认）" : "高置信候选（需确认）",
                confirmed
                    ? "源文件SHA-256一致；不计入普通相似候选"
                    : "高置信通用候选：名称严格相同且综合分、几何分、尺寸分均不低于98，或满足严格几何通用件规则；源文件并未证实相同，需工程师确认"
            ]);
        }
    }

    private static void BuildMirrored(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("镜像件");
        SetHeaders(ws, ["原件产品", "原件", "原件配置", "镜像件产品", "镜像件", "镜像件配置", "综合", "几何", "尺寸", "证据覆盖", "说明"]);
        for (var i = 0; i < report.MirroredMatches.Count; i++)
        {
            var x = report.MirroredMatches[i];
            SetRow(ws, i + 2,
            [
                x.Left.ProductName, x.Left.DisplayName, x.Left.ConfigurationName,
                x.Right.ProductName, x.Right.DisplayName, x.Right.ConfigurationName,
                x.TotalScore, x.GeometryScore, x.DimensionScore, x.EvidenceCoverage,
                "镜像件不能按同一零件直接互换，需确认左右方向和装配位置。"
            ]);
        }
    }

    private static void BuildClusters(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("相似簇");
        SetHeaders(ws, ["簇ID", "成员数量", "成员", "最高分", "建议"]);
        var edges = report.Matches.Where(x => x.Level is SimilarityLevel.HighReuse or SimilarityLevel.AdaptationReuse).ToArray();
        var clusters = BuildConnectedComponents(edges);
        for (var i = 0; i < clusters.Count; i++)
        {
            var ids = clusters[i];
            var members = report.Variants.Where(v => ids.Contains(v.Id)).ToArray();
            var score = edges.Where(e => ids.Contains(e.Left.Id) && ids.Contains(e.Right.Id)).Select(e => e.TotalScore).DefaultIfEmpty().Max();
            SetRow(ws, i + 2,
            [
                $"C{i + 1:000}", members.Length,
                string.Join(" | ", members.Select(x => $"{x.ProductName}/{x.Alias}")),
                score, "优先检查通用母版、参数化改型与库存通用机会"
            ]);
        }
    }

    private static List<HashSet<Guid>> BuildConnectedComponents(IReadOnlyList<SimilarityBreakdown> edges)
    {
        var graph = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var edge in edges)
        {
            graph.TryAdd(edge.Left.Id, []);
            graph.TryAdd(edge.Right.Id, []);
            graph[edge.Left.Id].Add(edge.Right.Id);
            graph[edge.Right.Id].Add(edge.Left.Id);
        }
        var visited = new HashSet<Guid>();
        var result = new List<HashSet<Guid>>();
        foreach (var root in graph.Keys)
        {
            if (!visited.Add(root)) continue;
            var component = new HashSet<Guid> { root };
            var queue = new Queue<Guid>(); queue.Enqueue(root);
            while (queue.Count > 0)
            {
                foreach (var next in graph[queue.Dequeue()])
                    if (visited.Add(next)) { component.Add(next); queue.Enqueue(next); }
            }
            result.Add(component);
        }
        return result;
    }

    private static void BuildDrawing(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("工程图约束");
        SetHeaders(ws,
        [
            "产品", "零件配置", "配置角色", "材料", "材料状态", "材料来源", "实体级材料",
            "是否有关联图纸", "图纸数", "图纸页",
            "尺寸数", "形位公差数", "表面处理数", "备注数", "表格数", "BOM行数",
            "PDF页数", "PDF可提取字符", "PDF是否需要OCR", "PDF尺寸文字候选",
            "约束标签", "尺寸值摘录(系统单位)", "通用公差文字", "形位公差内容", "表面处理符号",
            "材料文字线索", "表格内容摘录", "备注摘录"
        ]);
        for (var i = 0; i < report.Variants.Count; i++)
        {
            var x = report.Variants[i];
            SetRow(ws, i + 2,
            [
                x.ProductName, x.Alias, x.ConfigurationRole.ToString(), x.MaterialName ?? "未知",
                x.MaterialEvidenceStatus.ToString(), x.MaterialSource ?? "未指定", string.Join("；", x.BodyMaterialNames),
                x.Drawing.IsAvailable ? "是" : "否",
                x.Drawing.DrawingPaths.Count, string.Join("；", x.Drawing.SheetNames),
                x.Drawing.DimensionCount, x.Drawing.GeometricToleranceCount, x.Drawing.SurfaceFinishCount,
                x.Drawing.NoteCount, x.Drawing.TableCount, x.Drawing.BomRowCount,
                x.Drawing.PdfPageCount, x.Drawing.PdfTextCharacterCount, x.Drawing.PdfOcrRequired ? "是" : "否",
                string.Join("；", x.Drawing.PdfDimensionCandidates.Take(50)),
                string.Join("；", x.Drawing.ConstraintTags),
                string.Join("；", x.Drawing.Dimensions.Take(30).Select(d =>
                    $"{d.Name}:{d.Type}={d.SystemValue:G6}/{d.ToleranceType}[{d.LowerTolerance:G4},{d.UpperTolerance:G4}]")),
                string.Join("；", x.Drawing.GeneralToleranceTexts.Take(50)),
                string.Join("；", x.Drawing.GeometricToleranceTexts.Take(50)),
                string.Join("；", x.Drawing.SurfaceFinishTexts.Take(50)),
                string.Join("；", x.Drawing.MaterialMentions.Take(50)),
                string.Join("；", x.Drawing.TableTexts.Take(100)),
                string.Join("；", x.Drawing.NoteTexts.Take(20))
            ]);
        }
    }

    private static void BuildIssues(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("提取错误");
        SetHeaders(ws, ["级别", "状态", "代码", "消息", "来源装配体", "相关/缺失文件", "配置"]);
        for (var i = 0; i < report.Issues.Count; i++)
        {
            var x = report.Issues[i];
            var status = x.Code switch
            {
                "ASSEMBLY_REFERENCE_MISSING" => "历史引用/文件不存在",
                "ASSEMBLY_EXTERNAL_REFERENCE_EXCLUDED" => "目录外引用/未参与比较",
                "ASSEMBLY_CROSS_PRODUCT_REFERENCE_EXCLUDED" => "跨产品引用/未参与比较",
                "VARIANT_PRODUCT_PATH_MISMATCH_EXCLUDED" => "产品归属与路径不一致/已排除",
                _ => "提取问题"
            };
            SetRow(ws, i + 2, [x.Severity.ToString(), status, x.Code, x.Message,
                x.SourceAssemblyPath ?? "", x.SourcePath ?? "", x.ConfigurationName ?? ""]);
        }
    }

    private static void BuildAiAnalysis(XLWorkbook workbook, AnalysisReport report)
    {
        var ws = workbook.AddWorksheet("AI分析");
        SetHeaders(ws, ["类别", "序号", "内容", "来源"]);
        var rows = new List<(string Category, string Text)>();
        if (!string.IsNullOrWhiteSpace(report.Narrative.ExecutiveSummary))
            rows.Add(("综合判断", report.Narrative.ExecutiveSummary));
        rows.AddRange(report.Narrative.SimilarityExplanations.Select(x => ("为什么相似", x)));
        rows.AddRange(report.Narrative.Differences.Select(x => ("关键差异", x)));
        rows.AddRange(report.Narrative.ProcessReuseAssessments.Select(x => ("通用性", x)));
        rows.AddRange(report.Narrative.Recommendations.Select(x => ("建议", x)));
        rows.AddRange(report.Narrative.Risks.Select(x => ("风险", x)));
        for (var i = 0; i < rows.Count; i++)
            SetRow(ws, i + 2, [rows[i].Category, i + 1, rows[i].Text, report.Narrative.Source]);
    }

    private static void SetHeaders(IXLWorksheet worksheet, IReadOnlyList<string> headers)
    {
        for (var i = 0; i < headers.Count; i++) worksheet.Cell(1, i + 1).Value = headers[i];
    }

    private static void SetRow(IXLWorksheet worksheet, int row, IReadOnlyList<object?> values)
    {
        for (var i = 0; i < values.Count; i++) worksheet.Cell(row, i + 1).Value = XLCellValue.FromObject(values[i]);
    }
}
