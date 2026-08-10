using PartReuse.Core;
using PartReuse.Infrastructure;

namespace PartReuse.Tests;

public sealed class SimilarityEngineTests
{
    private readonly SimilarityEngine _engine = new();

    [Fact]
    public void Clearing_current_product_scores_keeps_unrelated_scoring_cache()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-clear-score-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "scores.db");
        try
        {
            var a = TestData.Part("ClearA", Guid.NewGuid());
            var b = TestData.Part("ClearB", Guid.NewGuid());
            var c = TestData.Part("KeepC", Guid.NewGuid());
            var d = TestData.Part("KeepD", Guid.NewGuid());
            var options = new SimilarityOptions { ComparisonCachePath = database };

            _engine.FindMatches([a, b], options);
            Assert.True(_engine.LastCacheMissCount > 0);
            _engine.FindMatches([c, d], options);
            Assert.True(_engine.LastCacheMissCount > 0);

            var deleted = _engine.ClearCachedScores(database, [a.ProductId, b.ProductId]);
            Assert.True(deleted > 0);

            _engine.FindMatches([c, d], options);
            Assert.True(_engine.LastCacheHitCount > 0);
            Assert.Equal(0, _engine.LastCacheMissCount);
            _engine.FindMatches([a, b], options);
            Assert.True(_engine.LastCacheMissCount > 0);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Identical_parts_are_high_reuse_candidates()
    {
        var left = TestData.Part("A", Guid.NewGuid(), scale: 1, material: "SUS304");
        var right = TestData.Part("B", Guid.NewGuid(), scale: 1, material: "SUS304");

        var result = _engine.Compare(left, right);

        Assert.True(result.TotalScore >= 88);
        Assert.True(result.GeometryScore >= 90);
        Assert.True(result.DimensionScore >= 90);
        Assert.Equal(SimilarityLevel.HighReuse, result.Level);
    }

    [Fact]
    public void Scaled_part_is_flagged_and_not_high_reuse()
    {
        var left = TestData.Part("A", Guid.NewGuid(), scale: 1, material: "SUS304");
        var right = TestData.Part("B", Guid.NewGuid(), scale: 1.8, material: "SUS304");

        var result = _engine.Compare(left, right);

        Assert.True(result.GeometryScore > result.DimensionScore);
        Assert.True(result.IsScaled);
        Assert.NotEqual(SimilarityLevel.HighReuse, result.Level);
    }

    [Fact]
    public void Score_explanation_reproduces_saved_scores_and_exposes_factor_weights()
    {
        var left = TestData.Part("ExplainA", Guid.NewGuid(), scale: 1, material: null);
        var right = TestData.Part("ExplainB", Guid.NewGuid(), scale: 1.08, material: null);

        var result = _engine.Compare(left, right);
        var explanation = _engine.ExplainScores(left, right);

        Assert.Equal(result.TotalScore, explanation.TotalScore);
        Assert.Equal(result.EvidenceCoverage, explanation.EvidenceCoverage);
        Assert.Equal(result.GeometryScore,
            explanation.Categories.Single(category => category.Name == "几何形状").Score);
        Assert.Equal(result.DimensionScore,
            explanation.Categories.Single(category => category.Name == "尺寸接口").Score);
        Assert.Equal(result.ManufacturingScore,
            explanation.Categories.Single(category => category.Name == "制造工艺").Score);
        var geometry = explanation.Categories.Single(category => category.Name == "几何形状");
        Assert.Equal(55d, geometry.Factors.Single(factor => factor.Name.StartsWith("点云形状")).EffectiveWeightPercent, 6);
        Assert.Contains(geometry.Factors, factor => factor.Name == "拓扑结构");
        Assert.Null(explanation.Categories.Single(category => category.Name == "材料").Score);
    }

    [Fact]
    public void Known_material_conflict_does_not_change_similarity_total_coverage_or_level()
    {
        var left = TestData.Part("A", Guid.NewGuid(), scale: 1, material: "SUS304");
        var rightBase = TestData.Part("B", Guid.NewGuid(), scale: 1, material: "SUS304");
        var sameMaterial = _engine.Compare(left, rightBase);
        var differentMaterial = _engine.Compare(left, rightBase with { MaterialName = "ABS" });

        Assert.True(differentMaterial.HasMaterialConflict);
        Assert.Equal(sameMaterial.TotalScore, differentMaterial.TotalScore);
        Assert.Equal(sameMaterial.EvidenceCoverage, differentMaterial.EvidenceCoverage);
        Assert.Equal(sameMaterial.Level, differentMaterial.Level);
        Assert.Equal(SimilarityLevel.HighReuse, differentMaterial.Level);
    }

    [Fact]
    public void Manufacturing_difference_does_not_change_total_coverage_or_level()
    {
        var left = TestData.Part("A", Guid.NewGuid());
        var rightBase = TestData.Part("B", Guid.NewGuid());
        var sameManufacturing = _engine.Compare(left, rightBase);
        var differentManufacturing = _engine.Compare(left, rightBase with
        {
            Manufacturing = rightBase.Manufacturing with
            {
                Kind = ManufacturingKind.SheetMetal,
                BendCount = 7,
                SheetThicknessMeters = 0.003
            }
        });

        Assert.NotEqual(sameManufacturing.ManufacturingScore, differentManufacturing.ManufacturingScore);
        Assert.Equal(sameManufacturing.TotalScore, differentManufacturing.TotalScore);
        Assert.Equal(sameManufacturing.EvidenceCoverage, differentManufacturing.EvidenceCoverage);
        Assert.Equal(sameManufacturing.Level, differentManufacturing.Level);
    }

    [Fact]
    public void Manufacturing_score_alone_cannot_trigger_reference_level()
    {
        var left = TestData.Part("A", Guid.NewGuid());
        var rightBase = TestData.Part("B", Guid.NewGuid());
        var right = rightBase with
        {
            Geometry = rightBase.Geometry with
            {
                PointCloud = rightBase.Geometry.PointCloud
                    .Select(_ => new Point3D(0, 0, 0)).ToArray()
            }
        };

        var result = _engine.Compare(left, right);

        Assert.Equal(100d, result.ManufacturingScore);
        Assert.True(result.GeometryScore < 60d);
        Assert.Equal(SimilarityLevel.Unique, result.Level);
    }

    [Fact]
    public void Candidate_search_never_compares_parts_in_same_product()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var parts = new[]
        {
            TestData.Part("A1", productA),
            TestData.Part("A2", productA, scale: 1.01),
            TestData.Part("B1", productB)
        };

        var results = _engine.FindMatches(parts);

        Assert.NotEmpty(results);
        Assert.All(results, match => Assert.NotEqual(match.Left.ProductId, match.Right.ProductId));
    }

    [Fact]
    public void Same_physical_file_is_separated_from_reuse_candidates()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var left = TestData.Part("Shared", productA);
        var right = TestData.Part("Shared-copy", productB) with
        {
            SourceHash = left.SourceHash,
            SourcePath = left.SourcePath
        };

        var raw = _engine.FindMatches([left, right]);
        var shared = PartLevelMatchAggregator.BuildSharedMatches(
            [left, right], _engine, new SimilarityOptions());
        var result = PartLevelMatchAggregator.Aggregate([left, right], raw, shared);

        Assert.Empty(raw);
        Assert.Empty(result.Matches);
        var sharedMatch = Assert.Single(result.SharedMatches);
        Assert.Equal(left.SourceHash, sharedMatch.Right.SourceHash);
        Assert.Contains("文件一致，已确认", string.Join("；", sharedMatch.Reasons));
        Assert.Empty(result.UniqueParts);
    }

    [Fact]
    public void Exact_name_and_required_geometry_are_moved_to_public_parts_as_candidate()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var left = TestData.Part("304插销1-1", productA);
        var right = TestData.Part("304插销1-1", productB) with
        {
            SourceHash = new string('F', 64),
            SourcePath = @"C:\other\304插销1-1.SLDPRT"
        };
        var perfect = _engine.Compare(left, right);
        Assert.Equal(100d, perfect.TotalScore);
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(perfect));

        var result = PartLevelMatchAggregator.Aggregate([left, right], [perfect]);

        Assert.Empty(result.Matches);
        var publicCandidate = Assert.Single(result.SharedMatches);
        Assert.NotEqual(publicCandidate.Left.SourceHash, publicCandidate.Right.SourceHash);
        Assert.Contains("同名三项98分规则", string.Join("；", publicCandidate.Reasons));

        var restored = PartLevelMatchAggregator.Aggregate([left, right], [], result.SharedMatches);
        Assert.Empty(restored.Matches);
        Assert.Single(restored.SharedMatches);
    }

    [Fact]
    public void Strict_original_and_mirror_names_are_separated_from_candidates_and_public_parts()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var original = TestData.Part("前叉φ10单节链环", productA);
        var mirrored = TestData.Part("镜向前叉φ10单节链环", productB) with
        {
            SourceHash = new string('4', 64),
            Geometry = original.Geometry
        };

        var match = _engine.Compare(original, mirrored);
        var result = PartLevelMatchAggregator.Aggregate([original, mirrored], [match]);

        Assert.True(match.IsMirrored);
        Assert.Equal(87.9, match.TotalScore);
        Assert.NotEqual(SimilarityLevel.HighReuse, match.Level);
        Assert.False(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
        Assert.Empty(result.Matches);
        Assert.Empty(result.SharedMatches);
        Assert.Empty(result.UniqueParts);
        var mirrorPair = Assert.Single(result.MirroredMatches);
        Assert.Equal("前叉φ10单节链环", mirrorPair.Left.DisplayName);
        Assert.Equal("镜向前叉φ10单节链环", mirrorPair.Right.DisplayName);
    }

    [Fact]
    public void Confirmed_mirror_member_does_not_duplicate_ordinary_candidates()
    {
        var original = TestData.Part("钢琴铰链1900A", Guid.NewGuid());
        var mirrored = TestData.Part("镜向钢琴铰链1900A", Guid.NewGuid());
        var other = TestData.Part("钢琴铰链1900B", Guid.NewGuid());
        var mirrorRelation = new SimilarityBreakdown
        {
            Left = original,
            Right = mirrored,
            GeometryScore = 100,
            DimensionScore = 100,
            TotalScore = 87.9,
            IsMirrored = true
        };
        var originalCandidate = new SimilarityBreakdown
        {
            Left = original,
            Right = other,
            GeometryScore = 98,
            DimensionScore = 99,
            TotalScore = 98
        };
        var duplicateMirrorCandidate = new SimilarityBreakdown
        {
            Left = mirrored,
            Right = other,
            GeometryScore = 99,
            DimensionScore = 99,
            TotalScore = 99
        };

        var result = PartLevelMatchAggregator.Aggregate(
            [original, mirrored, other],
            [mirrorRelation, originalCandidate, duplicateMirrorCandidate]);

        Assert.Single(result.MirroredMatches);
        var candidate = Assert.Single(result.Matches);
        Assert.Same(original, candidate.Left);
        Assert.Same(other, candidate.Right);
        Assert.DoesNotContain(result.SharedMatches,
            match => match.Left.Id == mirrored.Id || match.Right.Id == mirrored.Id);
        Assert.DoesNotContain(result.UniqueParts, part => part.Id == mirrored.Id);
    }

    [Fact]
    public void Mirror_named_part_never_enters_ordinary_candidates_or_unique_parts()
    {
        var orphanMirror = TestData.Part("镜向钢琴铰链1900A", Guid.NewGuid());
        var other = TestData.Part("钢琴铰链1900B", Guid.NewGuid());
        var candidate = new SimilarityBreakdown
        {
            Left = orphanMirror,
            Right = other,
            GeometryScore = 99,
            DimensionScore = 99,
            TotalScore = 99
        };

        var result = PartLevelMatchAggregator.Aggregate(
            [orphanMirror, other],
            [candidate]);

        Assert.Empty(result.Matches);
        Assert.Empty(result.MirroredMatches);
        Assert.DoesNotContain(result.UniqueParts, part => part.Id == orphanMirror.Id);
        Assert.Contains(result.UniqueParts, part => part.Id == other.Id);
    }

    [Fact]
    public void Mirror_marker_synonyms_on_both_sides_are_treated_as_the_same_mirrored_part()
    {
        var left = TestData.Part("镜向侧柜边条", Guid.NewGuid());
        var right = TestData.Part("镜像侧柜边条", Guid.NewGuid()) with
        {
            SourceHash = new string('2', 64),
            Geometry = left.Geometry
        };

        var match = _engine.Compare(left, right);
        var result = PartLevelMatchAggregator.Aggregate([left, right], [match]);

        Assert.False(match.IsMirrored);
        Assert.True(MirrorPartClassifier.AreEquivalentPublicPartNames(left, right));
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
        Assert.Empty(result.Matches);
        Assert.Empty(result.MirroredMatches);
        Assert.Single(result.SharedMatches);
    }

    [Fact]
    public void Identical_mirror_members_remain_public_parts_even_when_an_original_exists()
    {
        var original = TestData.Part("侧柜边条", Guid.NewGuid());
        var leftMirror = TestData.Part("镜向侧柜边条", Guid.NewGuid()) with
        {
            SourceHash = new string('5', 64),
            Geometry = original.Geometry
        };
        var rightMirror = TestData.Part("镜像侧柜边条", Guid.NewGuid()) with
        {
            SourceHash = new string('6', 64),
            Geometry = original.Geometry
        };
        var mirrorRelation = _engine.Compare(original, leftMirror);
        var sameMirrorRelation = _engine.Compare(leftMirror, rightMirror);

        var result = PartLevelMatchAggregator.Aggregate(
            [original, leftMirror, rightMirror],
            [mirrorRelation, sameMirrorRelation]);

        Assert.Single(result.MirroredMatches);
        var publicPart = Assert.Single(result.SharedMatches);
        Assert.Equal(leftMirror.Id, publicPart.Left.Id);
        Assert.Equal(rightMirror.Id, publicPart.Right.Id);
        Assert.Empty(result.Matches);
    }

    [Fact]
    public void Repeated_or_misplaced_mirror_markers_still_identify_original_to_mirror_pair()
    {
        var noisyMirror = TestData.Part("镜向侧柜边条镜像", Guid.NewGuid());
        var original = TestData.Part("侧柜边条", Guid.NewGuid()) with
        {
            SourceHash = new string('1', 64),
            Geometry = noisyMirror.Geometry
        };

        var match = _engine.Compare(noisyMirror, original);
        var result = PartLevelMatchAggregator.Aggregate([noisyMirror, original], [match]);

        Assert.True(match.IsMirrored);
        Assert.Equal(87.9, match.TotalScore);
        Assert.Empty(result.Matches);
        Assert.Empty(result.SharedMatches);
        var pair = Assert.Single(result.MirroredMatches);
        Assert.Equal("侧柜边条", pair.Left.DisplayName);
        Assert.Equal("镜向侧柜边条镜像", pair.Right.DisplayName);
    }

    [Theory]
    [InlineData("镜向零件", "镜像零件")]
    [InlineData("镜向零件A", "零件B")]
    [InlineData("镜像", "零件")]
    public void Mirror_name_rule_requires_exactly_one_marker_and_an_exact_remaining_name(
        string leftName,
        string rightName)
    {
        var left = TestData.Part(leftName, Guid.NewGuid());
        var right = TestData.Part(rightName, Guid.NewGuid());

        Assert.False(MirrorPartClassifier.IsNameMirrorPair(left, right));
    }

    [Fact]
    public void Public_candidate_with_different_names_requires_refined_point_evidence()
    {
        var left = TestData.Part("BASHOU", Guid.NewGuid());
        var right = TestData.Part("bashou", Guid.NewGuid()) with
        {
            SourceHash = new string('E', 64)
        };
        var perfect = _engine.Compare(left, right);
        Assert.Equal(100d, perfect.TotalScore);
        Assert.False(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(perfect));

        var refined = perfect with { PointSampleLimitUsed = 1024 };
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(refined));

        var result = PartLevelMatchAggregator.Aggregate([left, right], [refined]);
        Assert.Empty(result.Matches);
        Assert.Single(result.SharedMatches);
    }

    [Fact]
    public void Public_candidate_name_ignores_only_outer_whitespace()
    {
        var left = TestData.Part("制动灯LTL2153R ", Guid.NewGuid());
        var right = TestData.Part("制动灯LTL2153R", Guid.NewGuid()) with
        {
            SourceHash = new string('D', 64)
        };
        var perfect = _engine.Compare(left, right);

        Assert.Equal(100d, perfect.TotalScore);
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(perfect));

        var result = PartLevelMatchAggregator.Aggregate([left, right], [perfect]);
        Assert.Empty(result.Matches);
        Assert.Single(result.SharedMatches);

        var internalWhitespace = TestData.Part("制动灯 LTL2153R", Guid.NewGuid());
        Assert.False(MirrorPartClassifier.AreEquivalentPublicPartNames(internalWhitespace, right));
    }

    [Fact]
    public void Public_candidate_accepts_point_cloud_score_above_ninety_when_required_geometry_matches()
    {
        var left = TestData.Part("同名件", Guid.NewGuid());
        var movedPoints = left.Geometry.PointCloud
            .Select((point, index) => index == 9
                ? point with { X = point.X + 0.002 }
                : point)
            .ToArray();
        var right = TestData.Part("同名件", Guid.NewGuid()) with
        {
            SourceHash = new string('9', 64),
            Geometry = left.Geometry with { PointCloud = movedPoints }
        };

        var match = _engine.Compare(left, right);

        Assert.InRange(match.GeometryScore, 90.1, 99.9);
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
    }

    [Fact]
    public void Same_name_and_all_three_scores_at_least_ninety_eight_override_topology_difference()
    {
        var left = TestData.Part("同名件", Guid.NewGuid());
        var right = TestData.Part("同名件", Guid.NewGuid()) with
        {
            SourceHash = new string('8', 64),
            Geometry = left.Geometry with
            {
                Topology = left.Geometry.Topology with { FaceCount = left.Geometry.Topology.FaceCount + 1 }
            }
        };

        var match = _engine.Compare(left, right);
        var explanation = _engine.ExplainScores(left, right);

        Assert.Equal(99.9, explanation.Categories[0].Factors[1].Score);
        Assert.True(match.TotalScore >= 98d);
        Assert.True(match.GeometryScore >= 98d);
        Assert.True(match.DimensionScore >= 98d);
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
        var publicCandidate = Assert.Single(
            PartLevelMatchAggregator.Aggregate([left, right], [match]).SharedMatches);
        Assert.Contains("同名三项98分规则", string.Join("；", publicCandidate.Reasons));
    }

    [Fact]
    public void Same_name_three_score_rule_includes_exactly_ninety_eight()
    {
        var left = TestData.Part("临界同名件", Guid.NewGuid());
        var right = TestData.Part("临界同名件", Guid.NewGuid()) with
        {
            SourceHash = new string('A', 64),
            Geometry = left.Geometry with
            {
                Topology = left.Geometry.Topology with { FaceCount = left.Geometry.Topology.FaceCount + 1 }
            }
        };
        var atThreshold = new SimilarityBreakdown
        {
            Left = left,
            Right = right,
            GeometryScore = 98d,
            DimensionScore = 98d,
            TotalScore = 98d
        };

        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(atThreshold));
    }

    [Theory]
    [InlineData(97.9, 98, 98)]
    [InlineData(98, 97.9, 98)]
    [InlineData(98, 98, 97.9)]
    public void Same_name_three_score_rule_rejects_when_any_score_is_below_ninety_eight(
        double total,
        double geometry,
        double dimension)
    {
        var left = TestData.Part("尺寸临界同名件", Guid.NewGuid());
        var right = TestData.Part("尺寸临界同名件", Guid.NewGuid()) with
        {
            SourceHash = new string('B', 64),
            Geometry = left.Geometry with
            {
                Topology = left.Geometry.Topology with { FaceCount = left.Geometry.Topology.FaceCount + 1 }
            }
        };
        var match = new SimilarityBreakdown
        {
            Left = left,
            Right = right,
            GeometryScore = geometry,
            DimensionScore = dimension,
            TotalScore = total
        };

        Assert.False(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
    }

    [Fact]
    public void Candidate_score_bands_use_exact_boundaries_and_partition_all_displayed_candidates()
    {
        var left = TestData.Part("区间A", Guid.NewGuid());
        var right = TestData.Part("区间B", Guid.NewGuid());
        var matches = new[] { 100d, 90d, 89.9d, 80d, 79.9d, 70d, 69.9d }
            .Select(score => new SimilarityBreakdown
            {
                Left = left,
                Right = right,
                TotalScore = score
            })
            .ToArray();

        var bands = PartLevelMatchAggregator.CountCandidateScoreBands(matches);

        Assert.Equal(2, bands.NinetyPlus);
        Assert.Equal(2, bands.EightyToNinety);
        Assert.Equal(2, bands.SeventyToEighty);
        Assert.Equal(6, bands.Total);
        Assert.Equal(matches.Count(match => match.TotalScore >= 70d), bands.Total);
    }

    [Theory]
    [InlineData("volume")]
    [InlineData("area")]
    public void Public_candidate_accepts_volume_or_area_difference_below_two_decimal_unit_tolerance(string field)
    {
        var left = TestData.Part("同名件", Guid.NewGuid());
        var geometry = field switch
        {
            "volume" => left.Geometry with
            {
                VolumeCubicMeters = left.Geometry.VolumeCubicMeters + 0.0099 / 1_000_000d
            },
            _ => left.Geometry with
            {
                SurfaceAreaSquareMeters = left.Geometry.SurfaceAreaSquareMeters + 0.0099 / 10_000d
            }
        };
        var right = TestData.Part("同名件", Guid.NewGuid()) with
        {
            SourceHash = new string('7', 64),
            Geometry = geometry
        };

        var match = _engine.Compare(left, right);

        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
    }

    [Fact]
    public void Public_candidate_accepts_the_reported_small_volume_and_area_differences()
    {
        var leftBase = TestData.Part("镜向爬梯固定板2", Guid.NewGuid());
        var left = leftBase with
        {
            Geometry = leftBase.Geometry with
            {
                VolumeCubicMeters = 16.923833 / 1_000_000d,
                SurfaceAreaSquareMeters = 84.083683 / 10_000d
            }
        };
        var right = TestData.Part("镜向爬梯固定板2", Guid.NewGuid()) with
        {
            SourceHash = new string('0', 64),
            Geometry = left.Geometry with
            {
                VolumeCubicMeters = 16.925974 / 1_000_000d,
                SurfaceAreaSquareMeters = 84.087964 / 10_000d
            }
        };

        var match = _engine.Compare(left, right);

        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
        Assert.Single(PartLevelMatchAggregator.Aggregate([left, right], [match]).SharedMatches);
    }

    [Theory]
    [InlineData("volume")]
    [InlineData("area")]
    public void Strict_public_rule_rejects_volume_or_area_difference_above_two_decimal_unit_tolerance(string field)
    {
        var left = TestData.Part("同名件", Guid.NewGuid());
        var geometry = field switch
        {
            "volume" => left.Geometry with
            {
                VolumeCubicMeters = left.Geometry.VolumeCubicMeters + 0.0101 / 1_000_000d
            },
            _ => left.Geometry with
            {
                SurfaceAreaSquareMeters = left.Geometry.SurfaceAreaSquareMeters + 0.0101 / 10_000d
            }
        };
        var right = TestData.Part("不同名件", Guid.NewGuid()) with
        {
            SourceHash = new string('6', 64),
            Geometry = geometry
        };

        var match = _engine.Compare(left, right) with { PointSampleLimitUsed = 1024 };

        Assert.False(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
    }

    [Fact]
    public void Manufacturing_and_material_do_not_block_the_confirmed_public_candidate_rule()
    {
        var left = TestData.Part("同名件", Guid.NewGuid(), material: "SUS304");
        var right = TestData.Part("同名件", Guid.NewGuid(), material: "5052铝") with
        {
            SourceHash = new string('5', 64),
            Geometry = left.Geometry,
            Manufacturing = left.Manufacturing with { Kind = ManufacturingKind.SheetMetal }
        };

        var match = _engine.Compare(left, right);

        Assert.True(match.HasMaterialConflict);
        Assert.NotEqual(100d, match.ManufacturingScore);
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
    }

    [Fact]
    public void Confirmed_same_file_public_parts_are_sorted_before_inferred_candidates()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var confirmedLeft = TestData.Part("Z-confirmed", productA);
        var confirmedRight = TestData.Part("Z-confirmed-copy", productB) with
        {
            SourceHash = confirmedLeft.SourceHash
        };
        var inferredLeft = TestData.Part("A-inferred", productA);
        var inferredRight = TestData.Part("A-inferred", productB) with
        {
            SourceHash = new string('C', 64)
        };
        var confirmed = _engine.Compare(confirmedLeft, confirmedRight);
        var inferred = _engine.Compare(inferredLeft, inferredRight);

        var result = PartLevelMatchAggregator.Aggregate(
            [confirmedLeft, confirmedRight, inferredLeft, inferredRight],
            [inferred],
            [confirmed]);

        Assert.Equal(2, result.SharedMatches.Count);
        Assert.True(PartLevelMatchAggregator.IsSamePhysicalFile(
            result.SharedMatches[0].Left,
            result.SharedMatches[0].Right));
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(result.SharedMatches[1]));
    }

    [Fact]
    public void Configuration_pairs_are_aggregated_to_one_source_part_pair()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var leftDefault = TestData.Part("Left", productA);
        var leftLong = leftDefault with { Id = Guid.NewGuid(), ConfigurationName = "Long" };
        var rightDefault = TestData.Part("Right", productB);
        var rightLong = rightDefault with { Id = Guid.NewGuid(), ConfigurationName = "Long" };
        var variants = new[] { leftDefault, leftLong, rightDefault, rightLong };
        var raw = new[]
        {
            _engine.Compare(leftDefault, rightDefault),
            _engine.Compare(leftDefault, rightLong),
            _engine.Compare(leftLong, rightDefault),
            _engine.Compare(leftLong, rightLong)
        };

        var result = PartLevelMatchAggregator.Aggregate(variants, raw);

        var match = Assert.Single(result.Matches);
        Assert.Contains("4 个配置组合", string.Join("；", match.Reasons));
    }

    [Fact]
    public void Ordinary_candidates_below_seventy_are_hidden_and_their_parts_become_unique()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var scores = new[] { 69.9, 70d, 79.9, 80d, 89.9, 90d };
        var variants = new List<PartVariant>();
        var matches = new List<SimilarityBreakdown>();
        for (var index = 0; index < scores.Length; index++)
        {
            var left = TestData.Part($"A-{index}", productA);
            var right = TestData.Part($"B-{index}", productB) with
            {
                SourceHash = new string((char)('A' + index), 64)
            };
            variants.Add(left);
            variants.Add(right);
            matches.Add(_engine.Compare(left, right) with { TotalScore = scores[index] });
        }

        var result = PartLevelMatchAggregator.Aggregate(variants, matches);

        Assert.Equal(5, result.Matches.Count);
        Assert.DoesNotContain(result.Matches, match => match.TotalScore < 70d);
        Assert.Contains(result.Matches, match => match.TotalScore == 70d);
        Assert.Equal(2, result.UniqueParts.Count);
        Assert.All(result.UniqueParts, part =>
            Assert.True(part.DisplayName is "A-0" or "B-0"));
    }

    [Fact]
    public void Repeated_scoring_is_deterministic()
    {
        var left = TestData.Part("A", Guid.NewGuid());
        var right = TestData.Part("B", Guid.NewGuid(), scale: 1.02);

        var first = _engine.Compare(left, right);
        var second = _engine.Compare(left, right);

        Assert.Equal(first.TotalScore, second.TotalScore);
        Assert.Equal(first.GeometryScore, second.GeometryScore);
        Assert.Equal(first.Level, second.Level);
    }

    [Fact]
    public void Small_dataset_uses_one_hundred_candidate_limit_and_keeps_all_available_pairs()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var variants = Enumerable.Range(1, 3).Select(x => TestData.Part($"A{x}", productA, 1 + x * 0.01))
            .Concat(Enumerable.Range(1, 4).Select(x => TestData.Part($"B{x}", productB, 1 + x * 0.02)))
            .ToArray();
        var options = new SimilarityOptions
        {
            CandidateLimitPerPart = 1,
            SmallDatasetCandidateLimitPerPart = 100,
            SmallDatasetPairThreshold = 5_000,
            LargeDatasetPairThreshold = 100
        };

        var matches = new SimilarityEngine().FindMatches(variants, options);

        Assert.Equal(12, matches.Count);
        Assert.All(matches, match => Assert.NotEqual(match.Left.ProductId, match.Right.ProductId));
    }

    [Fact]
    public void Dynamic_recall_defaults_to_fifty_and_large_mode_uses_point_descriptor()
    {
        var defaults = new SimilarityOptions();
        Assert.Equal(50, defaults.CandidateLimitPerPart);
        Assert.Equal(100, defaults.SmallDatasetCandidateLimitPerPart);
        Assert.Equal("1.14.0", defaults.AlgorithmVersion);

        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        PartVariant[] variants =
        [
            TestData.Part("A1", productA), TestData.Part("A2", productA, 1.05),
            TestData.Part("B1", productB), TestData.Part("B2", productB, 1.08)
        ];
        var updates = new List<ProgressUpdate>();
        var options = defaults with
        {
            SmallDatasetPairThreshold = 0,
            LargeDatasetPairThreshold = 0
        };

        _ = new SimilarityEngine().FindMatches(
            variants, options, new InlineProgress<ProgressUpdate>(updates.Add));

        Assert.Contains(updates, update =>
            update.Stage == "recall" && update.Message.Contains("轻量点云描述符", StringComparison.Ordinal));
    }

    [Fact]
    public void Refined_scoring_records_the_512_score_and_uses_the_1024_point_limit()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var points = Enumerable.Range(0, 2048)
            .Select(index => new Point3D(
                Math.Sin(index * 0.017) * 0.4 + index * 0.0001,
                Math.Cos(index * 0.013) * 0.3,
                Math.Sin(index * 0.007) * 0.2))
            .ToArray();
        var leftBase = TestData.Part("RefineA", productA);
        var rightBase = TestData.Part("RefineB", productB);
        var left = leftBase with { Geometry = leftBase.Geometry with { PointCloud = points } };
        var right = rightBase with
        {
            Geometry = rightBase.Geometry with { PointCloud = points.Reverse().ToArray() }
        };
        var options = new SimilarityOptions { PointSampleLimit = 512, RefinedPointSampleLimit = 1024 };
        var initial = _engine.Compare(left, right, options);

        var refined = Assert.Single(_engine.RefineMatches([initial], options));

        Assert.Equal(initial.PointCloudScore, refined.InitialPointCloudScore);
        Assert.NotNull(refined.PointCloudScore);
        Assert.Equal(1024, refined.PointSampleLimitUsed);
        Assert.Contains("1024点", string.Join("；", refined.Reasons));
    }

    [Fact]
    public void Assembly_context_is_reference_only_and_does_not_change_score_or_coverage()
    {
        var leftBase = TestData.Part("A", Guid.NewGuid());
        var rightBase = TestData.Part("B", Guid.NewGuid());
        var withoutContext = _engine.Compare(
            leftBase with { AssemblyContext = new AssemblyContext() },
            rightBase with { AssemblyContext = new AssemblyContext() });
        var withContext = _engine.Compare(leftBase, rightBase);

        Assert.Equal(100, withoutContext.EvidenceCoverage);
        Assert.Equal(100, withContext.EvidenceCoverage);
        Assert.Equal(withoutContext.TotalScore, withContext.TotalScore);
        Assert.Null(withContext.DrawingScore);
        Assert.False(withContext.HasDrawingConflict);
    }

    [Fact]
    public void Perfect_part_body_with_different_assembly_usage_is_a_public_candidate()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        var left = TestData.Part("管1", productA) with
        {
            AssemblyContext = new AssemblyContext
            {
                OccurrenceCount = 2, MateCount = 4, ParentAssemblyCount = 2
            }
        };
        var right = TestData.Part("管1", productB) with
        {
            SourceHash = new string('B', 64),
            AssemblyContext = new AssemblyContext
            {
                OccurrenceCount = 4, MateCount = 4, ParentAssemblyCount = 3
            }
        };

        var match = _engine.Compare(left, right);

        Assert.NotEqual(100d, match.AssemblyContextScore);
        Assert.Equal(100d, match.TotalScore);
        Assert.Equal(100d, match.EvidenceCoverage);
        Assert.True(PartLevelMatchAggregator.IsHighConfidencePublicCandidate(match));
        var aggregated = PartLevelMatchAggregator.Aggregate([left, right], [match]);
        Assert.Empty(aggregated.Matches);
        Assert.Single(aggregated.SharedMatches);
    }

    [Fact]
    public void Parallel_precomputation_preserves_every_score_and_level()
    {
        var productA = Guid.NewGuid();
        var productB = Guid.NewGuid();
        PartVariant[] variants =
        [
            TestData.Part("A", productA, 1.00), TestData.Part("B", productA, 1.03),
            TestData.Part("C", productA, 1.08), TestData.Part("D", productA, 1.12),
            TestData.Part("E", productB, 1.01), TestData.Part("F", productB, 1.04),
            TestData.Part("G", productB, 1.09), TestData.Part("H", productB, 1.15)
        ];
        var sequential = new SimilarityEngine().FindMatches(variants,
            new SimilarityOptions { MaxDegreeOfParallelism = 1 });
        var parallel = new SimilarityEngine().FindMatches(variants,
            new SimilarityOptions { MaxDegreeOfParallelism = 4 });

        Assert.Equal(sequential.Count, parallel.Count);
        for (var index = 0; index < sequential.Count; index++)
        {
            Assert.Equal(sequential[index].TotalScore, parallel[index].TotalScore);
            Assert.Equal(sequential[index].GeometryScore, parallel[index].GeometryScore);
            Assert.Equal(sequential[index].DimensionScore, parallel[index].DimensionScore);
            Assert.Equal(sequential[index].Level, parallel[index].Level);
        }
        foreach (var match in parallel.Take(8))
        {
            var direct = _engine.Compare(match.Left, match.Right);
            Assert.Equal(direct.TotalScore, match.TotalScore);
            Assert.Equal(direct.GeometryScore, match.GeometryScore);
            Assert.Equal(direct.IsMirrored, match.IsMirrored);
        }
    }

    [Fact]
    public void Deterministic_pair_cache_reuses_all_scores_without_changing_results()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-score-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "scores.db");
        try
        {
            var productA = Guid.NewGuid();
            var productB = Guid.NewGuid();
            PartVariant[] variants =
            [
                TestData.Part("A", productA), TestData.Part("B", productA, 1.05),
                TestData.Part("C", productB, 1.01), TestData.Part("D", productB, 1.08)
            ];
            var options = new SimilarityOptions
            {
                ComparisonCachePath = database,
                MaxDegreeOfParallelism = 2
            };
            var firstEngine = new SimilarityEngine();
            var first = firstEngine.FindMatches(variants, options);
            var secondEngine = new SimilarityEngine();
            var second = secondEngine.FindMatches(variants, options);

            Assert.Equal(first.Count, firstEngine.LastCacheMissCount);
            Assert.Equal(0, firstEngine.LastCacheHitCount);
            Assert.Equal(second.Count, secondEngine.LastCacheHitCount);
            Assert.Equal(0, secondEngine.LastCacheMissCount);
            Assert.Equal(first.Select(x => x.TotalScore), second.Select(x => x.TotalScore));
            Assert.Equal(first.Select(x => x.Level), second.Select(x => x.Level));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}

