using Microsoft.Agents.AI.Hosting;

namespace FinanceApp.Web.Services.AgUi.Chat;

/// <summary>Carries the hosted-agent builder from registration time to endpoint mapping time.</summary>
public sealed record ChatAgentRegistration(IHostedAgentBuilder Builder);

/// <summary>Same, for the /agui/chat-advance agent (shared draft form).</summary>
public sealed record ChatAdvanceAgentRegistration(IHostedAgentBuilder Builder);

/// <summary>Same, for the /agui/checklist agent (monthly checklist as shared state).</summary>
public sealed record ChecklistAgentRegistration(IHostedAgentBuilder Builder);

/// <summary>
/// Registers the shared /agui/chat agent as a HOSTED agent with a per-user session store (Step S6).
/// Spike evidence (S5 and Spike4a §17): approval resume only worked on this path
/// (<c>AddAIAgent(...).WithInMemorySessionStore(withIsolation: true)</c>), not with a selector or a hand-assembled host.
/// </summary>
public static class AgUiChatAgentExtensions
{
    public static IHostApplicationBuilder AddAgUiChatAgent(this IHostApplicationBuilder builder)
    {
        builder.Services.AddSingleton<AgentIsolationKeyProvider, UserIsolationKeyProvider>();
        builder.Services.AddSingleton<Chat.ChatAgentProvider>();

        var hosted = builder.AddAIAgent(
                ChatAgentProvider.AgentName,
                (sp, name) => sp.GetRequiredService<ChatAgentProvider>().CreateAgent(name))
            .WithInMemorySessionStore(withIsolation: true);

        builder.Services.AddSingleton(new ChatAgentRegistration(hosted));

        // /agui/chat-advance: the same skills and per-user store, plus the shared-draft tool. A separate agent so /agui-chat is unchanged.
        var advance = builder.AddAIAgent(
                ChatAgentProvider.AdvanceAgentName,
                (sp, name) => sp.GetRequiredService<ChatAgentProvider>().CreateAdvanceAgent(name))
            .WithInMemorySessionStore(withIsolation: true);
        builder.Services.AddSingleton(new ChatAdvanceAgentRegistration(advance));

        // /agui/checklist: the same skills and per-user store, plus the monthly-checklist tools (STATE_SNAPSHOT then STATE_DELTA).
        var checklist = builder.AddAIAgent(
                ChatAgentProvider.ChecklistAgentName,
                (sp, name) => sp.GetRequiredService<ChatAgentProvider>().CreateChecklistAgent(name))
            .WithInMemorySessionStore(withIsolation: true);
        builder.Services.AddSingleton(new ChecklistAgentRegistration(checklist));
        return builder;
    }
}

/// <summary>
/// The session-store key: the user of this request, resolved ONLY by <see cref="AgentRequestContext"/> (the validated
/// AG-UI token), never from the request body or a thread id. No user means no key, so the store refuses the request
/// instead of falling back to a shared bucket.
/// </summary>
public sealed class UserIsolationKeyProvider(IHttpContextAccessor httpContextAccessor) : AgentIsolationKeyProvider
{
    public override async ValueTask<string?> GetIsolationKeyAsync(CancellationToken cancellationToken = default)
    {
        var context = httpContextAccessor.HttpContext;
        var user = context is null ? null : await context.RequestServices.GetRequiredService<AgentRequestContext>().GetUserAsync();
        return user?.UserId.ToString("N");
    }
}
