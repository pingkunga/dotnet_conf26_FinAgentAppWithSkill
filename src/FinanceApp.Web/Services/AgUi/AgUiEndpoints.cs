using AGUI.Server;
using Microsoft.Agents.AI.Hosting.AGUI.AspNetCore;

namespace FinanceApp.Web.Services.AgUi;

public static class AgUiEndpoints
{
    /// <summary>
    /// Determines whether AG-UI diagnostics are enabled based on configuration and environment.
    /// </summary>
    /// <param name="configuration"></param>
    /// <param name="environment"></param>
    /// <returns></returns>
    public static bool DiagnosticsEnabled(IConfiguration configuration, IHostEnvironment environment)
        => configuration.GetValue("AgUi:EnableDiagnostics", environment.IsDevelopment());

    /// <summary>
    /// Maps the AG-UI endpoint group. Everything under /agui requires the bearer policy (the Identity cookie is
    /// never accepted here). Agents are added to this group in later steps.    
    /// </summary>
    /// <param name="app"></param>
    /// <returns></returns>
    public static IEndpointRouteBuilder MapAgUiEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/agui").RequireAuthorization(AgUiAccessTokenIssuer.Policy);

        // No database access, no user lookup: proves only that the token is valid.
        group.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        // pilot: shared-state form + frontend tools. No session store: the client resends the history.
        group.MapAGUIServer("/draft", (HttpContext ctx) => ctx.RequestServices.GetRequiredService<Draft.DraftAgentProvider>().Agent)
            .WithMetadata(new AGUIStreamOptions().MapResultAsStateSnapshot(Draft.DraftTools.UpdateDraftName));

        // S6: the shared chat agent (budgeting, exchange-rates, savings-*) as a hosted agent with a per-user session
        // store. Writes wait for the user's approval according to THIS request's user toggles.
        group.MapAGUIServer(app.Services.GetRequiredService<Chat.ChatAgentRegistration>().Builder, "/chat");

        // /agui-chat-advance: the same agent plus update_draft, whose result becomes the shared draft form (STATE_SNAPSHOT).
        group.MapAGUIServer(app.Services.GetRequiredService<Chat.ChatAdvanceAgentRegistration>().Builder, "/chat-advance")
            .WithMetadata(new AGUIStreamOptions().MapResultAsStateSnapshot(Draft.DraftTools.UpdateDraftName));

        // /agui-checklist: the monthly checklist. start_checklist is the first snapshot, each set_checklist_step is a STATE_DELTA.
        group.MapAGUIServer(app.Services.GetRequiredService<Chat.ChecklistAgentRegistration>().Builder, "/checklist")
            .WithMetadata(new AGUIStreamOptions()
                .MapResultAsStateSnapshot(Checklist.ChecklistTools.StartName)
                .MapResultAsStateDelta(Checklist.ChecklistTools.SetStepName));

        if (DiagnosticsEnabled(app.Configuration, app.Environment))
        {
            // Echoes the identity the server resolved for THIS request. Never accepts an id from the caller.
            group.MapGet("/whoami", async (AgentRequestContext context) =>
                await context.GetUserAsync() is { } user
                    ? Results.Ok(new
                    {
                        userId = user.UserId,
                        autoApproveWrites = user.AutoApproveWrites,
                        autoApproveExecuteScript = user.AutoApproveExecuteScript,
                        preferredCurrency = user.PreferredCurrency,
                    })
                    : Results.Unauthorized());
        }

        return app;
    }
}
