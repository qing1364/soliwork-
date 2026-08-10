using System.Text.Json.Serialization;

namespace PartReuse.Core;

public enum CadDocumentType { Part, Assembly, Drawing, Unknown }
public enum ManufacturingKind { Unknown, Machined, SheetMetal }
public enum ConfigurationRole { Design, FlatPattern, Preview }
public enum SimilarityLevel { HighReuse, AdaptationReuse, ProcessReference, Unique }
public enum IssueSeverity { Information, Warning, Error }
public enum EvidenceValueStatus { Available, NotAssigned, ExtractionFailed, NotApplicable }

public sealed record ProductFolder(Guid Id, string Name, string RootPath)
{
    public static ProductFolder Create(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var hash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        var id = new Guid(hash.AsSpan(0, 16));
        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar));
        return new ProductFolder(id, string.IsNullOrWhiteSpace(name) ? fullPath : name, fullPath);
    }
}

public readonly record struct Point3D(double X, double Y, double Z);

public sealed record HoleSignature
{
    public double RadiusMeters { get; init; }
    public double DepthMeters { get; init; }
    public Point3D AxisPoint { get; init; }
    public Point3D AxisDirection { get; init; }
}

public sealed record BoundingBox3D(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)
{
    public static BoundingBox3D Empty { get; } = new(0, 0, 0, 0, 0, 0);
    public double LengthX => Math.Abs(MaxX - MinX);
    public double LengthY => Math.Abs(MaxY - MinY);
    public double LengthZ => Math.Abs(MaxZ - MinZ);
    public double Diagonal => Math.Sqrt(LengthX * LengthX + LengthY * LengthY + LengthZ * LengthZ);
    public double[] SortedDimensions => new[] { LengthX, LengthY, LengthZ }.Order().ToArray();
}

public sealed record TopologyFeatures
{
    public int FaceCount { get; init; }
    public int EdgeCount { get; init; }
    public int VertexCount { get; init; }
    public int PlanarFaceCount { get; init; }
    public int CylindricalFaceCount { get; init; }
    public int ConicalFaceCount { get; init; }
    public int SphericalFaceCount { get; init; }
    public int ToroidalFaceCount { get; init; }
    public IReadOnlyList<double> HoleRadiiMeters { get; init; } = [];
    public IReadOnlyList<HoleSignature> HoleSignatures { get; init; } = [];
}

public sealed record GeometryFeatures
{
    public BoundingBox3D BoundingBox { get; init; } = BoundingBox3D.Empty;
    public double VolumeCubicMeters { get; init; }
    public double SurfaceAreaSquareMeters { get; init; }
    public double MassKilograms { get; init; }
    public Point3D CenterOfMass { get; init; }
    public IReadOnlyList<double> PrincipalMoments { get; init; } = [];
    public int SolidBodyCount { get; init; }
    public TopologyFeatures Topology { get; init; } = new();
    public IReadOnlyList<Point3D> PointCloud { get; init; } = [];
}

public sealed record ManufacturingFeatures
{
    public ManufacturingKind Kind { get; init; }
    public double? SheetThicknessMeters { get; init; }
    public int BendCount { get; init; }
    public IReadOnlyList<double> BendRadiiMeters { get; init; } = [];
    public IReadOnlyList<double> BendAnglesDegrees { get; init; } = [];
    public BoundingBox3D? FlatPatternBoundingBox { get; init; }
    public IReadOnlyDictionary<string, int> FeatureTypeCounts { get; init; } = new Dictionary<string, int>();
    public IReadOnlyList<string> ProcessTags { get; init; } = [];
}

public sealed record DrawingDimensionEvidence
{
    public string Name { get; init; } = "";
    public string Type { get; init; } = "";
    public string Source { get; init; } = "";
    public string ToleranceType { get; init; } = "";
    public string? HoleFit { get; init; }
    public string? ShaftFit { get; init; }
    public double SystemValue { get; init; }
    public double? LowerTolerance { get; init; }
    public double? UpperTolerance { get; init; }
}

