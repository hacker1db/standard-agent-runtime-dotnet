using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StandardAgents.Runtime;

/// <summary>
/// Subscription-backed providers (extension, not in the spec): drive the official, locally
/// logged-in CLIs headlessly. <c>claude-cli</c> runs <c>claude -p</c>; <c>codex-cli</c> runs
/// <c>codex exec</c>; <c>agy-cli</c> runs <c>agy -p</c>. API-key env vars are removed so the CLI
/// bills the subscription. No tokens are read or replayed.
/// <para>Chat mode (<c>*-cli</c>): the CLI's own tools are disabled or sandboxed read-only in an
/// empty private directory; this runtime executes tools via a JSON reply protocol in the prompt.</para>
/// <para>Agent mode (<c>*-agent</c>): one call is one complete headless CLI run with the CLI's own
/// tools, skills, and MCP servers, in the model's <c>workDir</c>, at its <c>access</c> level
/// (<c>read</c> or <c>edit</c>). The runtime offers no tools of its own and takes the final text.
/// Permission bypass flags are never passed.</para>
/// </summary>
public sealed class CliProvider : IProvider
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(600);
    static readonly string[] RemovedEnv = ["ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "OPENAI_API_KEY", "GEMINI_API_KEY", "GOOGLE_API_KEY", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT",
        "AGENT_RUNTIME_TOKEN"];  // the runtime's own bearer token must never reach a CLI that runs tools

    readonly string _kind;
    readonly string _bin;
    readonly TimeSpan _timeout;

    /// <param name="kind">One of <see cref="Kinds"/>.</param>
    /// <param name="bin">CLI executable. Defaults to <c>SA_CLAUDE_BIN</c> / <c>SA_CODEX_BIN</c> / <c>SA_AGY_BIN</c>, then <c>claude</c> / <c>codex</c> / <c>agy</c> on PATH.</param>
    /// <param name="timeout">Per-call timeout. Defaults to <see cref="DefaultTimeout"/>.</param>
    public CliProvider(string kind, string? bin = null, TimeSpan? timeout = null)
    {
        var (envVar, fallback) = kind switch
        {
            "claude-cli" or "claude-agent" => ("SA_CLAUDE_BIN", "claude"),
            "codex-cli" or "codex-agent" => ("SA_CODEX_BIN", "codex"),
            "agy-cli" or "agy-agent" => ("SA_AGY_BIN", "agy"),
            _ => throw new NotSupportedException($"unknown cli provider {kind}"),
        };
        _kind = kind;
        _bin = bin ?? (Environment.GetEnvironmentVariable(envVar) is { Length: > 0 } v ? v : fallback);
        _timeout = timeout ?? DefaultTimeout;
    }

    /// <summary>Provider names that run a local, logged-in subscription CLI.</summary>
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string> { "claude-cli", "codex-cli", "agy-cli", "claude-agent", "codex-agent", "agy-agent" };

    /// <summary>Provider names that run the CLI as a whole agent, with its own tools, in a working directory.</summary>
    public static readonly IReadOnlySet<string> AgentKinds = new HashSet<string> { "claude-agent", "codex-agent", "agy-agent" };

    public async Task<ModelResponse> CompleteAsync(ModelRequest req, CancellationToken ct)
    {
        if (AgentKinds.Contains(_kind))
        {
            var (sys, convo) = Render(req with { Tools = [] });
            var dir = AgentWorkDir(req.Model);
            var edit = req.Model.Access == "edit";
            var final = _kind switch
            {
                "claude-agent" => await ClaudeAsync(req.Model, ["--permission-mode", edit ? "acceptEdits" : "plan", "--append-system-prompt", sys], convo, dir, ct),
                "codex-agent" => await CodexAsync(req.Model, edit ? "workspace-write" : "read-only", $"{sys}\n\n{convo}", dir, ct),
                _ => await AgyAsync(req.Model, edit ? "accept-edits" : "plan", $"{sys}\n\n{convo}", dir, ct),
            };
            return new ModelResponse(final.Trim(), []);
        }
        var (system, transcript) = Render(req);
        var text = _kind switch
        {
            "claude-cli" => await ClaudeAsync(req.Model, ["--tools", "", "--strict-mcp-config", "--setting-sources", "", "--system-prompt", system], transcript, null, ct),
            "codex-cli" => await CodexAsync(req.Model, "read-only", $"{system}\n\n{transcript}", null, ct),
            _ => await AgyAsync(req.Model, "plan", $"{system}\n\n{transcript}", null, ct),
        };
        return ParseReply(text, req.Tools.Count > 0);
    }

    static DirectoryInfo AgentWorkDir(ModelDef model)
    {
        if (model.WorkDir is null) throw new InvalidOperationException($"model '{model.Name}' needs a workDir for agent mode");
        var dir = new DirectoryInfo(model.WorkDir);
        return dir.Exists ? dir : throw new InvalidOperationException($"workDir '{model.WorkDir}' of model '{model.Name}' does not exist");
    }

    /// <summary>System prompt (with tool protocol) and a plain-text transcript.</summary>
    public static (string System, string Transcript) Render(ModelRequest req)
    {
        var system = new StringBuilder();
        var transcript = new StringBuilder();
        foreach (var m in req.Messages)
        {
            var content = m.Content ?? "";
            switch (m.Role)
            {
                case "system": system.Append(content); break;
                case "user": transcript.Append(CultureInfo.InvariantCulture, $"[user]\n{content}\n\n"); break;
                case "assistant":
                    if (content.Length > 0) transcript.Append(CultureInfo.InvariantCulture, $"[assistant]\n{content}\n\n");
                    foreach (var tc in m.ToolCalls ?? [])
                        transcript.Append(CultureInfo.InvariantCulture, $"[assistant tool call id={tc.Id}]\n{tc.Name} {(string.IsNullOrEmpty(tc.Arguments) ? "{}" : tc.Arguments)}\n\n");
                    break;
                case "tool": transcript.Append(CultureInfo.InvariantCulture, $"[tool result id={m.ToolCallId ?? ""}]\n{content}\n\n"); break;
            }
        }
        if (req.Tools.Count > 0)
        {
            var catalog = new JsonArray(req.Tools.Select(t => (JsonNode)new JsonObject
            {
                ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Parameters.DeepClone(),
            }).ToArray());
            system.Append("\n\n# Tools\nYou can call these tools (JSON Schema parameters):\n")
                .Append(catalog.ToJsonString(new JsonSerializerOptions { WriteIndented = true }))
                .Append("\n\n# Reply format (mandatory)\nReply with ONE JSON object and nothing else.\n")
                .Append("To call tools: {\"tool_calls\":[{\"name\":\"<tool>\",\"arguments\":{...}}]}\n")
                .Append("To answer the user: {\"content\":\"<your answer>\"}\n")
                .Append("Tool results arrive as [tool result] blocks in the transcript. Do not use any other tools.");
        }
        transcript.Append("[assistant]\n");
        return (system.ToString(), transcript.ToString());
    }

    /// <summary>Extracts the JSON reply; falls back to treating the text as a plain answer.</summary>
    public static ModelResponse ParseReply(string text, bool toolsEnabled)
    {
        var trimmed = text.Trim();
        if (toolsEnabled && FirstJsonObject(trimmed) is { } v)
        {
            if (v["tool_calls"] is JsonArray { Count: > 0 } calls)
            {
                var toolCalls = calls
                    .Where(c => c?["name"] is JsonValue n && n.GetValueKind() == JsonValueKind.String)
                    .Select(c => new ToolCall("call_" + Guid.NewGuid().ToString("N"), c!["name"]!.GetValue<string>(),
                        c["arguments"] is JsonObject a ? a.ToJsonString() : "{}"))
                    .ToList();
                if (toolCalls.Count > 0) return new ModelResponse(null, toolCalls);
            }
            if (v["content"] is JsonValue cv && cv.GetValueKind() == JsonValueKind.String)
                return new ModelResponse(cv.GetValue<string>(), []);
        }
        return new ModelResponse(trimmed, []);
    }

    /// <summary>First balanced <c>{...}</c> that parses as a JSON object (tolerates fences / prose).</summary>
    public static JsonObject? FirstJsonObject(string s)
    {
        for (var start = s.IndexOf('{'); start >= 0; start = s.IndexOf('{', start + 1))
        {
            int depth = 0; bool inStr = false, esc = false;
            for (var i = start; i < s.Length; i++)
            {
                var c = s[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '{') depth++;
                else if (c == '}' && --depth == 0)
                {
                    try { if (JsonNode.Parse(s[start..(i + 1)]) is JsonObject o) return o; } catch (JsonException) { }
                    break;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// A fresh, empty, owner-only (0700 on Unix) working directory per call, so the CLI never picks up
    /// project instructions (AGENTS.md, CLAUDE.md, settings) planted in a shared directory such as /tmp.
    /// </summary>
    static DirectoryInfo PrivateWorkDir() => Directory.CreateTempSubdirectory("sa-cli-");

    static void TryDelete(DirectoryInfo dir) { try { dir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    ProcessStartInfo BaseStart(DirectoryInfo workDir)
    {
        var psi = new ProcessStartInfo(_bin)
        {
            WorkingDirectory = workDir.FullName,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var k in RemovedEnv) psi.Environment.Remove(k);
        return psi;
    }

    async Task<string> RunAsync(ProcessStartInfo psi, string stdin, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        Process proc;
        try { proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start CLI"); }
        catch (System.ComponentModel.Win32Exception e) { throw new InvalidOperationException($"failed to start CLI '{psi.FileName}' (is it installed and on PATH?): {e.Message}", e); }
        using (proc)
        {
            try
            {
                var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
                await proc.StandardInput.WriteAsync(stdin.AsMemory(), timeout.Token);
                proc.StandardInput.Close();
                await proc.WaitForExitAsync(timeout.Token);
                var (o, e) = (await stdout, await stderr);
                if (proc.ExitCode != 0) throw new InvalidOperationException($"CLI exited {proc.ExitCode}: {e.Trim()}");
                return o;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                throw new TimeoutException("CLI timed out");
            }
        }
    }

    /// <param name="agentDir">Agent mode working directory; null runs in a fresh private directory that is deleted afterwards.</param>
    async Task<string> ClaudeAsync(ModelDef model, string[] modeArgs, string transcript, DirectoryInfo? agentDir, CancellationToken ct)
    {
        var workDir = agentDir ?? PrivateWorkDir();
        string output;
        try
        {
            var psi = BaseStart(workDir);
            foreach (var a in (string[])["-p", "--output-format", "json", "--no-session-persistence", .. modeArgs])
                psi.ArgumentList.Add(a);
            if (model.Model != "default") { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(model.Model); }
            output = await RunAsync(psi, transcript, ct);
        }
        finally { if (agentDir is null) TryDelete(workDir); }
        JsonNode? v;
        try { v = JsonNode.Parse(output.Trim()); } catch (JsonException e) { throw new InvalidOperationException("claude returned non-JSON", e); }
        // With some settings the CLI prints the whole event list; the final answer is its last `result` event.
        if (v is JsonArray events)
            v = events.LastOrDefault(n => n is JsonObject o && o["type"] is JsonValue ty && ty.GetValueKind() == JsonValueKind.String && ty.GetValue<string>() == "result")
                ?? throw new InvalidOperationException("claude output has no `result` event");
        if (v is not JsonObject) throw new InvalidOperationException("claude output missing `result`");
        if (v?["is_error"] is JsonValue err && err.GetValueKind() == JsonValueKind.True)
            throw new InvalidOperationException($"claude error: {v["result"]?.ToJsonString()}");
        return v?["result"] is JsonValue r && r.GetValueKind() == JsonValueKind.String ? r.GetValue<string>()
            : throw new InvalidOperationException("claude output missing `result`");
    }

    async Task<string> CodexAsync(ModelDef model, string sandbox, string prompt, DirectoryInfo? agentDir, CancellationToken ct)
    {
        var scratch = PrivateWorkDir();
        var outFile = Path.Combine(scratch.FullName, "final-message.txt");
        var psi = BaseStart(agentDir ?? scratch);
        foreach (var a in new[] { "exec", "--skip-git-repo-check", "--ephemeral", "--sandbox", sandbox, "--color", "never", "-o", outFile })
            psi.ArgumentList.Add(a);
        if (model.Model != "default") { psi.ArgumentList.Add("-m"); psi.ArgumentList.Add(model.Model); }
        psi.ArgumentList.Add("-");
        try
        {
            await RunAsync(psi, prompt, ct);
            try { return await File.ReadAllTextAsync(outFile, ct); }
            catch (IOException e) { throw new InvalidOperationException("codex produced no final message", e); }
        }
        finally { TryDelete(scratch); }
    }

    /// <summary>
    /// Antigravity takes the prompt attached to <c>-p=</c> (it does not read it from stdin) and has no
    /// flag that turns its tools off, so chat mode runs it in <c>plan</c> mode, sandboxed, in an empty directory.
    /// </summary>
    async Task<string> AgyAsync(ModelDef model, string mode, string prompt, DirectoryInfo? agentDir, CancellationToken ct)
    {
        var workDir = agentDir ?? PrivateWorkDir();
        string output;
        try
        {
            var psi = BaseStart(workDir);
            foreach (var a in new[] { "-p=" + prompt, "--output-format", "json", "--mode", mode, "--sandbox",
                "--print-timeout", ((int)_timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s" })
                psi.ArgumentList.Add(a);
            if (model.Model != "default") { psi.ArgumentList.Add("--model"); psi.ArgumentList.Add(model.Model); }
            output = await RunAsync(psi, "", ct);
        }
        finally { if (agentDir is null) TryDelete(workDir); }
        JsonNode? v;
        try { v = JsonNode.Parse(output.Trim()); } catch (JsonException e) { throw new InvalidOperationException("agy returned non-JSON", e); }
        if (v?["status"] is not JsonValue st || st.GetValueKind() != JsonValueKind.String || st.GetValue<string>() != "SUCCESS")
            throw new InvalidOperationException($"agy error: {v?["status"]?.ToJsonString() ?? "no status"} {v?["response"]?.ToJsonString()}");
        return v["response"] is JsonValue r && r.GetValueKind() == JsonValueKind.String ? r.GetValue<string>()
            : throw new InvalidOperationException("agy output missing `response`");
    }
}
