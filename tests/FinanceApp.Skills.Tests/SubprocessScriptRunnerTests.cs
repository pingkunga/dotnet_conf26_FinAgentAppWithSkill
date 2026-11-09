using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace FinanceApp.Skills.Tests;

/// <summary>
/// Unit tests for <see cref="SubprocessScriptRunner"/>'s argument-handling and error paths — deliberately
/// **not** invoking python3 (Docker/LLM-free bar, docs/spec.md §8; a real end-to-end invocation would need
/// python3 available in whatever environment runs the tests, which isn't guaranteed here — see
/// docs/spec.md §4.3's dev-machine note). Every case below short-circuits before <c>Process.Start</c>.
/// </summary>
/// <remarks>
/// <see cref="AgentFileSkill"/>/<see cref="AgentFileSkillScript"/> have no public constructor — the only way
/// to get real instances is through the framework's own discovery pipeline
/// (<see cref="AgentFileSkillsSource"/>, confirmed public via a spike), so these tests discover the real
/// `skills/savings-calculator` script (copied into the test output by
/// <c>FinanceApp.Skills.Tests.csproj</c>'s Content item) rather than faking objects.
/// </remarks>
public sealed class SubprocessScriptRunnerTests
{
    [Fact]
    public async Task RunAsync_ThrowsInvalidOperationException_WhenArgumentsAreNotAnArray()
    {
        var script = await DiscoverProjectSavingsScriptAsync();
        using var badArgs = JsonDocument.Parse("""{"current_amount": "1000"}""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SubprocessScriptRunner.RunAsync(script.Skill, script.Script, badArgs.RootElement, null, CancellationToken.None));

        Assert.Contains("JSON array", ex.Message);
    }

    [Fact]
    public async Task RunAsync_ThrowsInvalidOperationException_WhenArrayElementIsNotAString()
    {
        var script = await DiscoverProjectSavingsScriptAsync();
        using var badArgs = JsonDocument.Parse("""[1000, 200, 5, 12]""");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SubprocessScriptRunner.RunAsync(script.Skill, script.Script, badArgs.RootElement, null, CancellationToken.None));

        Assert.Contains("string CLI arguments", ex.Message);
    }

    [Fact]
    public async Task RunAsync_ReturnsErrorString_WhenScriptFileIsMissing()
    {
        // A throwaway skill folder, not the real skills/savings-calculator — the script file is deleted
        // out from under the discovered AgentFileSkillScript before invocation, to exercise the
        // File.Exists guard without touching real repo content.
        //
        // The frontmatter `name` must equal the containing folder's own name, or discovery silently
        // returns zero skills (no exception, no error) — found via a spike, undocumented anywhere. Hence
        // "vanish-skill" is both the subfolder name and the frontmatter name below, not a random GUID.
        var tempSkillsRoot = Path.Combine(Path.GetTempPath(), "subprocess-runner-test-" + Guid.NewGuid(), "vanish-skill");
        var scriptsDir = Path.Combine(tempSkillsRoot, "scripts");
        Directory.CreateDirectory(scriptsDir);
        await File.WriteAllTextAsync(Path.Combine(tempSkillsRoot, "SKILL.md"),
            "---\nname: vanish-skill\ndescription: temp\n---\nTemp skill for a test.");
        var scriptPath = Path.Combine(scriptsDir, "vanish.py");
        await File.WriteAllTextAsync(scriptPath, "print('hi')\n");

        try
        {
            var (skill, script) = await DiscoverScriptAsync(tempSkillsRoot, "scripts/vanish.py");
            File.Delete(scriptPath);

            var result = await SubprocessScriptRunner.RunAsync(skill, script, null, null, CancellationToken.None);

            Assert.Contains("not found", Assert.IsType<string>(result));
        }
        finally
        {
            // tempSkillsRoot's parent is the GUID-named container created above — delete that, not just
            // the "vanish-skill" leaf, so nothing is left behind in the OS temp directory.
            Directory.Delete(Path.GetDirectoryName(tempSkillsRoot)!, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_DiscoversProjectDebtPayoffScript()
    {
        // Proves the new sibling script is present, correctly named (frontmatter/folder match, per the
        // discovery gotcha documented above), and discoverable through the real file-skill pipeline —
        // same "prove it's reachable" bar as project-savings.py's own coverage, no real python3 invocation.
        var skillsRoot = Path.Combine(AppContext.BaseDirectory, "skills", "savings-calculator");
        var (skill, script) = await DiscoverScriptAsync(skillsRoot, "scripts/project-debt-payoff.py");

        Assert.Equal("savings-calculator", skill.Frontmatter.Name);
        Assert.Equal("scripts/project-debt-payoff.py", script.Name);
    }

    [Fact]
    public void PythonCommand_IsPyOnWindows_Python3Elsewhere()
    {
        // "python3" on Windows is usually the Microsoft Store App Execution Alias stub (exit 9009) — python.org
        // installers ship no python3.exe; the Linux Docker image installs python3 via apt.
        Assert.Equal(OperatingSystem.IsWindows() ? "py" : "python3", SubprocessScriptRunner.PythonCommand);
    }

    [Fact]
    public async Task RunAsync_RunsProjectSavingsEndToEnd_WhenInterpreterIsAvailable()
    {
        // The one real python invocation in this suite — silently passes where no interpreter exists (the
        // Docker/python-free testing bar, docs/spec.md §8), but actually runs the script wherever one does.
        if (!IsOnPath(SubprocessScriptRunner.PythonCommand))
        {
            return;
        }

        var script = await DiscoverProjectSavingsScriptAsync();
        using var args = JsonDocument.Parse("""["0", "5000", "0", "24"]""");

        var result = Assert.IsType<string>(await SubprocessScriptRunner.RunAsync(
            script.Skill, script.Script, args.RootElement, null, CancellationToken.None));

        Assert.DoesNotContain("exited with code", result);
        Assert.Contains("120000", result.Replace(",", ""));
    }

    [Theory]
    [InlineData("""["0", "5000", "0", "840000"]""", "168", "840000.00")]                // no growth: 840000 / 5000 = 168 months
    [InlineData("""["1000", "100", "0", "1000"]""", "0", "1000.00")]                     // already there: 0 months
    [InlineData("""["0", "1000", "0", "2500"]""", "3", "3000.00")]                       // rounds up to whole months
    public async Task RunAsync_MonthsToTarget_GivesTheAnswerInOneCall(string args, string months, string balance)
    {
        if (!IsOnPath(SubprocessScriptRunner.PythonCommand))
        {
            return;
        }

        var (skill, script) = await DiscoverScriptAsync(
            Path.Combine(AppContext.BaseDirectory, "skills", "savings-calculator"), "scripts/months-to-target.py");
        using var json = JsonDocument.Parse(args);

        var result = Assert.IsType<string>(await SubprocessScriptRunner.RunAsync(
            skill, script, json.RootElement, null, CancellationToken.None));

        Assert.Contains($": {months} (", result);
        Assert.Contains(balance, result);
    }

    [Fact]
    public async Task RunAsync_MonthsToTarget_WithGrowth_AgreesWithProjectSavings()
    {
        if (!IsOnPath(SubprocessScriptRunner.PythonCommand))
        {
            return;
        }

        var root = Path.Combine(AppContext.BaseDirectory, "skills", "savings-calculator");
        var (skill, months) = await DiscoverScriptAsync(root, "scripts/months-to-target.py");
        var (_, project) = await DiscoverScriptAsync(root, "scripts/project-savings.py");

        using var a = JsonDocument.Parse("""["1000", "300", "6", "20000"]""");
        var answer = Assert.IsType<string>(await SubprocessScriptRunner.RunAsync(skill, months, a.RootElement, null, CancellationToken.None));
        var n = int.Parse(System.Text.RegularExpressions.Regex.Match(answer, @": (\d+) \(").Groups[1].Value);

        // Projecting n months reaches the target; one month fewer does not.
        decimal Balance(string text) => decimal.Parse(
            System.Text.RegularExpressions.Regex.Match(text, @": ([\d.]+)$").Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        async Task<decimal> ProjectAsync(int m)
        {
            using var args = JsonDocument.Parse($"[\"1000\", \"300\", \"6\", \"{m}\"]");
            return Balance(Assert.IsType<string>(await SubprocessScriptRunner.RunAsync(skill, project, args.RootElement, null, CancellationToken.None)).Trim());
        }

        Assert.True(await ProjectAsync(n) >= 20000m);
        Assert.True(await ProjectAsync(n - 1) < 20000m);
    }

    [Fact]
    public async Task RunAsync_MonthsToTarget_UnreachableTarget_ReportsAnError()
    {
        if (!IsOnPath(SubprocessScriptRunner.PythonCommand))
        {
            return;
        }

        var (skill, script) = await DiscoverScriptAsync(
            Path.Combine(AppContext.BaseDirectory, "skills", "savings-calculator"), "scripts/months-to-target.py");
        using var json = JsonDocument.Parse("""["0", "0", "0", "100"]""");

        var result = Assert.IsType<string>(await SubprocessScriptRunner.RunAsync(
            skill, script, json.RootElement, null, CancellationToken.None));

        Assert.Contains("not reached", result);
    }

    [Theory]
    [InlineData("0", "5000", "0", "840000")]
    [InlineData("1000", "300", "6", "20000")]
    [InlineData("250.5", "99.99", "3.75", "12345.67")]
    [InlineData("0", "100", "12", "1000000")]
    [InlineData("50000", "0", "7", "100000")]            // growth alone, no contribution
    public async Task SavingsProjection_AgreesWithTheRealMonthsToTargetScript(string current, string monthly, string rate, string target)
    {
        // The chart is drawn from SavingsProjection; the skill's own script is the authority. They must agree to the cent.
        if (!IsOnPath(SubprocessScriptRunner.PythonCommand))
        {
            return;
        }

        var (skill, script) = await DiscoverScriptAsync(
            Path.Combine(AppContext.BaseDirectory, "skills", "savings-calculator"), "scripts/months-to-target.py");
        using var json = JsonDocument.Parse($"[\"{current}\", \"{monthly}\", \"{rate}\", \"{target}\"]");
        var text = Assert.IsType<string>(await SubprocessScriptRunner.RunAsync(skill, script, json.RootElement, null, CancellationToken.None));

        var series = FinanceApp.Core.Calculations.SavingsProjection.Series(
            double.Parse(current, System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(monthly, System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(rate, System.Globalization.CultureInfo.InvariantCulture),
            double.Parse(target, System.Globalization.CultureInfo.InvariantCulture))!;

        var match = System.Text.RegularExpressions.Regex.Match(text, @": (\d+) \(balance then: (-?[\d.]+)\)");
        Assert.True(match.Success, text);
        Assert.Equal(int.Parse(match.Groups[1].Value), series.Count - 1);
        Assert.Equal(double.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), series[^1], 2);
    }

    private static bool IsOnPath(string command)
    {
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", ".bat" } : new[] { "" };
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => extensions.Any(ext => File.Exists(Path.Combine(dir, command + ext))));
    }

    private static async Task<(AgentFileSkill Skill, AgentFileSkillScript Script)> DiscoverProjectSavingsScriptAsync()
    {
        var skillsRoot = Path.Combine(AppContext.BaseDirectory, "skills", "savings-calculator");
        return await DiscoverScriptAsync(skillsRoot, "scripts/project-savings.py");
    }

    private static async Task<(AgentFileSkill Skill, AgentFileSkillScript Script)> DiscoverScriptAsync(
        string skillPath, string scriptName)
    {
        // scriptRunner is never actually invoked by GetSkillsAsync/GetScriptAsync — discovery alone doesn't
        // run anything — so a stub that would throw if called is fine here.
        var source = new AgentFileSkillsSource(
            skillPath,
            scriptRunner: (_, _, _, _, _) => throw new InvalidOperationException("Not expected to run during discovery."),
            options: null,
            loggerFactory: null);

        // AgentSkillsSourceContext requires a non-null AIAgent even though a file-based source never uses
        // it — any real AIAgent instance works, it's just never invoked.
        var dummyAgent = new UnusedChatClient().AsAIAgent(new ChatClientAgentOptions());
        var context = new AgentSkillsSourceContext(dummyAgent, session: null);

        var skills = await source.GetSkillsAsync(context, CancellationToken.None);
        var skill = Assert.IsType<AgentFileSkill>(Assert.Single(skills));
        var script = Assert.IsType<AgentFileSkillScript>(await skill.GetScriptAsync(scriptName, CancellationToken.None));
        return (skill, script);
    }

    private sealed class UnusedChatClient : IChatClient
    {
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Never called — only used to satisfy AgentSkillsSourceContext's non-null AIAgent.");

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Never called — only used to satisfy AgentSkillsSourceContext's non-null AIAgent.");

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }
}