public sealed record DrawingEvidence
{
    public string? DrawingPath { get; init; }
    public int DimensionCount { get; init; }
    public int GeometricToleranceCount { get; init; }
    public int SurfaceFinishCount { get; init; }
    public int NoteCount { get; init; }
    public int TableCount { get; init; }
    public int BomRowCount { get; init; }
    public IReadOnlyList<DrawingDimensionEvidence> Dimensions { get; init; } = [];
    public IReadOnlyList<double> ToleranceValuesMeters { get; init; } = [];
    public IReadOnlyList<string> ConstraintTags { get; init; } = [];
    public IReadOnlyList<string> NoteTexts { get; init; } = [];
    public IReadOnlyList<string> GeometricToleranceTexts { get; init; } = [];
    public IReadOnlyList<string> SurfaceFinishTexts { get; init; } = [];
    public IReadOnlyList<string> TableTexts { get; init; } = [];
    public IReadOnlyList<string> GeneralToleranceTexts { get; init; } = [];
    public IReadOnlyList<string> MaterialMentions { get; init; } = [];
    public IReadOnlyList<string> SheetNames { get; init; } = [];
    public IReadOnlyList<string> DrawingPaths { get; init; } = [];
    public int PdfPageCount { get; init; }
    public int PdfTextCharacterCount { get; init; }
    public bool PdfOcrRequired { get; init; }
    public IReadOnlyList<string> PdfDimensionCandidates { get; init; } = [];
    public bool IsAvailable => DrawingPath is not null;
    [JsonIgnore]
    public bool HasScorableEvidence => DimensionCount > 0 || GeometricToleranceCount > 0 ||
        SurfaceFinishCount > 0 || TableCount > 0 || (!PdfOcrRequired && NoteCount > 0);
}

public sealed record AssemblyContext
{
    public int OccurrenceCount { get; init; }
    public int MateCount { get; init; }
    public int ParentAssemblyCount { get; init; }
    public IReadOnlyList<string> ParentAssemblyAliases { get; init; } = [];
    public IReadOnlyDictionary<string, int> MateTypeCounts { get; init; } = new Dictionary<string, int>();
    public bool IsAvailable => OccurrenceCount > 0 || ParentAssemblyCount > 0;
}

public sealed record PartVariant
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid ProductId { get; init; }
    public required string ProductName { get; init; }
    public required string SourcePath { get; init; }
    public required string SourceHash { get; init; }
    public required string DisplayName { get; init; }
    public required string ConfigurationName { get; init; }
    public ConfigurationRole ConfigurationRole { get; init; }
    public DateTimeOffset SourceLastWriteUtc { get; init; }
    public GeometryFeatures Geometry { get; init; } = new();
    public ManufacturingFeatures Manufacturing { get; init; } = new();
    public DrawingEvidence Drawing { get; init; } = new();
    public AssemblyContext AssemblyContext { get; init; } = new();
    public string? MaterialName { get; init; }
    public string? MaterialSource { get; init; }
    public EvidenceValueStatus MaterialEvidenceStatus { get; init; } = EvidenceValueStatus.NotAssigned;
    public IReadOnlyList<string> BodyMaterialNames { get; init; } = [];
    public IReadOnlyDictionary<string, string> CustomProperties { get; init; } = new Dictionary<string, string>();
    [JsonIgnore] public string VariantKey => $"{SourceHash}:{ConfigurationName}";
    [JsonIgnore] public string Alias => $"{DisplayName} [{ConfigurationName}]";
    [JsonIgnore] public bool IsComparisonEligible => ConfigurationRole == ConfigurationRole.Design;
}

public sealed record AssemblyRecord(
    Guid ProductId,
    string SourcePath,
    string ConfigurationName,
    IReadOnlyList<AssemblyComponentRecord> Components);

public sealed record AssemblyComponentRecord(
    string ReferencedPath,
    string ReferencedConfiguration,
    int OccurrenceCount,
    int MateCount,
    bool IsSuppressed,
    IReadOnlyDictionary<string, int>? MateTypeCounts = null);

