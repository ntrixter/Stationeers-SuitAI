using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SuitAI;

/// <summary>One long-running `claude -p` process speaking stream-json on stdin/stdout.</summary>
public sealed class ClaudeProcess : IDisposable
{
    private Process _process;
    private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();
    private readonly ConcurrentQueue<string> _stderr = new ConcurrentQueue<string>();
    private static readonly JsonSerializerSettings AsciiJson = new JsonSerializerSettings
    {
        StringEscapeHandling = StringEscapeHandling.EscapeNonAscii,
        Formatting = Formatting.None
    };

    public string Model { get; private set; }
    public bool Alive
    {
        get
        {
            try { return _process != null && !_process.HasExited; }
            catch { return false; }
        }
    }

    public void Start(string exe, string workingDirectory, IList<string> args, string model, IDictionary<string, string> env = null)
    {
        Model = model;
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = string.Join(" ", args.Select(Quote)),
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        // Use the signed-in Claude account, never an API key from the environment.
        foreach (var key in psi.EnvironmentVariables.Keys.Cast<string>().ToList())
        {
            if (key.Equals("ANTHROPIC_API_KEY", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("ANTHROPIC_AUTH_TOKEN", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("CLAUDE_CODE_ENTRYPOINT", StringComparison.OrdinalIgnoreCase))
                psi.EnvironmentVariables.Remove(key);
        }

        if (env != null) foreach (var kv in env) psi.EnvironmentVariables[kv.Key] = kv.Value;

        Log.Info($"Starting: {exe} {psi.Arguments}");
        _process = Process.Start(psi);
        var p = _process;
        new Thread(() => Pump(p.StandardOutput, _lines)) { IsBackground = true, Name = "SuitAI-stdout" }.Start();
        new Thread(() => Pump(p.StandardError, _stderr)) { IsBackground = true, Name = "SuitAI-stderr" }.Start();
    }

    private static void Pump(System.IO.StreamReader reader, ConcurrentQueue<string> queue)
    {
        try
        {
            string line;
            while ((line = reader.ReadLine()) != null) queue.Enqueue(line);
        }
        catch { }
    }

    public bool TryRead(out string line) => _lines.TryDequeue(out line);
    public bool HasLines => !_lines.IsEmpty;

    public string DrainStderr()
    {
        var sb = new StringBuilder();
        while (_stderr.TryDequeue(out var l)) sb.AppendLine(l);
        return sb.ToString().Trim();
    }

    public void Send(JObject message)
    {
        if (!Alive) return;
        try
        {
            _process.StandardInput.WriteLine(JsonConvert.SerializeObject(message, AsciiJson));
            _process.StandardInput.Flush();
        }
        catch (Exception e) { Log.Error("stdin write failed", e); }
    }

    public void Dispose()
    {
        var p = _process;
        _process = null;
        if (p == null) return;
        try { p.StandardInput.Close(); } catch { }
        try
        {
            if (!p.WaitForExit(2000))
            {
                // Kill the tree so the StationMCP sidecar child does not linger.
                var kill = Process.Start(new ProcessStartInfo("taskkill", $"/T /F /PID {p.Id}")
                    { UseShellExecute = false, CreateNoWindow = true });
                kill?.WaitForExit(3000);
            }
        }
        catch (Exception e) { Log.Warn("Stopping claude failed: " + e.Message); }
    }

    private static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return arg;
        var sb = new StringBuilder("\"");
        int backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') { sb.Append('\\', backslashes * 2 + 1); sb.Append('"'); }
            else { sb.Append('\\', backslashes); sb.Append(c); }
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }
}
