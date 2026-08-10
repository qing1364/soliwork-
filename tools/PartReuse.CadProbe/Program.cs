using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Diagnostics;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: PartReuse.CadProbe <SLDPRT folder> [sample limit]");
            return 2;
        }

        var root = Path.GetFullPath(args[0]);
        var limit = int.TryParse(args.ElementAtOrDefault(1), out var parsed) ? Math.Clamp(parsed, 1, 1000) : 120;
        var all = Directory.EnumerateFiles(root, "*.SLDPRT", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            })
            .Select(Path.GetFullPath)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var files = SelectSample(all, limit);
        Console.WriteLine($"ROOT={root}");
        Console.WriteLine($"PARTS={all.Length}; SAMPLE={files.Count}");

        SldWorks? sw = null;
        var ownsSolidWorksInstance = false;
        var opened = 0;
        var failures = 0;
        var filesWithAnnotations = 0;
        var filesWithDimXpert = 0;
        var filesWithExplicitTolerance = 0;
        var filesWithPmi = 0;
        var annotationTotal = 0;
        var dimXpertTotal = 0;
        var explicitToleranceTotal = 0;
        var gtolTotal = 0;
        var surfaceFinishTotal = 0;
        var pmiTotal = 0;
        var blockToleranceDocuments = 0;
        var generalToleranceDocuments = 0;
        var generalToleranceClasses = new Dictionary<int, int>();
        var hits = new List<string>();
        try
        {
            var existingSolidWorksPids = Process.GetProcessesByName("SLDWORKS")
                .Select(process => process.Id).ToHashSet();
            sw = new SldWorks { Visible = false, UserControl = false, CommandInProgress = true };
            var probePid = sw.GetProcessID();
            ownsSolidWorksInstance = !existingSolidWorksPids.Contains(probePid);
            if (!ownsSolidWorksInstance)
            {
                Console.Error.WriteLine($"ABORT_EXISTING_SOLIDWORKS_SESSION pid={probePid}");
                return 2;
            }
            Console.WriteLine($"PROBE_SOLIDWORKS_PID={probePid}");
            for (var index = 0; index < files.Count; index++)
            {
                var path = files[index];
                ModelDoc2? model = null;
                var beforeHash = Hash(path);
                var beforeWrite = File.GetLastWriteTimeUtc(path);
                try
                {
                    var spec = (IDocumentSpecification)sw.GetOpenDocSpec(path);
                    spec.DocumentType = (int)swDocumentTypes_e.swDocPART;
                    spec.ReadOnly = true;
                    spec.Silent = true;
                    model = sw.OpenDoc7(spec);
                    Release(spec);
                    if (model is null)
                    {
                        failures++;
                        Console.WriteLine($"[{index + 1}/{files.Count}] OPEN_FAILED {path}");
                        continue;
                    }

                    opened++;
                    var result = Inspect(model);
                    annotationTotal += result.AnnotationCount;
                    dimXpertTotal += result.DimXpertCount;
                    explicitToleranceTotal += result.ExplicitToleranceCount;
                    gtolTotal += result.GtolCount;
                    surfaceFinishTotal += result.SurfaceFinishCount;
                    pmiTotal += result.PmiOnlyCount;
                    if (result.AnnotationCount > 0) filesWithAnnotations++;
                    if (result.DimXpertCount > 0) filesWithDimXpert++;
                    if (result.ExplicitToleranceCount > 0) filesWithExplicitTolerance++;
                    if (result.PmiOnlyCount > 0) filesWithPmi++;
                    if (result.UsesBlockTolerance) blockToleranceDocuments++; else generalToleranceDocuments++;
                    generalToleranceClasses[result.GeneralToleranceClass] =
                        generalToleranceClasses.GetValueOrDefault(result.GeneralToleranceClass) + 1;

                    if (result.AnnotationCount > 0 || result.ExplicitToleranceCount > 0 || result.DimXpertCount > 0)
                    {
                        var hit = $"HIT {path} | annotations={result.AnnotationCount}, dimxpert={result.DimXpertCount}, " +
                                  $"explicitTol={result.ExplicitToleranceCount}, gtol={result.GtolCount}, " +
                                  $"surface={result.SurfaceFinishCount}, pmi={result.PmiOnlyCount}, " +
                                  $"blockTol={result.UsesBlockTolerance}, generalClass={result.GeneralToleranceClass}";
                        hits.Add(hit);
                        Console.WriteLine(hit);
                    }
                    else if ((index + 1) % 10 == 0)
                    {
                        Console.WriteLine($"[{index + 1}/{files.Count}] inspected");
                    }
                }
                catch (Exception ex)
                {
                    failures++;
                    Console.WriteLine($"[{index + 1}/{files.Count}] ERROR {Path.GetFileName(path)} | {ex.Message}");
                }
                finally
                {
                    if (model is not null)
                    {
                        try { sw.CloseDoc(model.GetTitle()); } catch { }
                        Release(model);
                    }
                    var afterHash = Hash(path);
                    var afterWrite = File.GetLastWriteTimeUtc(path);
                    if (!beforeHash.Equals(afterHash, StringComparison.OrdinalIgnoreCase) || beforeWrite != afterWrite)
                        throw new InvalidOperationException($"SOURCE_CHANGED {path}");
                }
            }
        }
        finally
        {
            if (sw is not null)
            {
                if (ownsSolidWorksInstance)
                {
                    try { sw.CommandInProgress = false; sw.ExitApp(); } catch { }
                }
                Release(sw);
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Console.WriteLine("=== SUMMARY ===");
        Console.WriteLine($"opened={opened}; failures={failures}");
        Console.WriteLine($"filesWithAnnotations={filesWithAnnotations}; annotations={annotationTotal}");
        Console.WriteLine($"filesWithDimXpert={filesWithDimXpert}; dimXpertAnnotations={dimXpertTotal}");
        Console.WriteLine($"filesWithExplicitTolerance={filesWithExplicitTolerance}; explicitTolerances={explicitToleranceTotal}");
        Console.WriteLine($"gtols={gtolTotal}; surfaceFinishes={surfaceFinishTotal}; filesWithPmi={filesWithPmi}; pmiOnly={pmiTotal}");
        Console.WriteLine($"blockToleranceDocuments={blockToleranceDocuments}; generalToleranceDocuments={generalToleranceDocuments}");
        Console.WriteLine("generalToleranceClasses=" + string.Join(",", generalToleranceClasses.OrderBy(x => x.Key).Select(x => $"{x.Key}:{x.Value}")));
        Console.WriteLine($"sourceIntegrity=unchanged ({opened + failures} checked)");
        return 0;
    }

    private static ProbeResult Inspect(ModelDoc2 model)
    {
        var extension = model.Extension;
        var usesBlockTolerance = extension.GetUserPreferenceToggle(
            (int)swUserPreferenceToggle_e.swPartDimXpertBlockTolerance,
            (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);
        var generalToleranceClass = extension.GetUserPreferenceInteger(
            (int)swUserPreferenceIntegerValue_e.swPartDimXpertGeneralToleranceClass,
            (int)swUserPreferenceOption_e.swDetailingNoOptionSpecified);

        var annotationCount = 0;
        var dimXpertCount = 0;
        var explicitToleranceCount = 0;
        var gtolCount = 0;
        var surfaceFinishCount = 0;
        var pmiOnlyCount = 0;
        Annotation? annotation = null;
        try
        {
            annotation = model.GetFirstAnnotation2() as Annotation;
            var guard = 0;
            while (annotation is not null && guard++ < 100000)
            {
                annotationCount++;
                var type = annotation.GetType();
                if (annotation.IsDimXpert()) dimXpertCount++;
                if (type == (int)swAnnotationType_e.swGTol) gtolCount++;
                if (type == (int)swAnnotationType_e.swSFSymbol) surfaceFinishCount++;
                if (type == (int)swAnnotationType_e.swPMIOnly) pmiOnlyCount++;
                if (type == (int)swAnnotationType_e.swDisplayDimension)
                {
                    object? specific = null;
                    Dimension? dimension = null;
                    DimensionTolerance? tolerance = null;
                    try
                    {
                        specific = annotation.GetSpecificAnnotation();
                        if (specific is DisplayDimension display)
                        {
                            dimension = display.GetDimension2(0);
                            tolerance = dimension?.Tolerance;
                            if (tolerance is not null && tolerance.Type != (int)swTolType_e.swTolNONE)
                                explicitToleranceCount++;
                        }
                    }
                    catch { }
                    finally
                    {
                        Release(tolerance);
                        Release(dimension);
                        Release(specific);
                    }
                }
                var next = annotation.GetNext3() as Annotation;
                Release(annotation);
                annotation = next;
            }
        }
        finally
        {
            Release(annotation);
            Release(extension);
        }
        return new ProbeResult(annotationCount, dimXpertCount, explicitToleranceCount, gtolCount,
            surfaceFinishCount, pmiOnlyCount, usesBlockTolerance, generalToleranceClass);
    }

    private static IReadOnlyList<string> SelectSample(IReadOnlyList<string> all, int limit)
    {
        if (all.Count <= limit) return all.ToArray();
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in all.OrderByDescending(path => new FileInfo(path).Length).Take(Math.Min(30, limit)))
            selected.Add(path);
        var remaining = limit - selected.Count;
        for (var i = 0; i < remaining; i++)
            selected.Add(all[(int)Math.Floor(i * all.Count / (double)Math.Max(1, remaining))]);
        return selected.Take(limit).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void Release(object? value)
    {
        if (value is null || !Marshal.IsComObject(value)) return;
        try { Marshal.FinalReleaseComObject(value); } catch { }
    }

    private sealed record ProbeResult(
        int AnnotationCount,
        int DimXpertCount,
        int ExplicitToleranceCount,
        int GtolCount,
        int SurfaceFinishCount,
        int PmiOnlyCount,
        bool UsesBlockTolerance,
        int GeneralToleranceClass);
}
