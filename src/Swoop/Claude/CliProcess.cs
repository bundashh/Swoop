using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Swoop.Agent;

namespace Swoop.Claude;

/// <summary>The pipe to one CLI process; tests substitute a fake.</summary>
internal interface ICliProcess
{
    /// <summary>Stdout lines. Completes when the process closes its output.</summary>
    ChannelReader<string> Output { get; }
    bool HasExited { get; }
    string ErrorTail { get; }
    /// <summary>Writes one already newline-terminated UTF-8 line.</summary>
    Task WriteAsync(ReadOnlyMemory<byte> line);
    void Kill();
}

internal sealed class CliProcess : ICliProcess
{
    private readonly Process _process;
    private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly StringBuilder _errors = new();

    public CliProcess(ProcessStartInfo info)
    {
        _process = Process.Start(info) ?? throw new InvalidOperationException("claude did not start");
        try { JobObject.Add(_process); }
        catch { Kill(); throw; }
        var errors = Pump(_process.StandardError, KeepError);
        Pump(_process.StandardOutput, line => _output.Writer.TryWrite(line), () =>
        {
            errors.Join(500);  // so ErrorTail is complete by the time anyone sees the output end
            _output.Writer.TryComplete();
        });
    }

    public int Id => _process.Id;
    public ChannelReader<string> Output => _output.Reader;

    public bool HasExited
    {
        get { try { return _process.HasExited; } catch (InvalidOperationException) { return true; } }
    }

    public string ErrorTail { get { lock (_errors) return _errors.ToString().Trim(); } }

    public async Task WriteAsync(ReadOnlyMemory<byte> line)
    {
        await _writing.WaitAsync().ConfigureAwait(false);
        try
        {
            var pipe = _process.StandardInput.BaseStream;
            await pipe.WriteAsync(line).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
        }
        finally { _writing.Release(); }
    }

    public void Kill()
    {
        try { _process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }

    // Dedicated threads: process pipes are not overlapped, so async reads would tie up pool threads for the process's life.
    private static Thread Pump(StreamReader from, Action<string> line, Action? end = null)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (from.ReadLine() is { } text) line(text);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
            finally { end?.Invoke(); }
        })
        { IsBackground = true, Name = "claude pipe" };
        thread.Start();
        return thread;
    }

    private void KeepError(string line)
    {
        lock (_errors)
        {
            _errors.AppendLine(line);
            if (_errors.Length > 2000) _errors.Remove(0, _errors.Length - 2000);
        }
    }

    public static ProcessStartInfo StartInfo(Settings settings, string workingDirectory)
    {
        var utf8 = new UTF8Encoding(false);
        var info = new ProcessStartInfo(FindExe(settings.ClaudePath))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            WorkingDirectory = workingDirectory,
        };
        foreach (var arg in new[]
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--include-partial-messages", "--model", ModelRouter.Concrete(settings.Model), "--effort", settings.Effort, "--tools", "",
            "--system-prompt", Prompt.System, "--setting-sources", "", "--strict-mcp-config",
            "--disable-slash-commands", "--no-session-persistence", "--no-chrome",
        })
            info.ArgumentList.Add(arg);
        CleanEnvironment(info.Environment);
        return info;
    }

    /// <summary>Drops anything that could point the CLI at another provider or account, so it uses the claude.ai login.</summary>
    internal static void CleanEnvironment(IDictionary<string, string?> env)
    {
        foreach (var key in env.Keys.ToList())
            if (key.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("MCP_", StringComparison.OrdinalIgnoreCase))
                env.Remove(key);
        env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1";
        env["MAX_THINKING_TOKENS"] = "0";
        // The default retry schedule can stall for minutes; better to tell the owner quickly.
        env["CLAUDE_CODE_MAX_RETRIES"] = "2";
    }

    // Only a real .exe: a .cmd shim would go through cmd.exe, which mangles the multi-line system prompt.
    private static string FindExe(string configured)
    {
        if (configured.Length > 0)
            return File.Exists(configured) ? configured : throw new FileNotFoundException($"ClaudePath does not exist: {configured}");
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin"));
        return dirs.Select(d => Path.Combine(d.Trim('"'), "claude.exe")).FirstOrDefault(File.Exists)
            ?? throw new FileNotFoundException("Claude Code (claude.exe) was not found. Install it or set ClaudePath in swoop.json.");
    }
}
