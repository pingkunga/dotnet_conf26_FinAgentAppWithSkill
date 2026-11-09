using FinanceApp.AI;
using FinanceApp.Skills;
using FinanceApp.Skills.Budgeting;
using FinanceApp.Skills.ExchangeRates;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi.Chat;

/// <summary>
/// The shared agent behind /agui/chat (Steps S4, S6). One instance serves every user, so nothing user-specific may
/// be captured when it is built: the skills that touch user data (<c>BudgetSkill</c>) resolve the caller from the
/// current request's validated AG-UI token on every call, and the approval rule reads that user's toggles on every
/// call (never at build time). Approval needs the hosted-agent path (<c>AddAIAgent</c> + session store + isolation,
/// see <see cref="AgUiChatAgentExtensions"/>), which spikes S5/§17 showed is the only one whose approval resume works.
/// Built lazily on first use so the app starts, and tests run, without an AI provider configured.
/// </summary>
public sealed class ChatAgentProvider(
    IServiceProvider services, IHttpContextAccessor httpContextAccessor, IConfiguration configuration, ILoggerFactory loggerFactory)
{
    public const string AgentName = "chat";

    public const string Instructions =
        "You are a helpful personal finance assistant. You can manage the signed-in user's transactions and budgets with the budgeting skill "
        + "(add/list transactions, set or transfer budgets, check budget status, contribute to savings goals; when the user asks about one budget category, pass its name as categoryName to check_budget_status), convert currencies with the exchange-rates skill, "
        + "and give savings-goal guidance with the savings-goals skill; use the savings-calculator skill for exact savings or debt-payoff projections "
        + "(to find how many months a plan needs, run its months-to-target script ONCE; never try month counts one by one). "
        + "You cannot see or change the user's receipts or monthly summaries here: if asked, say that is not available in this chat yet. "
        + "Recording or changing data may be held for the user's approval. If a tool result says the call was rejected, the user declined it: "
        + "do NOT call that tool again (with the same or changed arguments) in this turn; reply in one short sentence that it was not done and ask what they want to change. "
        + "Never claim to have information you did not actually get from a skill. Keep answers short.";

    /// <summary>The user of the CURRENT request, or an exception (fail closed). Never a tool/LLM argument.</summary>
    private Guid ResolveUserId()
    {
        var context = httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("No HTTP request: refusing to run a user-scoped skill without a user.");
        var user = context.RequestServices.GetRequiredService<AgentRequestContext>().GetUserAsync().GetAwaiter().GetResult();
        return user?.UserId ?? throw new InvalidOperationException("No authenticated AG-UI user: refusing to run a user-scoped skill.");
    }

    /// <summary>For log lines only: the caller's id, or "-" (never throws; a missing user is refused elsewhere).</summary>
    private string LoggedUser()
    {
        try { return ResolveUserId().ToString(); }
        catch (InvalidOperationException) { return "-"; }
    }

    private async ValueTask<bool> IsAutoApprovedAsync(ToolAutoApprovalRuleContext ctx)
    {
        var context = httpContextAccessor.HttpContext;
        var user = context is null ? null : await context.RequestServices.GetRequiredService<AgentRequestContext>().GetUserAsync();
        // No user: never auto-approve (the request is refused anyway).
        return user is not null
            && SkillApprovalPolicy.IsAutoApproved(ctx.FunctionCallContent, user.AutoApproveWrites, user.AutoApproveExecuteScript);
    }

    public AIAgent CreateAgent(string name)
    {
        var skillsRoot = Path.Combine(AppContext.BaseDirectory, "skills");
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();

        var skills = new AgentSkillsProviderBuilder()
            .UseSkill(new BudgetSkill(scopeFactory, ResolveUserId))
            .UseSkill(new ExchangeRateSkill(scopeFactory))
            .UseFileSkill(Path.Combine(skillsRoot, "savings-goals"), options: null, scriptRunner: SubprocessScriptRunner.RunAsync)
            .UseFileSkill(Path.Combine(skillsRoot, "savings-calculator"), options: null, scriptRunner: SubprocessScriptRunner.RunAsync)
            .UseOptions(o =>
            {
                o.DisableLoadSkillApproval = true;
                o.DisableReadSkillResourceApproval = true;
                o.DisableRunSkillScriptApproval = false; // every run_skill_script goes through the per-call rule below
            })
            .Build();

        IChatClient model = services.GetRequiredService<IChatClient>();
        if (configuration.GetValue("AgUi:LogModelInput", false))
        {
            model = new Draft.ModelInputLoggingChatClient(model, loggerFactory.CreateLogger("AgUi.ModelInput"));
        }

        // Today's date goes in on every call (the agent is shared and built once).
        model = new CurrentDateChatClient(model);

        // After a Reject, or after too many tool calls for one question, the model may only answer in text
        // (a small model otherwise loops on the same call and the user has to keep pressing Approve/Reject).
        model = new ToolLimitChatClient(
            model, configuration.GetValue("AgUi:MaxToolResultsPerTurn", ToolLimitChatClient.DefaultMaxToolResultsPerTurn));

        var approval = new ToolApprovalAgentOptions { AutoApprovalRules = [IsAutoApprovedAsync] };
        var logging = services.GetService<SkillCallLoggingOptions>() ?? new SkillCallLoggingOptions();
        return new AgentFactory(model, loggerFactory).CreateAgent(skills, Instructions, approval, name)
            .WithSkillCallLogging(loggerFactory.CreateLogger(typeof(SkillCallLogging)), LoggedUser, logging);
    }
}
