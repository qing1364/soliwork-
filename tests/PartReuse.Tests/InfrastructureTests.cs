using ClosedXML.Excel;
using System.Net;
using System.Text;
using System.Text.Json;
using PartReuse.Core;
using PartReuse.Infrastructure;

namespace PartReuse.Tests;

public sealed class InfrastructureTests
{
    [Fact]
    public void Product_id_is_stable_for_same_path()
    {
        var first = ProductFolder.Create(@"C:\Products\Pump");
        var second = ProductFolder.Create(@"c:\products\pump");
        Assert.Equal(first.Id, second.Id);
    }

    [Fact]
    public void Bailian_payload_contains_no_local_paths_or_point_cloud()
    {
        var credential = new MemoryCredentialStore();
        using var client = new HttpClient();
        var narrator = new BailianNarrator(client, credential);
        var variant = TestData.Part("Valve", Guid.NewGuid());
        var report = new AnalysisReport { Variants = [variant], Products = [new ProductFolder(variant.ProductId, "P1", @"C:\private")] };

        var payload = narrator.BuildSanitizedPayload(report);

        Assert.DoesNotContain(@"C:\private", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pointCloud", payload, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Valve", payload);
        Assert.DoesNotContain("topMatches", payload);
        Assert.DoesNotContain("candidateIndex", payload);
        Assert.Contains("part-reuse-global-report.v2", payload);
    }

    [Fact]
    public async Task Missing_key_uses_local_narrative()
    {
        using var client = new HttpClient();
        var narrator = new BailianNarrator(client, new MemoryCredentialStore());
        var report = new AnalysisReport
        {
            Products = [ProductFolder.Create(@"C:\P1"), ProductFolder.Create(@"C:\P2")],
            Variants = [TestData.Part("A", Guid.NewGuid()), TestData.Part("B", Guid.NewGuid())]
        };

        var narrative = await narrator.SummarizeAsync(report);

        Assert.False(narrative.UsedCloudModel);
        Assert.Equal("local-template", narrative.Source);
        Assert.NotEmpty(narrative.ExecutiveSummary);
    }

