using System.Text.Json.Nodes;
using StandardAgents.Runtime;

namespace StandardAgents.IntegrationTests;

/// <summary>Runs the subscription providers against <see cref="FakeCli"/>: no login, no network, no API key.</summary>
[Trait("Category", "Integration")]
public sealed class CliProviderProcessTests : IDisposable
{
    readonly FakeCli _cli = new();

    public void Dispose() => _cli.Dispose();

    static ModelRequest Request(string provider, string model = "sonnet", bool tools = false) => new(
        new ModelDef("m", provider, model, null, null, []),
        [new ChatMessage("system", "be brief"), new ChatMessage("user", "hello")],
        tools ? [new ToolSpec("calc", "adds", new JsonObject { ["type"] = "object" })] : [],
        "auto");

    [Fact]
    public async Task ClaudePassesHeadlessArgumentsAndTranscriptOnStdin()
    {
        _cli.Reply(FakeCli.ClaudeJson("hi there"));
        var r = await _cli.Provider("claude-cli").CompleteAsync(Request("claude-cli"), CancellationToken.None);

        Assert.Equal("hi there", r.Text);
        var args = _cli.Args();
        Assert.Equal(["-p", "--output-format", "json", "--no-session-persistence", "--tools", "", "--strict-mcp-config",
            "--setting-sources", "", "--system-prompt", "be brief", "--model", "sonnet"], args);
        Assert.Equal("[user]\nhello\n\n[assistant]\n", _cli.Stdin());
    }

    [Fact]
    public async Task DefaultModelOmitsTheModelFlag()
    {
        _cli.Reply(FakeCli.ClaudeJson("ok"));
        await _cli.Provider("claude-cli").CompleteAsync(Request("claude-cli", model: "default"), CancellationToken.None);
        Assert.DoesNotContain("--model", _cli.Args());
    }

    [Fact]
    public async Task ClaudeToolCallReplyBecomesToolCalls()
    {
        _cli.Reply(FakeCli.ClaudeJson("""{"tool_calls":[{"name":"calc","arguments":{"a":1}}]}"""));
        var r = await _cli.Provider("claude-cli").CompleteAsync(Request("claude-cli", tools: true), CancellationToken.None);
        var call = Assert.Single(r.ToolCalls);
        Assert.Equal("calc", call.Name);
        Assert.Contains("# Reply format (mandatory)", string.Join("\n", _cli.Args()));
    }

