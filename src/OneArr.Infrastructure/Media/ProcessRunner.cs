using System.Diagnostics;
using System.Text;

namespace OneArr.Infrastructure.Media;

/// <summary>Outcome of one external process run. ExitCode is -1 when the process could not
/// start or was killed at the timeout; <see cref="TimedOut"/> distinguishes the two.</summary>
public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut)
{
    public bool Success => ExitCode == 0 && !TimedOut;
}

/// <summary>
/// Runs an external tool (ffmpeg/ffprobe, tar) with an argument list — never a shell, so file
/// paths with spaces or shell metacharacters are passed through exactly. Injectable so tests
/// drive probing, detection and extraction with a fake and never spawn a real binary.
/// </summary>
public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct);

    /// <summary>
    /// Like <see cref="RunAsync"/>, but each stdout/stderr line is also delivered to the callback
    /// as it arrives. Long encodes need this: ffmpeg's -progress output is how progress % and ETA
    /// are known while the encode is still running, not after it. The default implementation
    /// replays the captured output line by line at the end, which keeps simple fakes working;
    /// the system runner overrides it with true incremental delivery. Callbacks run on reader
    /// threads and must be cheap and thread-safe. The returned result still carries the full
    /// (capped) stdout/stderr.
    /// </summary>
    async Task<ProcessResult> RunStreamingAsync(string fileName, IReadOnlyList<string> arguments,
        TimeSpan timeout, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
    {
        var result = await RunAsync(fileName, arguments, timeout, ct);
        if (onStdOutLine is not null)
            foreach (var line in result.StdOut.Split('\n')) onStdOutLine(line.TrimEnd('\r'));
        if (onStdErrLine is not null)
            foreach (var line in result.StdErr.Split('\n')) onStdErrLine(line.TrimEnd('\r'));
        return result;
    }
}

public sealed class SystemProcessRunner : IProcessRunner
{
    // ffprobe JSON and -version output are small; the cap only guards against a tool gone wrong.
    private const int MaxOutputChars = 4 * 1024 * 1024;

    public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) =>
        RunCoreAsync(fileName, arguments, timeout, null, null, ct);

    public Task<ProcessResult> RunStreamingAsync(string fileName, IReadOnlyList<string> arguments,
        TimeSpan timeout, Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct) =>
        RunCoreAsync(fileName, arguments, timeout, onStdOutLine, onStdErrLine, ct);

    private async Task<ProcessResult> RunCoreAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout,
        Action<string>? onStdOutLine, Action<string>? onStdErrLine, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("process did not start");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new ProcessResult(-1, "", ex.Message, false);
        }

        using (process)
        {
            try { process.StandardInput.Close(); } catch (IOException) { /* already gone */ }
            // Both streams are drained concurrently: reading one to the end before the other
            // deadlocks when the tool fills the unread pipe.
            var stdout = ReadCappedAsync(process.StandardOutput, onStdOutLine);
            var stderr = ReadCappedAsync(process.StandardError, onStdErrLine);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* exited meanwhile */ }
                await Task.WhenAll(Swallow(stdout), Swallow(stderr));
                if (ct.IsCancellationRequested) throw;
                return new ProcessResult(-1, await Swallow(stdout), await Swallow(stderr), true);
            }
            return new ProcessResult(process.ExitCode, await stdout, await stderr, false);
        }
    }

    private static async Task<string> Swallow(Task<string> read)
    {
        try { return await read; } catch (Exception) { return ""; }
    }

    private static async Task<string> ReadCappedAsync(StreamReader reader, Action<string>? onLine)
    {
        var builder = new StringBuilder();
        var pending = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            if (builder.Length < MaxOutputChars)
                builder.Append(buffer, 0, Math.Min(read, MaxOutputChars - builder.Length));
            // Past the cap the stream is still drained, just not kept. Line callbacks keep
            // firing past the cap: a long encode's progress matters more than its log head.
            if (onLine is not null)
            {
                for (var i = 0; i < read; i++)
                {
                    var c = buffer[i];
                    // ffmpeg status lines end with \r when writing to a terminal and \n with
                    // -progress pipe:1; treat both as line ends so either shape is delivered.
                    if (c is '\n' or '\r')
                    {
                        if (pending.Length > 0) { onLine(pending.ToString()); pending.Clear(); }
                    }
                    else if (pending.Length < 8192) pending.Append(c);
                }
            }
        }
        if (onLine is not null && pending.Length > 0) onLine(pending.ToString());
        return builder.ToString();
    }
}