    [Fact]
    public async Task Local_report_uses_global_scope_public_parts_distribution_and_actions()
    {
        using var client = new HttpClient();
        var narrator = new BailianNarrator(client, new MemoryCredentialStore());
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var variants = new[]
        {
            TestData.Part("A1", productA), TestData.Part("A2", productA, scale: 1.1),
            TestData.Part("B1", productB), TestData.Part("B2", productB, scale: 1.2)
        };
        var matches = new SimilarityEngine().FindMatches(variants);
        var report = new AnalysisReport
        {
            Products =
            [
                new ProductFolder(productA, "产品A", @"C:\private\A"),
                new ProductFolder(productB, "产品B", @"C:\private\B")
            ],
            Variants = variants,
            Matches = matches
        };

        var narrative = await narrator.SummarizeAsync(report);

        Assert.Contains($"{matches.Count} 个普通零件级候选", narrative.ExecutiveSummary);
        Assert.Contains(narrative.SimilarityExplanations, x => x.Contains("分析范围", StringComparison.Ordinal));
        Assert.Contains(narrative.Differences, x => x.Contains("通用零件", StringComparison.Ordinal));
        Assert.Contains(narrative.ProcessReuseAssessments, x => x.Contains("通用", StringComparison.Ordinal));
        Assert.Contains(narrative.Recommendations, x => x.Contains("优先", StringComparison.Ordinal));
        Assert.DoesNotContain(narrative.SimilarityExplanations,
            x => x.Contains("代表候选", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Bailian_http_failure_falls_back_without_changing_report()
    {
        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        using var client = new HttpClient(new FixedResponseHandler(
            HttpStatusCode.TooManyRequests, """{"message":"rate limited"}"""));
        var narrator = new BailianNarrator(client, credentials);
        var report = new AnalysisReport
        {
            Products = [ProductFolder.Create(@"C:\P1"), ProductFolder.Create(@"C:\P2")],
            Variants = [TestData.Part("A", Guid.NewGuid()), TestData.Part("B", Guid.NewGuid())]
        };

        var narrative = await narrator.SummarizeAsync(report);

        Assert.False(narrative.UsedCloudModel);
        Assert.StartsWith("local-fallback:", narrative.Source);
        Assert.Empty(report.Matches);
    }

    [Fact]
    public async Task Bailian_valid_json_returns_structured_engineering_analysis()
    {
        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        var content = JsonSerializer.Serialize(new
        {
            executiveSummary = "存在改型复用机会。",
            similarityExplanations = new[] { "主体轮廓接近。" },
            differences = new[] { "孔径不同。" },
            processReuseAssessments = new[] { "加工路线可复用，夹具需调整。" },
            recommendations = new[] { "复核接口尺寸。" },
            risks = new[] { "材料未知。" }
        });
        var response = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content } } }
        });
        var handler = new FixedResponseHandler(HttpStatusCode.OK, response);
        using var client = new HttpClient(handler);
        var narrator = new BailianNarrator(client, credentials, new BailianOptions { Model = "qwen3.7-plus" });
        var report = new AnalysisReport
        {
            Products = [ProductFolder.Create(@"C:\P1"), ProductFolder.Create(@"C:\P2")],
            Variants = [TestData.Part("A", Guid.NewGuid()), TestData.Part("B", Guid.NewGuid())]
        };

        var narrative = await narrator.SummarizeAsync(report);

        Assert.True(narrative.UsedCloudModel);
        Assert.Equal("qwen3.7-plus", narrative.Source);
        Assert.Contains(narrative.Differences, x => x.Contains("孔径不同", StringComparison.Ordinal));
        Assert.Contains(narrative.ProcessReuseAssessments, x => x.Contains("夹具", StringComparison.Ordinal));
        Assert.Contains("\"enable_thinking\":false", handler.LastRequestBody);
        Assert.Contains("\"response_format\":{\"type\":\"json_object\"}", handler.LastRequestBody);
        using var request = JsonDocument.Parse(handler.LastRequestBody);
        var systemPrompt = request.RootElement.GetProperty("messages")[0]
            .GetProperty("content").GetString() ?? "";
        Assert.Contains("数据范围与可信度", systemPrompt);
        Assert.Contains("通用零件分析", systemPrompt);
        Assert.Contains("优先行动清单", systemPrompt);
    }

    [Fact]
    public async Task Engineering_chat_without_key_returns_evidence_only_summary()
    {
        using var client = new HttpClient();
        var narrator = new BailianNarrator(client, new MemoryCredentialStore());
        var part = TestData.Part("ChatPart", Guid.NewGuid());

        var answer = await narrator.AskAsync(new EngineeringQuestionRequest(
            "这个零件多大？", [part], [], [], null, "selected-comparisons"));

        Assert.Contains("未配置百炼 API Key", answer);
        Assert.Contains("ChatPart", answer);
        Assert.Contains("外形尺寸", answer);
        Assert.Contains("【结论】", answer);
        Assert.True(answer.Length < 500);
    }

    [Fact]
    public async Task Engineering_chat_uses_complete_global_counts_instead_of_truncated_details()
    {
        using var client = new HttpClient();
        var narrator = new BailianNarrator(client, new MemoryCredentialStore());
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var partsA = Enumerable.Range(1, 3).Select(x => TestData.Part($"A{x}", productA)).ToArray();
        var partsB = Enumerable.Range(1, 11).Select(x => TestData.Part($"B{x}", productB)).ToArray();
        var variants = partsA.Concat(partsB).ToArray();
        var matches = new SimilarityEngine().FindMatches(variants);
        var report = new AnalysisReport
        {
            Products =
            [
                new ProductFolder(productA, "杰瑞壶", @"C:\private\杰瑞壶"),
                new ProductFolder(productB, "鲸鱼锁", @"C:\private\鲸鱼锁")
            ],
            Variants = variants,
            Matches = matches
        };

        var answer = await narrator.AskAsync(new EngineeringQuestionRequest(
            "3个杰瑞壶零件和11个鲸鱼锁零件为什么不是33个组合？",
            variants.Take(5).ToArray(),
            matches.Take(15).ToArray(),
            [],
            report));

        Assert.Equal(33, matches.Count);
        Assert.Contains("理论组合与实际候选均为 33 组", answer);
        Assert.Contains("杰瑞壶 3 个", answer);
        Assert.Contains("鲸鱼锁 11 个", answer);
        Assert.DoesNotContain(@"C:\private", answer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Selected_candidate_chat_excludes_global_context_and_explains_missing_coverage()
    {
        var leftBase = TestData.Part("SelectedA", Guid.NewGuid(), material: null);
        var rightBase = TestData.Part("SelectedB", Guid.NewGuid(), material: null);
        var left = leftBase with { Drawing = new DrawingEvidence(), AssemblyContext = new AssemblyContext() };
        var right = rightBase with { Drawing = new DrawingEvidence(), AssemblyContext = new AssemblyContext() };
        var selected = new SimilarityEngine().Compare(left, right);
        var report = new AnalysisReport
        {
            Products =
            [
                new ProductFolder(left.ProductId, "GlobalA", @"C:\private\global-a"),
                new ProductFolder(right.ProductId, "GlobalB", @"C:\private\global-b")
            ],
            Variants = [left, right],
            Matches = [selected]
        };

        using var localClient = new HttpClient();
        var localNarrator = new BailianNarrator(localClient, new MemoryCredentialStore());
        var localAnswer = await localNarrator.AskAsync(new EngineeringQuestionRequest(
            "为什么证据不是100？", [left, right], [selected], [], null, "selected-comparisons"));
        Assert.Contains("材料、制造工艺、装配上下文和工程图不参与覆盖率或相似度", localAnswer);
        Assert.DoesNotContain("材料证据缺失", localAnswer);
        Assert.DoesNotContain("装配上下文证据缺失", localAnswer);
        Assert.DoesNotContain("工程图证据缺失", localAnswer);
        Assert.DoesNotContain("全局分析包含", localAnswer);

        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        var response = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content =
                "结论\n- 主要差异在材料和装配配合。\n关键依据\n- 几何与尺寸分数接近。" } } }
        });
        var handler = new FixedResponseHandler(HttpStatusCode.OK, response);
        using var cloudClient = new HttpClient(handler);
        var cloudNarrator = new BailianNarrator(cloudClient, credentials);
        var cloudAnswer = await cloudNarrator.AskAsync(new EngineeringQuestionRequest(
            "这两个零件能否复用？", [left, right], [selected], [], report, "selected-comparisons"));

        Assert.DoesNotContain("主要差异在材料", cloudAnswer);
        Assert.DoesNotContain("装配配合", cloudAnswer);
        Assert.Contains("几何与尺寸分数接近", cloudAnswer);

        using var requestJson = JsonDocument.Parse(handler.LastRequestBody);
        var evidenceJson = requestJson.RootElement.GetProperty("messages")[1]
            .GetProperty("content").GetString() ?? "";
        Assert.Contains("\"answerScope\":\"selected-comparisons-only\"", evidenceJson);
        Assert.Contains("\"analysisSummary\":null", evidenceJson);
        Assert.Contains("\"comparisonIndex\":null", evidenceJson);
        Assert.DoesNotContain("global-a", evidenceJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"material\"", evidenceJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"manufacturing\"", evidenceJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"assembly\"", evidenceJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Difference_question_uses_actual_deduction_instead_of_raw_hole_depth()
    {
        var leftBase = TestData.Part("点云差异A", Guid.NewGuid());
        var rightBase = TestData.Part("点云差异B", Guid.NewGuid());
        var left = leftBase with
        {
            Geometry = leftBase.Geometry with
            {
                Topology = leftBase.Geometry.Topology with
                {
                    HoleSignatures =
                    [
                        new HoleSignature { RadiusMeters = .005, DepthMeters = .256361 }
                    ]
                }
            }
        };
        var right = rightBase with
        {
            Geometry = rightBase.Geometry with
            {
                Topology = rightBase.Geometry.Topology with
                {
                    HoleSignatures =
                    [
                        new HoleSignature { RadiusMeters = .005, DepthMeters = .253499 }
                    ]
                }
            }
        };
        var comparison = new SimilarityEngine().Compare(left, right) with
        {
            GeometryScore = 99.0,
            PointCloudScore = 98.7,
            DimensionScore = 100.0
        };
        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        var handler = new FixedResponseHandler(HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var narrator = new BailianNarrator(client, credentials);

        var answer = await narrator.AskAsync(new EngineeringQuestionRequest(
            "这两个零件的差异点在哪里？",
            [left, right],
            [comparison],
            [],
            null,
            "selected-comparisons"));

        Assert.Contains("主要扣分来自几何形状", answer);
        Assert.Contains("点云形状", answer);
        Assert.Contains("几何 99.0，尺寸 100.0", answer);
        Assert.Contains("不能定位到具体孔、边或面", answer);
        Assert.DoesNotContain("主要差异在孔深", answer);
        Assert.DoesNotContain("256.361", answer);
        Assert.Equal("", handler.LastRequestBody);
    }

    [Fact]
    public async Task Global_evidence_question_returns_concise_weight_and_missing_summary()
    {
        using var client = new HttpClient();
        var narrator = new BailianNarrator(client, new MemoryCredentialStore());
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var fullLeft = TestData.Part("FullA", productA);
        var fullRight = TestData.Part("FullB", productB);
        var missingLeftBase = TestData.Part("MissingA", productA, material: null);
        var missingRightBase = TestData.Part("MissingB", productB, material: null);
        var missingLeft = missingLeftBase with { Drawing = new DrawingEvidence(), AssemblyContext = new AssemblyContext() };
        var missingRight = missingRightBase with { Drawing = new DrawingEvidence(), AssemblyContext = new AssemblyContext() };
        var materialOnlyLeftBase = TestData.Part("MaterialA", productA);
        var materialOnlyRightBase = TestData.Part("MaterialB", productB);
        var materialOnlyLeft = materialOnlyLeftBase with { Drawing = new DrawingEvidence(), AssemblyContext = new AssemblyContext() };
        var materialOnlyRight = materialOnlyRightBase with { Drawing = new DrawingEvidence(), AssemblyContext = new AssemblyContext() };
        var matches = new[]
        {
            new SimilarityEngine().Compare(fullLeft, fullRight),
            new SimilarityEngine().Compare(missingLeft, missingRight),
            new SimilarityEngine().Compare(materialOnlyLeft, materialOnlyRight)
        };
        var variants = new[] { fullLeft, fullRight, missingLeft, missingRight, materialOnlyLeft, materialOnlyRight };
        var report = new AnalysisReport
        {
            Products =
            [
                new ProductFolder(productA, "产品A", @"C:\private\A"),
                new ProductFolder(productB, "产品B", @"C:\private\B")
            ],
            Variants = variants,
            Matches = matches
        };

        var answer = await narrator.AskAsync(new EngineeringQuestionRequest(
            "全局证据为什么不是100？", variants, matches, [], report));

        Assert.Contains("几何 61.5%", answer);
        Assert.Contains("尺寸 38.5%", answer);
        Assert.Contains("材料、制造工艺、装配上下文和工程图不参与覆盖率或相似度", answer);
        Assert.DoesNotContain("工程图与公差", answer);
        Assert.DoesNotContain("缺少材料", answer);
        Assert.DoesNotContain("缺失组合", answer);
    }

    [Fact]
    public async Task Score_threshold_question_is_not_misrouted_as_candidate_count()
    {
        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        var handler = new FixedResponseHandler(HttpStatusCode.OK, "{}");
        using var client = new HttpClient(handler);
        var narrator = new BailianNarrator(client, credentials);
        var part = TestData.Part("ThresholdPart", Guid.NewGuid());
        var report = new AnalysisReport
        {
            Variants = [part],
            Options = new SimilarityOptions
            {
                Thresholds = new SimilarityThresholds
                {
                    HighReuseTotal = 91,
                    HighReuseGeometry = 92,
                    HighReuseDimensions = 93,
                    HighReuseCoverage = 85
                }
            }
        };

        var answer = await narrator.AskAsync(new EngineeringQuestionRequest(
            "综合分多少我们就可以觉得高度复用？", [part], [], [], report));

        Assert.Contains("综合分至少 91", answer);
        Assert.Contains("几何 ≥ 92", answer);
        Assert.Contains("尺寸 ≥ 93", answer);
        Assert.Contains("证据 ≥ 85%", answer);
        Assert.DoesNotContain("材料冲突", answer);
        Assert.Contains("同时满足", answer);
        Assert.DoesNotContain("多少组", answer);
        Assert.Equal("", handler.LastRequestBody);
    }

    [Fact]
    public void Similarity_levels_use_high_and_adaptation_universal_labels()
    {
        Assert.Equal("高度通用候选", BailianNarrator.LevelText(SimilarityLevel.HighReuse));
        Assert.Equal("改型通用候选", BailianNarrator.LevelText(SimilarityLevel.AdaptationReuse));
        Assert.Equal("不通用", BailianNarrator.LevelText(SimilarityLevel.ProcessReference));
        Assert.Equal("不通用", BailianNarrator.LevelText(SimilarityLevel.Unique));
    }

    [Fact]
    public async Task Engineering_knowledge_markdown_is_embedded_and_only_relevant_sections_are_sent()
    {
        Assert.Contains(typeof(BailianNarrator).Assembly.GetManifestResourceNames(), name =>
            name.EndsWith("PartReuseStudio-软件与工程规则.md", StringComparison.OrdinalIgnoreCase));
        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        var response = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = "结论\n- 按说明操作。" } } }
        });
        var handler = new FixedResponseHandler(HttpStatusCode.OK, response);
        using var client = new HttpClient(handler);
        var narrator = new BailianNarrator(client, credentials);
        var part = TestData.Part("GuidePart", Guid.NewGuid());
        var report = new AnalysisReport { Variants = [part] };

        await narrator.AskAsync(new EngineeringQuestionRequest(
            "这个软件应该如何操作和导入文件？", [part], [], [], report));

        using var requestJson = JsonDocument.Parse(handler.LastRequestBody);
        var evidenceJson = requestJson.RootElement.GetProperty("messages")[1]
            .GetProperty("content").GetString() ?? "";
        using var evidence = JsonDocument.Parse(evidenceJson);
        var systemPrompt = requestJson.RootElement.GetProperty("messages")[0]
            .GetProperty("content").GetString() ?? "";
        Assert.Contains("相似度唯一依据", systemPrompt);
        Assert.Contains("只能使用几何形状与尺寸接口", systemPrompt);
        var knowledge = evidence.RootElement.GetProperty("softwareKnowledge").GetString() ?? "";
        Assert.Contains("## 1. 软件用途", knowledge);
        Assert.Contains("## 2. 基本操作", knowledge);
        Assert.Contains("## 3. 零件、配置和比较资格", knowledge);
        Assert.DoesNotContain("## 11. 本地存储", knowledge);
        Assert.True(evidence.RootElement.TryGetProperty("classificationRules", out _));
    }

    [Fact]
    public async Task Engineering_chat_sends_no_paths_or_point_cloud_to_bailian()
    {
        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        var response = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = "## 结论\n- **仅依据证据回答。**\n\n### 关键依据\n- 尺寸存在差异。" } } }
        });
        var handler = new FixedResponseHandler(HttpStatusCode.OK, response);
        using var client = new HttpClient(handler);
        var narrator = new BailianNarrator(client, credentials);
        var part = TestData.Part("SecurePart", Guid.NewGuid()) with
        {
            MaterialSource = "SolidWorks 配置材料",
            MaterialEvidenceStatus = EvidenceValueStatus.Available,
            Drawing = TestData.Part("DrawingEvidence", Guid.NewGuid()).Drawing with
            {
                GeneralToleranceTexts = ["未注公差按 GB/T 1804-m"],
                GeometricToleranceTexts = ["位置度 0.1 A B"],
                SurfaceFinishTexts = ["Ra 3.2"],
                TableTexts = ["R2C3: SUS304"]
            }
        };

        var report = new AnalysisReport
        {
            Products = [new ProductFolder(part.ProductId, "安全测试产品", @"C:\private\product")],
            Variants = [part]
        };
        var answer = await narrator.AskAsync(new EngineeringQuestionRequest(
            "分析这个零件", [part], [], [], report, "selected-comparisons"));

        Assert.Contains("仅依据证据", answer);
        Assert.Contains("【结论】", answer);
        Assert.Contains("【关键依据】", answer);
        Assert.Contains("• 尺寸存在差异", answer);
        Assert.DoesNotContain("**", answer);
        Assert.DoesNotContain("##", answer);
        Assert.DoesNotContain(@"C:\private", handler.LastRequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("pointCloud", handler.LastRequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cadFilesUploaded", handler.LastRequestBody);
        Assert.Contains("analysisSummary", handler.LastRequestBody);
        Assert.Contains("metricDefinitions", handler.LastRequestBody);
        Assert.Contains("\"enable_thinking\":false", handler.LastRequestBody);
        Assert.DoesNotContain("modelDimensions", handler.LastRequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"material\"", handler.LastRequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"manufacturing\"", handler.LastRequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"assembly\"", handler.LastRequestBody, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("GB/T 1804-m", handler.LastRequestBody);
        Assert.DoesNotContain("0.1 A B", handler.LastRequestBody);
        Assert.DoesNotContain("Ra 3.2", handler.LastRequestBody);
    }

    [Fact]
    public async Task Global_chat_sends_only_aggregate_context_without_parts_candidates_or_index()
    {
        var credentials = new MemoryCredentialStore();
        credentials.Save("DASHSCOPE_API_KEY", "test-key");
        var response = JsonSerializer.Serialize(new
        {
            choices = new[] { new { message = new { content = "结论\n- 全局汇总。" } } }
        });
        var handler = new FixedResponseHandler(HttpStatusCode.OK, response);
        using var client = new HttpClient(handler);
        var narrator = new BailianNarrator(client, credentials);
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var left = TestData.Part("GlobalPartA", productA);
        var right = TestData.Part("GlobalPartB", productB);
        var match = new SimilarityEngine().Compare(left, right);
        var report = new AnalysisReport
        {
            Products =
            [
                new ProductFolder(productA, "产品A", @"C:\private\A"),
                new ProductFolder(productB, "产品B", @"C:\private\B")
            ],
            Variants = [left, right],
            Matches = [match]
        };

        await narrator.AskAsync(new EngineeringQuestionRequest(
            "概括当前全局分析", [left, right], [match], [], report));

        using var requestJson = JsonDocument.Parse(handler.LastRequestBody);
        var evidenceJson = requestJson.RootElement.GetProperty("messages")[1]
            .GetProperty("content").GetString() ?? "";
        using var evidence = JsonDocument.Parse(evidenceJson);
        var root = evidence.RootElement;
        Assert.Equal("global-report", root.GetProperty("answerScope").GetString());
        Assert.True(root.TryGetProperty("analysisSummary", out var summary));
        Assert.Equal(1, summary.GetProperty("actualCandidatePairCount").GetInt32());
        Assert.False(root.TryGetProperty("parts", out _));
        Assert.False(root.TryGetProperty("comparisons", out _));
        Assert.False(root.TryGetProperty("comparisonIndex", out _));
        Assert.DoesNotContain("GlobalPartA", evidenceJson, StringComparison.Ordinal);
        Assert.DoesNotContain("GlobalPartB", evidenceJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Excel_report_contains_required_sheets_and_ai_analysis()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-{Guid.NewGuid():N}.xlsx");
        try
        {
            var left = TestData.Part("A", Guid.NewGuid());
            var right = TestData.Part("B", Guid.NewGuid());
            var match = new SimilarityEngine().Compare(left, right);
            var report = new AnalysisReport
            {
                Products = [new ProductFolder(left.ProductId, "P1", @"C:\P1"), new ProductFolder(right.ProductId, "P2", @"C:\P2")],
                Variants = [left, right],
                Matches = [match],
                Narrative = new ReportNarrative { ExecutiveSummary = "test" }
            };

            await new ExcelReportExporter().ExportAsync(report, path);

            using var workbook = new XLWorkbook(path);
            string[] expected = ["任务摘要", "相似候选", "通用零件", "镜像件", "相似簇", "提取错误", "AI分析"];
            Assert.All(expected, name => Assert.True(workbook.Worksheets.Contains(name), name));
            Assert.False(workbook.Worksheets.Contains("独特零件"));
            Assert.False(workbook.Worksheets.Contains("不通用零件"));
            Assert.False(workbook.Worksheets.Contains("工程图约束"));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Sqlite_store_round_trips_cached_variant()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            var variant = TestData.Part("Cache", Guid.NewGuid());
            await store.SaveExtractionAsync(new ExtractionResult { Variants = [variant] });

            var restored = await store.TryGetCachedVariantAsync(
                variant.ProductId, variant.SourceHash, variant.ConfigurationName);

            Assert.NotNull(restored);
            Assert.Equal(variant.Alias, restored!.Alias);
            Assert.Equal(variant.Geometry.PointCloud.Count, restored.Geometry.PointCloud.Count);
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task Sqlite_store_clears_only_reports_and_variants_for_selected_products()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-clear-products-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            var clear = TestData.Part("Clear", Guid.NewGuid());
            var keep = TestData.Part("Keep", Guid.NewGuid());
            await store.SaveExtractionAsync(new ExtractionResult { Variants = [clear, keep] });
            await store.SaveReportAsync(new AnalysisReport
            {
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                Products = [new ProductFolder(clear.ProductId, "Clear", @"C:\Clear")],
                Variants = [clear]
            });
            await store.SaveReportAsync(new AnalysisReport
            {
                CreatedAt = DateTimeOffset.UtcNow,
                Products = [new ProductFolder(keep.ProductId, "Keep", @"C:\Keep")],
                Variants = [keep]
            });

            var result = await store.ClearProductDataAsync([clear.ProductId]);

            Assert.Equal(1, result.DeletedVariantCount);
            Assert.Equal(1, result.DeletedReportCount);
            Assert.Null(await store.TryGetCachedVariantAsync(
                clear.ProductId, clear.SourceHash, clear.ConfigurationName));
            Assert.NotNull(await store.TryGetCachedVariantAsync(
                keep.ProductId, keep.SourceHash, keep.ConfigurationName));
            var latest = await store.TryGetLatestReportAsync(false);
            Assert.NotNull(latest);
            Assert.Single(latest!.Products);
            Assert.Equal(keep.ProductId, latest.Products[0].Id);
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task Sqlite_store_skips_unchanged_variant_payload_and_updates_changed_assembly_context()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-fingerprint-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            var variant = TestData.Part("Fingerprint", Guid.NewGuid());
            await store.SaveExtractionAsync(new ExtractionResult { Variants = [variant] });

            async Task<string> UpdatedUtc()
            {
                await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
                await connection.OpenAsync();
                var command = connection.CreateCommand();
                command.CommandText = "SELECT updated_utc FROM variants LIMIT 1";
                return Convert.ToString(await command.ExecuteScalarAsync())!;
            }

            var firstUpdated = await UpdatedUtc();
            await Task.Delay(20);
            await store.SaveExtractionAsync(new ExtractionResult { Variants = [variant] });
            Assert.Equal(firstUpdated, await UpdatedUtc());

            var changed = variant with
            {
                AssemblyContext = variant.AssemblyContext with
                {
                    OccurrenceCount = variant.AssemblyContext.OccurrenceCount + 1
                }
            };
            await Task.Delay(20);
            await store.SaveExtractionAsync(new ExtractionResult { Variants = [changed] });
            Assert.NotEqual(firstUpdated, await UpdatedUtc());
            var restored = await store.TryGetCachedVariantAsync(
                changed.ProductId, changed.SourceHash, changed.ConfigurationName);
            Assert.Equal(changed.AssemblyContext.OccurrenceCount, restored!.AssemblyContext.OccurrenceCount);
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task Sqlite_report_is_normalized_and_restores_full_point_cloud_without_score_changes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-compact-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            var productA = Guid.NewGuid();
            var productB = Guid.NewGuid();
            var points = Enumerable.Range(0, 2048)
                .Select(x => new Point3D(x * 0.001, Math.Sin(x * 0.01), Math.Cos(x * 0.01)))
                .ToArray();
            var leftBase = TestData.Part("CompactA", productA);
            var rightBase = TestData.Part("CompactB", productB, scale: 1.02);
            var left = leftBase with
            {
                ProductName = "P1",
                SourcePath = @"C:\P1\CompactA.SLDPRT",
                Geometry = leftBase.Geometry with { PointCloud = points }
            };
            var right = rightBase with
            {
                ProductName = "P2",
                SourcePath = @"C:\P2\CompactB.SLDPRT",
                Geometry = rightBase.Geometry with { PointCloud = points.Reverse().ToArray() }
            };
            var match = new SimilarityEngine().Compare(leftBase, rightBase) with { Left = left, Right = right };
            var report = new AnalysisReport
            {
                Products =
                [
                    new ProductFolder(productA, "P1", @"C:\P1"),
                    new ProductFolder(productB, "P2", @"C:\P2")
                ],
                Variants = [left, right],
                Matches = [match],
                UniqueParts = [left],
                Narrative = new ReportNarrative { ExecutiveSummary = "compact" }
            };
            await store.SaveExtractionAsync(new ExtractionResult { Variants = [left, right] });
            await store.SaveReportAsync(report);

            var startupMetadata = await store.TryGetLatestReportAsync(false);
            Assert.NotNull(startupMetadata);
            Assert.All(startupMetadata!.Variants, variant => Assert.Empty(variant.Geometry.PointCloud));
            Assert.Equal(match.TotalScore, startupMetadata.Matches[0].TotalScore);
            var onDemand = await store.TryGetCachedVariantAsync(
                left.ProductId, left.SourceHash, left.ConfigurationName);
            Assert.NotNull(onDemand);
            Assert.Equal(2048, onDemand!.Geometry.PointCloud.Count);

            var restored = await store.TryGetLatestReportAsync();
            Assert.NotNull(restored);
            Assert.Equal(2, restored!.Variants.Count);
            Assert.Equal(2048, restored.Variants[0].Geometry.PointCloud.Count);
            Assert.Equal(points[1024].X, restored.Variants[0].Geometry.PointCloud[1024].X, 5);
            Assert.Equal(points[1024].Y, restored.Variants[0].Geometry.PointCloud[1024].Y, 5);
            Assert.Equal(points[1024].Z, restored.Variants[0].Geometry.PointCloud[1024].Z, 5);
            Assert.Single(restored.Matches);
            Assert.Equal(match.TotalScore, restored.Matches[0].TotalScore);
            Assert.Same(restored.Variants.Single(x => x.Id == left.Id), restored.Matches[0].Left);

            var oldJsonLength = JsonSerializer.Serialize(report,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)).Length;
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT length(json) FROM reports LIMIT 1";
            var compactLength = Convert.ToInt32(await command.ExecuteScalarAsync());
            Assert.True(compactLength < oldJsonLength / 4,
                $"compact={compactLength}, old={oldJsonLength}");
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task Historical_report_is_reweighted_without_assembly_context_or_point_cloud_rescoring()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-policy-migration-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            var left = TestData.Part("管1", Guid.NewGuid()) with
            {
                ProductName = "A",
                SourcePath = @"C:\A\管1.SLDPRT",
                AssemblyContext = new AssemblyContext
                {
                    OccurrenceCount = 2, MateCount = 4, ParentAssemblyCount = 2
                }
            };
            var right = TestData.Part("管1", Guid.NewGuid()) with
            {
                ProductName = "B",
                SourcePath = @"C:\B\管1.SLDPRT",
                SourceHash = new string('A', 64),
                AssemblyContext = new AssemblyContext
                {
                    OccurrenceCount = 4, MateCount = 4, ParentAssemblyCount = 3
                }
            };
            var legacyOptions = new SimilarityOptions
            {
                Weights = new SimilarityWeights { Manufacturing = 0.15, AssemblyContext = 0.05 },
                AlgorithmVersion = "1.4.0"
            };
            var legacy = new SimilarityEngine().Compare(left, right, legacyOptions);
            Assert.True(legacy.TotalScore < 100);
            await store.SaveReportAsync(new AnalysisReport
            {
                Products =
                [
                    new ProductFolder(left.ProductId, "A", @"C:\A"),
                    new ProductFolder(right.ProductId, "B", @"C:\B")
                ],
                Variants = [left, right],
                Matches = [legacy],
                Options = legacyOptions
            });

            var restored = await store.TryGetLatestReportAsync(false);

            Assert.NotNull(restored);
            Assert.Equal(0, restored!.Options.Weights.AssemblyContext);
            Assert.Equal("1.14.0", restored.Options.AlgorithmVersion);
            Assert.Equal(0, restored.Options.Weights.Manufacturing);
            var publicPart = Assert.Single(restored.SharedMatches);
            Assert.Equal(100d, publicPart.TotalScore);
            Assert.Equal(100d, publicPart.EvidenceCoverage);
            Assert.NotEqual(100d, publicPart.AssemblyContextScore);
            Assert.Empty(restored.Matches);
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task Historical_candidate_with_strict_mirror_name_is_migrated_to_mirror_list()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-mirror-migration-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            var original = TestData.Part("门板", Guid.NewGuid()) with
            {
                ProductName = "A",
                SourcePath = @"C:\A\门板.SLDPRT"
            };
            var mirrored = TestData.Part("镜像门板", Guid.NewGuid()) with
            {
                ProductName = "B",
                SourcePath = @"C:\B\镜像门板.SLDPRT",
                SourceHash = new string('3', 64),
                Geometry = original.Geometry
            };
            var legacyMatch = new SimilarityEngine().Compare(original, mirrored) with
            {
                IsMirrored = false,
                TotalScore = 100,
                Level = SimilarityLevel.HighReuse,
                AlgorithmVersion = "1.6.0"
            };
            await store.SaveReportAsync(new AnalysisReport
            {
                Products =
                [
                    new ProductFolder(original.ProductId, "A", @"C:\A"),
                    new ProductFolder(mirrored.ProductId, "B", @"C:\B")
                ],
                Variants = [original, mirrored],
                Matches = [legacyMatch],
                Options = new SimilarityOptions { AlgorithmVersion = "1.6.0" }
            });

            var restored = await store.TryGetLatestReportAsync(false);

            Assert.NotNull(restored);
            Assert.Empty(restored!.Matches);
            Assert.Empty(restored.SharedMatches);
            var mirrorPair = Assert.Single(restored.MirroredMatches);
            Assert.True(mirrorPair.IsMirrored);
            Assert.Equal(87.9, mirrorPair.TotalScore);
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task Sqlite_store_lists_restores_and_deletes_project_history()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-history-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            var productA = ProductFolder.Create(@"C:\产品A");
            var productB = ProductFolder.Create(@"C:\产品B");
            var partA = TestData.Part("零件A", productA.Id) with { ProductName = productA.Name };
            var partB = TestData.Part("零件B", productB.Id) with
            {
                ProductName = productB.Name,
                SourceHash = new string('B', 64)
            };
            var match = new SimilarityEngine().Compare(partA, partB);
            var report = new AnalysisReport
            {
                CreatedAt = new DateTimeOffset(2026, 7, 29, 9, 30, 0, TimeSpan.FromHours(8)),
                Products = [productA, productB],
                Variants = [partA, partB],
                Matches = [match]
            };
            await store.SaveReportAsync(report);

            var summary = Assert.Single(await store.ListReportsAsync());
            Assert.Equal(report.JobId, summary.JobId);
            Assert.Equal(2, summary.ProductCount);
            Assert.Equal(2, summary.VariantCount);
            Assert.Equal(1, summary.CandidateCount);
            Assert.Contains(productA.Name, summary.ProductNames);

            var restored = await store.TryGetReportAsync(report.JobId, false);
            Assert.NotNull(restored);
            Assert.Equal(report.JobId, restored!.JobId);

            Assert.True(await store.DeleteReportAsync(report.JobId));
            Assert.Empty(await store.ListReportsAsync());
            Assert.Null(await store.TryGetReportAsync(report.JobId));
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    [Fact]
    public async Task Sqlite_store_keeps_at_most_twenty_recent_reports()
    {
        var path = Path.Combine(Path.GetTempPath(), $"partreuse-retention-{Guid.NewGuid():N}.db");
        try
        {
            var store = new AnalysisStore(path);
            await store.InitializeAsync();
            for (var index = 0; index < 23; index++)
            {
                await store.SaveReportAsync(new AnalysisReport
                {
                    JobId = Guid.NewGuid(),
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(index),
                    Narrative = new ReportNarrative { ExecutiveSummary = $"report-{index}" }
                });
            }

            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
            await connection.OpenAsync();
            var count = connection.CreateCommand();
            count.CommandText = "SELECT count(*) FROM reports";
            Assert.Equal(20L, Convert.ToInt64(await count.ExecuteScalarAsync()));
            var latest = connection.CreateCommand();
            latest.CommandText = "SELECT json FROM reports ORDER BY created_utc DESC LIMIT 1";
            Assert.StartsWith("gzip-v1:", Convert.ToString(await latest.ExecuteScalarAsync()));
            var restored = await store.TryGetLatestReportAsync(false);
            Assert.NotNull(restored);
            Assert.Equal("report-22", restored!.Narrative.ExecutiveSummary);
        }
        finally
        {
            SqliteConnectionClearPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        }
    }

    private static void SqliteConnectionClearPools() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    private sealed class MemoryCredentialStore : ICredentialStore
    {
        private readonly Dictionary<string, string> _values = [];
        public void Save(string target, string secret) => _values[target] = secret;
        public string? Read(string target) => _values.GetValueOrDefault(target);
        public void Delete(string target) => _values.Remove(target);
    }

    private sealed class FixedResponseHandler(HttpStatusCode status, string content) : HttpMessageHandler
    {
        public string LastRequestBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestBody = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }
    }
}
