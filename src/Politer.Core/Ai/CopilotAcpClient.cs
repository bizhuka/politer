using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Politer.Core.Ai;

public sealed record CopilotOptions(string ExePath, string Model, string ReasoningEffort, string WorkDir);

public sealed class CopilotException(string message) : Exception(message);

/// <summary>
/// Talks to a long-lived `copilot --acp` process (Agent Client Protocol, JSON-RPC over stdio).
/// Keeping the process warm and a spare session ready cuts latency from ~6 s to ~1 s per rewrite.
/// Every rewrite gets its own fresh session so earlier texts never leak into the context.
/// </summary>
public sealed class CopilotAcpClient : IAsyncDisposable
{
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly ConcurrentDictionary<string, Action<string>> _chunkHandlers = new();
    private readonly LinkedList<string> _stderrTail = new();
    private Process? _proc;
    private StreamWriter? _stdin;
    private CopilotOptions? _procOptions;
    private Task<string>? _spareSession;
    private int _nextId;

    public CopilotOptions Options { get; set; }
    public event Action<string>? Log;

    public CopilotAcpClient(CopilotOptions options) => Options = options;

    public bool IsRunning => _proc is { HasExited: false };

    /// <summary>Starts the process (if needed) and prepares a spare session.</summary>
    public async Task WarmUpAsync(CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct);
        _spareSession ??= NewSessionAsync(CancellationToken.None);
        await _spareSession.WaitAsync(ct);
    }

    /// <summary>Sends one prompt in a fresh session; streams text chunks to <paramref name="onChunk"/>.</summary>
    public async Task<string> PromptAsync(string prompt, Action<string>? onChunk = null, CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct);
        string sessionId = await TakeSessionAsync(ct);
        _spareSession = NewSessionAsync(CancellationToken.None); // ready for next time
        _ = _spareSession.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

        var text = new StringBuilder();
        _chunkHandlers[sessionId] = chunk =>
        {
            lock (text) text.Append(chunk);
            onChunk?.Invoke(chunk);
        };
        try
        {
            using var reg = ct.Register(() =>
            {
                // Runs inside CancellationTokenSource.Cancel(): a dead Copilot must not make that call throw.
                try { Notify("session/cancel", new JsonObject { ["sessionId"] = sessionId }); }
                catch (CopilotException ex) { Log?.Invoke("Cancel not delivered: " + ex.Message); }
            });
            var result = await RequestAsync("session/prompt", new JsonObject
            {
                ["sessionId"] = sessionId,
                ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = prompt }),
            }, TimeSpan.FromSeconds(120), ct);
            ct.ThrowIfCancellationRequested();
            string? stop = (string?)result?["stopReason"];
            if (stop == "cancelled") throw new OperationCanceledException();
            if (stop is "refusal") throw new CopilotException("The model refused to rewrite this text.");
            lock (text) return text.ToString();
        }
        finally
        {
            _chunkHandlers.TryRemove(sessionId, out _);
            _ = RequestAsync("session/close", new JsonObject { ["sessionId"] = sessionId }, TimeSpan.FromSeconds(10), CancellationToken.None)
                .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
    }

    private async Task<string> TakeSessionAsync(CancellationToken ct)
    {
        var spare = _spareSession;
        _spareSession = null;
        if (spare != null)
        {
            try { return await spare.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { Log?.Invoke("Spare session failed, creating a new one: " + ex.Message); }
        }
        return await NewSessionAsync(ct);
    }

    private async Task<string> NewSessionAsync(CancellationToken ct)
    {
        var r = await RequestAsync("session/new", new JsonObject
        {
            ["cwd"] = Options.WorkDir,
            ["mcpServers"] = new JsonArray(),
        }, TimeSpan.FromSeconds(60), ct);
        return (string?)r?["sessionId"] ?? throw new CopilotException("Copilot did not return a session id.");
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        await _startLock.WaitAsync(ct);
        try
        {
            if (IsRunning && _procOptions == Options) return;
            if (_proc != null) StopProcess();
            StartProcess();
            var init = await RequestAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = 1,
                ["clientCapabilities"] = new JsonObject
                {
                    ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                    ["terminal"] = false,
                },
            }, TimeSpan.FromSeconds(60), ct);
            Log?.Invoke($"Copilot ACP ready ({Options.Model}): {init?["agentInfo"]?.ToJsonString()}");
        }
        finally { _startLock.Release(); }
    }

    private void StartProcess()
    {
        var o = Options;
        Directory.CreateDirectory(o.WorkDir);
        string args = BuildArguments(o, UserMcpServers());

        bool isScript = o.ExePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || o.ExePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo
        {
            FileName = isScript ? "cmd.exe" : o.ExePath,
            Arguments = isScript ? $"/d /s /c \"{Quote(o.ExePath)} {args}\"" : args,
            WorkingDirectory = o.WorkDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        Log?.Invoke($"Starting {psi.FileName} {psi.Arguments}");
        Process proc;
        try { proc = Process.Start(psi) ?? throw new CopilotException("Could not start Copilot CLI."); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new CopilotException($"Could not start Copilot CLI at '{o.ExePath}': {ex.Message}");
        }
        proc.EnableRaisingEvents = true;
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (_stderrTail) { _stderrTail.AddLast(e.Data); while (_stderrTail.Count > 20) _stderrTail.RemoveFirst(); }
            Log?.Invoke("copilot stderr: " + e.Data);
        };
        proc.BeginErrorReadLine();
        proc.Exited += (_, _) =>
        {
            if (!ReferenceEquals(proc, _proc)) return; // we stopped it ourselves
            Log?.Invoke($"Copilot CLI exited unexpectedly (exit code {proc.ExitCode}). {StderrSummary()}");
            FailAll(new CopilotException("Copilot CLI exited. " + StderrSummary()));
        };
        _proc = proc;
        _procOptions = o;
        _stdin = proc.StandardInput;
        _stdin.AutoFlush = true;
        _spareSession = null;
        var reader = proc.StandardOutput;
        _ = Task.Run(() => ReadLoop(proc, reader));
    }

    /// <summary>
    /// Command line for `copilot --acp`. Keeps every request small and quick:
    /// `--available-tools=` (an explicitly empty list; a bare `--available-tools` means all tools)
    /// drops ~22k tokens of tool definitions, and the user's own MCP servers are switched off because
    /// Copilot waits for them on every turn (an unreachable one costs about a second each time).
    /// </summary>
    public static string BuildArguments(CopilotOptions o, IEnumerable<string> mcpServersToDisable)
    {
        var args = new StringBuilder($"--acp --model {Quote(o.Model)} --available-tools= --no-custom-instructions --disable-builtin-mcps --no-color");
        foreach (var server in mcpServersToDisable)
            args.Append($" --disable-mcp-server {Quote(server)}");
        if (!string.IsNullOrWhiteSpace(o.ReasoningEffort)) args.Append($" --reasoning-effort {Quote(o.ReasoningEffort)}");
        return args.ToString();
    }

    /// <summary>Names of the MCP servers in the user's Copilot config (`$COPILOT_HOME` or ~/.copilot).</summary>
    public static IReadOnlyList<string> UserMcpServers(string? configPath = null)
    {
        configPath ??= Path.Combine(
            Environment.GetEnvironmentVariable("COPILOT_HOME") is { Length: > 0 } home
                ? home
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot"),
            "mcp-config.json");
        try
        {
            if (!File.Exists(configPath)) return [];
            var root = JsonNode.Parse(File.ReadAllText(configPath), documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            return root?["mcpServers"] is JsonObject servers
                ? servers.Select(kv => kv.Key).Where(name => name.Length > 0).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return []; // Unreadable config: Copilot just starts the servers as usual.
        }
    }

    private void ReadLoop(Process proc, StreamReader reader)
    {
        try
        {
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                JsonNode? msg;
                try { msg = JsonNode.Parse(line); } catch { continue; }
                if (msg is not JsonObject obj) continue;
                bool hasId = obj.TryGetPropertyValue("id", out var idNode) && idNode != null;
                string? method = (string?)obj["method"];

                if (method == null && hasId)
                {
                    if (idNode!.GetValueKind() == JsonValueKind.Number && _pending.TryRemove(idNode.GetValue<int>(), out var tcs))
                    {
                        if (obj["error"] is JsonNode err)
                            tcs.TrySetException(new CopilotException(DescribeError(err)));
                        else
                            tcs.TrySetResult(obj["result"]);
                    }
                }
                else if (method == "session/update")
                {
                    var p = obj["params"];
                    var update = p?["update"];
                    if ((string?)update?["sessionUpdate"] == "agent_message_chunk" &&
                        (string?)update?["content"]?["type"] == "text" &&
                        _chunkHandlers.TryGetValue((string?)p?["sessionId"] ?? "", out var handler))
                    {
                        handler((string?)update?["content"]?["text"] ?? "");
                    }
                }
                else if (method != null && hasId)
                {
                    // Agent -> client request. We never grant tools or file access.
                    JsonObject reply = method == "session/request_permission"
                        ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(), ["result"] = new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } } }
                        : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = idNode!.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Not supported by Politer" } };
                    Write(reply);
                }
            }
        }
        catch (Exception ex) { Log?.Invoke("ACP read loop error: " + ex.Message); }
        finally
        {
            if (ReferenceEquals(proc, _proc)) FailAll(new CopilotException("Copilot CLI closed the connection. " + StderrSummary()));
        }
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonObject @params, TimeSpan timeout, CancellationToken ct)
    {
        int id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = @params });
        try { return await tcs.Task.WaitAsync(timeout, ct); }
        catch (TimeoutException) { throw new CopilotException($"Copilot did not answer '{method}' in {timeout.TotalSeconds:0} s."); }
        finally { _pending.TryRemove(id, out _); }
    }

    private void Notify(string method, JsonObject @params) =>
        Write(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = @params });

    private void Write(JsonObject msg)
    {
        var w = _stdin ?? throw new CopilotException("Copilot CLI is not running.");
        string json = msg.ToJsonString();
        lock (w)
        {
            try { w.WriteLine(json); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                throw new CopilotException("Copilot CLI is not running. " + StderrSummary());
            }
        }
    }

    private static string DescribeError(JsonNode err)
    {
        string msg = (string?)err["message"] ?? err.ToJsonString();
        string? data = err["data"]?.ToJsonString();
        string text = data != null && data.Length < 400 ? $"{msg} {data}" : msg;
        if (text.Contains("auth", StringComparison.OrdinalIgnoreCase) || text.Contains("login", StringComparison.OrdinalIgnoreCase))
            text += " — run `copilot login` in a terminal.";
        return "Copilot error: " + text;
    }

    private string StderrSummary()
    {
        lock (_stderrTail) return string.Join(" ", _stderrTail.TakeLast(3)).Trim();
    }

    private void FailAll(Exception ex)
    {
        foreach (var kv in _pending)
            if (_pending.TryRemove(kv.Key, out var tcs)) tcs.TrySetException(ex);
    }

    private void StopProcess()
    {
        var p = _proc;
        _proc = null;
        _stdin = null;
        _spareSession = null;
        if (p == null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        p.Dispose();
    }

    private static string Quote(string s) => s.Contains(' ') || s.Contains('"') ? "\"" + s.Replace("\"", "\\\"") + "\"" : s;

    public ValueTask DisposeAsync()
    {
        StopProcess();
        return ValueTask.CompletedTask;
    }

    /// <summary>Finds the Copilot CLI executable.</summary>
    public static string? Locate(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        string local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GitHubCopilotCLI", "copilot.exe");
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in new[] { "copilot.exe", "copilot.cmd" })
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }
}
