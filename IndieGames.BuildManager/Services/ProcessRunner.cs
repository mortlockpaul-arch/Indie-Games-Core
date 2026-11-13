using System.Diagnostics;
using System.IO;
namespace IndieGames.BuildManager.Services;
public static class ProcessRunner
{
    public static async Task<int> RunAsync(string exe, IEnumerable<string> args, string workingDir,
        Action<string> output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        using var process = new Process();
        process.StartInfo = new ProcessStartInfo(exe) {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in args) process.StartInfo.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        process.Start();

        async Task PumpAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync(token) is { } line)
                output(line);
        }

        Task completion = Task.WhenAll(PumpAsync(process.StandardOutput), PumpAsync(process.StandardError),
            process.WaitForExitAsync(token));
        try
        {
            await completion.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            int pid = process.Id;
            output($"Cancelling {exe} (PID {pid})...");
            try
            {
                await Task.Run(() =>
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                });
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (Exception error) when (error is InvalidOperationException ||
                error is System.ComponentModel.Win32Exception || error is TimeoutException)
            {
                output($"Could not confirm {exe} (PID {pid}) stopped: {error.Message}");
            }
            finally
            {
                // Observe faults if inherited pipes finish after cancellation.
                _ = completion.ContinueWith(task => { _ = task.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted |
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            throw;
        }
    }
}
