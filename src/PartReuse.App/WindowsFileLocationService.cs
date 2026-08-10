using System.Diagnostics;
using System.IO;

namespace PartReuse.App;

public sealed record FileLocationResult(bool Success, string Message);

public sealed class WindowsFileLocationService
{
    public FileLocationResult Reveal(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new FileLocationResult(false, "没有记录该零件的源文件路径。");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex)
        {
            return new FileLocationResult(false, $"零件路径无效：{ex.Message}");
        }

        if (!File.Exists(fullPath))
            return new FileLocationResult(false, $"零件文件不存在：{fullPath}");

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = BuildSelectArguments(fullPath),
                UseShellExecute = true
            });
            return new FileLocationResult(
                true,
                $"已打开文件位置并选中“{Path.GetFileName(fullPath)}”。");
        }
        catch (Exception ex)
        {
            return new FileLocationResult(false, $"无法打开文件位置：{ex.Message}");
        }
    }

    internal static string BuildSelectArguments(string fullPath) =>
        $"/select,\"{fullPath}\"";
}
