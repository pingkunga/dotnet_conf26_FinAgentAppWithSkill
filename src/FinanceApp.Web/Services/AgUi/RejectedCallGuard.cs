using System.Text.Json;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// Stops a small model from nagging after the user clicked Reject. Real models (qwen 9B in S6) often call the very same
/// tool again right after a rejection, which would show the same Approve card over and over. The only thing this ever
/// does is REJECT a repeat of a call the user already rejected in the same user turn; it never approves anything, and a
/// new user message starts a new turn so the user can ask again. (The reject reason does not reach the model, only
/// "Tool call invocation rejected.", so this cannot be solved by wording the Reject call alone.)
/// </summary>
public sealed class RejectedCallGuard
{
    private readonly HashSet<(int Turn, string Key)> _rejected = [];

    public static string KeyOf(string? toolName, object? arguments)
        => (toolName ?? "") + "|" + (arguments is null ? "" : JsonSerializer.Serialize(arguments));

    public void Remember(int userTurn, string? toolName, object? arguments)
    {
        lock (_rejected)
        {
            // Only this turn matters: forget older ones so a later, deliberate request is never auto-rejected.
            _rejected.RemoveWhere(r => r.Turn != userTurn);
            _rejected.Add((userTurn, KeyOf(toolName, arguments)));
        }
    }

    public bool IsRepeat(int userTurn, string? toolName, object? arguments)
    {
        lock (_rejected)
        {
            return _rejected.Contains((userTurn, KeyOf(toolName, arguments)));
        }
    }

    public void Clear()
    {
        lock (_rejected)
        {
            _rejected.Clear();
        }
    }
}
