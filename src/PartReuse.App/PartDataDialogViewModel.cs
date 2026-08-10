using System.Globalization;
using System.Text;
using System.Text.Json;
using PartReuse.Core;
using PartReuse.Infrastructure;

namespace PartReuse.App;

public sealed record PartDataField(
    string Label,
    string Value,
    bool IsCollapsible = false,
    string CollapsedSummary = "");

public sealed record PartDataSection(string Title, IReadOnlyList<PartDataField> Fields);

public sealed record PartDataPage(
    string Title,
    string Subtitle,
    IReadOnlyList<PartDataSection> Sections)
{
    public string ToPlainText()
    {
        var builder = new StringBuilder();
        builder.AppendLine(Title);
        builder.AppendLine(Subtitle);
        foreach (var section in Sections)
        {
            builder.AppendLine();
            builder.AppendLine(section.Title);
            foreach (var field in section.Fields)
                builder.AppendLine($"{field.Label}：{field.Value}");
        }
        return builder.ToString().TrimEnd();
    }
}

public sealed class PartDataDialogViewModel : ObservableObject
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private PartDataPage? _selectedPage;

    private PartDataDialogViewModel(
        string title,
        string subtitle,
        IReadOnlyList<PartDataPage> pages,
        string rawJson,
        PartVariant? leftVariant = null,
        PartVariant? rightVariant = null)
    {
        Title = title;
        Subtitle = subtitle;
        Pages = pages;
        RawJson = rawJson;
        LeftVariant = leftVariant;
        RightVariant = rightVariant;
        _selectedPage = pages.FirstOrDefault();
    }

    public string Title { get; }
    public string Subtitle { get; }
    public IReadOnlyList<PartDataPage> Pages { get; }
    public string RawJson { get; }
    public PartVariant? LeftVariant { get; }
    public PartVariant? RightVariant { get; }
    public bool CanLocatePair => LeftVariant is not null && RightVariant is not null;
    public PartDataPage? SelectedPage
    {
        get => _selectedPage;
        set => SetProperty(ref _selectedPage, value);
    }

    public static PartDataDialogViewModel ForVariant(PartVariant variant)
    {
        var page = BuildVariantPage(variant, "零件实际数据");
        return new PartDataDialogViewModel(
            $"{variant.DisplayName} [{variant.ConfigurationName}]",
            $"{variant.ProductName} · SolidWorks 提取快照 · {variant.SourceLastWriteUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
            [page],
            JsonSerializer.Serialize(variant, JsonOptions));
    }

    public static PartDataDialogViewModel ForComparison(SimilarityBreakdown comparison)
    {
        return new PartDataDialogViewModel(
            "候选零件实际数据对比",
            $"{comparison.Left.ProductName}/{comparison.Left.Alias}  ↔  {comparison.Right.ProductName}/{comparison.Right.Alias}",
            [
                BuildComparisonPage(comparison),
                BuildVariantPage(comparison.Left, "零件 A"),
                BuildVariantPage(comparison.Right, "零件 B")
            ],
            JsonSerializer.Serialize(comparison, JsonOptions),
            comparison.Left,
            comparison.Right);
    }

    private static PartDataPage BuildComparisonPage(SimilarityBreakdown comparison)
    {
        var left = comparison.Left;
        var right = comparison.Right;
        var lg = left.Geometry;
        var rg = right.Geometry;
        var lbox = lg.BoundingBox;
        var rbox = rg.BoundingBox;
        var explanationPointLimit = comparison.PointSampleLimitUsed > 0
            ? comparison.PointSampleLimitUsed
            : 512;
        var scoreExplanation = new SimilarityEngine().ExplainScores(
            left,
            right,
            new SimilarityOptions { PointSampleLimit = explanationPointLimit });

        return new PartDataPage(
            "对比摘要",
            "分数由本地算法计算；以下集中显示两侧已提取的实际值、差异和缺失项。长明细默认折叠。",
            [
                BuildScoreOverviewSection(comparison, scoreExplanation),
                BuildScoreCategorySection(scoreExplanation, "几何形状", comparison.GeometryScore,
                    "点云形状、拓扑结构、体积和表面积参与本项评分；包围盒尺寸不在本项中。"),
                BuildScoreCategorySection(scoreExplanation, "尺寸接口", comparison.DimensionScore,
                    "包围盒三边、孔径和孔深参与本项评分；质量、质心、惯性矩和建模历史不参与。"),
                BuildScoreCategorySection(scoreExplanation, "制造工艺", comparison.ManufacturingScore,
                    "仅作工程参考；不参与综合分、证据覆盖率、候选排序或等级判定。"),
                BuildScoreCategorySection(scoreExplanation, "材料", comparison.MaterialScore,
                    "仅作工程核对信息；不参与综合分、证据覆盖率、候选排序、等级或相似度判断。"),
                BuildScoreCategorySection(scoreExplanation, "装配上下文", comparison.AssemblyContextScore,
                    "仅作使用场景和载荷风险参考，不参与综合分、证据覆盖率或通用零件判定。"),
                Section("文件与配置对比",
                    SideBySideField("产品", left.ProductName, right.ProductName),
                    SideBySideField("零件名称/图号", left.DisplayName, right.DisplayName),
                    CompareTextField("配置名称", left.ConfigurationName, right.ConfigurationName),
                    CompareTextField("配置角色", RoleText(left.ConfigurationRole), RoleText(right.ConfigurationRole)),
                    SideBySideField("源文件", left.SourcePath, right.SourcePath),
                    SideBySideField("源文件 SHA-256", left.SourceHash, right.SourceHash),
                    SideBySideField("源文件修改时间",
                        left.SourceLastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                        right.SourceLastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture))),
                Section("尺寸接口原始证据（参与尺寸评分）",
                    CompareField("包围盒 X", lbox.LengthX, rbox.LengthX, "mm", 1000d),
                    CompareField("包围盒 Y", lbox.LengthY, rbox.LengthY, "mm", 1000d),
                    CompareField("包围盒 Z", lbox.LengthZ, rbox.LengthZ, "mm", 1000d),
                    CompareNumberListField("孔半径 (mm)", lg.Topology.HoleRadiiMeters, rg.Topology.HoleRadiiMeters, 1000d, "F6"),
                    CompareNumberListField("孔深 (mm)",
                        lg.Topology.HoleSignatures.Select(hole => hole.DepthMeters).ToArray(),
                        rg.Topology.HoleSignatures.Select(hole => hole.DepthMeters).ToArray(), 1000d, "F6"),
                    Field("计分说明", "包围盒按三边排序后比较，因此不受零件摆放方向影响；孔径和孔深仅在两侧均读取到时参与。SolidWorks特征树中的驱动尺寸不提取、不比较。")),
                Section("几何形状原始证据（参与几何评分）",
                    CompareField("体积", lg.VolumeCubicMeters, rg.VolumeCubicMeters, "cm³", 1_000_000d),
                    CompareField("表面积", lg.SurfaceAreaSquareMeters, rg.SurfaceAreaSquareMeters, "cm²", 10_000d),
                    CompareIntegerField("面数量", lg.Topology.FaceCount, rg.Topology.FaceCount),
                    CompareIntegerField("边数量", lg.Topology.EdgeCount, rg.Topology.EdgeCount),
                    CompareIntegerField("顶点数量", lg.Topology.VertexCount, rg.Topology.VertexCount),
                    CompareIntegerField("平面数量", lg.Topology.PlanarFaceCount, rg.Topology.PlanarFaceCount),
                    CompareIntegerField("圆柱面数量", lg.Topology.CylindricalFaceCount, rg.Topology.CylindricalFaceCount),
                    CompareIntegerField("圆锥面数量", lg.Topology.ConicalFaceCount, rg.Topology.ConicalFaceCount),
                    CompareIntegerField("球面数量", lg.Topology.SphericalFaceCount, rg.Topology.SphericalFaceCount),
                    CompareIntegerField("环面数量", lg.Topology.ToroidalFaceCount, rg.Topology.ToroidalFaceCount),
                    CompareIntegerField("点云采样数", lg.PointCloud.Count, rg.PointCloud.Count),
                    CollapsibleField("点云坐标 A（全部，mm）", PointCloudText(lg.PointCloud), $"A 共 {lg.PointCloud.Count} 个采样点"),
                    CollapsibleField("点云坐标 B（全部，mm）", PointCloudText(rg.PointCloud), $"B 共 {rg.PointCloud.Count} 个采样点"),
                    Field("计分公式", "几何形状 = 点云形状×55% + 拓扑结构×25% + 体积×10% + 表面积×10%。")),
                Section("辅助属性和孔位明细（当前不参与评分）",
                    CompareField("质量", lg.MassKilograms, rg.MassKilograms, "kg", 1d),
                    CompareIntegerField("实体数量", lg.SolidBodyCount, rg.SolidBodyCount),
                    CompareTextField("质心 (mm)", Point(lg.CenterOfMass), Point(rg.CenterOfMass)),
                    CompareNumberListField("主惯性矩 (kg·m²)", lg.PrincipalMoments, rg.PrincipalMoments, 1d, "G12"),
                    CompareIntegerField("孔签名数量", lg.Topology.HoleSignatures.Count, rg.Topology.HoleSignatures.Count),
                    CollapsibleField("孔签名 A（全部）", HoleSignatureText(lg.Topology.HoleSignatures), $"A 共 {lg.Topology.HoleSignatures.Count} 条孔签名"),
                    CollapsibleField("孔签名 B（全部）", HoleSignatureText(rg.Topology.HoleSignatures), $"B 共 {rg.Topology.HoleSignatures.Count} 条孔签名"),
                    Field("说明", "质量、实体数量、质心、惯性矩以及孔轴点/方向会完整展示，但当前算法未将这些字段计入分数。")),
                Section("制造工艺原始证据（仅供参考，不参与相似度判定）",
                    CompareTextField("制造类型", ManufacturingText(left.Manufacturing.Kind), ManufacturingText(right.Manufacturing.Kind)),
                    CompareTextField("钣金厚度", NullableMm(left.Manufacturing.SheetThicknessMeters), NullableMm(right.Manufacturing.SheetThicknessMeters)),
                    CompareIntegerField("折弯数量", left.Manufacturing.BendCount, right.Manufacturing.BendCount),
                    CompareNumberListField("折弯半径 (mm)", left.Manufacturing.BendRadiiMeters, right.Manufacturing.BendRadiiMeters, 1000d, "F6"),
                    CompareNumberListField("折弯角度 (°)", left.Manufacturing.BendAnglesDegrees, right.Manufacturing.BendAnglesDegrees, 1d, "F6"),
                    CompareTextField("平板尺寸", FlatPatternText(left.Manufacturing.FlatPatternBoundingBox), FlatPatternText(right.Manufacturing.FlatPatternBoundingBox)),
                    CollapsibleField("特征类型计数对比", DictionaryComparisonText(left.Manufacturing.FeatureTypeCounts, right.Manufacturing.FeatureTypeCounts),
                        $"A {left.Manufacturing.FeatureTypeCounts.Count} 类 · B {right.Manufacturing.FeatureTypeCounts.Count} 类"),
                    CompareTextField("工艺标签", ListText(left.Manufacturing.ProcessTags), ListText(right.Manufacturing.ProcessTags))),
                Section("材料与自定义属性对比",
                    CompareTextField("材料", Unknown(left.MaterialName), Unknown(right.MaterialName)),
                    CompareTextField("材料数据状态", EvidenceStatusText(left.MaterialEvidenceStatus), EvidenceStatusText(right.MaterialEvidenceStatus)),
                    CompareTextField("材料来源", Unknown(left.MaterialSource), Unknown(right.MaterialSource)),
                    CompareTextField("实体级材料", ListText(left.BodyMaterialNames), ListText(right.BodyMaterialNames)),
                    CollapsibleField("配置/文件属性对比", DictionaryComparisonText(left.CustomProperties, right.CustomProperties),
                        $"A {left.CustomProperties.Count} 项 · B {right.CustomProperties.Count} 项")),
                Section("装配上下文对比（仅供参考，不参与评分）",
                    CompareIntegerField("出现次数", left.AssemblyContext.OccurrenceCount, right.AssemblyContext.OccurrenceCount),
                    CompareIntegerField("配合数量", left.AssemblyContext.MateCount, right.AssemblyContext.MateCount),
                    CompareIntegerField("父装配体数量", left.AssemblyContext.ParentAssemblyCount, right.AssemblyContext.ParentAssemblyCount),
                    CompareTextField("父装配体", ListText(left.AssemblyContext.ParentAssemblyAliases), ListText(right.AssemblyContext.ParentAssemblyAliases)),
                    CollapsibleField("配合类型计数对比", DictionaryComparisonText(left.AssemblyContext.MateTypeCounts, right.AssemblyContext.MateTypeCounts),
                        $"A {left.AssemblyContext.MateTypeCounts.Count} 类 · B {right.AssemblyContext.MateTypeCounts.Count} 类")),
                Section("算法证据说明",
                    Field("相似或差异原因", comparison.Reasons.Count == 0 ? "无" : string.Join(Environment.NewLine, comparison.Reasons)),
                    Field("算法版本", comparison.AlgorithmVersion),
                    Field("工程结论", "该结果是基于3D证据的候选筛选依据，不代表零件可直接互换；关键尺寸、材料、载荷和制造状态仍需工程师确认。"))
            ]);
    }

    private static PartDataPage BuildVariantPage(PartVariant variant, string title)
    {
        var geometry = variant.Geometry;
        var topology = geometry.Topology;
        var manufacturing = variant.Manufacturing;
        var assembly = variant.AssemblyContext;

        return new PartDataPage(
            title,
            $"{variant.ProductName} / {variant.DisplayName} / {variant.ConfigurationName}",
            [
                Section("文件与配置",
                    Field("产品", variant.ProductName),
                    Field("零件", variant.DisplayName),
                    Field("配置名称", variant.ConfigurationName),
                    Field("配置角色", RoleText(variant.ConfigurationRole)),
                    Field("比较资格", variant.IsComparisonEligible ? "参与跨产品相似度比较" : "仅保留为提取证据，不参与排名"),
                    Field("源文件", variant.SourcePath),
                    Field("源文件 SHA-256", variant.SourceHash),
                    Field("源文件修改时间", variant.SourceLastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture)),
                    Field("配置记录 ID", variant.Id.ToString())),
                Section("几何与质量属性",
                    Field("包围盒尺寸 X × Y × Z", $"{Mm(geometry.BoundingBox.LengthX)} × {Mm(geometry.BoundingBox.LengthY)} × {Mm(geometry.BoundingBox.LengthZ)} mm"),
                    Field("包围盒最小点", Point(new Point3D(geometry.BoundingBox.MinX, geometry.BoundingBox.MinY, geometry.BoundingBox.MinZ))),
                    Field("包围盒最大点", Point(new Point3D(geometry.BoundingBox.MaxX, geometry.BoundingBox.MaxY, geometry.BoundingBox.MaxZ))),
                    Field("包围盒对角线", $"{Mm(geometry.BoundingBox.Diagonal)} mm"),
                    Field("体积", $"{geometry.VolumeCubicMeters * 1_000_000d:F6} cm³  ({geometry.VolumeCubicMeters * 1_000_000_000d:F3} mm³)"),
                    Field("表面积", $"{geometry.SurfaceAreaSquareMeters * 10_000d:F6} cm²  ({geometry.SurfaceAreaSquareMeters * 1_000_000d:F3} mm²)"),
                    Field("质量", $"{geometry.MassKilograms:F9} kg  ({geometry.MassKilograms * 1000d:F6} g)"),
                    Field("质心", $"{Point(geometry.CenterOfMass)} mm"),
                    Field("主惯性矩", geometry.PrincipalMoments.Count == 0 ? "未提取" : string.Join(", ", geometry.PrincipalMoments.Select(x => $"{x:G12} kg·m²"))),
                    Field("实体数量", geometry.SolidBodyCount.ToString(CultureInfo.InvariantCulture)),
                    Field("点云采样数", geometry.PointCloud.Count.ToString(CultureInfo.InvariantCulture)),
                    geometry.PointCloud.Count == 0
                        ? Field("点云坐标（mm）", "未提取")
                        : CollapsibleField(
                            "点云坐标（全部，mm）",
                            string.Join(Environment.NewLine, geometry.PointCloud.Select((p, i) => $"{i + 1}: {Point(p)}")),
                            $"共 {geometry.PointCloud.Count} 个采样点")),
                Section("拓扑与孔特征",
                    Field("面 / 边 / 顶点", $"{topology.FaceCount} / {topology.EdgeCount} / {topology.VertexCount}"),
                    Field("平面", topology.PlanarFaceCount.ToString(CultureInfo.InvariantCulture)),
                    Field("圆柱面", topology.CylindricalFaceCount.ToString(CultureInfo.InvariantCulture)),
                    Field("圆锥面", topology.ConicalFaceCount.ToString(CultureInfo.InvariantCulture)),
                    Field("球面", topology.SphericalFaceCount.ToString(CultureInfo.InvariantCulture)),
                    Field("环面", topology.ToroidalFaceCount.ToString(CultureInfo.InvariantCulture)),
                    Field("孔半径", topology.HoleRadiiMeters.Count == 0 ? "未识别" : string.Join(", ", topology.HoleRadiiMeters.Select(x => $"{Mm(x)} mm"))),
                    Field("孔签名（全部）", topology.HoleSignatures.Count == 0 ? "未识别" : string.Join(Environment.NewLine, topology.HoleSignatures.Select((h, i) =>
                        $"{i + 1}: 半径 {Mm(h.RadiusMeters)} mm；深度 {Mm(h.DepthMeters)} mm；轴点 {Point(h.AxisPoint)} mm；方向 ({h.AxisDirection.X:F6}, {h.AxisDirection.Y:F6}, {h.AxisDirection.Z:F6})")))),
                Section("制造、特征树与钣金",
                    Field("制造类型", ManufacturingText(manufacturing.Kind)),
                    Field("钣金厚度", NullableMm(manufacturing.SheetThicknessMeters)),
                    Field("折弯数量", manufacturing.BendCount.ToString(CultureInfo.InvariantCulture)),
                    Field("折弯半径", manufacturing.BendRadiiMeters.Count == 0 ? "未提取" : string.Join(", ", manufacturing.BendRadiiMeters.Select(x => $"{Mm(x)} mm"))),
                    Field("折弯角度", manufacturing.BendAnglesDegrees.Count == 0 ? "未提取" : string.Join(", ", manufacturing.BendAnglesDegrees.Select(x => $"{x:F4}°"))),
                    Field("平板尺寸", manufacturing.FlatPatternBoundingBox is null ? "未提取" : $"{Mm(manufacturing.FlatPatternBoundingBox.LengthX)} × {Mm(manufacturing.FlatPatternBoundingBox.LengthY)} × {Mm(manufacturing.FlatPatternBoundingBox.LengthZ)} mm"),
                    Field("特征类型计数", DictionaryText(manufacturing.FeatureTypeCounts)),
                    Field("工艺标签", ListText(manufacturing.ProcessTags))),
                Section("材料与自定义属性",
                    Field("材料", Unknown(variant.MaterialName)),
                    Field("材料数据状态", EvidenceStatusText(variant.MaterialEvidenceStatus)),
                    Field("材料来源", Unknown(variant.MaterialSource)),
                    Field("实体级材料", ListText(variant.BodyMaterialNames)),
                    Field("配置/文件属性", DictionaryText(variant.CustomProperties))),
                Section("装配上下文",
                    Field("出现次数", assembly.OccurrenceCount.ToString(CultureInfo.InvariantCulture)),
                    Field("配合数量", assembly.MateCount.ToString(CultureInfo.InvariantCulture)),
                    Field("父装配体数量", assembly.ParentAssemblyCount.ToString(CultureInfo.InvariantCulture)),
                    Field("父装配体", ListText(assembly.ParentAssemblyAliases)),
                    Field("配合类型计数", DictionaryText(assembly.MateTypeCounts)))
            ]);
    }

    private static PartDataSection BuildScoreOverviewSection(
        SimilarityBreakdown comparison,
        SimilarityScoreExplanation explanation)
    {
        var availableCategories = explanation.Categories.Where(category => category.Score.HasValue).ToArray();
        var largestDeduction = availableCategories
            .Select(category => new
            {
                category.Name,
                Deduction = (100d - category.Score!.Value) * category.EffectiveOverallWeightPercent / 100d
            })
            .OrderByDescending(item => item.Deduction)
            .FirstOrDefault();
        var unavailable = explanation.Categories.Where(category => !category.Score.HasValue)
            .Select(category => category.Name)
            .ToArray();

        return Section("评分总览：分数是怎样得到的",
            Field("综合相似度", $"{comparison.TotalScore:F1} / 100"),
            Field("点云评分阶段", comparison.InitialPointCloudScore.HasValue
                ? $"512点初筛 {comparison.InitialPointCloudScore:F1} → {comparison.PointSampleLimitUsed}点复核 {comparison.PointCloudScore:F1}（最终采用）"
                : comparison.PointCloudScore.HasValue
                    ? $"{(comparison.PointSampleLimitUsed > 0 ? comparison.PointSampleLimitUsed : 512)}点评分 {comparison.PointCloudScore:F1}（未触发1024点复核）"
                    : "历史报告未记录点云评分阶段"),
            Field("主要扣分来源", largestDeduction is null
                ? "无可用评分项"
                : $"{largestDeduction.Name}。继续查看对应评分模块中的“★ 主要差异”可定位具体参数。"),
            Field("未参与的综合维度", unavailable.Length == 0
                ? "无；所有综合维度均有证据"
                : $"{string.Join("、", unavailable)}（按未知处理，不按0分处理，因此会降低证据覆盖率）"),
            Field("证据覆盖率", $"{comparison.EvidenceCoverage:F0}%"),
            Field("通用性", LevelText(comparison.Level)),
            Field("风险标记", JoinNonEmpty(
                comparison.IsMirrored ? "镜像件" : null,
                comparison.IsScaled ? "检测到缩放" : null,
                comparison.HasMaterialConflict ? "材料冲突" : null)),
            Field("阅读方法", "先看下面各评分模块中的“主要差异”行；每行同时给出分项得分、维度内占比、造成的扣分和A/B原始证据。"));
    }

    private static PartDataSection BuildScoreCategorySection(
        SimilarityScoreExplanation explanation,
        string categoryName,
        double? displayedScore,
        string scopeDescription,
        string? keyDifferenceEvidence = null)
    {
        var category = explanation.Categories.Single(item => item.Name == categoryName);
        var fields = new List<PartDataField>
        {
            Field("本项得分", displayedScore is null ? "未知/未参与" : $"{displayedScore:F1} / 100"),
            Field("参数归属", scopeDescription)
        };
        if (!string.IsNullOrWhiteSpace(keyDifferenceEvidence))
            fields.Add(Field("★ 关键实际差异", keyDifferenceEvidence));

        var scoredFactors = category.Factors.Where(factor => factor.Score.HasValue).ToArray();
        var largestFactorDeduction = scoredFactors.Length == 0
            ? 0d
            : scoredFactors.Max(factor => (100d - factor.Score!.Value) * factor.EffectiveWeightPercent / 100d);
        foreach (var factor in category.Factors)
        {
            if (!factor.Score.HasValue)
            {
                fields.Add(Field(factor.Name, $"未参与评分｜原因/证据：{factor.Evidence}"));
                continue;
            }

            var deduction = (100d - factor.Score.Value) * factor.EffectiveWeightPercent / 100d;
            var isPrimary = deduction > 0.0005 && Math.Abs(deduction - largestFactorDeduction) < 0.0005;
            var label = isPrimary ? $"★ 主要差异：{factor.Name}" : factor.Name;
            fields.Add(Field(label, $"分项得分 {factor.Score:F1}｜A/B证据：{factor.Evidence}"));
        }

        return new PartDataSection($"{categoryName}评分：为什么是 {Score(displayedScore)}", fields);
    }

    private static PartDataSection Section(string title, params PartDataField[] fields) => new(title, fields);
    private static PartDataField Field(string label, string value) => new(label, string.IsNullOrWhiteSpace(value) ? "—" : value);
    private static PartDataField SideBySideField(string label, string? left, string? right)
    {
        var leftText = string.IsNullOrWhiteSpace(left) ? "未提取" : left;
        var rightText = string.IsNullOrWhiteSpace(right) ? "未提取" : right;
        return Field(label, $"A {leftText}  |  B {rightText}");
    }
    private static PartDataField CollapsibleField(string label, string value, string summary) =>
        new(label, string.IsNullOrWhiteSpace(value) ? "—" : value, true, summary);

    private static PartDataField CompareField(string label, double left, double right, string unit, double scale)
    {
        var denominator = Math.Max(Math.Max(Math.Abs(left), Math.Abs(right)), 1e-12);
        var percent = Math.Abs(left - right) / denominator * 100d;
        return Field(label, $"A {left * scale:F6} {unit}  |  B {right * scale:F6} {unit}  |  差异 {percent:F2}%");
    }

    private static PartDataField CompareTextField(string label, string? left, string? right)
    {
        var leftText = string.IsNullOrWhiteSpace(left) ? "未提取" : left;
        var rightText = string.IsNullOrWhiteSpace(right) ? "未提取" : right;
        var status = string.Equals(leftText, rightText, StringComparison.OrdinalIgnoreCase) ? "一致" : "差异";
        return Field(label, $"A {leftText}  |  B {rightText}  |  {status}");
    }

    private static PartDataField CompareIntegerField(string label, int left, int right) =>
        Field(label, $"A {left}  |  B {right}  |  {(left == right ? "一致" : $"差 {Math.Abs(left - right)}")}");

    private static PartDataField CompareNumberListField(
        string label,
        IReadOnlyList<double> left,
        IReadOnlyList<double> right,
        double scale,
        string format)
    {
        var leftValues = left.Order().Select(value => value * scale).ToArray();
        var rightValues = right.Order().Select(value => value * scale).ToArray();
        var same = NumberSequencesEqual(leftValues, rightValues);
        return Field(label,
            $"A {NumberListText(leftValues, format)}  |  B {NumberListText(rightValues, format)}  |  {(same ? "一致" : "差异")}");
    }

    private static bool NumberSequencesEqual(IReadOnlyList<double> left, IReadOnlyList<double> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Count; i++)
        {
            var tolerance = Math.Max(1e-9, Math.Max(Math.Abs(left[i]), Math.Abs(right[i])) * 1e-8);
            if (Math.Abs(left[i] - right[i]) > tolerance)
            {
                return false;
            }
        }

        return true;
    }

    private static string NumberListText(IReadOnlyList<double> values, string format) =>
        values.Count == 0
            ? "未提取"
            : string.Join(", ", values.Select(value => value.ToString(format, CultureInfo.InvariantCulture)));

    private static string PointCloudText(IReadOnlyList<Point3D> points) =>
        points.Count == 0
            ? "未提取"
            : string.Join(Environment.NewLine, points.Select((point, index) => $"{index + 1}: {Point(point)}"));

    private static string HoleSignatureText(IReadOnlyList<HoleSignature> signatures) =>
        signatures.Count == 0
            ? "未识别"
            : string.Join(Environment.NewLine, signatures.Select((hole, index) =>
                $"{index + 1}: 半径 {Mm(hole.RadiusMeters)} mm；深度 {Mm(hole.DepthMeters)} mm；轴点 {Point(hole.AxisPoint)} mm；方向 ({hole.AxisDirection.X:F6}, {hole.AxisDirection.Y:F6}, {hole.AxisDirection.Z:F6})"));

    private static string FlatPatternText(BoundingBox3D? box) =>
        box is null ? "未提取" : $"{Mm(box.LengthX)} × {Mm(box.LengthY)} × {Mm(box.LengthZ)} mm";

    private static string DictionaryComparisonText(
        IReadOnlyDictionary<string, int> left,
        IReadOnlyDictionary<string, int> right)
    {
        var keys = left.Keys.Union(right.Keys, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (keys.Length == 0)
        {
            return "A/B 均未提取";
        }

        return string.Join(Environment.NewLine, keys.Select(key =>
        {
            var hasLeft = left.TryGetValue(key, out var leftValue);
            var hasRight = right.TryGetValue(key, out var rightValue);
            var status = !hasLeft ? "仅B" : !hasRight ? "仅A" : leftValue == rightValue ? "一致" : "差异";
            return $"[{status}] {key}｜A {(hasLeft ? leftValue : "—")}｜B {(hasRight ? rightValue : "—")}";
        }));
    }

    private static string DictionaryComparisonText(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right)
    {
        var keys = left.Keys.Union(right.Keys, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (keys.Length == 0)
        {
            return "A/B 均未提取";
        }

        return string.Join(Environment.NewLine, keys.Select(key =>
        {
            var hasLeft = left.TryGetValue(key, out var leftValue);
            var hasRight = right.TryGetValue(key, out var rightValue);
            var same = hasLeft && hasRight && string.Equals(leftValue, rightValue, StringComparison.OrdinalIgnoreCase);
            var status = !hasLeft ? "仅B" : !hasRight ? "仅A" : same ? "一致" : "差异";
            return $"[{status}] {key}｜A {(hasLeft ? leftValue : "—")}｜B {(hasRight ? rightValue : "—")}";
        }));
    }

    private static string Mm(double meters) => (meters * 1000d).ToString("F4", CultureInfo.InvariantCulture);
    private static string Point(Point3D p) => $"({Mm(p.X)}, {Mm(p.Y)}, {Mm(p.Z)})";
    private static string NullableMm(double? meters) => meters is null ? "未知/未提取" : $"{Mm(meters.Value)} mm";
    private static string EvidenceStatusText(EvidenceValueStatus status) => status switch
    {
        EvidenceValueStatus.Available => "已从文件读取",
        EvidenceValueStatus.NotAssigned => "文件中未指定",
        EvidenceValueStatus.ExtractionFailed => "SolidWorks API 提取失败",
        EvidenceValueStatus.NotApplicable => "不适用",
        _ => "未知"
    };
    private static string Score(double? value) => value is null ? "未知" : value.Value.ToString("F1", CultureInfo.InvariantCulture);
    private static string Unknown(string? value) => string.IsNullOrWhiteSpace(value) ? "未知/未提取" : value;
    private static string ListText(IEnumerable<string> values)
    {
        var items = values.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        return items.Length == 0 ? "未提取" : string.Join(Environment.NewLine, items);
    }
    private static string DictionaryText<TKey>(IReadOnlyDictionary<TKey, int> values) where TKey : notnull =>
        values.Count == 0 ? "未提取" : string.Join(Environment.NewLine, values.OrderBy(x => x.Key).Select(x => $"{x.Key}: {x.Value}"));
    private static string DictionaryText(IReadOnlyDictionary<string, string> values) =>
        values.Count == 0 ? "未提取" : string.Join(Environment.NewLine, values.OrderBy(x => x.Key).Select(x => $"{x.Key}: {x.Value}"));
    private static string JoinNonEmpty(params string?[] values)
    {
        var items = values.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        return items.Length == 0 ? "无已知冲突标记" : string.Join("；", items!);
    }
    private static string LevelText(SimilarityLevel level) => level switch
    {
        SimilarityLevel.HighReuse => "高度通用候选",
        SimilarityLevel.AdaptationReuse => "改型通用候选",
        SimilarityLevel.ProcessReference => "不通用",
        _ => "不通用"
    };
    private static string RoleText(ConfigurationRole role) => role switch
    {
        ConfigurationRole.Design => "设计配置",
        ConfigurationRole.FlatPattern => "钣金展开图",
        ConfigurationRole.Preview => "预览/派生配置",
        _ => "未知"
    };
    private static string ManufacturingText(ManufacturingKind kind) => kind switch
    {
        ManufacturingKind.Machined => "机加工件",
        ManufacturingKind.SheetMetal => "钣金件",
        _ => "未知/未识别"
    };
}