    [Fact]
    public async Task ClaudeIsErrorFails()
    {
        _cli.Reply(FakeCli.ClaudeJson("usage limit reached", isError: true));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _cli.Provider("claude-cli").CompleteAsync(Request("claude-cli"), CancellationToken.None));
        Assert.Contains("usage limit reached", e.Message);
    }

    [Fact]
    public async Task ClaudeNonJsonFails()
    {
        _cli.Reply("not json");
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _cli.Provider("claude-cli").CompleteAsync(Request("claude-cli"), CancellationToken.None));
        Assert.Contains("non-JSON", e.Message);
    }

    [Fact]
    public async Task NonZeroExitFailsWithStderr()
    {
        _cli.ExitWith(3);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _cli.Provider("claude-cli").CompleteAsync(Request("claude-cli"), CancellationToken.None));
        Assert.Contains("exited 3", e.Message);
        Assert.Contains("fake failure", e.Message);
    }

    [Fact]
    public async Task SlowCliTimesOut()
    {
        _cli.SleepFor(30).Reply(FakeCli.ClaudeJson("late"));
        await Assert.ThrowsAsync<TimeoutException>(() =>
            _cli.Provider("claude-cli", TimeSpan.FromMilliseconds(500)).CompleteAsync(Request("claude-cli"), CancellationToken.None));
    }

    [Fact]
    public async Task MissingBinaryFailsWithHint()
    {
        var p = new CliProvider("claude-cli", Path.Combine(_cli.Dir, "does-not-exist"));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => p.CompleteAsync(Request("claude-cli"), CancellationToken.None));
        Assert.Contains("is it installed and on PATH", e.Message);
    }

    [Fact]
    public async Task CodexReadsFinalMessageFileAndDeletesIt()
    {
        _cli.Reply("""{"content":"from codex"}""");
        var r = await _cli.Provider("codex-cli").CompleteAsync(Request("codex-cli", model: "default", tools: true), CancellationToken.None);

        Assert.Equal("from codex", r.Text);
        var args = _cli.Args();
        Assert.Equal(["exec", "--skip-git-repo-check", "--ephemeral", "--sandbox", "read-only", "--color", "never", "-o"], args[..8]);
        Assert.Equal("-", args[^1]);
        Assert.DoesNotContain("-m", args);
        Assert.False(File.Exists(args[8]));
        Assert.StartsWith("be brief", _cli.Stdin());
    }

    [Fact]
    public async Task CodexWithoutFinalMessageFails()
    {
        _cli.NoOutputFile().Reply("ignored");
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _cli.Provider("codex-cli").CompleteAsync(Request("codex-cli"), CancellationToken.None));
        Assert.Contains("no final message", e.Message);
    }

    [Fact]
    public async Task ApiKeysAreNotPassedToTheCliAndItRunsInAPrivateEmptyDir()
    {
        const string var = "ANTHROPIC_API_KEY";
        var before = Environment.GetEnvironmentVariable(var);
        Environment.SetEnvironmentVariable(var, "sk-should-not-leak");
        try
        {
            _cli.Reply(FakeCli.ClaudeJson("ok"));
            await _cli.Provider("claude-cli").CompleteAsync(Request("claude-cli"), CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(var, before); }

        var env = _cli.Env();
        foreach (var k in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "OPENAI_API_KEY", "CLAUDECODE", "CLAUDE_CODE_ENTRYPOINT" })
            Assert.False(env.ContainsKey(k), $"{k} reached the CLI");
        var cwd = _cli.Cwd();
        Assert.StartsWith("sa-cli-", Path.GetFileName(cwd));
        Assert.NotEqual(Path.GetFullPath(Path.GetTempPath()).TrimEnd('/'), cwd.TrimEnd('/'));
        Assert.Equal("drwx------", _cli.Mode());
        Assert.False(Directory.Exists(cwd), "work dir must be deleted after the call");
    }

    static string AgyJson(string text, string status = "SUCCESS") =>
        new JsonObject { ["status"] = status, ["response"] = text }.ToJsonString();

    ModelRequest AgentRequest(string provider, string access, string? workDir = null) => new(
        new ModelDef("m", provider, "default", null, null, [], workDir ?? _cli.Dir, access),
        [new ChatMessage("system", "be brief"), new ChatMessage("user", "hello")],
        [new ToolSpec("calc", "adds", new JsonObject { ["type"] = "object" })],
        "auto");

    [Fact]
    public async Task AgyChatModePassesThePromptAttachedAndRunsInPlanModeSandboxed()
    {
        _cli.Reply(AgyJson("hi from agy\n"));
        var r = await _cli.Provider("agy-cli").CompleteAsync(Request("agy-cli", model: "gemini-4-neon-low"), CancellationToken.None);

        Assert.Equal("hi from agy", r.Text);
        var args = _cli.Args();
        Assert.StartsWith("-p=be brief", args[0]);
        Assert.Contains("--output-format\njson\n--mode\nplan\n--sandbox\n--print-timeout\n600s\n--model\ngemini-4-neon-low", string.Join("\n", args));
        Assert.Equal("", _cli.Stdin());
        Assert.StartsWith("sa-cli-", Path.GetFileName(_cli.Cwd()));
        Assert.False(Directory.Exists(_cli.Cwd()), "work dir must be deleted after the call");
    }

    [Fact]
    public async Task AgyNonSuccessStatusFails()
    {
        _cli.Reply(AgyJson("quota exhausted", status: "ERROR"));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _cli.Provider("agy-cli").CompleteAsync(Request("agy-cli"), CancellationToken.None));
        Assert.Contains("quota exhausted", e.Message);
    }

    [Theory]
    [InlineData("read", "plan")]
    [InlineData("edit", "acceptEdits")]
    public async Task ClaudeAgentModeKeepsTheCliToolsAndRunsInTheWorkDir(string access, string permissionMode)
    {
        _cli.Reply(FakeCli.ClaudeJson("""{"tool_calls":[{"name":"calc","arguments":{}}]}"""));
        var r = await _cli.Provider("claude-agent").CompleteAsync(AgentRequest("claude-agent", access), CancellationToken.None);

        Assert.Empty(r.ToolCalls);
        Assert.Contains("tool_calls", r.Text);
        var args = _cli.Args();
        Assert.Equal(["-p", "--output-format", "json", "--no-session-persistence", "--permission-mode", permissionMode,
            "--append-system-prompt", "be brief"], args);
        Assert.DoesNotContain("--tools", args);
        Assert.DoesNotContain(args, a => a.Contains("dangerously", StringComparison.Ordinal));
        Assert.Equal(Path.GetFileName(_cli.Dir), Path.GetFileName(_cli.Cwd()));  // macOS resolves /var to /private/var
        Assert.True(Directory.Exists(_cli.Dir), "agent mode must not delete the work dir");
    }

    [Theory]
    [InlineData("read", "read-only")]
    [InlineData("edit", "workspace-write")]
    public async Task CodexAgentModeSetsTheSandboxFromAccess(string access, string sandbox)
    {
        _cli.Reply("done");
        var r = await _cli.Provider("codex-agent").CompleteAsync(AgentRequest("codex-agent", access), CancellationToken.None);

        Assert.Equal("done", r.Text);
        var args = _cli.Args();
        Assert.Equal(["exec", "--skip-git-repo-check", "--ephemeral", "--sandbox", sandbox], args[..5]);
        Assert.DoesNotContain(args, a => a.Contains("dangerously", StringComparison.Ordinal));
        Assert.Equal(Path.GetFileName(_cli.Dir), Path.GetFileName(_cli.Cwd()));  // macOS resolves /var to /private/var
        Assert.DoesNotContain("# Reply format (mandatory)", _cli.Stdin());
    }

    [Theory]
    [InlineData("read", "plan")]
    [InlineData("edit", "accept-edits")]
    public async Task AgyAgentModeSetsTheModeFromAccess(string access, string mode)
    {
        _cli.Reply(AgyJson("done"));
        var r = await _cli.Provider("agy-agent").CompleteAsync(AgentRequest("agy-agent", access), CancellationToken.None);

        Assert.Equal("done", r.Text);
        Assert.Contains($"--mode\n{mode}\n--sandbox", string.Join("\n", _cli.Args()));
        Assert.Equal(Path.GetFileName(_cli.Dir), Path.GetFileName(_cli.Cwd()));  // macOS resolves /var to /private/var
    }

    [Fact]
    public async Task ClaudeEventListOutputUsesTheLastResultEvent()
    {
        _cli.Reply($$"""[{"type":"system","subtype":"init"},{"type":"assistant"},{{FakeCli.ClaudeJson("final answer")}}]""");
        var r = await _cli.Provider("claude-agent").CompleteAsync(AgentRequest("claude-agent", "read"), CancellationToken.None);
        Assert.Equal("final answer", r.Text);
    }

    [Fact]
    public async Task ClaudeEventListWithoutAResultFails()
    {
        _cli.Reply("""[{"type":"system","subtype":"init"}]""");
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _cli.Provider("claude-agent").CompleteAsync(AgentRequest("claude-agent", "read"), CancellationToken.None));
        Assert.Contains("no `result` event", e.Message);
    }

    [Fact]
    public async Task TheRuntimeTokenIsNotPassedToAnAgentModeCli()
    {
        const string var = "AGENT_RUNTIME_TOKEN";
        var before = Environment.GetEnvironmentVariable(var);
        Environment.SetEnvironmentVariable(var, "runtime-token-should-not-leak");
        try
        {
            _cli.Reply("done");
            await _cli.Provider("codex-agent").CompleteAsync(AgentRequest("codex-agent", "edit"), CancellationToken.None);
        }
        finally { Environment.SetEnvironmentVariable(var, before); }
        Assert.False(_cli.Env().ContainsKey(var), "AGENT_RUNTIME_TOKEN reached the CLI");
    }

    [Fact]
    public async Task AgentModeFailsWhenTheWorkDirIsMissing()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _cli.Provider("claude-agent")
            .CompleteAsync(AgentRequest("claude-agent", "read", Path.Combine(_cli.Dir, "nope")), CancellationToken.None));
        Assert.Contains("does not exist", e.Message);
        Assert.Equal(0, _cli.Calls);
    }

    [Fact]
    public void UnknownCliKindIsRejected()
    {
        Assert.Throws<NotSupportedException>(() => new CliProvider("gemini-cli"));
    }
}
