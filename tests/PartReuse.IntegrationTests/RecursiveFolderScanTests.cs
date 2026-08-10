using PartReuse.Core;
using PartReuse.App;
using PartReuse.SolidWorks;

namespace PartReuse.IntegrationTests;

public sealed class RecursiveFolderScanTests
{
    [Fact]
    public void Selected_3d_folder_remains_the_product_and_sibling_pdf_is_not_imported()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-bundle-{Guid.NewGuid():N}");
        try
        {
            var cadFolder = Path.Combine(root, "3D");
            var pdfFolder = Path.Combine(root, "T-260326-OGP-1", "工程图", "下级目录");
            Directory.CreateDirectory(cadFolder);
            Directory.CreateDirectory(pdfFolder);
            File.WriteAllText(Path.Combine(cadFolder, "零件A.SLDPRT"), "test");
            File.WriteAllText(Path.Combine(pdfFolder, "零件A.PDF"), "test");

            var from3d = MainViewModel.CreateAnalysisInput(new ChatAttachmentItem(cadFolder));
            var merged = MainViewModel.CreateAnalysisInputs([
                new ChatAttachmentItem(cadFolder)
            ]);
            var files = SolidWorksCadExtractor.EnumerateSupportedProductFiles(root);

            Assert.Equal(Path.GetFullPath(cadFolder), from3d.Product.RootPath);
            Assert.Single(merged);
            Assert.Contains(files, path => path.EndsWith("零件A.SLDPRT", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, path => path.EndsWith("零件A.PDF", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Product_folder_scan_reads_supported_files_at_every_nested_level()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-deep-{Guid.NewGuid():N}");
        try
        {
            var level1 = Path.Combine(root, "车身次焊接");
            var level2 = Path.Combine(level1, "抽屉安装板组焊");
            var level3 = Path.Combine(level2, "更深层零件");
            Directory.CreateDirectory(level3);
            File.WriteAllText(Path.Combine(root, "总装.SLDASM"), "test");
            File.WriteAllText(Path.Combine(level1, "子装配.SLDASM"), "test");
            File.WriteAllText(Path.Combine(level2, "侧板.SLDPRT"), "test");
            File.WriteAllText(Path.Combine(level3, "工程图.SLDDRW"), "test");
            File.WriteAllText(Path.Combine(level3, "说明.PDF"), "test");
            File.WriteAllText(Path.Combine(level3, "忽略.txt"), "test");
            File.WriteAllText(Path.Combine(level3, "~$临时锁定.SLDPRT"), "temporary");
            File.WriteAllBytes(Path.Combine(level3, "空文件.SLDASM"), []);
            var issues = new List<ExtractionIssue>();

            var files = SolidWorksCadExtractor.EnumerateSupportedProductFiles(root, issues);

            Assert.Equal(3, files.Count);
            Assert.Contains(files, x => x.EndsWith("总装.SLDASM", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(files, x => x.EndsWith("子装配.SLDASM", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(files, x => x.EndsWith("侧板.SLDPRT", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, x => x.EndsWith("工程图.SLDDRW", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, x => x.EndsWith("说明.PDF", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(files, x => x.EndsWith("忽略.txt", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(issues, x => x.Code == "TEMPORARY_CAD_FILE_SKIPPED");
            Assert.Contains(issues, x => x.Code == "EMPTY_CAD_FILE_SKIPPED");
            Assert.Equal(files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase), files);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Same_named_3d_folders_receive_distinct_A_and_B_product_labels()
    {
        var root = Path.Combine(Path.GetTempPath(), $"partreuse-labels-{Guid.NewGuid():N}");
        var first = Path.Combine(root, "产品甲", "3D");
        var second = Path.Combine(root, "产品乙", "3D");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        try
        {
            var inputs = MainViewModel.CreateAnalysisInputs(
            [
                new ChatAttachmentItem(first),
                new ChatAttachmentItem(second)
            ]);

            Assert.Equal(2, inputs.Count);
            Assert.StartsWith("产品A · 产品甲 / 3D", inputs[0].Product.Name);
            Assert.StartsWith("产品B · 产品乙 / 3D", inputs[1].Product.Name);
            Assert.NotEqual(inputs[0].Product.Name, inputs[1].Product.Name);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
