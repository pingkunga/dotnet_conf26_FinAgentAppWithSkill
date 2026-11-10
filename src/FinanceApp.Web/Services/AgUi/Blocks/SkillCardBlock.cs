using Microsoft.AspNetCore.Components.AI;
using Microsoft.Extensions.AI;

namespace FinanceApp.Web.Services.AgUi;

/// <summary>
/// Turns one skill's tool call into a card. Implement this to give a skill a card; no page change is needed. The adapter says which
/// call it is for (skill and script compared as text only) and reads the result into a <see cref="CardModel"/> of a kind the page
/// already knows how to draw (<see cref="ProgressModel"/>, <see cref="LineChartModel"/>).
/// </summary>
public interface ISkillCardAdapter
{
    bool Accepts(FunctionCallContent call);

    /// <summary>The card for this call's result, or null when the result does not fit (the page then shows the plain tool chip).</summary>
    CardModel? Read(FunctionCallContent call, string? resultText);
}

/// <summary>
/// A <c>run_skill_script</c> call that some <see cref="ISkillCardAdapter"/> can draw. The framework's own tool block cannot tell skills
/// apart (every skill goes through the one tool name), so <see cref="SkillCardHandler"/> picks the calls an adapter accepts and emits this
/// block; the page renders every one of them the same way (chip + <see cref="Card"/>), whatever the skill.
/// </summary>
public sealed class SkillCardBlock : FunctionInvocationContentBlock
{
    public CardModel? Card { get; private set; }

    internal ISkillCardAdapter? Adapter { get; set; }

    internal void Finish(FunctionResultContent result)
    {
        Result = result;
        Card = Call is null ? null : Adapter?.Read(Call, ToolResultText.Of(result));
        NotifyChanged();
    }
}

/// <summary>
/// Claims a call that an adapter accepts, emits the <see cref="SkillCardBlock"/>, and hands it the result when it arrives (matched by call id).
/// Everything else is left for the built-in handlers. The framework supplies a fresh <see cref="SkillCardBlock"/> as the state until a block
/// has been emitted from it.
/// </summary>
public sealed class SkillCardHandler(IReadOnlyList<ISkillCardAdapter> adapters) : ContentBlockHandler<SkillCardBlock>
{
    public override BlockMappingResult<SkillCardBlock> Handle(BlockMappingContext context, SkillCardBlock state)
    {
        if (state.Call is null)
        {
            foreach (var content in context.UnhandledContents)
            {
                if (content is FunctionCallContent call && adapters.FirstOrDefault(a => a.Accepts(call)) is { } adapter)
                {
                    context.MarkHandled(call);
                    state.Call = call;
                    state.Adapter = adapter;
                    return BlockMappingResult<SkillCardBlock>.Emit(state, state);
                }
            }

            return BlockMappingResult<SkillCardBlock>.Pass();
        }

        foreach (var content in context.UnhandledContents)
        {
            if (content is FunctionResultContent result && result.CallId == state.Call.CallId)
            {
                context.MarkHandled(result);
                state.Finish(result);
                return BlockMappingResult<SkillCardBlock>.Complete();
            }
        }

        return BlockMappingResult<SkillCardBlock>.Pass();
    }
}
