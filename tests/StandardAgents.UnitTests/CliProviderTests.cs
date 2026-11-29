using System.Text.Json.Nodes;
using StandardAgents.Runtime;

namespace StandardAgents.UnitTests;

public sealed class CliProviderTests
{
    [Fact]
    public void ParsesToolCallWithBraceInsideString()
    {
        var r = CliProvider.ParseReply("```json\n{\"tool_calls\":[{\"name\":\"calc\",\"arguments\":{\"x\":\"}\"}}]}\n```", true);
        Assert.Null(r.Text);
        var call = Assert.Single(r.ToolCalls);
        Assert.Equal("calc", call.Name);
        Assert.Equal("}", JsonNode.Parse(call.Arguments)!["x"]!.GetValue<string>());
    }

    [Fact]
    public void ParsesContent() => Assert.Equal("hi", CliProvider.ParseReply("Sure: {\"content\":\"hi\"}", true).Text);

    [Fact]
    public void FallsBackToPlainText()
    {
        var r = CliProvider.ParseReply("  plain words  ", true);
        Assert.Equal("plain words", r.Text);
        Assert.Empty(r.ToolCalls);
    }

    static JsonObject AgentDefs(string model, string prompt = """{ "name": "main", "model": "m", "prompt": "x" }""") => JsonNode.Parse($$"""
        { "models": { "m": {{model}} }, "prompts": { "main": {{prompt}} },
          "tools": { "calc": { "description": "adds", "command": ["true"] } },
          "agents": { "bot": { "name": "bot", "title": "Bot", "sideA": { "prompt": "main" }, "sideB": { "human": true } } } }
        """)!.AsObject();

    [Fact]
    public void AgentModeModelResolvesWorkDirAgainstThePackageDir()
    {
        var dir = Path.GetTempPath();
        var pkg = AgentPackage.FromJson(dir, new JsonObject(), AgentDefs("""{ "provider": "claude-agent", "model": "default", "workDir": "repo", "access": "edit" }"""));
        Assert.Equal(Path.GetFullPath(Path.Combine(dir, "repo")), pkg.Models["m"].WorkDir);
        Assert.Equal("edit", pkg.Models["m"].Access);
    }

    [Fact]
    public void AgentModeModelNeedsAWorkDir()
    {
        var e = Assert.Throws<PackageLoadException>(() => AgentPackage.FromJson(Path.GetTempPath(), new JsonObject(),
            AgentDefs("""{ "provider": "codex-agent", "model": "default" }""")));
        Assert.Contains("needs a workDir", e.Message);
    }

    [Fact]
    public void AgentModeModelRejectsRuntimeTools()
    {
        var e = Assert.Throws<PackageLoadException>(() => AgentPackage.FromJson(Path.GetTempPath(), new JsonObject(),
            AgentDefs("""{ "provider": "agy-agent", "model": "default", "workDir": "." }""",
                """{ "name": "main", "model": "m", "prompt": "x", "tools": ["calc"] }""")));
        Assert.Contains("runs the CLI's own tools", e.Message);
    }

    [Fact]
    public void UnknownAccessIsRejected()
    {
        var e = Assert.Throws<PackageLoadException>(() => AgentPackage.FromJson(Path.GetTempPath(), new JsonObject(),
            AgentDefs("""{ "provider": "mock", "model": "default", "access": "admin" }""")));
        Assert.Contains("unknown access", e.Message);
    }

    [Fact]
    public void SoftwareFactoryExampleLoadsWithReadOnlyReviewersAndNoBypass()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "examples", "software-factory");
        var pkg = AgentPackage.Load(Path.GetFullPath(dir));

        Assert.True(pkg.IsCreatable(pkg.Agents["factory"]));
        Assert.Equal(["architect", "security_architect", "engineer", "frontend", "appsec_tester"], pkg.Prompts["factory_main"].Tools.Select(t => t.Name));
        foreach (var reviewer in new[] { "architect", "security_architect", "appsec_tester" })
            Assert.Equal("read", pkg.Models[pkg.Prompts[reviewer].Model].Access);
        foreach (var builder in new[] { "engineer", "frontend" })
            Assert.Equal("edit", pkg.Models[pkg.Prompts[builder].Model].Access);
        // The role that writes code is never the provider that security tests it.
        Assert.NotEqual(pkg.Models["engineer"].Provider, pkg.Models["appsec_tester"].Provider);
        Assert.All(pkg.Models.Values.Where(m => CliProvider.AgentKinds.Contains(m.Provider)), m => Assert.EndsWith("workspace", m.WorkDir));
    }
}
