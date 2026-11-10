using System.Text.Json;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// The <c>run_skill_script</c> call behind a tool block: which skill and script, and the script's arguments. Everything is read
/// as text from what the model sent (never trusted); anything that is not shaped like that gives <c>false</c>.
/// </summary>
public readonly record struct ScriptCall(string Skill, string Script, IReadOnlyList<JsonElement> Args)
{
    public static bool TryRead(object? arguments, out ScriptCall call)
    {
        call = default;
        if (arguments is null)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Text(root, "skillName") is not { } skill
                || Text(root, "scriptName") is not { } script)
            {
                return false;
            }

            var args = root.TryGetProperty("arguments", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(item => item.Clone()).ToList()
                : [];
            call = new ScriptCall(skill, script, args);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True when this is the given skill's script, compared as text only.</summary>
    public bool Is(string skill, string script) => Skill == skill && Script == script;

    private static string? Text(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>The text of a tool result as the cards need it.</summary>
public static class ToolResultText
{
    /// <summary>The text of a tool result, whether it arrives as a <see cref="FunctionResultContent"/>, a JSON string or a plain string.</summary>
    public static string? Of(object? result)
    {
        var value = result is FunctionResultContent function ? function.Result : result;
        var text = value switch
        {
            null => null,
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } json => json.GetString(),
            _ => value.ToString(),
        };

        return UnwrapJsonString(text);
    }

    /// <summary>
    /// A string result crosses the AG-UI protocol as JSON, so the client gets <c>"Groceries: $5.00 ..."</c> with the quotes
    /// (and <c>\n</c> as two characters) around it. Undo that; anything that is not a JSON string is returned as it is.
    /// </summary>
    private static string? UnwrapJsonString(string? text)
    {
        if (text is not { Length: >= 2 } || text[0] != '"' || text[^1] != '"')
        {
            return text;
        }

        try
        {
            return JsonSerializer.Deserialize<string>(text) ?? text;
        }
        catch (JsonException)
        {
            return text;
        }
    }
}

/// <summary>How a tool call is named in the chat log. Names come from the model's arguments and are shown as text only.</summary>
public static class ToolLabel
{
    /// <summary>"budgeting · check_budget_status", "load skill budgeting", "read references/x.md (budgeting)", or the tool name itself.</summary>
    public static string Of(string? toolName, object? arguments)
    {
        var name = toolName ?? "tool";
        var skill = Arg(arguments, "skillName");
        if (skill is null)
        {
            return name;
        }

        return name switch
        {
            "run_skill_script" when Arg(arguments, "scriptName") is { } script => $"{skill} · {script}",
            "load_skill" => $"load skill {skill}",
            "read_skill_resource" when Arg(arguments, "resourceName") is { } resource => $"read {resource} ({skill})",
            _ => name,
        };
    }

    /// <summary>The call's arguments as one short line of JSON.</summary>
    public static string Describe(object? arguments)
    {
        var text = arguments is null ? "" : JsonSerializer.Serialize(arguments);
        return text.Length > 300 ? text[..300] + "..." : text;
    }

    private static string? Arg(object? arguments, string name)
    {
        if (arguments is null)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(arguments));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }
}
