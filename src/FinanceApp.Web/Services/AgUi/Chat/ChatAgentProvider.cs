using FinanceApp.AI;
using FinanceApp.Skills.ExchangeRates;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Chat;

/// <summary>
/// The shared agent behind /agui/chat (Step S4). Deliberately limited to skills that touch NO per-user data:
/// <c>exchange-rates</c> (public rates) and <c>savings-goals</c> (guidance text only, no scripts). Because nothing
/// in it reads or writes anything user-specific, one instance can safely serve every user. Per-user skills
/// (BudgetSkill, receipts, MCP) arrive in later steps, once the user is read per request (S7+).
/// Built lazily on first use so the app starts, and tests run, without an AI provider configured.
/// </summary>
public sealed class ChatAgentProvider(IServiceProvider services, IConfiguration configuration, ILoggerFactory loggerFactory)
{
    public const string Instructions =
        "You are a helpful personal finance assistant. In this chat you can convert currencies using the exchange-rates skill "
        + "and give general savings-goal guidance using the savings-goals skill. You cannot see or change the user's own transactions, "
        + "budgets, goals or receipts here: if asked, say that is not available in this chat yet. "
        + "The savings-goals guidance mentions a savings-calculator skill for exact projections: it is NOT available in this chat, so if exact projections are requested say so instead of trying to use it. "
        + "Never claim to have information you did not actually get from a skill. Keep answers short.";

    private readonly Lazy<AIAgent> agent = new(() => Build(services, configuration, loggerFactory));

    public AIAgent Agent => agent.Value;

    private static AIAgent Build(IServiceProvider services, IConfiguration configuration, ILoggerFactory loggerFactory)
    {
        var skillsRoot = Path.Combine(AppContext.BaseDirectory, "skills");

        var skills = new AgentSkillsProviderBuilder()
            // Class-based: scripts get_exchange_rate / convert_amount. Reads no per-user data.
            .UseSkill(new ExchangeRateSkill(services.GetRequiredService<IServiceScopeFactory>()))
            // File-based, guidance only (no scripts/ folder). The savings-calculator skill is NOT included: its script
            // runs a subprocess and needs an approval step, which arrives in S6.
            .UseFileSkill(Path.Combine(skillsRoot, "savings-goals"), options: null, scriptRunner: NoScriptsRunner)
            .UseOptions(o =>
            {
                // Only read-only skills are wired, so nothing here needs approval.
                o.DisableLoadSkillApproval = true;
                o.DisableReadSkillResourceApproval = true;
                o.DisableRunSkillScriptApproval = true;
            })
            .Build();

        IChatClient model = services.GetRequiredService<IChatClient>();
        if (configuration.GetValue("AgUi:LogModelInput", false))
        {
            model = new Draft.ModelInputLoggingChatClient(model, loggerFactory.CreateLogger("AgUi.ModelInput"));
        }

        return new AgentFactory(model, loggerFactory).CreateAgent(skills, Instructions, name: "chat");
    }

    private static Task<object?> NoScriptsRunner(
        AgentFileSkill skill, AgentFileSkillScript script, System.Text.Json.JsonElement? arguments,
        IServiceProvider? serviceProvider, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"'{skill.Frontmatter.Name}' has no scripts; '{script.Name}' must never run.");
}
