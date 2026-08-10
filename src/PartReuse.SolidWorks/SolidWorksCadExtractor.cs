using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using PartReuse.Core;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace PartReuse.SolidWorks;

public sealed class SolidWorksCadExtractor : ICadExtractor
{
    private const string CacheRevision = "r7-3d-only";
    private static readonly HashSet<string> SupportedExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".SLDPRT", ".SLDASM" };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public Task<ExtractionResult> ExtractAsync(
        ExtractionRequest request,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<ExtractionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.SetResult(ExtractOnSta(request, progress, cancellationToken)); }
            catch (OperationCanceledException) { completion.SetCanceled(cancellationToken); }
            catch (Exception ex) { completion.SetException(ex); }
        }) { IsBackground = true, Name = "PartReuse.SolidWorks.STA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static ExtractionResult ExtractOnSta(
        ExtractionRequest request,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var variants = new List<PartVariant>();
        var assemblies = new List<AssemblyRecord>();
        var issues = new List<ExtractionIssue>();
        var contexts = new Dictionary<ContextKey, MutableContext>(ContextKeyComparer.Instance);
        var performance = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        SldWorks? sw = null;
        try
        {
            progress?.Report(new ProgressUpdate("scan", "正在扫描产品文件夹", 0));
            List<ScannedDocument> documents = [];
            MeasureStage(performance, "扫描文件", () =>
                documents = Scan(request.Products, issues, request.SourceFiles, request.Inputs));
            if (documents.Count == 0)
                return new ExtractionResult
                {
                    Issues = issues,
                    PerformanceSeconds = performance,
                    Elapsed = stopwatch.Elapsed
                };

            SldWorks GetSolidWorks()
            {
                if (sw is not null) return sw;
                MeasureStage(performance, "启动SolidWorks", () =>
                    sw = new SldWorks { Visible = false, UserControl = false, CommandInProgress = true });
                return sw!;
            }
            var partDocs = documents.Where(x => x.Type == CadDocumentType.Part).ToList();
            var assemblyDocs = documents.Where(x => x.Type == CadDocumentType.Assembly).ToList();
            var processedParts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            MeasureStage(performance, "零件提取", () =>
                ProcessParts(GetSolidWorks, partDocs, variants, processedParts, request.CacheDirectory, issues,
                    progress, cancellationToken, 0, 60));
            MeasureStage(performance, "装配体提取", () =>
                ProcessAssemblies(GetSolidWorks, assemblyDocs, assemblies, contexts, partDocs, request.CacheDirectory,
                    request.Products, request.IncludeExternalReferences, issues, progress, cancellationToken, 60, 15));
            MeasureStage(performance, "外部引用零件", () =>
                ProcessParts(GetSolidWorks, partDocs, variants, processedParts, request.CacheDirectory, issues,
                    progress, cancellationToken, 75, 12));
            MeasureStage(performance, "展开配置关联", () => variants = EnrichFlatPatternEvidence(variants));

            variants = variants.Select(v =>
            {
                var key = new ContextKey(v.ProductId, v.SourcePath, v.ConfigurationName);
                return v with
                {
                    AssemblyContext = contexts.TryGetValue(key, out var context) ? context.ToImmutable() : v.AssemblyContext
                };
            }).ToList();
            progress?.Report(new ProgressUpdate("extract", "SolidWorks 特征提取完成", 100));
        }
        catch (COMException ex)
        {
            issues.Add(new ExtractionIssue(IssueSeverity.Error, "SW_COM_FAILURE",
                $"SolidWorks COM 调用失败：0x{ex.HResult:X8} {ex.Message}"));
        }
        finally
        {
            if (sw is not null)
            {
                try { sw.CommandInProgress = false; sw.ExitApp(); } catch { }
                Release(sw);
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        return new ExtractionResult
        {
            Variants = variants,
            Assemblies = assemblies,
            Issues = issues,
            PerformanceSeconds = performance
                .Append(new KeyValuePair<string, double>("提取总计", stopwatch.Elapsed.TotalSeconds))
                .ToDictionary(x => x.Key, x => Math.Round(x.Value, 3), StringComparer.OrdinalIgnoreCase),
            Elapsed = stopwatch.Elapsed
        };
    }

    private static void MeasureStage(
        IDictionary<string, double> performance,
        string stage,
        Action action)
    {
        var timer = Stopwatch.StartNew();
        try { action(); }
        finally
        {
            timer.Stop();
            performance.TryGetValue(stage, out var previous);
            performance[stage] = previous + timer.Elapsed.TotalSeconds;
        }
    }

    private static List<ScannedDocument> Scan(
        IReadOnlyList<ProductFolder> products,
        ICollection<ExtractionIssue> issues,
        IReadOnlyList<string>? sourceFiles = null,
        IReadOnlyList<AnalysisInput>? inputs = null)
    {
        var result = new List<ScannedDocument>();
        var sources = inputs is { Count: > 0 }
            ? inputs
            : products.Select(product => new AnalysisInput(product, sourceFiles)).ToArray();
        foreach (var input in sources)
        {
            var product = input.Product;
            if (!Directory.Exists(product.RootPath))
            {
                issues.Add(new ExtractionIssue(IssueSeverity.Error, "PRODUCT_FOLDER_MISSING", "产品文件夹不存在。", product.RootPath));
                continue;
            }
            try
            {
                var requested = input.SourceFiles is { Count: > 0 }
                    ? input.SourceFiles.Where(File.Exists)
                    : EnumerateSupportedProductFiles(product.RootPath, issues);
                foreach (var path in requested
                             .Where(path => IsSupportedSourceFile(path, issues)))
                    result.Add(new ScannedDocument(product, Path.GetFullPath(path), DetectType(path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues.Add(new ExtractionIssue(IssueSeverity.Error, "PRODUCT_SCAN_FAILED", ex.Message, product.RootPath));
            }
        }
        return result;
    }

    private static bool IsSupportedSourceFile(string path, ICollection<ExtractionIssue>? issues)
    {
        var extension = Path.GetExtension(path);
        if (!SupportedExtensions.Contains(extension)) return false;
        if (Path.GetFileName(path).StartsWith("~$", StringComparison.OrdinalIgnoreCase))
        {
            issues?.Add(new ExtractionIssue(IssueSeverity.Information, "TEMPORARY_CAD_FILE_SKIPPED",
                "已跳过 SolidWorks 临时锁定文件。", path));
            return false;
        }
        try
        {
            if (new FileInfo(path).Length > 0) return true;
            issues?.Add(new ExtractionIssue(IssueSeverity.Warning, "EMPTY_CAD_FILE_SKIPPED",
                "文件大小为零，无法包含有效 CAD 数据，已跳过。", path));
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issues?.Add(new ExtractionIssue(IssueSeverity.Warning, "CAD_FILE_STATUS_FAILED",
                $"无法读取文件状态，已跳过：{ex.Message}", path));
            return false;
        }
    }

    internal static IReadOnlyList<string> EnumerateSupportedProductFiles(
        string rootPath,
        ICollection<ExtractionIssue>? issues = null)
    {
        var root = Path.GetFullPath(rootPath);
        var pending = new Stack<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Push(root);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!visited.Add(current)) continue;

            string[] currentFiles;
            try
            {
                currentFiles = Directory.GetFiles(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues?.Add(new ExtractionIssue(IssueSeverity.Warning, "PRODUCT_SUBFOLDER_SKIPPED",
                    $"子文件夹无法读取，已跳过；其他目录将继续扫描：{ex.Message}", current));
                continue;
            }

            foreach (var file in currentFiles)
            {
                if (IsSupportedSourceFile(file, issues))
                    files.Add(Path.GetFullPath(file));
            }

            string[] subdirectories;
            try
            {
                subdirectories = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                issues?.Add(new ExtractionIssue(IssueSeverity.Warning, "PRODUCT_SUBFOLDER_ENUM_FAILED",
                    $"无法列出下一层子文件夹；当前目录中的文件已读取：{ex.Message}", current));
                continue;
            }

            foreach (var directory in subdirectories.OrderByDescending(x => x, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    {
                        issues?.Add(new ExtractionIssue(IssueSeverity.Information, "PRODUCT_REPARSE_FOLDER_SKIPPED",
                            "检测到链接/重解析目录，为避免循环扫描已跳过。", directory));
                        continue;
                    }
                    pending.Push(Path.GetFullPath(directory));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    issues?.Add(new ExtractionIssue(IssueSeverity.Warning, "PRODUCT_SUBFOLDER_SKIPPED",
                        $"子文件夹状态无法读取，已跳过：{ex.Message}", directory));
                }
            }
        }

        return files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static void ProcessParts(
        Func<SldWorks> getSolidWorks,
        List<ScannedDocument> partDocs,
        List<PartVariant> variants,
        HashSet<string> processed,
        string cacheDirectory,
        List<ExtractionIssue> issues,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken,
        double progressStart,
        double progressSpan)
    {
        for (var i = 0; i < partDocs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = partDocs[i];
            if (!processed.Add($"{document.Product.Id:N}|{document.Path}")) continue;
            progress?.Report(new ProgressUpdate("extract", $"正在提取 {Path.GetFileName(document.Path)}",
                progressStart + progressSpan * (i + 1d) / Math.Max(1, partDocs.Count)));
            ModelDoc2? model = null;
            SldWorks? sw = null;
            try
            {
                var hash = ComputeHash(document.Path);
                if (TryLoadFeatureCache(cacheDirectory, hash, document.Product, document.Path, out var cached))
                {
                    variants.AddRange(cached);
                    continue;
                }
                sw = getSolidWorks();
                var open = OpenReadOnly(sw, document.Path, swDocumentTypes_e.swDocPART);
                model = open.Model;
                if (model is null)
                {
                    issues.Add(new ExtractionIssue(IssueSeverity.Error, "PART_OPEN_FAILED",
                        BuildOpenFailureMessage("零件", open), document.Path));
                    continue;
                }
                var configurations = ToStrings(model.GetConfigurationNames());
                if (configurations.Count == 0) configurations = ["默认"];
                var successfulConfigurations = new List<string>();
                WriteFeatureCacheManifest(cacheDirectory, hash, configurations, successfulConfigurations, false, issues, document.Path);
                foreach (var configuration in configurations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!EnsureConfigurationActive(model, configuration))
                    {
                        issues.Add(new ExtractionIssue(IssueSeverity.Warning, "CONFIG_ACTIVATE_FAILED",
                            "无法激活配置，已跳过。", document.Path, configuration));
                        continue;
                    }
                    var variant = ExtractPartVariant(model, document.Product, document.Path, hash, configuration, issues);
                    variants.Add(variant);
                    WriteFeatureCache(variant, cacheDirectory, issues);
                    successfulConfigurations.Add(configuration);
                }
                WriteFeatureCacheManifest(cacheDirectory, hash, configurations, successfulConfigurations,
                    successfulConfigurations.Count == configurations.Count, issues, document.Path);
            }
            catch (Exception ex)
            {
                issues.Add(new ExtractionIssue(IssueSeverity.Error, "PART_EXTRACT_FAILED", ex.Message, document.Path));
            }
            finally
            {
                if (model is not null)
                {
                    try { sw?.CloseDoc(model.GetTitle()); } catch { }
                    Release(model);
                }
            }
        }
    }

    private static PartVariant ExtractPartVariant(
        ModelDoc2 model,
        ProductFolder product,
        string path,
        string hash,
        string configuration,
        ICollection<ExtractionIssue> issues)
    {
        var part = (PartDoc)model;
        var bodyObjects = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[] ?? [];
        var minX = double.PositiveInfinity; var minY = double.PositiveInfinity; var minZ = double.PositiveInfinity;
        var maxX = double.NegativeInfinity; var maxY = double.NegativeInfinity; var maxZ = double.NegativeInfinity;
        var volume = 0d; var area = 0d; var mass = 0d;
        var weightedCx = 0d; var weightedCy = 0d; var weightedCz = 0d;
        var moments = new double[3];
        var points = new List<Point3D>();
        var faces = 0; var edges = 0; var vertices = 0;
        var planar = 0; var cylindrical = 0; var conical = 0; var spherical = 0; var toroidal = 0;
        var radii = new List<double>();
        var holeSignatures = new List<HoleSignature>();
        var bodyMaterials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bodyMaterialReadFailed = false;

        foreach (var bodyObject in bodyObjects)
        {
            if (bodyObject is not Body2 body) continue;
            try
            {
                var bodyMaterial = ReadBodyMaterial(body, configuration);
                if (!string.IsNullOrWhiteSpace(bodyMaterial)) bodyMaterials.Add(bodyMaterial);
            }
            catch
            {
                bodyMaterialReadFailed = true;
            }
            var box = ToDoubles(body.GetBodyBox());
            if (box.Length >= 6)
            {
                minX = Math.Min(minX, box[0]); minY = Math.Min(minY, box[1]); minZ = Math.Min(minZ, box[2]);
                maxX = Math.Max(maxX, box[3]); maxY = Math.Max(maxY, box[4]); maxZ = Math.Max(maxZ, box[5]);
            }
            var properties = ToDoubles(body.GetMassProperties(1));
            if (properties.Length >= 12)
            {
                var bodyVolume = Math.Abs(properties[3]);
                volume += bodyVolume; area += Math.Abs(properties[4]); mass += Math.Abs(properties[5]);
                weightedCx += properties[0] * bodyVolume;
                weightedCy += properties[1] * bodyVolume;
                weightedCz += properties[2] * bodyVolume;
                moments[0] += Math.Abs(properties[6]); moments[1] += Math.Abs(properties[7]); moments[2] += Math.Abs(properties[8]);
            }
            faces += body.GetFaceCount(); edges += body.GetEdgeCount(); vertices += body.GetVertexCount();
            Face2? face = body.GetFirstFace() as Face2;
            while (face is not null)
            {
                try
                {
                    dynamic surface = face.GetSurface();
                    switch ((swSurfaceTypes_e)surface.Identity())
                    {
                        case swSurfaceTypes_e.PLANE_TYPE: planar++; break;
                        case swSurfaceTypes_e.CYLINDER_TYPE:
                            cylindrical++;
                            var cylinder = ToDoubles(surface.CylinderParams);
                            if (cylinder.Length >= 7 && cylinder[6] > 1e-9 && !face.FaceInSurfaceSense())
                            {
                                var radius = Math.Abs(cylinder[6]);
                                radii.Add(radius);
                                var faceBox = ToDoubles(face.GetBox());
                                holeSignatures.Add(new HoleSignature
                                {
                                    RadiusMeters = radius,
                                    DepthMeters = EstimateAxialSpan(faceBox, cylinder[3], cylinder[4], cylinder[5]),
                                    AxisPoint = new Point3D(cylinder[0], cylinder[1], cylinder[2]),
                                    AxisDirection = NormalizeDirection(cylinder[3], cylinder[4], cylinder[5])
                                });
                            }
                            break;
                        case swSurfaceTypes_e.CONE_TYPE: conical++; break;
                        case swSurfaceTypes_e.SPHERE_TYPE: spherical++; break;
                        case swSurfaceTypes_e.TORUS_TYPE: toroidal++; break;
                    }
                    var triangles = ToDoubles(face.GetTessTriangles(true));
                    for (var p = 0; p + 8 < triangles.Length; p += 9)
                    {
                        points.Add(new Point3D(triangles[p], triangles[p + 1], triangles[p + 2]));
                        points.Add(new Point3D(triangles[p + 3], triangles[p + 4], triangles[p + 5]));
                        points.Add(new Point3D(triangles[p + 6], triangles[p + 7], triangles[p + 8]));
                    }
                    Release(surface);
                }
                catch { }
                var next = face.GetNextFace() as Face2;
                Release(face);
                face = next;
            }
            Release(body);
        }

        if (double.IsInfinity(minX)) minX = minY = minZ = maxX = maxY = maxZ = 0;
        var customProperties = ReadCustomProperties(model, configuration);
        var featureResult = ExtractFeatures(model);
        var material = ReadMaterial(part, configuration, customProperties, bodyMaterials, bodyMaterialReadFailed);
        if (bodyObjects.Length == 0)
            issues.Add(new ExtractionIssue(IssueSeverity.Warning, "NO_SOLID_BODY",
                "配置中未找到实体，几何评分证据不足。", path, configuration));

        return new PartVariant
        {
            Id = CreateVariantId(product.Id, hash, configuration),
            ProductId = product.Id,
            ProductName = product.Name,
            SourcePath = path,
            SourceHash = hash,
            DisplayName = Path.GetFileNameWithoutExtension(path),
            ConfigurationName = configuration,
            ConfigurationRole = DetectConfigurationRole(configuration),
            SourceLastWriteUtc = File.GetLastWriteTimeUtc(path),
            MaterialName = material.Name,
            MaterialSource = material.Source,
            MaterialEvidenceStatus = material.Status,
            BodyMaterialNames = bodyMaterials.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
            CustomProperties = customProperties,
            Geometry = new GeometryFeatures
            {
                BoundingBox = new BoundingBox3D(minX, minY, minZ, maxX, maxY, maxZ),
                VolumeCubicMeters = volume,
                SurfaceAreaSquareMeters = area,
                MassKilograms = mass,
                CenterOfMass = volume > 0 ? new Point3D(weightedCx / volume, weightedCy / volume, weightedCz / volume) : default,
                PrincipalMoments = moments,
                SolidBodyCount = bodyObjects.Length,
                PointCloud = DeterministicPointSample(points, 2048),
                Topology = new TopologyFeatures
                {
                    FaceCount = faces, EdgeCount = edges, VertexCount = vertices,
                    PlanarFaceCount = planar, CylindricalFaceCount = cylindrical,
                    ConicalFaceCount = conical, SphericalFaceCount = spherical, ToroidalFaceCount = toroidal,
                    HoleRadiiMeters = radii.Order().ToArray(),
                    HoleSignatures = holeSignatures
                        .OrderBy(x => x.RadiusMeters)
                        .ThenBy(x => x.DepthMeters)
                        .ToArray()
                }
            },
            Manufacturing = featureResult
        };
    }

    private static ManufacturingFeatures ExtractFeatures(ModelDoc2 model)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var bendRadii = new List<double>();
        var bendAngles = new List<double>();
        var processTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        double? thickness = null;
        var bendCount = 0;
        var kind = ManufacturingKind.Machined;
        Feature? feature = model.FirstFeature() as Feature;
        while (feature is not null)
        {
            var type = feature.GetTypeName2() ?? "Unknown";
            counts[type] = counts.GetValueOrDefault(type) + 1;
            AddProcessTags(type, processTags);
            if (type.Contains("SheetMetal", StringComparison.OrdinalIgnoreCase))
            {
                kind = ManufacturingKind.SheetMetal;
                processTags.Add("钣金");
                try
                {
                    if (feature.GetDefinition() is SheetMetalFeatureData data)
                    {
                        thickness ??= Math.Abs(data.Thickness);
                        if (data.BendRadius > 0) bendRadii.Add(Math.Abs(data.BendRadius));
                        Release(data);
                    }
                }
                catch { }
            }
            object? definition = null;
            try { definition = feature.GetDefinition(); } catch { }
            try
            {
                switch (type)
                {
                    case "EdgeFlange" when definition is EdgeFlangeFeatureData edge:
                        bendCount += Math.Max(1, edge.GetEdgeCount());
                        AddPositive(bendRadii, edge.BendRadius);
                        AddAngle(bendAngles, edge.BendAngle);
                        break;
                    case "MiterFlange" when definition is MiterFlangeFeatureData miter:
                        bendCount += Math.Max(1, miter.IGetEdgesCount());
                        AddPositive(bendRadii, miter.BendRadius);
                        break;
                    case "Hem" when definition is HemFeatureData hem:
                        bendCount++;
                        AddPositive(bendRadii, hem.Radius);
                        break;
                    case "OneBend" when definition is OneBendFeatureData oneBend:
                        bendCount++;
                        AddPositive(bendRadii, oneBend.BendRadius);
                        AddAngle(bendAngles, oneBend.BendAngle);
                        break;
                    case "SketchedBend" when definition is SketchedBendFeatureData sketched:
                        bendCount++;
                        AddPositive(bendRadii, sketched.BendRadius);
                        AddAngle(bendAngles, sketched.BendAngle);
                        break;
                    case "Jog" when definition is JogFeatureData jog:
                        bendCount += 2;
                        AddPositive(bendRadii, jog.BendRadius);
                        AddAngle(bendAngles, jog.JogAngle);
                        break;
                    case "Fold":
                    case "Folds":
                        bendCount += Math.Max(1, counts[type]);
                        break;
                }
            }
            catch { }
            Release(definition);
            var next = feature.GetNextFeature() as Feature;
            Release(feature);
            feature = next;
        }
        return new ManufacturingFeatures
        {
            Kind = kind,
            SheetThicknessMeters = thickness,
            BendCount = bendCount,
            BendRadiiMeters = bendRadii.Distinct().Order().ToArray(),
            BendAnglesDegrees = bendAngles.Order().ToArray(),
            FeatureTypeCounts = counts,
            ProcessTags = processTags.Order().ToArray()
        };
    }

    private static void AddProcessTags(string featureType, ISet<string> tags)
    {
        if (featureType.Contains("Cut", StringComparison.OrdinalIgnoreCase) ||
            featureType.Contains("Hole", StringComparison.OrdinalIgnoreCase)) tags.Add("切割/孔加工");
        if (featureType.Contains("Flange", StringComparison.OrdinalIgnoreCase) ||
            featureType.Contains("Bend", StringComparison.OrdinalIgnoreCase) ||
            featureType.Equals("Fold", StringComparison.OrdinalIgnoreCase)) tags.Add("折弯/翻边");
        if (featureType.Contains("Hem", StringComparison.OrdinalIgnoreCase)) tags.Add("压边");
        if (featureType.Contains("Pattern", StringComparison.OrdinalIgnoreCase)) tags.Add("阵列");
        if (featureType.Contains("Fillet", StringComparison.OrdinalIgnoreCase)) tags.Add("圆角");
        if (featureType.Contains("Boss", StringComparison.OrdinalIgnoreCase) ||
            featureType.Contains("Extrusion", StringComparison.OrdinalIgnoreCase)) tags.Add("拉伸成形");
    }

    private static void AddPositive(ICollection<double> target, double value)
    {
        if (double.IsFinite(value) && Math.Abs(value) > 1e-9) target.Add(Math.Abs(value));
    }

    private static void AddAngle(ICollection<double> target, double radians)
    {
        if (double.IsFinite(radians) && Math.Abs(radians) > 1e-9)
            target.Add(Math.Abs(radians) * 180d / Math.PI);
    }

    private static void ProcessAssemblies(
        Func<SldWorks> getSolidWorks,
        IReadOnlyList<ScannedDocument> documents,
        ICollection<AssemblyRecord> records,
        IDictionary<ContextKey, MutableContext> contexts,
        List<ScannedDocument> partDocuments,
        string cacheDirectory,
        IReadOnlyList<ProductFolder> products,
        bool includeExternalReferences,
        ICollection<ExtractionIssue> issues,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken,
        double progressStart,
        double progressSpan)
    {
        var reportedReferenceIssues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < documents.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = documents[i];
            progress?.Report(new ProgressUpdate("assembly", $"正在读取装配结构 {Path.GetFileName(document.Path)}",
                progressStart + progressSpan * (i + 1d) / Math.Max(1, documents.Count)));
            ModelDoc2? model = null;
            SldWorks? sw = null;
            var extractedRecords = new List<AssemblyRecord>();
            var sourceHash = "";
            var cacheComplete = true;
            try
            {
                sourceHash = ComputeHash(document.Path);
                if (TryLoadAssemblyCache(cacheDirectory, sourceHash, document, out var cachedRecords))
                {
                    foreach (var cachedRecord in cachedRecords)
                        ApplyAssemblyRecord(cachedRecord, document, records, contexts, partDocuments,
                            products, includeExternalReferences, reportedReferenceIssues, issues);
                    continue;
                }
                sw = getSolidWorks();
                var open = OpenReadOnly(sw, document.Path, swDocumentTypes_e.swDocASSEMBLY);
                model = open.Model;
                if (model is null) throw new InvalidOperationException(BuildOpenFailureMessage("装配体", open));
                var configurations = ToStrings(model.GetConfigurationNames());
                if (configurations.Count == 0) configurations = ["默认"];
                foreach (var configuration in configurations)
                {
                    if (!EnsureConfigurationActive(model, configuration))
                    {
                        cacheComplete = false;
                        issues.Add(new ExtractionIssue(IssueSeverity.Warning, "CONFIG_ACTIVATE_FAILED",
                            "无法激活装配体配置，已跳过。", document.Path, configuration));
                        continue;
                    }
                    var components = ((AssemblyDoc)model).GetComponents(false) as object[] ?? [];
                    var groups = new Dictionary<(string Path, string Config), MutableComponent>();
                    foreach (var value in components)
                    {
                        if (value is not Component2 component) continue;
                        var path = component.GetPathName();
                        var referencedConfiguration = component.ReferencedConfiguration ?? "";
                        var suppressed = component.GetSuppression() == (int)swComponentSuppressionState_e.swComponentSuppressed;
                        var mateCount = 0;
                        var mateTypes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        try
                        {
                            var mates = component.GetMates() as object[] ?? [];
                            mateCount = mates.Length;
                            foreach (var mateObject in mates)
                            {
                                if (mateObject is Mate2 mate)
                                {
                                    var typeName = ((swMateType_e)mate.Type).ToString();
                                    mateTypes[typeName] = mateTypes.GetValueOrDefault(typeName) + 1;
                                }
                                Release(mateObject);
                            }
                        }
                        catch { }
                        if (!string.IsNullOrWhiteSpace(path))
                        {
                            var key = (Path.GetFullPath(path), referencedConfiguration);
                            groups.TryAdd(key, new MutableComponent());
                            groups[key].Occurrences++;
                            groups[key].MateCount += mateCount;
                            foreach (var pair in mateTypes)
                                groups[key].MateTypes[pair.Key] = groups[key].MateTypes.GetValueOrDefault(pair.Key) + pair.Value;
                            groups[key].Suppressed |= suppressed;
                        }
                        Release(component);
                    }
                    var componentRecords = groups.Select(x => new AssemblyComponentRecord(
                        x.Key.Path, x.Key.Config, x.Value.Occurrences, x.Value.MateCount, x.Value.Suppressed,
                        x.Value.MateTypes)).ToArray();
                    var record = new AssemblyRecord(document.Product.Id, document.Path, configuration, componentRecords);
                    extractedRecords.Add(record);
                    ApplyAssemblyRecord(record, document, records, contexts, partDocuments,
                        products, includeExternalReferences, reportedReferenceIssues, issues);
                }
                if (cacheComplete && extractedRecords.Count == configurations.Count)
                    WriteAssemblyCache(cacheDirectory, sourceHash, document.Path, extractedRecords, issues);
            }
            catch (Exception ex)
            {
                issues.Add(new ExtractionIssue(IssueSeverity.Error, "ASSEMBLY_EXTRACT_FAILED", ex.Message, document.Path));
            }
            finally
            {
                if (model is not null)
                {
                    try { sw?.CloseDoc(model.GetTitle()); } catch { }
                    Release(model);
                }
            }
        }
    }

    private static void ApplyAssemblyRecord(
        AssemblyRecord record,
        ScannedDocument document,
        ICollection<AssemblyRecord> records,
        IDictionary<ContextKey, MutableContext> contexts,
        List<ScannedDocument> partDocuments,
        IReadOnlyList<ProductFolder> products,
        bool includeExternalReferences,
        ISet<string> reportedReferenceIssues,
        ICollection<ExtractionIssue> issues)
    {
        var mapped = record with { ProductId = document.Product.Id, SourcePath = document.Path };
        records.Add(mapped);
        foreach (var component in mapped.Components.Where(x =>
                     Path.GetExtension(x.ReferencedPath).Equals(".SLDPRT", StringComparison.OrdinalIgnoreCase)))
        {
            var contextKey = new ContextKey(document.Product.Id, component.ReferencedPath, component.ReferencedConfiguration);
            contexts.TryAdd(contextKey, new MutableContext());
            contexts[contextKey].Occurrences += component.OccurrenceCount;
            contexts[contextKey].Mates += component.MateCount;
            foreach (var pair in component.MateTypeCounts ?? new Dictionary<string, int>())
                contexts[contextKey].MateTypes[pair.Key] = contexts[contextKey].MateTypes.GetValueOrDefault(pair.Key) + pair.Value;
            contexts[contextKey].Parents.Add(Path.GetFileNameWithoutExtension(document.Path));
            if (partDocuments.Any(x => x.Product.Id == document.Product.Id &&
                                       x.Path.Equals(component.ReferencedPath, StringComparison.OrdinalIgnoreCase))) continue;
            if (File.Exists(component.ReferencedPath))
            {
                if (includeExternalReferences || IsPathInsideProductFolder(document.Product, component.ReferencedPath))
                {
                    partDocuments.Add(new ScannedDocument(document.Product, component.ReferencedPath, CadDocumentType.Part));
                }
                else
                {
                    var referencedProduct = FindContainingOtherProduct(
                        document.Product,
                        component.ReferencedPath,
                        products);
                    var code = referencedProduct is null
                        ? "ASSEMBLY_EXTERNAL_REFERENCE_EXCLUDED"
                        : "ASSEMBLY_CROSS_PRODUCT_REFERENCE_EXCLUDED";
                    var message = referencedProduct is null
                        ? $"目录外装配引用：{document.Product.Name} 装配体引用的文件存在，" +
                          "但不属于当前产品文件夹；该引用保留用于BOM和定位，不作为相似度候选。"
                        : $"跨产品装配引用：{document.Product.Name} 使用了 {referencedProduct.Name} 目录中的文件；" +
                          "该引用保留用于BOM和定位，但不作为当前产品的相似度候选。";
                    var issueKey = $"{code}|{document.Product.Id:N}|{document.Path}|{component.ReferencedPath}";
                    if (reportedReferenceIssues.Add(issueKey))
                        issues.Add(new ExtractionIssue(IssueSeverity.Information,
                            code,
                            message,
                            component.ReferencedPath, component.ReferencedConfiguration, document.Path));
                }
            }
            else
            {
                var issueKey = $"missing|{document.Product.Id:N}|{document.Path}|{component.ReferencedPath}";
                if (reportedReferenceIssues.Add(issueKey))
                    issues.Add(new ExtractionIssue(IssueSeverity.Warning, "ASSEMBLY_REFERENCE_MISSING",
                        $"历史引用/文件不存在：{document.Product.Name} 装配体保存了该路径，" +
                        "当前计算机上未找到对应零件；不作为相似度候选。",
                        component.ReferencedPath, component.ReferencedConfiguration, document.Path));
            }
        }
    }

    internal static bool IsPathInsideProductFolder(ProductFolder product, string candidatePath)
    {
        try
        {
            var root = Path.GetFullPath(product.RootPath)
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

    internal static ProductFolder? FindContainingOtherProduct(
        ProductFolder currentProduct,
        string candidatePath,
        IReadOnlyList<ProductFolder> products) =>
        products.FirstOrDefault(product =>
            product.Id != currentProduct.Id &&
            IsPathInsideProductFolder(product, candidatePath));

    private static void ProcessDrawings(
        Func<SldWorks> getSolidWorks,
        IReadOnlyList<ScannedDocument> documents,
        IDictionary<ContextKey, DrawingEvidence> drawings,
        IReadOnlyList<ProductFolder> products,
        string cacheDirectory,
        ICollection<ExtractionIssue> issues,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken,
        double progressStart,
        double progressSpan)
    {
        for (var i = 0; i < documents.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = documents[i];
            progress?.Report(new ProgressUpdate("drawing", $"正在读取工程图 {Path.GetFileName(document.Path)}",
                progressStart + progressSpan * (i + 1d) / Math.Max(1, documents.Count)));
            ModelDoc2? model = null;
            SldWorks? sw = null;
            var fileEvidence = new Dictionary<DrawingTarget, DrawingEvidence>();
            try
            {
                var sourceHash = ComputeHash(document.Path);
                if (TryLoadDrawingCache(cacheDirectory, sourceHash, document, out var cachedEvidence))
                {
                    foreach (var pair in cachedEvidence)
                        ApplyDrawingEvidence(drawings, document.Product.Id, pair.Key, pair.Value);
                    continue;
                }
                sw = getSolidWorks();
                var open = OpenReadOnly(sw, document.Path, swDocumentTypes_e.swDocDRAWING);
                model = open.Model;
                if (model is null) throw new InvalidOperationException(BuildOpenFailureMessage("工程图", open));
                var drawing = (DrawingDoc)model;
                var sheets = ToStrings(drawing.GetSheetNames());
                if (sheets.Count == 0) sheets = [""];
                foreach (var sheetName in sheets)
                {
                    if (!string.IsNullOrWhiteSpace(sheetName)) drawing.ActivateSheet(sheetName);
                    DrawingEvidence? sheetGeneralEvidence = null;
                    var evidenceByTarget = new Dictionary<DrawingTarget, DrawingEvidence>();
                    View? view = drawing.GetFirstView() as View;
                    while (view is not null)
                    {
                        var evidence = ExtractDrawingEvidence(view, document.Path, sheetName);
                        var targets = ResolveDrawingTargets(view, document, products);
                        if (targets.Count == 0)
                        {
                            sheetGeneralEvidence = sheetGeneralEvidence is null
                                ? evidence
                                : MergeDrawingEvidence(sheetGeneralEvidence, evidence);
                        }
                        else
                        {
                            foreach (var target in targets)
                            {
                                evidenceByTarget[target] = evidenceByTarget.TryGetValue(target, out var targetEvidence)
                                    ? MergeDrawingEvidence(targetEvidence, evidence)
                                    : evidence;
                            }
                        }
                        var next = view.GetNextView() as View;
                        Release(view);
                        view = next;
                    }
                    foreach (var pair in evidenceByTarget)
                    {
                        var completeEvidence = sheetGeneralEvidence is null
                            ? pair.Value
                            : MergeDrawingEvidence(sheetGeneralEvidence, pair.Value);
                        fileEvidence[pair.Key] = fileEvidence.TryGetValue(pair.Key, out var fileExisting)
                            ? MergeDrawingEvidence(fileExisting, completeEvidence)
                            : completeEvidence;
                        ApplyDrawingEvidence(drawings, document.Product.Id, pair.Key, completeEvidence);
                    }
                }
                WriteDrawingCache(cacheDirectory, sourceHash, document.Path, fileEvidence, issues);
            }
            catch (Exception ex)
            {
                issues.Add(new ExtractionIssue(IssueSeverity.Warning, "DRAWING_EXTRACT_FAILED", ex.Message, document.Path));
            }
            finally
            {
                if (model is not null)
                {
                    try { sw?.CloseDoc(model.GetTitle()); } catch { }
                    Release(model);
                }
            }
        }
    }

    private static DrawingEvidence ExtractDrawingEvidence(View view, string drawingPath, string sheetName)
    {
        var dimensions = view.GetDisplayDimensions() as object[] ?? [];
        var gtols = view.GetGTols() as object[] ?? [];
        var surfaceFinishes = view.GetSFSymbols() as object[] ?? [];
        var notes = view.GetNotes() as object[] ?? [];
        var tables = view.GetTableAnnotations() as object[] ?? [];
        var noteTexts = new List<string>();
        foreach (var noteObject in notes)
        {
            try
            {
                if (noteObject is Note note)
                {
                    var text = note.GetText();
                    if (!string.IsNullOrWhiteSpace(text)) noteTexts.Add(text.Trim());
                }
            }
            catch { }
        }
        var tableRows = 0;
        var tableTexts = new List<string>();
        foreach (var tableObject in tables)
        {
            try
            {
                if (tableObject is TableAnnotation table)
                {
                    tableRows += Math.Max(0, table.RowCount - 1);
                    for (var row = 0; row < table.RowCount; row++)
                    for (var column = 0; column < table.ColumnCount; column++)
                    {
                        var text = table.DisplayedText2[row, column, false];
                        if (!string.IsNullOrWhiteSpace(text))
                            tableTexts.Add($"R{row + 1}C{column + 1}: {text.Trim()}");
                        if (tableTexts.Count >= 1000) break;
                    }
                }
            }
            catch { }
        }
        var geometricToleranceTexts = ExtractAnnotationTexts(gtols, includeSurfaceMetadata: false);
        var surfaceFinishTexts = ExtractAnnotationTexts(surfaceFinishes, includeSurfaceMetadata: true);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (gtols.Length > 0) tags.Add("含形位公差");
        if (surfaceFinishes.Length > 0) tags.Add("含表面粗糙度/表面处理符号");
        if (tables.Length > 0) tags.Add("含明细表或工艺表");
        var searchableTexts = noteTexts.Concat(tableTexts).ToArray();
        foreach (var text in searchableTexts)
        {
            if (ContainsAny(text, "表面", "喷", "镀", "氧化", "粗糙")) tags.Add("含表面处理说明");
            if (ContainsAny(text, "热处理", "硬度", "淬火")) tags.Add("含热处理说明");
            if (ContainsAny(text, "焊", "焊接")) tags.Add("含焊接说明");
            if (ContainsAny(text, "公差", "未注")) tags.Add("含通用公差说明");
        }
        var generalToleranceTexts = searchableTexts
            .Where(text => ContainsAny(text, "公差", "未注", "tolerance", "GB/T 1804", "GB/T1804", "ISO 2768"))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
        var materialMentions = searchableTexts
            .Where(text => ContainsAny(text, "材料", "材质", "material", "5052", "6061", "Q235", "SUS", "不锈钢", "铝", "钢"))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
        var dimensionEvidence = ExtractDimensions(dimensions, "工程图");
        var tolerances = dimensionEvidence
            .SelectMany(x => new[] { x.LowerTolerance, x.UpperTolerance })
            .Where(x => x.HasValue).Select(x => Math.Abs(x!.Value)).Distinct().Order().ToArray();
        foreach (var item in dimensions) Release(item);
        foreach (var item in gtols) Release(item);
        foreach (var item in surfaceFinishes) Release(item);
        foreach (var item in notes) Release(item);
        foreach (var item in tables) Release(item);
        return new DrawingEvidence
        {
            DrawingPath = drawingPath,
            DrawingPaths = [drawingPath],
            SheetNames = string.IsNullOrWhiteSpace(sheetName) ? [] : [sheetName],
            DimensionCount = dimensions.Length,
            GeometricToleranceCount = gtols.Length,
            SurfaceFinishCount = surfaceFinishes.Length,
            NoteCount = notes.Length,
            TableCount = tables.Length,
            BomRowCount = tableRows,
            Dimensions = dimensionEvidence,
            ToleranceValuesMeters = tolerances,
            NoteTexts = noteTexts.Distinct().Take(100).ToArray(),
            GeometricToleranceTexts = geometricToleranceTexts,
            SurfaceFinishTexts = surfaceFinishTexts,
            TableTexts = tableTexts.Distinct(StringComparer.OrdinalIgnoreCase).Take(1000).ToArray(),
            GeneralToleranceTexts = generalToleranceTexts,
            MaterialMentions = materialMentions,
            ConstraintTags = tags.Order().ToArray()
        };
    }

    private static IReadOnlyList<DrawingTarget> ResolveDrawingTargets(
        View view,
        ScannedDocument document,
        IReadOnlyList<ProductFolder> products)
    {
        var result = new Dictionary<string, DrawingTarget>(StringComparer.OrdinalIgnoreCase);
        var referenced = view.GetReferencedModelName();
        if (!string.IsNullOrWhiteSpace(referenced))
        {
            var path = ResolveReference(referenced, document, products);
            var configuration = view.ReferencedConfiguration ?? "";
            result[$"{path}|{configuration}"] = new DrawingTarget(path, configuration);
        }
        try
        {
            var drawingComponents = view.GetVisibleDrawingComponents() as object[] ?? [];
            foreach (var item in drawingComponents)
            {
                if (item is not DrawingComponent drawingComponent) continue;
                var component = drawingComponent.Component;
                if (component is not null)
                {
                    var path = component.GetPathName();
                    if (!string.IsNullOrWhiteSpace(path) &&
                        Path.GetExtension(path).Equals(".SLDPRT", StringComparison.OrdinalIgnoreCase))
                    {
                        var configuration = component.ReferencedConfiguration ?? "";
                        result[$"{path}|{configuration}"] = new DrawingTarget(Path.GetFullPath(path), configuration);
                    }
                    Release(component);
                }
                Release(drawingComponent);
            }
        }
        catch { }
        return result.Values.ToArray();
    }

    private static DrawingEvidence MergeDrawingEvidence(DrawingEvidence a, DrawingEvidence b) => new()
    {
        DrawingPath = a.DrawingPath ?? b.DrawingPath,
        DrawingPaths = a.DrawingPaths.Concat(b.DrawingPaths).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        SheetNames = a.SheetNames.Concat(b.SheetNames).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        DimensionCount = a.DimensionCount + b.DimensionCount,
        GeometricToleranceCount = a.GeometricToleranceCount + b.GeometricToleranceCount,
        SurfaceFinishCount = a.SurfaceFinishCount + b.SurfaceFinishCount,
        NoteCount = a.NoteCount + b.NoteCount,
        TableCount = a.TableCount + b.TableCount,
        BomRowCount = a.BomRowCount + b.BomRowCount,
        Dimensions = a.Dimensions.Concat(b.Dimensions)
            .DistinctBy(x => (x.Name, x.Type, x.Source, x.ToleranceType, x.SystemValue, x.LowerTolerance, x.UpperTolerance))
            .ToArray(),
        ToleranceValuesMeters = a.ToleranceValuesMeters.Concat(b.ToleranceValuesMeters).Distinct().Order().ToArray(),
        ConstraintTags = a.ConstraintTags.Concat(b.ConstraintTags).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
        NoteTexts = a.NoteTexts.Concat(b.NoteTexts).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray(),
        GeometricToleranceTexts = a.GeometricToleranceTexts.Concat(b.GeometricToleranceTexts)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray(),
        SurfaceFinishTexts = a.SurfaceFinishTexts.Concat(b.SurfaceFinishTexts)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray(),
        TableTexts = a.TableTexts.Concat(b.TableTexts)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(1000).ToArray(),
        GeneralToleranceTexts = a.GeneralToleranceTexts.Concat(b.GeneralToleranceTexts)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray(),
        MaterialMentions = a.MaterialMentions.Concat(b.MaterialMentions)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray(),
        PdfPageCount = a.PdfPageCount + b.PdfPageCount,
        PdfTextCharacterCount = a.PdfTextCharacterCount + b.PdfTextCharacterCount,
        PdfOcrRequired = a.PdfOcrRequired || b.PdfOcrRequired,
        PdfDimensionCandidates = a.PdfDimensionCandidates.Concat(b.PdfDimensionCandidates)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray()
    };

    private static void PropagateAssemblyDrawingEvidence(
        IDictionary<ContextKey, DrawingEvidence> drawings,
        IReadOnlyList<AssemblyRecord> assemblies,
        IReadOnlyList<PartVariant> variants)
    {
        foreach (var assembly in assemblies)
        {
            var assemblyKey = new ContextKey(assembly.ProductId, assembly.SourcePath, assembly.ConfigurationName);
            if (!drawings.TryGetValue(assemblyKey, out var evidence)) continue;
            var propagated = evidence with
            {
                ConstraintTags = evidence.ConstraintTags
                    .Append("来自装配工程图，需核对具体零件页")
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order()
                    .ToArray()
            };
            foreach (var component in assembly.Components.Where(x =>
                         Path.GetExtension(x.ReferencedPath).Equals(".SLDPRT", StringComparison.OrdinalIgnoreCase)))
            {
                var targets = variants.Where(v => v.ProductId == assembly.ProductId &&
                    PathEquals(v.SourcePath, component.ReferencedPath) &&
                    (string.IsNullOrWhiteSpace(component.ReferencedConfiguration) ||
                     v.ConfigurationName.Equals(component.ReferencedConfiguration, StringComparison.OrdinalIgnoreCase)));
                foreach (var target in targets)
                {
                    var partKey = new ContextKey(target.ProductId, target.SourcePath, target.ConfigurationName);
                    if (drawings.TryGetValue(partKey, out var existing) &&
                        propagated.DrawingPaths.All(path => existing.DrawingPaths.Contains(path, StringComparer.OrdinalIgnoreCase)))
                        continue;
                    drawings[partKey] = drawings.TryGetValue(partKey, out existing)
                        ? MergeDrawingEvidence(existing, propagated)
                        : propagated;
                }
            }
        }
    }

    private static void ProcessPdfDrawings(
        IReadOnlyList<ScannedDocument> documents,
        IReadOnlyList<PartVariant> variants,
        IReadOnlyList<AssemblyRecord> assemblies,
        IDictionary<ContextKey, DrawingEvidence> drawings,
        string cacheDirectory,
        ICollection<ExtractionIssue> issues,
        IProgress<ProgressUpdate>? progress,
        CancellationToken cancellationToken,
        double progressStart,
        double progressSpan)
    {
        for (var i = 0; i < documents.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var document = documents[i];
            progress?.Report(new ProgressUpdate("pdf", $"正在读取 PDF 工程图 {Path.GetFileName(document.Path)}",
                progressStart + progressSpan * (i + 1d) / Math.Max(1, documents.Count)));
            try
            {
                var sourceHash = ComputeHash(document.Path);
                var pdfCacheHit = TryLoadPdfCache(cacheDirectory, sourceHash, document.Path, out var cachedEvidence);
                var evidence = pdfCacheHit
                    ? cachedEvidence
                    : PdfDrawingEvidenceExtractor.Extract(document.Path);
                if (!pdfCacheHit)
                    WritePdfCache(cacheDirectory, sourceHash, document.Path, evidence, issues);
                var targetKeys = ResolvePdfTargets(document, evidence, variants, assemblies, drawings).ToArray();
                if (targetKeys.Length == 0)
                {
                    issues.Add(new ExtractionIssue(IssueSeverity.Warning, "PDF_DRAWING_UNMATCHED",
                        "PDF 内容已读取，但无法可靠关联到具体零件或装配体。请让 PDF 与 SLDPRT/SLDASM/SLDDRW 同名，或在图纸中保留零件名称。",
                        document.Path));
                    continue;
                }
                foreach (var key in targetKeys)
                    drawings[key] = drawings.TryGetValue(key, out var existing)
                        ? MergeDrawingEvidence(existing, evidence)
                        : evidence;
                if (evidence.PdfOcrRequired)
                    issues.Add(new ExtractionIssue(IssueSeverity.Warning, "PDF_OCR_REQUIRED",
                        "PDF 已关联，但内嵌文字为空或字体编码不可读；已保留页数和可读取内容，完整中文备注仍需要 OCR。",
                        document.Path));
            }
            catch (Exception ex)
            {
                issues.Add(new ExtractionIssue(IssueSeverity.Warning, "PDF_EXTRACT_FAILED", ex.Message, document.Path));
            }
        }
    }

    private static IEnumerable<ContextKey> ResolvePdfTargets(
        ScannedDocument document,
        DrawingEvidence pdfEvidence,
        IReadOnlyList<PartVariant> variants,
        IReadOnlyList<AssemblyRecord> assemblies,
        IDictionary<ContextKey, DrawingEvidence> drawings)
    {
        var keys = new HashSet<ContextKey>(ContextKeyComparer.Instance);
        var pdfStem = NormalizeDocumentName(Path.GetFileNameWithoutExtension(document.Path));
        var text = string.Join(" ", pdfEvidence.NoteTexts);

        foreach (var pair in drawings.Where(x => x.Key.ProductId == document.Product.Id))
        {
            if (pair.Value.DrawingPaths.Any(path =>
                    Path.GetExtension(path).Equals(".SLDDRW", StringComparison.OrdinalIgnoreCase) &&
                    NameMatches(pdfStem, NormalizeDocumentName(Path.GetFileNameWithoutExtension(path)))))
                keys.Add(pair.Key);
        }

        foreach (var variant in variants.Where(x => x.ProductId == document.Product.Id))
        {
            var sourceStem = Path.GetFileNameWithoutExtension(variant.SourcePath);
            var candidateNames = new[] { variant.DisplayName, sourceStem }
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (candidateNames.Any(candidate => NameMatches(pdfStem, NormalizeDocumentName(candidate))) ||
                candidateNames.Any(candidate => text.Contains(candidate, StringComparison.OrdinalIgnoreCase)))
                keys.Add(new ContextKey(variant.ProductId, variant.SourcePath, variant.ConfigurationName));
        }

        foreach (var assembly in assemblies.Where(x => x.ProductId == document.Product.Id))
        {
            var assemblyStem = NormalizeDocumentName(Path.GetFileNameWithoutExtension(assembly.SourcePath));
            if (!NameMatches(pdfStem, assemblyStem) && !text.Contains(Path.GetFileNameWithoutExtension(assembly.SourcePath), StringComparison.OrdinalIgnoreCase))
                continue;
            keys.Add(new ContextKey(assembly.ProductId, assembly.SourcePath, assembly.ConfigurationName));
            foreach (var component in assembly.Components.Where(x =>
                         Path.GetExtension(x.ReferencedPath).Equals(".SLDPRT", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var variant in variants.Where(v => v.ProductId == assembly.ProductId &&
                             PathEquals(v.SourcePath, component.ReferencedPath) &&
                             (string.IsNullOrWhiteSpace(component.ReferencedConfiguration) ||
                              v.ConfigurationName.Equals(component.ReferencedConfiguration, StringComparison.OrdinalIgnoreCase))))
                    keys.Add(new ContextKey(variant.ProductId, variant.SourcePath, variant.ConfigurationName));
            }
        }

        if (keys.Count == 0)
        {
            var sameFolderAssemblies = assemblies.Where(x => x.ProductId == document.Product.Id &&
                PathEquals(Path.GetDirectoryName(x.SourcePath), Path.GetDirectoryName(document.Path))).ToArray();
            if (sameFolderAssemblies.Length == 1)
            {
                var assembly = sameFolderAssemblies[0];
                keys.Add(new ContextKey(assembly.ProductId, assembly.SourcePath, assembly.ConfigurationName));
                foreach (var component in assembly.Components.Where(x =>
                             Path.GetExtension(x.ReferencedPath).Equals(".SLDPRT", StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var variant in variants.Where(v => v.ProductId == assembly.ProductId && PathEquals(v.SourcePath, component.ReferencedPath)))
                        keys.Add(new ContextKey(variant.ProductId, variant.SourcePath, variant.ConfigurationName));
                }
            }
        }
        return keys;
    }

    private static string NormalizeDocumentName(string value) => new(
        value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private static bool NameMatches(string left, string right) =>
        left.Length >= 2 && right.Length >= 2 &&
        (left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
         left.Contains(right, StringComparison.OrdinalIgnoreCase) ||
         right.Contains(left, StringComparison.OrdinalIgnoreCase));

    private static bool PathEquals(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<string> ExtractAnnotationTexts(
        IEnumerable<object> annotations,
        bool includeSurfaceMetadata)
    {
        var result = new List<string>();
        foreach (var item in annotations)
        {
            try
            {
                dynamic annotation = item;
                var count = Math.Max(0, Convert.ToInt32(annotation.GetTextCount()));
                var pieces = new List<string>();
                for (var i = 0; i < count; i++)
                {
                    var text = Convert.ToString(annotation.GetTextAtIndex(i));
                    if (!string.IsNullOrWhiteSpace(text)) pieces.Add(text.Trim());
                }
                if (includeSurfaceMetadata)
                {
                    pieces.Add($"符号={Convert.ToInt32(annotation.GetSymbol())}");
                    pieces.Add($"表面纹理={Convert.ToInt32(annotation.GetSymbolSurfaceTexture())}");
                    pieces.Add($"纹理方向={Convert.ToInt32(annotation.GetDirectionOfLay())}");
                }
                var value = string.Join(" | ", pieces.Distinct(StringComparer.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(value)) result.Add(value);
            }
            catch { }
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToArray();
    }

    private static IReadOnlyList<DrawingDimensionEvidence> ExtractDimensions(
        IEnumerable<object> dimensions,
        string source)
    {
        var result = new List<DrawingDimensionEvidence>();
        foreach (var item in dimensions)
        {
            var evidence = TryExtractDimension(item, source);
            if (evidence is not null) result.Add(evidence);
        }
        return result
            .DistinctBy(x => (x.Name, x.Type, x.Source, x.ToleranceType, x.SystemValue, x.LowerTolerance, x.UpperTolerance))
            .ToArray();
    }

    private static DrawingDimensionEvidence? TryExtractDimension(object displayObject, string source)
    {
        object? dimensionObject = null;
        object? toleranceObject = null;
        try
        {
            dynamic display = displayObject;
            dimensionObject = display.GetDimension2(0);
            if (dimensionObject is null) return null;
            dynamic dimension = dimensionObject;
            toleranceObject = dimension.Tolerance;
            var toleranceTypeValue = toleranceObject is null ? (int)swTolType_e.swTolNONE : Convert.ToInt32(((dynamic)toleranceObject).Type);
            var toleranceType = ((swTolType_e)toleranceTypeValue).ToString();
            double lower = 0, upper = 0;
            var hasLower = false;
            var hasUpper = false;
            string? holeFit = null;
            string? shaftFit = null;
            if (toleranceObject is not null && toleranceTypeValue != (int)swTolType_e.swTolNONE)
            {
                dynamic tolerance = toleranceObject!;
                hasLower = Convert.ToInt32(tolerance.GetMinValue2(out lower)) ==
                           (int)swDimensionToleranceWarning_e.swDimensionTolerance_ValidForType;
                hasUpper = Convert.ToInt32(tolerance.GetMaxValue2(out upper)) ==
                           (int)swDimensionToleranceWarning_e.swDimensionTolerance_ValidForType;
                holeFit = NormalizeEvidenceText(Convert.ToString(tolerance.GetHoleFitValue()));
                shaftFit = NormalizeEvidenceText(Convert.ToString(tolerance.GetShaftFitValue()));
            }
            return new DrawingDimensionEvidence
            {
                Name = Convert.ToString(dimension.FullName) ?? "",
                Type = ((swDimensionType_e)Convert.ToInt32(display.Type2)).ToString(),
                Source = source,
                ToleranceType = toleranceType,
                HoleFit = holeFit,
                ShaftFit = shaftFit,
                SystemValue = Convert.ToDouble(dimension.SystemValue),
                LowerTolerance = hasLower ? lower : null,
                UpperTolerance = hasUpper ? upper : null
            };
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(toleranceObject);
            Release(dimensionObject);
        }
    }

    private static OpenDocumentResult OpenReadOnly(SldWorks sw, string path, swDocumentTypes_e type)
    {
        var specification = (IDocumentSpecification)sw.GetOpenDocSpec(path);
        specification.DocumentType = (int)type;
        specification.ReadOnly = true;
        specification.Silent = true;
        specification.UseLightWeightDefault = false;
        var model = sw.OpenDoc7(specification);
        return new OpenDocumentResult(model, specification.Error, specification.Warning);
    }

    private static string BuildOpenFailureMessage(string documentType, OpenDocumentResult result) =>
        $"SolidWorks 无法打开{documentType}（OpenDoc7 Error={result.Error}, Warning={result.Warning}）。" +
        "请根据错误码检查文件版本、损坏状态、许可、引用或会话状态。";

    private static bool EnsureConfigurationActive(ModelDoc2 model, string configurationName)
    {
        if (IsActiveConfiguration(model, configurationName)) return true;
        if (model.ShowConfiguration2(configurationName)) return true;
        return IsActiveConfiguration(model, configurationName);
    }

    private static bool IsActiveConfiguration(ModelDoc2 model, string configurationName)
    {
        try
        {
            var active = model.GetActiveConfiguration() as Configuration;
            return active is not null &&
                   active.Name.Equals(configurationName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static MaterialReadResult ReadMaterial(
        PartDoc part,
        string configuration,
        IReadOnlyDictionary<string, string> customProperties,
        IReadOnlyCollection<string> bodyMaterials,
        bool bodyMaterialReadFailed)
    {
        var apiFailed = false;
        try
        {
            var database = "";
            var material = part.GetMaterialPropertyName2(configuration, out database);
            material = NormalizeMaterialName(material);
            if (!string.IsNullOrWhiteSpace(material))
                return new MaterialReadResult(material, "SolidWorks 配置材料", EvidenceValueStatus.Available);

            database = "";
            material = NormalizeMaterialName(part.GetMaterialPropertyName2("", out database));
            if (!string.IsNullOrWhiteSpace(material))
                return new MaterialReadResult(material, "SolidWorks 默认配置材料", EvidenceValueStatus.Available);
        }
        catch { apiFailed = true; }

        foreach (var candidate in new[]
                 {
                     SafeMaterialValue(() => part.MaterialUserName),
                     SafeMaterialValue(() => part.MaterialIdName)
                 })
        {
            var material = NormalizeMaterialName(candidate);
            if (!string.IsNullOrWhiteSpace(material))
                return new MaterialReadResult(material, "SolidWorks 零件材料属性", EvidenceValueStatus.Available);
        }

        if (bodyMaterials.Count > 0)
        {
            var material = string.Join(" / ", bodyMaterials.Order(StringComparer.OrdinalIgnoreCase));
            return new MaterialReadResult(material,
                bodyMaterials.Count == 1 ? "SolidWorks 实体材料" : "SolidWorks 多实体材料",
                EvidenceValueStatus.Available);
        }

        var propertyMaterial = NormalizeMaterialName(FindProperty(customProperties, "材料", "材质", "Material", "MaterialName"));
        if (!string.IsNullOrWhiteSpace(propertyMaterial))
            return new MaterialReadResult(propertyMaterial, "文件/配置自定义属性", EvidenceValueStatus.Available);

        return new MaterialReadResult(null, null,
            apiFailed && bodyMaterialReadFailed ? EvidenceValueStatus.ExtractionFailed : EvidenceValueStatus.NotAssigned);
    }

    private static string? ReadBodyMaterial(Body2 body, string configuration)
    {
        var database = "";
        var value = NormalizeMaterialName(body.GetMaterialPropertyName(configuration, out database));
        if (!string.IsNullOrWhiteSpace(value)) return value;
        value = NormalizeMaterialName(body.GetMaterialUserName2());
        if (!string.IsNullOrWhiteSpace(value)) return value;
        return NormalizeMaterialName(body.GetMaterialIdName2());
    }

    private static string? SafeMaterialValue(Func<string> reader)
    {
        try { return reader(); }
        catch { return null; }
    }

    private static string? NormalizeMaterialName(string? material)
    {
        if (string.IsNullOrWhiteSpace(material)) return null;
        var value = material.Trim();
        if (value.Contains('|'))
        {
            var pieces = value.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (pieces.Length >= 3) value = pieces[1];
            else if (pieces.Length == 2) value = pieces[1];
        }
        return value.Contains("<未指定>", StringComparison.OrdinalIgnoreCase) ||
               value.Contains("not specified", StringComparison.OrdinalIgnoreCase) ||
               value.Equals("未指定", StringComparison.OrdinalIgnoreCase)
            ? null
            : value;
    }

    private static string? NormalizeEvidenceText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Point3D NormalizeDirection(double x, double y, double z)
    {
        var length = Math.Sqrt(x * x + y * y + z * z);
        return length < 1e-12 ? default : new Point3D(x / length, y / length, z / length);
    }

    private static double EstimateAxialSpan(IReadOnlyList<double> box, double axisX, double axisY, double axisZ)
    {
        if (box.Count < 6) return 0;
        var axis = NormalizeDirection(axisX, axisY, axisZ);
        var projections = new List<double>(8);
        foreach (var x in new[] { box[0], box[3] })
        foreach (var y in new[] { box[1], box[4] })
        foreach (var z in new[] { box[2], box[5] })
            projections.Add(x * axis.X + y * axis.Y + z * axis.Z);
        return projections.Max() - projections.Min();
    }

    private static IReadOnlyDictionary<string, string> ReadCustomProperties(ModelDoc2 model, string configuration)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AppendCustomProperties(model, "", result);
        AppendCustomProperties(model, configuration, result);
        return result;
    }

    private static void AppendCustomProperties(
        ModelDoc2 model,
        string configuration,
        IDictionary<string, string> result)
    {
        try
        {
            dynamic manager = model.Extension.CustomPropertyManager[configuration];
            object names, types, values, resolved, links;
            manager.GetAll3(out names, out types, out values, out resolved, out links);
            var nameArray = ToStrings(names);
            var valueArray = ToStrings(values);
            var resolvedArray = ToStrings(resolved);
            for (var i = 0; i < Math.Min(nameArray.Count, valueArray.Count); i++)
            {
                if (string.IsNullOrWhiteSpace(nameArray[i])) continue;
                var value = i < resolvedArray.Count && !string.IsNullOrWhiteSpace(resolvedArray[i])
                    ? resolvedArray[i]
                    : valueArray[i];
                result[nameArray[i]] = value;
            }
            Release(manager);
        }
        catch { }
    }

    private static string? FindProperty(
        IReadOnlyDictionary<string, string> properties,
        params string[] candidateNames)
    {
        foreach (var name in candidateNames)
            if (properties.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value))
                return value.Trim();
        return null;
    }

    private static ConfigurationRole DetectConfigurationRole(string configuration) =>
        configuration.Contains("SM-FLAT-PATTERN", StringComparison.OrdinalIgnoreCase)
            ? ConfigurationRole.FlatPattern
            : configuration.Contains("PreviewCfg", StringComparison.OrdinalIgnoreCase)
                ? ConfigurationRole.Preview
                : ConfigurationRole.Design;

    private static List<PartVariant> EnrichFlatPatternEvidence(IReadOnlyList<PartVariant> variants)
    {
        var result = variants.ToList();
        foreach (var group in variants.GroupBy(x => (x.ProductId, x.SourcePath)))
        {
            var flats = group.Where(x => x.ConfigurationRole == ConfigurationRole.FlatPattern).ToArray();
            if (flats.Length == 0) continue;
            foreach (var design in group.Where(x => x.ConfigurationRole == ConfigurationRole.Design))
            {
                var flat = flats.FirstOrDefault(x =>
                    x.ConfigurationName.StartsWith(design.ConfigurationName, StringComparison.OrdinalIgnoreCase))
                    ?? flats.First();
                var index = result.FindIndex(x => x.Id == design.Id);
                if (index >= 0)
                    result[index] = design with
                    {
                        Manufacturing = design.Manufacturing with
                        {
                            FlatPatternBoundingBox = flat.Geometry.BoundingBox
                        }
                    };
            }
        }
        return result;
    }

    private static string ResolveReference(string reference, ScannedDocument document, IReadOnlyList<ProductFolder> products)
    {
        if (Path.IsPathRooted(reference) && File.Exists(reference)) return Path.GetFullPath(reference);
        var nearDrawing = Path.Combine(Path.GetDirectoryName(document.Path)!, Path.GetFileName(reference));
        if (File.Exists(nearDrawing)) return Path.GetFullPath(nearDrawing);
        foreach (var product in products.Where(x => x.Id == document.Product.Id))
        {
            var found = Directory.EnumerateFiles(product.RootPath, Path.GetFileName(reference), SearchOption.AllDirectories).FirstOrDefault();
            if (found is not null) return Path.GetFullPath(found);
        }
        return Path.GetFullPath(nearDrawing);
    }

    private static IReadOnlyList<Point3D> DeterministicPointSample(IReadOnlyList<Point3D> points, int limit)
    {
        if (points.Count <= limit) return points.ToArray();
        return Enumerable.Range(0, limit)
            .Select(i => points[(int)Math.Floor(i * points.Count / (double)limit)])
            .ToArray();
    }

    private static bool TryLoadAssemblyCache(
        string cacheDirectory,
        string sourceHash,
        ScannedDocument document,
        out IReadOnlyList<AssemblyRecord> records)
    {
        records = [];
        var path = Path.Combine(cacheDirectory, CacheRevision, "assemblies", sourceHash, "assembly.v1.json");
        if (!File.Exists(path)) return false;
        try
        {
            var cached = JsonSerializer.Deserialize<AssemblyCacheFile>(File.ReadAllText(path), JsonOptions);
            if (cached is null ||
                !cached.SourceHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase) ||
                !PathEquals(cached.SourcePath, document.Path) ||
                cached.Records.Count == 0)
                return false;
            records = cached.Records.Select(x => x with
            {
                ProductId = document.Product.Id,
                SourcePath = document.Path
            }).ToArray();
            return true;
        }
        catch
        {
            records = [];
            return false;
        }
    }

    private static void WriteAssemblyCache(
        string cacheDirectory,
        string sourceHash,
        string sourcePath,
        IReadOnlyList<AssemblyRecord> records,
        ICollection<ExtractionIssue> issues)
    {
        try
        {
            var directory = Path.Combine(cacheDirectory, CacheRevision, "assemblies", sourceHash);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "assembly.v1.json");
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new AssemblyCacheFile(sourceHash, Path.GetFullPath(sourcePath), records), JsonOptions));
            File.Move(temporary, path, true);
        }
        catch (Exception ex)
        {
            issues.Add(new ExtractionIssue(IssueSeverity.Warning, "ASSEMBLY_CACHE_WRITE_FAILED",
                ex.Message, sourcePath));
        }
    }

    private static void ApplyDrawingEvidence(
        IDictionary<ContextKey, DrawingEvidence> drawings,
        Guid productId,
        DrawingTarget target,
        DrawingEvidence evidence)
    {
        var key = new ContextKey(productId, target.Path, target.Configuration);
        drawings[key] = drawings.TryGetValue(key, out var existing)
            ? MergeDrawingEvidence(existing, evidence)
            : evidence;
    }

    private static bool TryLoadDrawingCache(
        string cacheDirectory,
        string sourceHash,
        ScannedDocument document,
        out IReadOnlyDictionary<DrawingTarget, DrawingEvidence> evidence)
    {
        evidence = new Dictionary<DrawingTarget, DrawingEvidence>();
        var path = Path.Combine(cacheDirectory, CacheRevision, "drawings", sourceHash, "drawing.v1.json");
        if (!File.Exists(path)) return false;
        try
        {
            var cached = JsonSerializer.Deserialize<DrawingCacheFile>(File.ReadAllText(path), JsonOptions);
            if (cached is null ||
                !cached.SourceHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase) ||
                !PathEquals(cached.SourcePath, document.Path))
                return false;

            evidence = cached.Targets
                .GroupBy(x => new DrawingTarget(x.Path, x.Configuration))
                .ToDictionary(x => x.Key, x => x.Select(y => y.Evidence).Aggregate(MergeDrawingEvidence));
            return true;
        }
        catch
        {
            evidence = new Dictionary<DrawingTarget, DrawingEvidence>();
            return false;
        }
    }

    private static void WriteDrawingCache(
        string cacheDirectory,
        string sourceHash,
        string sourcePath,
        IReadOnlyDictionary<DrawingTarget, DrawingEvidence> evidence,
        ICollection<ExtractionIssue> issues)
    {
        try
        {
            var directory = Path.Combine(cacheDirectory, CacheRevision, "drawings", sourceHash);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "drawing.v1.json");
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            var targets = evidence.Select(x =>
                new DrawingCacheTarget(x.Key.Path, x.Key.Configuration, x.Value)).ToArray();
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new DrawingCacheFile(sourceHash, Path.GetFullPath(sourcePath), targets), JsonOptions));
            File.Move(temporary, path, true);
        }
        catch (Exception ex)
        {
            issues.Add(new ExtractionIssue(IssueSeverity.Warning, "DRAWING_CACHE_WRITE_FAILED",
                ex.Message, sourcePath));
        }
    }

    private static bool TryLoadPdfCache(
        string cacheDirectory,
        string sourceHash,
        string sourcePath,
        out DrawingEvidence evidence)
    {
        evidence = new DrawingEvidence();
        var path = Path.Combine(cacheDirectory, CacheRevision, "pdf", sourceHash, "pdf.v1.json");
        if (!File.Exists(path)) return false;
        try
        {
            var cached = JsonSerializer.Deserialize<PdfCacheFile>(File.ReadAllText(path), JsonOptions);
            if (cached is null ||
                !cached.SourceHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase) ||
                !PathEquals(cached.SourcePath, sourcePath))
                return false;
            evidence = cached.Evidence;
            return true;
        }
        catch
        {
            evidence = new DrawingEvidence();
            return false;
        }
    }

    private static void WritePdfCache(
        string cacheDirectory,
        string sourceHash,
        string sourcePath,
        DrawingEvidence evidence,
        ICollection<ExtractionIssue> issues)
    {
        try
        {
            var directory = Path.Combine(cacheDirectory, CacheRevision, "pdf", sourceHash);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "pdf.v1.json");
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(
                new PdfCacheFile(sourceHash, Path.GetFullPath(sourcePath), evidence), JsonOptions));
            File.Move(temporary, path, true);
        }
        catch (Exception ex)
        {
            issues.Add(new ExtractionIssue(IssueSeverity.Warning, "PDF_CACHE_WRITE_FAILED",
                ex.Message, sourcePath));
        }
    }

    private static void WriteFeatureCache(PartVariant variant, string cacheDirectory, ICollection<ExtractionIssue> issues)
    {
        try
        {
            var safeConfig = string.Concat(variant.ConfigurationName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var directory = Path.Combine(cacheDirectory, CacheRevision, variant.SourceHash, safeConfig);
            Directory.CreateDirectory(directory);
            var metadata = variant with { Geometry = variant.Geometry with { PointCloud = [] } };
            File.WriteAllText(Path.Combine(directory, "features.v1.json"), JsonSerializer.Serialize(metadata, JsonOptions));
            using var file = File.Create(Path.Combine(directory, "pointcloud.v1.bin.gz"));
            using var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
            using var writer = new BinaryWriter(gzip);
            writer.Write(variant.Geometry.PointCloud.Count);
            foreach (var point in variant.Geometry.PointCloud)
            {
                writer.Write((float)point.X); writer.Write((float)point.Y); writer.Write((float)point.Z);
            }
        }
        catch (Exception ex)
        {
            issues.Add(new ExtractionIssue(IssueSeverity.Warning, "CACHE_WRITE_FAILED", ex.Message, variant.SourcePath, variant.ConfigurationName));
        }
    }

    private static bool TryLoadFeatureCache(
        string cacheDirectory,
        string sourceHash,
        ProductFolder product,
        string sourcePath,
        out IReadOnlyList<PartVariant> variants)
    {
        variants = [];
        var root = Path.Combine(cacheDirectory, CacheRevision, sourceHash);
        if (!Directory.Exists(root)) return false;
        try
        {
            var loaded = new List<PartVariant>();
            foreach (var metadataPath in Directory.EnumerateFiles(root, "features.v1.json", SearchOption.AllDirectories))
            {
                var variant = JsonSerializer.Deserialize<PartVariant>(File.ReadAllText(metadataPath), JsonOptions);
                if (variant is null || !variant.SourceHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase)) continue;
                var pointPath = Path.Combine(Path.GetDirectoryName(metadataPath)!, "pointcloud.v1.bin.gz");
                var points = ReadPointCloud(pointPath);
                loaded.Add(variant with
                {
                    Id = CreateVariantId(product.Id, sourceHash, variant.ConfigurationName),
                    ProductId = product.Id,
                    ProductName = product.Name,
                    SourcePath = sourcePath,
                    SourceLastWriteUtc = File.GetLastWriteTimeUtc(sourcePath),
                    Geometry = variant.Geometry with { PointCloud = points }
                });
            }
            var manifestPath = Path.Combine(root, "manifest.v1.json");
            if (File.Exists(manifestPath))
            {
                var manifest = JsonSerializer.Deserialize<FeatureCacheManifest>(
                    File.ReadAllText(manifestPath), JsonOptions);
                var loadedConfigurations = loaded.Select(x => x.ConfigurationName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (manifest is null || !manifest.Complete ||
                    !manifest.SourceHash.Equals(sourceHash, StringComparison.OrdinalIgnoreCase) ||
                    manifest.ExpectedConfigurations.Any(x => !loadedConfigurations.Contains(x)) ||
                    loadedConfigurations.Count != manifest.ExpectedConfigurations.Count)
                    return false;
            }
            variants = loaded;
            return loaded.Count > 0;
        }
        catch
        {
            variants = [];
            return false;
        }
    }

    private static void WriteFeatureCacheManifest(
        string cacheDirectory,
        string sourceHash,
        IReadOnlyList<string> expectedConfigurations,
        IReadOnlyList<string> extractedConfigurations,
        bool complete,
        ICollection<ExtractionIssue> issues,
        string sourcePath)
    {
        try
        {
            var directory = Path.Combine(cacheDirectory, CacheRevision, sourceHash);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "manifest.v1.json");
            var temporary = path + $".{Guid.NewGuid():N}.tmp";
            var manifest = new FeatureCacheManifest(
                sourceHash,
                expectedConfigurations.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                extractedConfigurations.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                complete);
            File.WriteAllText(temporary, JsonSerializer.Serialize(manifest, JsonOptions));
            File.Move(temporary, path, true);
        }
        catch (Exception ex)
        {
            issues.Add(new ExtractionIssue(IssueSeverity.Warning, "CACHE_MANIFEST_WRITE_FAILED",
                ex.Message, sourcePath));
        }
    }

    private static IReadOnlyList<Point3D> ReadPointCloud(string path)
    {
        if (!File.Exists(path)) return [];
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip);
        var count = reader.ReadInt32();
        if (count is < 0 or > 1_000_000) throw new InvalidDataException("点云缓存数量无效。");
        var result = new Point3D[count];
        for (var i = 0; i < count; i++)
            result[i] = new Point3D(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        return result;
    }

    private static Guid CreateVariantId(Guid productId, string sourceHash, string configuration)
    {
        var input = $"{productId:N}|{sourceHash}|{configuration}";
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return new Guid(hash.AsSpan(0, 16));
    }

    private static CadDocumentType DetectType(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".SLDPRT" => CadDocumentType.Part,
        ".SLDASM" => CadDocumentType.Assembly,
        ".SLDDRW" => CadDocumentType.Drawing,
        _ => CadDocumentType.Unknown
    };

    private static string ComputeHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static List<string> ToStrings(object? value) => value switch
    {
        string[] strings => strings.ToList(),
        object[] objects => objects.Select(Convert.ToString).Where(x => !string.IsNullOrWhiteSpace(x)).Cast<string>().ToList(),
        _ => []
    };

    private static double[] ToDoubles(object? value) => value switch
    {
        double[] doubles => doubles,
        float[] singles => singles.Select(x => (double)x).ToArray(),
        object[] objects => objects.Select(Convert.ToDouble).ToArray(),
        _ => []
    };

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            try { Marshal.FinalReleaseComObject(value); } catch { }
        }
    }

    private sealed record ScannedDocument(ProductFolder Product, string Path, CadDocumentType Type);
    private sealed record MaterialReadResult(
        string? Name,
        string? Source,
        EvidenceValueStatus Status);
    private sealed record DrawingTarget(string Path, string Configuration);
    private sealed record OpenDocumentResult(ModelDoc2? Model, int Error, int Warning);
    private sealed record AssemblyCacheFile(
        string SourceHash,
        string SourcePath,
        IReadOnlyList<AssemblyRecord> Records);
    private sealed record DrawingCacheFile(
        string SourceHash,
        string SourcePath,
        IReadOnlyList<DrawingCacheTarget> Targets);
    private sealed record DrawingCacheTarget(
        string Path,
        string Configuration,
        DrawingEvidence Evidence);
    private sealed record PdfCacheFile(
        string SourceHash,
        string SourcePath,
        DrawingEvidence Evidence);
    private sealed record FeatureCacheManifest(
        string SourceHash,
        IReadOnlyList<string> ExpectedConfigurations,
        IReadOnlyList<string> ExtractedConfigurations,
        bool Complete);
    private sealed class MutableComponent
    {
        public int Occurrences;
        public int MateCount;
        public bool Suppressed;
        public Dictionary<string, int> MateTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class MutableContext
    {
        public int Occurrences;
        public int Mates;
        public HashSet<string> Parents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> MateTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
        public AssemblyContext ToImmutable() => new()
        {
            OccurrenceCount = Occurrences,
            MateCount = Mates,
            ParentAssemblyCount = Parents.Count,
            ParentAssemblyAliases = Parents.Order().ToArray(),
            MateTypeCounts = MateTypes
        };
    }
    private sealed record ContextKey(Guid ProductId, string Path, string Configuration);
    private sealed class ContextKeyComparer : IEqualityComparer<ContextKey>
    {
        public static ContextKeyComparer Instance { get; } = new();
        public bool Equals(ContextKey? x, ContextKey? y) =>
            x is not null && y is not null && x.ProductId == y.ProductId &&
            x.Path.Equals(y.Path, StringComparison.OrdinalIgnoreCase) &&
            ConfigEquals(x.Configuration, y.Configuration);
        public int GetHashCode(ContextKey obj) => HashCode.Combine(
            obj.ProductId, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path));
        private static bool ConfigEquals(string x, string y) =>
            string.IsNullOrWhiteSpace(x) || string.IsNullOrWhiteSpace(y) ||
            x.Equals(y, StringComparison.OrdinalIgnoreCase);
    }
}
