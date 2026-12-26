using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Agent42.LocalBridge;

/// <summary>
/// The command could not be turned into a process. The message is written by the helper itself and holds no
/// argument values, so it is safe to print.
/// </summary>
public sealed class StdioLaunchException(string message) : Exception(message);

/// <summary>
/// A stdio MCP server the helper starts on this machine (ADR 0076 amendment): one child process per channel,
/// spoken to over its pipes.
///
/// <para><b>Not the SDK's <c>StdioClientTransport</c>.</b> On Windows that wraps every command in
/// <c>cmd.exe /c</c> with partial escaping, which breaks a path with spaces next to a quoted argument and
/// expands <c>%VAR%</c>. Here an <c>.exe</c> is started directly, and only a <c>.cmd</c>/<c>.bat</c> (such as
/// <c>npx</c>) goes through <c>cmd.exe</c>.</para>
///
/// <para>The child inherits the environment, which is how these servers take their API keys, <b>minus the
/// bridge key</b>. Its stderr shares the console with the confirmation prompt, so every line is sanitized,
/// shortened and prefixed.</para>
/// </summary>
public sealed class StdioUpstream : IUpstream, IClientTransport
{
    /// <summary>Longest server stderr line that is shown.</summary>
    public const int MaxStderrLineChars = 200;

    /// <summary>A shown line is broken at this width, so no terminal of 80 columns wraps it without the prefix.</summary>
    public const int StderrWrapChars = 60;

    public const string StderrPrefix = "[server] ";

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromMinutes(5);
    private static readonly string[] Launchable = [".com", ".exe", ".bat", ".cmd"];

    private readonly string _command;
    private readonly IReadOnlyList<string> _arguments;
    private readonly Action<string> _log;
    private readonly TimeSpan _shutdownTimeout;

    public StdioUpstream(string command, IReadOnlyList<string> arguments, Action<string> log, TimeSpan? shutdownTimeout = null)
    {
        _command = command;
        _arguments = arguments;
        _log = log;
        _shutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(5);
    }

    /// <summary>The executable's file name, the only part of the command line that is ever logged.</summary>
    public string Name => ConfirmationGate.Sanitize(Path.GetFileName(_command), keepNewlines: false);

