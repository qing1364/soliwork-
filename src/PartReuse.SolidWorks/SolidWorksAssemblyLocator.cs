using System.Diagnostics;
using System.Runtime.InteropServices;
using PartReuse.Core;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace PartReuse.SolidWorks;

public sealed class SolidWorksAssemblyLocator : IAssemblyLocator
{
    public Task<AssemblyLocationResult> OpenPartAsync(
        PartVariant part,
        CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<AssemblyLocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(OpenPartOnSta(part, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                completion.SetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                completion.SetResult(new AssemblyLocationResult(
                    false,
                    $"SolidWorks 打开零件失败：{ex.Message}"));
            }
        })
        {
            IsBackground = true,
            Name = "PartReuse.SolidWorks.PartOpener.STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    public Task<AssemblyLocationResult> LocateAsync(
        PartVariant part,
        IReadOnlyList<ProductFolder> products,
        CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<AssemblyLocationResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(LocateOnSta(part, products, cancellationToken));
            }
            catch (OperationCanceledException)
            {
                completion.SetCanceled(cancellationToken);
            }
            catch (Exception ex)
            {
                completion.SetResult(new AssemblyLocationResult(
                    false,
                    $"SolidWorks 定位失败：{ex.Message}"));
            }
        })
        {
            IsBackground = true,
            Name = "PartReuse.SolidWorks.Locator.STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static AssemblyLocationResult OpenPartOnSta(
        PartVariant part,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(part.SourcePath) || !File.Exists(part.SourcePath))
            return new AssemblyLocationResult(
                false,
                $"零件文件不存在，无法打开：{part.SourcePath}");

        SldWorks? solidWorks = null;
        ModelDoc2? model = null;
        var createdSession = false;
        try
        {
            solidWorks = TryGetActiveSolidWorks();
            if (solidWorks is null)
            {
                solidWorks = new SldWorks();
                createdSession = true;
            }

            solidWorks.Visible = true;
            solidWorks.UserControl = true;
            solidWorks.CommandInProgress = false;
            solidWorks.FrameState = (int)swWindowState_e.swWindowMaximized;

            model = solidWorks.IGetOpenDocumentByName2(part.SourcePath);
            if (model is null)
            {
                var specification = (IDocumentSpecification)solidWorks.GetOpenDocSpec(part.SourcePath);
                specification.DocumentType = (int)swDocumentTypes_e.swDocPART;
                specification.ReadOnly = true;
                specification.Silent = true;
                model = solidWorks.OpenDoc7(specification);
            }

            if (model is null)
                return new AssemblyLocationResult(
                    false,
                    $"SolidWorks 无法打开零件：{part.SourcePath}");

            if (!string.IsNullOrWhiteSpace(part.ConfigurationName))
            {
                try { model.ShowConfiguration2(part.ConfigurationName); }
                catch { }
            }

            var activationError = 0;
            solidWorks.ActivateDoc3(
                model.GetTitle(),
                true,
                (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                ref activationError);
            model.ClearSelection2(true);
            model.ViewZoomtofit2();
            BringSolidWorksToFront(solidWorks);
            return new AssemblyLocationResult(
                true,
                $"已在 SolidWorks 中只读打开零件“{part.DisplayName}”（{part.ConfigurationName}）。");
        }
        finally
        {
            Release(model);
            if (solidWorks is not null)
            {
                try
                {
                    solidWorks.Visible = true;
                    solidWorks.UserControl = true;
                }
                catch { }
                Release(solidWorks);
            }

            if (createdSession)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
    }

    private static AssemblyLocationResult LocateOnSta(
        PartVariant part,
        IReadOnlyList<ProductFolder> products,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(part.SourcePath) || !File.Exists(part.SourcePath))
            return new AssemblyLocationResult(
                false,
                $"零件文件不存在，无法在装配体中定位：{part.SourcePath}");

        var candidates = EnumerateAssemblyCandidatesAcrossProducts(
            products,
            part.AssemblyContext.ParentAssemblyAliases);
        if (candidates.Count == 0)
            return new AssemblyLocationResult(
                false,
                "当前导入的产品中没有找到可打开的 SLDASM 装配体。");

        SldWorks? solidWorks = null;
        var createdSession = false;
        var checkedAssemblies = 0;
        var failedAssemblies = 0;
        try
        {
            solidWorks = TryGetActiveSolidWorks();
            if (solidWorks is null)
            {
                solidWorks = new SldWorks();
                createdSession = true;
            }

            solidWorks.Visible = true;
            solidWorks.UserControl = true;
            solidWorks.CommandInProgress = false;
            solidWorks.FrameState = (int)swWindowState_e.swWindowMaximized;

            foreach (var assemblyPath in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                checkedAssemblies++;
                ModelDoc2? model = null;
                var openedByLocator = false;
                try
                {
                    model = solidWorks.IGetOpenDocumentByName2(assemblyPath);
                    if (model is null)
                    {
                        var specification = (IDocumentSpecification)solidWorks.GetOpenDocSpec(assemblyPath);
                        specification.DocumentType = (int)swDocumentTypes_e.swDocASSEMBLY;
                        specification.ReadOnly = true;
                        specification.Silent = true;
                        specification.UseLightWeightDefault = false;
                        model = solidWorks.OpenDoc7(specification);
                        openedByLocator = model is not null;
                    }

                    if (model is null)
                    {
                        failedAssemblies++;
                        continue;
                    }

                    var configurations = ConfigurationNames(model);
                    foreach (var configuration in configurations)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!IsActiveConfiguration(model, configuration) &&
                            !model.ShowConfiguration2(configuration))
                            continue;

                        var components = MatchingComponents(model, part.SourcePath);
                        if (components.Count == 0) continue;

                        var activationError = 0;
                        solidWorks.ActivateDoc3(
                            model.GetTitle(),
                            true,
                            (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                            ref activationError);
                        model.ClearSelection2(true);
                        var selected = 0;
                        foreach (var component in components)
                        {
                            try
                            {
                                if (component.Select4(selected > 0, null, false)) selected++;
                            }
                            finally
                            {
                                Release(component);
                            }
                        }

                        if (selected == 0) continue;
                        model.ViewZoomToSelection();
                        BringSolidWorksToFront(solidWorks);
                        // Keep the successfully located assembly open for the
                        // engineer. Unsuccessful documents are still closed.
                        openedByLocator = false;
                        var configurationText = string.IsNullOrWhiteSpace(configuration)
                            ? ""
                            : $"，配置“{configuration}”";
                        return new AssemblyLocationResult(
                            true,
                            $"已在装配体“{Path.GetFileNameWithoutExtension(assemblyPath)}”{configurationText}中选中 {selected} 个“{part.DisplayName}”实例。",
                            assemblyPath,
                            selected);
                    }
                }
                catch (COMException)
                {
                    failedAssemblies++;
                }
                finally
                {
                    if (model is not null)
                    {
                        if (openedByLocator)
                        {
                            try { solidWorks.CloseDoc(model.GetTitle()); }
                            catch { }
                        }
                        Release(model);
                    }
                }
            }

            var parentHint = part.AssemblyContext.ParentAssemblyAliases.Count == 0
                ? ""
                : $" 已记录父装配体：{string.Join("、", part.AssemblyContext.ParentAssemblyAliases)}。";
            var failureHint = failedAssemblies == 0
                ? ""
                : $" 其中 {failedAssemblies} 个装配体无法打开。";
            return new AssemblyLocationResult(
                false,
                $"已在 {products.Count} 个产品目录中检查 {checkedAssemblies} 个装配体，" +
                $"但没有找到真实引用路径为“{part.SourcePath}”的可选中实例。{parentHint}{failureHint}");
        }
        finally
        {
            if (solidWorks is not null)
            {
                // The visible user-controlled session must remain open after
                // locating. Releasing only this RCW does not close SolidWorks.
                try
                {
                    solidWorks.Visible = true;
                    solidWorks.UserControl = true;
                }
                catch { }
                Release(solidWorks);
            }

            if (createdSession)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
    }

    internal static IReadOnlyList<string> EnumerateAssemblyCandidatesAcrossProducts(
        IReadOnlyList<ProductFolder> products,
        IReadOnlyList<string>? parentAssemblyAliases = null)
    {
        var groups = products
            .Where(product => !string.IsNullOrWhiteSpace(product.RootPath))
            .GroupBy(product => Path.GetFullPath(product.RootPath), StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var product = group.First();
                return EnumerateAssemblyCandidates(
                    product.RootPath,
                    product.Name,
                    parentAssemblyAliases);
            })
            .Where(group => group.Count > 0)
            .ToArray();
        if (groups.Length == 0) return [];

        // Interleave the already-prioritized lists. This checks each product's
        // likely top-level assembly before walking deep subassemblies in only
        // one product, which is important for cross-product references.
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var maxCount = groups.Max(group => group.Count);
        for (var index = 0; index < maxCount; index++)
        {
            foreach (var group in groups)
            {
                if (index >= group.Count) continue;
                if (seen.Add(group[index])) result.Add(group[index]);
            }
        }
        return result;
    }

    internal static IReadOnlyList<string> EnumerateAssemblyCandidates(
        string rootPath,
        string productName,
        IReadOnlyList<string>? parentAssemblyAliases = null)
    {
        IEnumerable<string> paths;
        try
        {
            if (File.Exists(rootPath) &&
                Path.GetExtension(rootPath).Equals(".SLDASM", StringComparison.OrdinalIgnoreCase))
            {
                paths = [Path.GetFullPath(rootPath)];
            }
            else if (Directory.Exists(rootPath))
            {
                paths = Directory.EnumerateFiles(rootPath, "*.SLDASM", SearchOption.AllDirectories)
                    .Where(path => !Path.GetFileName(path).StartsWith("~$", StringComparison.OrdinalIgnoreCase))
                    .Select(Path.GetFullPath);
            }
            else
            {
                return [];
            }

            var aliases = (parentAssemblyAliases ?? [])
                .Where(alias => !string.IsNullOrWhiteSpace(alias))
                .Select(alias => alias.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var root = Directory.Exists(rootPath)
                ? Path.GetFullPath(rootPath)
                : Path.GetDirectoryName(Path.GetFullPath(rootPath)) ?? "";

            return paths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(path => new
                {
                    Path = path,
                    Depth = RelativeDepth(root, path),
                    ProductNameMatch = Path.GetFileNameWithoutExtension(path)
                        .Contains(productName, StringComparison.OrdinalIgnoreCase),
                    ParentAliasMatch = aliases.Contains(Path.GetFileNameWithoutExtension(path)),
                    Size = SafeFileLength(path)
                })
                // Root-level, product-like and larger assemblies are the most
                // likely complete products. Direct recorded parents are the
                // fallback when the top-level file cannot resolve the part.
                .OrderBy(item => item.Depth)
                .ThenByDescending(item => item.ProductNameMatch)
                .ThenByDescending(item => item.Size)
                .ThenByDescending(item => item.ParentAliasMatch)
                .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
                .Select(item => item.Path)
                .ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    private static IReadOnlyList<string> ConfigurationNames(ModelDoc2 model)
    {
        var names = (model.GetConfigurationNames() as object[] ?? [])
            .Select(Convert.ToString)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToList();
        try
        {
            var active = model.GetActiveConfiguration() as Configuration;
            if (active is not null)
            {
                names.RemoveAll(name => name.Equals(active.Name, StringComparison.OrdinalIgnoreCase));
                names.Insert(0, active.Name);
                Release(active);
            }
        }
        catch { }
        return names.Count == 0 ? [""] : names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsActiveConfiguration(ModelDoc2 model, string configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration)) return true;
        Configuration? active = null;
        try
        {
            active = model.GetActiveConfiguration() as Configuration;
            return active is not null &&
                   active.Name.Equals(configuration, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
        finally
        {
            Release(active);
        }
    }

    private static IReadOnlyList<Component2> MatchingComponents(ModelDoc2 model, string partPath)
    {
        var result = new List<Component2>();
        object[] components;
        try
        {
            components = ((AssemblyDoc)model).GetComponents(false) as object[] ?? [];
        }
        catch
        {
            return result;
        }

        foreach (var value in components)
        {
            if (value is not Component2 component) continue;
            try
            {
                if (PathsEqual(component.GetPathName(), partPath))
                {
                    result.Add(component);
                    continue;
                }
            }
            catch { }
            Release(component);
        }
        return result;
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return Path.GetFullPath(left).Equals(
                Path.GetFullPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return left.Equals(right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static int RelativeDepth(string root, string path)
    {
        try
        {
            var directory = Path.GetDirectoryName(path) ?? root;
            var relative = Path.GetRelativePath(root, directory);
            if (relative == ".") return 0;
            return relative.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries).Length;
        }
        catch
        {
            return int.MaxValue;
        }
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static SldWorks? TryGetActiveSolidWorks()
    {
        try
        {
            if (CLSIDFromProgID("SldWorks.Application", out var classId) != 0) return null;
            return GetActiveObject(ref classId, IntPtr.Zero, out var value) == 0
                ? value as SldWorks
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void BringSolidWorksToFront(SldWorks solidWorks)
    {
        try
        {
            var process = Process.GetProcessById(solidWorks.GetProcessID());
            var handle = process.MainWindowHandle;
            if (handle == IntPtr.Zero) return;
            ShowWindow(handle, 9);
            SetForegroundWindow(handle);
        }
        catch { }
    }

    private static void Release(object? value)
    {
        if (value is null || !Marshal.IsComObject(value)) return;
        try { Marshal.FinalReleaseComObject(value); }
        catch { }
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string programId, out Guid classId);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(
        ref Guid classId,
        IntPtr reserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object value);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr windowHandle, int command);
}