public sealed record ExtractionIssue(
    IssueSeverity Severity,
    string Code,
    string Message,
    string? SourcePath = null,
    string? ConfigurationName = null,
    string? SourceAssemblyPath = null);

public sealed record ExtractionRequest(
    IReadOnlyList<ProductFolder> Products,
    string CacheDirectory,
    bool IncludeExternalReferences = false,
    IReadOnlyList<string>? SourceFiles = null,
    IReadOnlyList<AnalysisInput>? Inputs = null);

public sealed record AnalysisInput(
    ProductFolder Product,
    IReadOnlyList<string>? SourceFiles = null);

public sealed record ExtractionResult
{
    public IReadOnlyList<PartVariant> Variants { get; init; } = [];
    public IReadOnlyList<AssemblyRecord> Assemblies { get; init; } = [];
    public IReadOnlyList<ExtractionIssue> Issues { get; init; } = [];
    public IReadOnlyDictionary<string, double> PerformanceSeconds { get; init; } =
        new Dictionary<string, double>();
    public TimeSpan Elapsed { get; init; }
}

public sealed record SimilarityWeights
{
    public double Geometry { get; init; } = 0.40;
    public double Dimensions { get; init; } = 0.25;
    // Manufacturing remains extracted for engineering reference, but it no
    // longer participates in similarity ranking, coverage or classification.
    public double Manufacturing { get; init; } = 0.00;
    // Material remains visible in part details for engineering review, but
    // similarity is determined only by geometry and dimensions.
    public double Material { get; init; } = 0.00;
    // Kept so historical reports remain readable. New analyses use 3D data only.
    public double Drawing { get; init; } = 0.00;
    // Assembly usage remains available as engineering evidence, but does not
    // describe the part body's similarity and therefore is not scored.
    public double AssemblyContext { get; init; } = 0.00;
}

public sealed record SimilarityThresholds
{
    public double HighReuseTotal { get; init; } = 88;
    public double HighReuseGeometry { get; init; } = 90;
    public double HighReuseDimensions { get; init; } = 90;
    public double HighReuseCoverage { get; init; } = 80;
    public double AdaptationTotal { get; init; } = 72;
    public double AdaptationGeometry { get; init; } = 75;
    public double ReferenceGeometry { get; init; } = 60;
    public double ReferenceManufacturing { get; init; } = 75;
}

public sealed record SimilarityOptions
{
    public SimilarityWeights Weights { get; init; } = new();
    public SimilarityThresholds Thresholds { get; init; } = new();
    public int CandidateLimitPerPart { get; init; } = 50;
    public int SmallDatasetCandidateLimitPerPart { get; init; } = 100;
    public long SmallDatasetPairThreshold { get; init; } = 5_000;
    public long LargeDatasetPairThreshold { get; init; } = 100_000;
    public double LargeRecallPointDescriptorWeight { get; init; } = 0.20;
    public int PointSampleLimit { get; init; } = 512;
    public double PointRefinementThreshold { get; init; } = 90;
    public int RefinedPointSampleLimit { get; init; } = 1024;
    public int MaxDegreeOfParallelism { get; init; } = 0;
    [JsonIgnore] public string? ComparisonCachePath { get; init; }
    public string AlgorithmVersion { get; init; } = "1.14.0";
}

public sealed record SimilarityBreakdown
{
    public required PartVariant Left { get; init; }
    public required PartVariant Right { get; init; }
    public double GeometryScore { get; init; }
    public double? PointCloudScore { get; init; }
    public double? InitialPointCloudScore { get; init; }
    public int PointSampleLimitUsed { get; init; }
    public double DimensionScore { get; init; }
    public double ManufacturingScore { get; init; }
    public double? MaterialScore { get; init; }
    public double? DrawingScore { get; init; }
    public double? AssemblyContextScore { get; init; }
    public double TotalScore { get; init; }
    public double EvidenceCoverage { get; init; }
    public SimilarityLevel Level { get; init; }
    public bool IsMirrored { get; init; }
    public bool IsScaled { get; init; }
    public bool HasMaterialConflict { get; init; }
    public bool HasDrawingConflict { get; init; }
    public IReadOnlyList<string> Reasons { get; init; } = [];
    public string AlgorithmVersion { get; init; } = "1.2.0";
}

