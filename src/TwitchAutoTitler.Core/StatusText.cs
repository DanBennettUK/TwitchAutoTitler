namespace TwitchAutoTitler.Core;

public static class StatusText
{
    public static string ForSession(string? login, bool connected, string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!connected)
        {
            return $"Not connected to Twitch. {message}";
        }

        var account = $"Connected as {login ?? "unknown"}.";
        return message.StartsWith(account, StringComparison.OrdinalIgnoreCase)
            ? message
            : $"{account} {message}";
    }

    public static string ForTick(RuntimeTickResult tick)
    {
        ArgumentNullException.ThrowIfNull(tick);
        var decision = tick.Evaluation.Decision;
        var line = decision.Explanation;
        if (tick.Update is { } update)
        {
            line += $" {update.Explanation}";
        }

        if (tick.Twitch is { } twitch)
        {
            line += $" {ForTwitchObservation(twitch)}";
        }

        if (tick.Obs is { } obs)
        {
            line += $" {ForObsObservation(obs)}";
        }

        if (tick.Evaluation.Decision.CategoryId is { } desiredCategory)
        {
            var currentCategory = tick.Twitch?.CurrentCategoryName ?? tick.Twitch?.CurrentCategoryId ?? "unknown";
            var desiredName = tick.Evaluation.Decision.CategoryName ?? desiredCategory;
            line += $" Current category: {currentCategory}. Next category: {desiredName}.";
        }

        if (tick.State.ManualHold)
        {
            line += " Category changes are paused because the Twitch category changed manually. Select Resume to continue.";
        }

        if (tick.IsPinned)
        {
            line += " The pinned category lasts until OBS closes.";
        }

        if (tick.LastUpdate is { } lastUpdate && tick.Update is null)
        {
            line += $" {lastUpdate.Explanation}";
        }

        return line;
    }

    public static string ForObsObservation(ObsObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        return $"OBS is {(observation.IsConnected ? "connected" : "disconnected")}; " +
               $"{(observation.IsStreaming ? "streaming" : "not streaming")}. " +
               $"Scene: {observation.ProgramSceneName ?? "not available"}.";
    }

    public static string ForTwitchObservation(TwitchObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        if (!observation.IsConnected)
        {
            return "Twitch isn't connected.";
        }

        if (!observation.IsAuthorized)
        {
            return "Sign in to Twitch again.";
        }

        var category = observation.CurrentCategoryName ?? "unknown";
        return observation.IsLive
            ? $"Your Twitch channel is live. Current category: {category}."
            : $"Your Twitch channel is offline. Current category: {category}.";
    }
}