    public async Task<ITransport> ConnectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var process = Process.Start(StartInfo())!;
        var stderr = Task.Run(() => RelayStderrAsync(process.StandardError), CancellationToken.None);
        try
        {
            var streams = new StreamClientTransport(
                process.StandardInput.BaseStream, process.StandardOutput.BaseStream, NullLoggerFactory.Instance);
            return new ProcessTransport(await streams.ConnectAsync(cancellationToken), process, stderr, _shutdownTimeout);
        }
        catch
        {
            await ProcessTransport.StopAsync(process, stderr, TimeSpan.Zero);
            throw;
        }
    }

    /// <summary>
    /// Starts the server once, before the helper dials: a full MCP handshake and <c>tools/list</c>. It also
    /// warms an <c>npx</c>/<c>uvx</c> download, which would not fit the backend's connect budget.
    /// </summary>
    public async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        _log($"starting {Name} to check it (a first download can take a while).");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        try
        {
            await using var client = await McpClient.CreateAsync(
                this, new McpClientOptions { InitializationTimeout = CheckTimeout }, NullLoggerFactory.Instance, timeout.Token);
            var tools = await client.ListToolsAsync(cancellationToken: timeout.Token);
            _log($"{Name} works: {tools.Count} tool(s).");
            return true;
        }
        catch (StdioLaunchException ex)
        {
            _log(ex.Message);
        }
        catch (Exception ex)
        {
            // Ctrl+C is not a failure. Never the message: it can echo what the server printed, or the command line.
            if (!cancellationToken.IsCancellationRequested)
            {
                _log($"{Name} did not start as an MCP server ({ex.GetType().Name}).");
            }
        }

        return false;
    }

    private ProcessStartInfo StartInfo()
    {
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment.Remove(BridgeOptions.KeyVariable);

        var file = OperatingSystem.IsWindows() ? ResolveOnWindows(_command) : _command;
        if (OperatingSystem.IsWindows() && Path.GetExtension(file).ToLowerInvariant() is ".cmd" or ".bat")
        {
            info.FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            info.Arguments = BatchArguments(file, _arguments);
            return info;
        }

        info.FileName = file;
        foreach (var argument in _arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }

    // Process.Start only ever appends ".exe", so "npx" (really npx.cmd) has to be resolved here.
    private static string ResolveOnWindows(string command)
    {
        var extensions = (Environment.GetEnvironmentVariable("PATHEXT") ?? string.Join(';', Launchable))
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(e => e.ToLowerInvariant())
            .Where(Launchable.Contains)
            .ToArray();
        string[] suffixes = Launchable.Contains(Path.GetExtension(command).ToLowerInvariant()) ? [""] : extensions;
        var directories = command.AsSpan().IndexOfAny('\\', '/') >= 0
            ? [""]
            : (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);

        return directories
            .SelectMany(directory => suffixes.Select(suffix => Path.Combine(directory.Trim('"'), command + suffix)))
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .FirstOrDefault()
            ?? throw new StdioLaunchException($"Cannot find '{ConfirmationGate.Sanitize(command, keepNewlines: false)}' (.exe, .cmd or .bat).");
    }

    // cmd.exe has no complete escaping. Inside quotes & | < > ^ are literal; a quote, %VAR% or a line break are
    // not, so those are refused. A trailing backslash is doubled, or the program behind the shim would read \" .
    private static string BatchArguments(string file, IReadOnlyList<string> arguments)
    {
        string[] tokens = [file, .. arguments];
        if (tokens.Any(t => t.AsSpan().IndexOfAny("\"%\r\n") >= 0))
        {
            throw new StdioLaunchException(
                $"{Path.GetFileName(file)} is a batch script: its path and arguments cannot contain \" or % or a line break.");
        }

        var quoted = tokens.Select(t => $"\"{t}{new string('\\', t.Length - t.TrimEnd('\\').Length)}\"");
        return $"/d /v:off /s /c \"{string.Join(' ', quoted)}\"";
    }

    // Read in chunks, not lines: a server that never writes a newline must not grow a buffer without bound.
    private async Task RelayStderrAsync(StreamReader stderr)
    {
        var buffer = new char[1024];
        var line = new StringBuilder();
        try
        {
            int read;
            while ((read = await stderr.ReadAsync(buffer)) > 0)
            {
                foreach (var c in buffer.AsSpan(0, read))
                {
                    if (c is '\n' or '\r')
                    {
                        Flush(line);
                    }
                    else if (line.Length <= MaxStderrLineChars * 2)
                    {
                        line.Append(c);
                    }
                }
            }

            Flush(line);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // the process is gone
        }
    }

    // Runs of white space collapse, so padding cannot wrap a line into something that looks like a prompt.
    private void Flush(StringBuilder line)
    {
        var words = ConfirmationGate.Sanitize(line.ToString().Replace('\t', ' '), keepNewlines: false)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        line.Clear();
        if (words.Length == 0)
        {
            return;
        }

        var text = string.Join(' ', words);
        foreach (var part in text.Take(MaxStderrLineChars).Chunk(StderrWrapChars))
        {
            _log(StderrPrefix + new string(part));
        }
    }

    /// <summary>The stream transport plus the life of the process behind it.</summary>
    private sealed class ProcessTransport(ITransport inner, Process process, Task stderr, TimeSpan shutdownTimeout) : ITransport
    {
        private int _disposed;

        public string? SessionId => inner.SessionId;

        public ChannelReader<JsonRpcMessage> MessageReader => inner.MessageReader;

        // A write to a pipe the server no longer reads cannot be cancelled; stop waiting on it instead.
        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) =>
            inner.SendMessageAsync(message, cancellationToken).WaitAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            // Stdin first: that is how a stdio server is asked to stop.
            await StopAsync(process, stderr, shutdownTimeout);
            await inner.DisposeAsync();
            process.Dispose();
        }

        public static async Task StopAsync(Process process, Task stderr, TimeSpan shutdownTimeout)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // already gone
            }

            using var wait = new CancellationTokenSource(shutdownTimeout);
            try
            {
                await process.WaitForExitAsync(wait.Token);
            }
            catch (OperationCanceledException)
            {
                // killed below
            }

            try
            {
                // Also when the direct process (cmd.exe) has already exited: its children may not have.
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
            {
                // nothing left to kill
            }

            // A grandchild that survived can hold the pipe open; do not wait on it.
            await Task.WhenAny(stderr, Task.Delay(TimeSpan.FromSeconds(1)));
        }
    }
}