public sealed record SimilarityScoreFactor
{
    public required string Name { get; init; }
    public double? Score { get; init; }
    public double NominalWeightPercent { get; init; }
    public double EffectiveWeightPercent { get; init; }
    public required string Evidence { get; init; }
}

public sealed record SimilarityScoreCategory
{
    public required string Name { get; init; }
    public double? Score { get; init; }
    public double ConfiguredOverallWeightPercent { get; init; }
    public double EffectiveOverallWeightPercent { get; init; }
    public IReadOnlyList<SimilarityScoreFactor> Factors { get; init; } = [];
}

public sealed record SimilarityScoreExplanation
{
    public double TotalScore { get; init; }
    public double EvidenceCoverage { get; init; }
    public IReadOnlyList<SimilarityScoreCategory> Categories { get; init; } = [];
}

public sealed record ReportNarrative
{
    public string ExecutiveSummary { get; init; } = "";
    public IReadOnlyList<string> SimilarityExplanations { get; init; } = [];
    public IReadOnlyList<string> Differences { get; init; } = [];
    public IReadOnlyList<string> ProcessReuseAssessments { get; init; } = [];
    public IReadOnlyList<string> Recommendations { get; init; } = [];
    public IReadOnlyList<string> Risks { get; init; } = [];
    public string Source { get; init; } = "local-template";
    public bool UsedCloudModel { get; init; }
}

public sealed record AnalysisReport
{
    public Guid JobId { get; init; } = Guid.NewGuid();
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public IReadOnlyList<ProductFolder> Products { get; init; } = [];
    public IReadOnlyList<PartVariant> Variants { get; init; } = [];
    public IReadOnlyList<SimilarityBreakdown> Matches { get; init; } = [];
    public IReadOnlyList<SimilarityBreakdown> SharedMatches { get; init; } = [];
    public IReadOnlyList<SimilarityBreakdown> MirroredMatches { get; init; } = [];
    public IReadOnlyList<PartVariant> UniqueParts { get; init; } = [];
    public IReadOnlyList<ExtractionIssue> Issues { get; init; } = [];
    public SimilarityOptions Options { get; init; } = new();
    public ReportNarrative Narrative { get; init; } = new();
    public IReadOnlyDictionary<string, double> PerformanceSeconds { get; init; } =
        new Dictionary<string, double>();
    public TimeSpan Elapsed { get; init; }
}

public sealed record ProgressUpdate(string Stage, string Message, double Percent);

public sealed record StoredProductDataClearResult(
    int DeletedVariantCount,
    int DeletedReportCount);

public sealed record AnalysisHistorySummary(
    Guid JobId,
    DateTimeOffset CreatedAt,
    IReadOnlyList<string> ProductNames,
    int ProductCount,
    int VariantCount,
    int CandidateCount,
    int SharedPartCount,
    string AlgorithmVersion);

public sealed record AnalysisDataClearResult
{
    public int ProductCount { get; init; }
    public int SourceFileCount { get; init; }
    public int DeletedVariantCount { get; init; }
    public int DeletedReportCount { get; init; }
    public int DeletedFeatureCacheDirectoryCount { get; init; }
    public int DeletedSimilarityScoreCount { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public sealed record EngineeringChatTurn(string Role, string Content);

public sealed record EngineeringQuestionRequest(
    string Question,
    IReadOnlyList<PartVariant> Parts,
    IReadOnlyList<SimilarityBreakdown> Comparisons,
    IReadOnlyList<EngineeringChatTurn> History,
    AnalysisReport? GlobalReport = null,
    string Scope = "global");
