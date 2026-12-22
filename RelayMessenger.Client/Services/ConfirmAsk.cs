namespace RelayMessenger.Client.Services;

/// <summary>A question before something is deleted (<c>Shared/ConfirmDialog</c>): <paramref name="Action"/> is the button's word, <paramref name="Run"/> what it does.</summary>
public sealed record ConfirmAsk(string Title, string Body, string Action, Func<Task> Run)
{
    public ConfirmAsk(string title, string body, string action, Action run) : this(title, body, action, () => { run(); return Task.CompletedTask; }) { }
}