internal static class TestData
{
    public static PartVariant Part(
        string name,
        Guid productId,
        double scale = 1,
        string? material = "SUS304")
    {
        var points = new[]
        {
            new Point3D(0, 0, 0), new Point3D(2, 0, 0), new Point3D(2, 1, 0), new Point3D(0, 1, 0),
            new Point3D(0, 0, .5), new Point3D(2, 0, .5), new Point3D(2, 1, .5), new Point3D(0, 1, .5),
            new Point3D(.4, .2, .5), new Point3D(1.7, .8, .5)
        }.Select(p => new Point3D(p.X * scale, p.Y * scale, p.Z * scale)).ToArray();
        return new PartVariant
        {
            ProductId = productId,
            ProductName = $"Product-{productId:N}"[..16],
            SourcePath = $@"C:\private\{name}.SLDPRT",
            SourceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(name))),
            DisplayName = name,
            ConfigurationName = "Default",
            MaterialName = material,
            Geometry = new GeometryFeatures
            {
                BoundingBox = new BoundingBox3D(0, 0, 0, 2 * scale, 1 * scale, .5 * scale),
                VolumeCubicMeters = scale * scale * scale,
                SurfaceAreaSquareMeters = 7 * scale * scale,
                SolidBodyCount = 1,
                PointCloud = points,
                Topology = new TopologyFeatures
                {
                    FaceCount = 10, EdgeCount = 24, VertexCount = 16,
                    PlanarFaceCount = 8, CylindricalFaceCount = 2,
                    HoleRadiiMeters = [.005 * scale, .005 * scale]
                }
            },
            Manufacturing = new ManufacturingFeatures
            {
                Kind = ManufacturingKind.Machined,
                FeatureTypeCounts = new Dictionary<string, int> { ["Boss"] = 2, ["Cut"] = 2 }
            },
            Drawing = new DrawingEvidence
            {
                DrawingPath = $@"C:\private\{name}.SLDDRW",
                DimensionCount = 8, GeometricToleranceCount = 1,
                ToleranceValuesMeters = [.0001]
            },
            AssemblyContext = new AssemblyContext { OccurrenceCount = 1, MateCount = 3, ParentAssemblyCount = 1 }
        };
    }
}
