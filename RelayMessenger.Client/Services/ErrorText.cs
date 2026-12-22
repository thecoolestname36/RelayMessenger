namespace RelayMessenger.Client.Services;

/// <summary>What an exception says, for the user.</summary>
public static class ErrorText
{
    /// <summary>
    /// The message without what is there for programmers: the "(Parameter 'x')" that <see cref="ArgumentException"/> adds, and all but
    /// the first line of an error from the browser, which repeats itself and carries the JS stack ("msg\nError: msg\n    at …").
    /// </summary>
    public static string Of(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return ex switch
        {
            ArgumentException { ParamName.Length: > 0 } argument => ex.Message.Replace($" (Parameter '{argument.ParamName}')", ""),
            Microsoft.JSInterop.JSException => ex.Message.Split('\n', 2)[0].Trim(),
            _ => ex.Message,
        };
    }
}
