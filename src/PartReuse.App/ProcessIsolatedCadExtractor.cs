using System.Diagnostics;
using System.Text.Json;
using System.IO;
using PartReuse.Core;
using PartReuse.SolidWorks;

namespace PartReuse.App;

internal static class ExtractionWorkerProtocol
{
    public const string WorkerArgument = "--extraction-worker";
    public const string ProgressPrefix = "PARTREUSE_PROGRESS:";
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web);
}

internal static class ExtractionWorkerHost
{
    public static async Task<int> RunAsync(string requestPath, string resultPath)
    {
        try
        {
            var requestJson = await File.ReadAllTextAsync(requestPath);
            var request = JsonSerializer.Deserialize<ExtractionRequest>(
                requestJson, ExtractionWorkerProtocol.JsonOptions)
                ?? throw new InvalidDataException("无法读取提取请求。");
            var progress = new InlineProgress<ProgressUpdate>(update =>
            {
                Console.Out.WriteLine(
                    ExtractionWorkerProtocol.ProgressPrefix +
                    JsonSerializer.Serialize(update, ExtractionWorkerProtocol.JsonOptions));
                Console.Out.Flush();
            });
            var result = await new SolidWorksCadExtractor().ExtractAsync(request, progress);
            await File.WriteAllTextAsync(
                resultPath,
                JsonSerializer.Serialize(result, ExtractionWorkerProtocol.JsonOptions));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Console.Error.Flush();
            return 1;
        }
    }

    private sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}

/// <summary>Runs SolidWorks COM extraction in a separate copy of this executable.</summary>
public sealed class ProcessIsolatedCadExtractor(
    string? executablePath = null,
    TimeSpan? idleTimeout = null) : ICadExtractor
{
    private readonly string _executablePath = executablePath ?? Environment.ProcessPath
        ?? throw new InvalidOperationException("无法确定当前程序路径。");
    private readonly TimeSpan _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(10);

    public async Task<ExtractionResult> ExtractAsync(
        ExtractionRequest request,
        IProgress<ProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var workingDirectory = Path.Combine(
            Path.GetTempPath(), "PartReuseStudio", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workingDirectory);
        var requestPath = Path.Combine(workingDirectory, "request.json");
        var resultPath = Path.Combine(workingDirectory, "result.json");
        await File.WriteAllTextAsync(
            requestPath,
            JsonSerializer.Serialize(request, ExtractionWorkerProtocol.JsonOptions),
            cancellationToken);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _executablePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = AppContext.BaseDirectory
            }
        };
        process.StartInfo.ArgumentList.Add(ExtractionWorkerProtocol.WorkerArgument);
        process.StartInfo.ArgumentList.Add(requestPath);
        process.StartInfo.ArgumentList.Add(resultPath);

        progress?.Report(new ProgressUpdate(
            "extract-worker", "正在启动隔离的 SolidWorks 提取进程…", 1));
        if (!process.Start())
            throw new InvalidOperationException("无法启动 SolidWorks 提取进程。");

        var stderrTask = process.StandardError.ReadToEndAsync();
        var lastProgressUtcTicks = DateTimeOffset.UtcNow.UtcTicks;
        var progressTask = ForwardProgressAsync(
            process,
            progress,
            () => Interlocked.Exchange(
                ref lastProgressUtcTicks,
                DateTimeOffset.UtcNow.UtcTicks));
        try
        {
            await WaitForExitWithIdleTimeoutAsync(
                process,
                () => new DateTimeOffset(
                    Interlocked.Read(ref lastProgressUtcTicks), TimeSpan.Zero),
                cancellationToken);
            await progressTask;
        }
        catch (ExtractionIdleTimeoutException)
        {
            TryTerminate(process);
            TryDeleteWorkingDirectory(workingDirectory);
            throw new TimeoutException(
                $"SolidWorks 提取已连续 {_idleTimeout.TotalMinutes:F0} 分钟没有进度更新，" +
                "可能已经卡死，隔离进程已终止。源文件未被修改。");
        }
        catch (OperationCanceledException)
        {
            TryTerminate(process);
            TryDeleteWorkingDirectory(workingDirectory);
            throw;
        }

        var stderr = (await stderrTask).Trim();
        if (process.ExitCode != 0 || !File.Exists(resultPath))
        {
            TryDeleteWorkingDirectory(workingDirectory);
            throw new InvalidOperationException(
                "SolidWorks 隔离提取进程异常结束。" +
                (stderr.Length == 0 ? "" : $"\n{stderr}"));
        }

        try
        {
            var json = await File.ReadAllTextAsync(resultPath, cancellationToken);
            return JsonSerializer.Deserialize<ExtractionResult>(
                       json, ExtractionWorkerProtocol.JsonOptions)
                   ?? throw new InvalidDataException("隔离提取进程未返回有效结果。");
        }
        finally
        {
            TryDeleteWorkingDirectory(workingDirectory);
        }
    }

    private static async Task ForwardProgressAsync(
        Process process,
        IProgress<ProgressUpdate>? progress,
        Action recordActivity)
    {
        while (await process.StandardOutput.ReadLineAsync() is { } line)
        {
            if (!line.StartsWith(ExtractionWorkerProtocol.ProgressPrefix, StringComparison.Ordinal))
                continue;
            try
            {
                var update = JsonSerializer.Deserialize<ProgressUpdate>(
                    line[ExtractionWorkerProtocol.ProgressPrefix.Length..],
                    ExtractionWorkerProtocol.JsonOptions);
                if (update is not null)
                {
                    recordActivity();
                    progress?.Report(update);
                }
            }
            catch (JsonException)
            {
            }
        }
    }

    private async Task WaitForExitWithIdleTimeoutAsync(
        Process process,
        Func<DateTimeOffset> lastProgressUtc,
        CancellationToken cancellationToken)
    {
        var exitTask = process.WaitForExitAsync(cancellationToken);
        var checkInterval = TimeSpan.FromSeconds(Math.Clamp(
            _idleTimeout.TotalSeconds / 20d, 1d, 30d));
        while (!exitTask.IsCompleted)
        {
            await Task.WhenAny(exitTask, Task.Delay(checkInterval, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (exitTask.IsCompleted) break;
            if (DateTimeOffset.UtcNow - lastProgressUtc() >= _idleTimeout)
                throw new ExtractionIdleTimeoutException();
        }
        await exitTask;
    }

    private sealed class ExtractionIdleTimeoutException : Exception;

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static void TryDeleteWorkingDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
