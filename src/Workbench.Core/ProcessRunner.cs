using System.Diagnostics;
using System.Text;

namespace Workbench.Core;

public sealed record ProcessResult(int ExitCode, string Output, string Error);

public static class ProcessRunner
{
    public static async Task<ProcessResult> RunAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, CancellationToken cancellationToken,
        Action<string>? log = null, string? pathPrefix = null, bool cleanBuildEnvironment = false,
        int captureLimit = 0)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        if (cleanBuildEnvironment)
        {
            foreach (var name in new[] { "CC", "CXX", "RC", "CMAKE_GENERATOR", "CMAKE_GENERATOR_INSTANCE",
                "CMAKE_GENERATOR_PLATFORM", "CMAKE_GENERATOR_TOOLSET", "CMAKE_TOOLCHAIN_FILE" })
                start.Environment.Remove(name);
        }
        if (pathPrefix is not null)
            start.Environment["PATH"] = pathPrefix + ";" + start.Environment["PATH"];

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动 {executable}。");
        using var registration = cancellationToken.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        });
        var stdout = ReadAsync(process.StandardOutput, log, captureLimit);
        var stderr = ReadAsync(process.StandardError, log, captureLimit);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await Task.WhenAll(stdout, stderr).WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return new(process.ExitCode, await stdout, await stderr);
    }

    private static async Task<string> ReadAsync(StreamReader reader, Action<string>? log, int captureLimit)
    {
        var content = new StringBuilder();
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            content.AppendLine(line);
            if (captureLimit > 0 && content.Length - captureLimit > captureLimit)
                content.Remove(0, content.Length - captureLimit);
            log?.Invoke(line);
        }
        return content.ToString();
    }
}
