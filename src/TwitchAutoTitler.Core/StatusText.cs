namespace TwitchAutoTitler.Core;

/// <summary>
/// Pure formatting helpers that turn engine and session state into the short
/// status lines shown by the UI. Kept in Core so they stay fixture-testable
/// without a WPF dependency.
/// </summary>
public static class StatusText
{
    public static string ForSession(string? login, bool connected, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        return connected
            ? $"Connected as {login ?? "unknown"}. {message}"
            : $"Disconnected. {message}";
    }

    public static string ForTick(RuntimeTickResult tick)
    {
        ArgumentNullException.ThrowIfNull(tick);
        var decision = tick.Evaluation.Decision;
        var line = $"{decision.Kind} ({decision.Reason}): {decision.Explanation}";
        if (tick.Update is { } update)
        {
            line += $" Update: {update.Outcome} — {update.Explanation}";
        }

        return line;
    }

    public static string ForTwitchObservation(TwitchObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (!observation.IsConnected)
        {
            return "Twitch: not connected.";
        }

        if (!observation.IsAuthorized)
        {
            return "Twitch: authorization is invalid — sign in again.";
        }

        var category = observation.CurrentCategoryName ?? "unknown";
        return observation.IsLive
            ? $"Twitch: live. Current category: {category}."
            : $"Twitch: channel offline. Current category: {category}.";
    }
}
