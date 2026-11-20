using System.Diagnostics;
using System.IO;
using System.Text;

namespace HyperVWorkstation.Services;

public sealed record PowerShellRunResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool Success => ExitCode == 0;
}

public sealed class PowerShellRunnerService
{
    private readonly PathResolver _paths;

    public PowerShellRunnerService(PathResolver paths)
    {
        _paths = paths;
    }

    public static string EscapeSingleQuoted(string value) => value.Replace("'", "''");

    public async Task<PowerShellRunResult> RunHostProxyCommandAsync(
        string psBody,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        var scriptPath = EscapeSingleQuoted(_paths.HostProxyManagerScript);
        var wrapped = $"""
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $OutputEncoding = [System.Text.Encoding]::UTF8
            . '{scriptPath}'
            {psBody}
            """;

        return await RunInlineScriptAsync(wrapped, onOutput, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PowerShellRunResult> RunScriptFileAsync(
        string scriptFilePath,
        string arguments,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        var escapedPath = EscapeSingleQuoted(scriptFilePath);
        var wrapped = $$"""
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            $OutputEncoding = [System.Text.Encoding]::UTF8
            try {
                & '{{escapedPath}}' {{arguments}}
                if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
                exit 0
            } catch {
                [Console]::Error.WriteLine($_.Exception.Message)
                exit 1
            }
            """;

        return await RunInlineScriptAsync(wrapped, onOutput, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PowerShellRunResult> RunInlineScriptAsync(
        string scriptContent,
        Action<string>? onOutput = null,
        CancellationToken cancellationToken = default)
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"hv_ws_{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(tempFile, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), cancellationToken)
            .ConfigureAwait(false);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -InputFormat None -ExecutionPolicy Bypass -File \"{tempFile}\"",
                WorkingDirectory = _paths.RepoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var stdout = new StringBuilder();
            var stderr = new StringBuilder();

            var outDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var errDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    outDone.TrySetResult();
                }
                else
                {
                    lock (stdout) { stdout.AppendLine(e.Data); }
                    onOutput?.Invoke(e.Data);
                }
            };

            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null)
                {
                    errDone.TrySetResult();
                }
                else
                {
                    lock (stderr) { stderr.AppendLine(e.Data); }
                    onOutput?.Invoke($"[ERR] {e.Data}");
                }
            };

            process.Start();
            process.StandardInput.Close();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var reg = cancellationToken.Register(() =>
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch
                {
                    // Process already exited
                }
            });

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(outDone.Task, errDone.Task).ConfigureAwait(false);

            return new PowerShellRunResult(process.ExitCode, stdout.ToString().Trim(), stderr.ToString().Trim());
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile))
                {
                    File.Delete(tempFile);
                }
            }
            catch
            {
                // Ignore temp cleanup failure
            }
        }
    }
}
