using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace FinanceApp.AI;

/// <>
/// Factory for creating AI agents configured with the app's chat client and optional logger factory.
/// Provides a convenient way to create AI agents with the necessary configuration for the FinanceApp.
/// This factory ensures that all agents created have the appropriate settings for handling chat interactions, tool approvals, and skill providers within the FinanceApp context.
/// This includes setting up chat options, disabling unnecessary features, and ensuring proper logging and context handling.
/// Example usage:
///     var agent = new AgentFactory(chatClient).CreateAgent(skillsProvider, instructions: "Handle finance tasks");
/// 
/// </summary>
/// <param name="chatClient"></param>
/// <param name="loggerFactory"></param>
public sealed class AgentFactory(IChatClient chatClient, ILoggerFactory? loggerFactory = null) : IAgentFactory
{
    public AIAgent CreateAgent(AgentSkillsProvider skillsProvider, string? instructions = null, ToolApprovalAgentOptions? toolApprovalOptions = null, string? name = null, IList<AITool>? tools = null)
    {
        #pragma warning disable MAAI001 // HarnessAgentOptions is evaluation-purposes-only in this package version. DisableCompaction Error
        var options = new HarnessAgentOptions
        {
            Name = name,
            ChatOptions = instructions is null && tools is null ? null : new ChatOptions { Instructions = instructions, Tools = tools },
            AIContextProviders = [skillsProvider],
            DisableAgentSkillsProvider = true,
            ToolApprovalAgentOptions = toolApprovalOptions,
            DisableCompaction = true,
            DisableFileMemory = true,
            DisableWebSearch = true,
            DisableTodoProvider = true,
            DisableAgentModeProvider = true,
            DisableOpenTelemetry = true,
        };

        #pragma warning restore MAAI001
        return chatClient.AsHarnessAgent(options, loggerFactory);
    }
}
