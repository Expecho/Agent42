using System.Diagnostics;
using System.Text;

namespace Agent42.Backend;

/// <summary>What one child process printed and how it ended.</summary>
internal sealed record AppProcessResult(int ExitCode, bool TimedOut, AppCapture Output, AppCapture Error);

/// <summary>A stream's text up to the capture limit; <see cref="Cut"/> when more was printed.</summary>
internal sealed record AppCapture(string Text, bool Cut);

/// <summary>
/// Starts a child with a CLEARED environment, feeds its stdin, captures bounded output and kills the whole process tree
/// on timeout or cancellation.
/// </summary>
internal static class AppProcess
{
    // Far above what is returned, so masking has the whole of what can survive truncation.
    private const int CaptureLimit = 256 * 1024;

    private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(2);

    public static async Task<AppProcessResult> RunAsync(
        ProcessStartInfo start, string stdin, TimeSpan timeout, CancellationToken cancellationToken)
    {
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;

        using var process = Process.Start(start) ?? throw new InvalidOperationException("The process did not start.");
        var output = new CaptureBuffer();
        var error = new CaptureBuffer();
        var readers = Task.WhenAll(output.DrainAsync(process.StandardOutput), error.DrainAsync(process.StandardError));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        var timedOut = false;
        try
        {
            await WriteAsync(process, stdin, deadline.Token);
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
        }

        // A detached grandchild can hold the pipe open forever: take what arrived.
        await Task.WhenAny(readers, Task.Delay(DrainGrace, CancellationToken.None));
        return new AppProcessResult(timedOut ? -1 : process.ExitCode, timedOut, output.Snapshot(), error.Snapshot());
    }

    private static async Task WriteAsync(Process process, string stdin, CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The child exited without reading its input. Its exit code and output say why.
        }
    }

    private sealed class CaptureBuffer
    {
        private readonly StringBuilder _text = new();
        private bool _cut;

        public async Task DrainAsync(StreamReader reader)
        {
            var chunk = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(chunk)) > 0)
            {
                lock (_text)
                {
                    var room = Math.Min(read, CaptureLimit - _text.Length);
                    _text.Append(chunk, 0, room);
                    _cut |= room < read;
                }
            }
        }

        public AppCapture Snapshot()
        {
            lock (_text)
            {
                return new AppCapture(_text.ToString(), _cut);
            }
        }
    }
}
