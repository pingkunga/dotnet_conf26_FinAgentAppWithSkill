namespace FinanceApp.Web.Services.AgUi.ReceiptReview;

/// <summary>
/// What keeps the run open while the user reviews a receipt. The page declares await_receipt_review as a frontend action whose body is
/// <see cref="WaitAsync"/>: the call does not return (so the run does not end, and the proposal stays pending) until the Receipts panel
/// calls <see cref="Decide"/>. Without something holding the run open, a proposal is rolled back the moment the run finishes.
/// </summary>
public sealed class ReceiptReviewGate
{
    private TaskCompletionSource<string>? _waiting;

    /// <summary>True while the assistant's review call is waiting for the user.</summary>
    public bool IsWaiting => _waiting is { Task.IsCompleted: false };

    /// <summary>Raised when waiting starts or ends, so the panel can enable or disable its buttons.</summary>
    public event Action? Changed;

    public Task<string> WaitAsync()
    {
        _waiting?.TrySetResult("rejected");   // a newer review replaces an older one that was never answered
        var next = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting = next;
        Changed?.Invoke();
        return next.Task;
    }

    /// <summary>Answers the waiting call with what the model should hear. False when nothing was waiting (or it was already answered).</summary>
    public bool Decide(string result)
    {
        if (_waiting is not { } waiting || !waiting.TrySetResult(result))
        {
            return false;
        }

        Changed?.Invoke();
        return true;
    }

    /// <summary>Gives up (panel closed, new chat, page gone): the model hears "rejected" and the run can end.</summary>
    public void Cancel() => Decide("rejected");
}
