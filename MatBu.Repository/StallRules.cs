namespace MatBu.Services.Repository;

/// <summary>When a run that reports nothing new counts as hanging, and what the user is told then: the same on the Primary and on a Secondary.</summary>
internal static class StallRules
{
    // Making the version reports nothing in between, and a slow target may take its time to put the last blocks onto the disk.
    // Before that it may have to wait until the repository has been tidied up, which has nothing to do with how fast the source is.
    private const int FinishingFactor = 4;
    private static readonly TimeSpan AtLeastToFinish = TimeSpan.FromHours(2);

    /// <param name="current">The path the run is at: null before the first one, empty when everything has been read and only the version is still to be made.</param>
    public static TimeSpan PatienceFor(TimeSpan window, string? current) => current != "" ? window : window * FinishingFactor is var patience && patience > AtLeastToFinish ? patience : AtLeastToFinish;

    /// <summary>
    /// Runs work that may get stuck in a frozen mount, which holds its caller in the kernel, and no cancellation ends that. Such work is left behind: its caller goes
    /// on after <paramref name="cancelPatience"/>, with the <paramref name="reason"/> or as cancelled.
    /// </summary>
    /// <param name="isStalled">Asked every second.</param>
    public static async Task<T> WatchAsync<T>(Func<CancellationToken, Task<T>> work, Func<bool> isStalled, Func<string> reason, TimeSpan cancelPatience, Action<Task> leaveBehind, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        var running = Task.Run(() => work(token), CancellationToken.None);
        var hasStalled = false;
        while (await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken)) != running && !cancellationToken.IsCancellationRequested && !hasStalled) hasStalled = isStalled();
        if (!running.IsCompleted)
        {
            stop.Cancel();
            if (await Task.WhenAny(running, Task.Delay(cancelPatience, CancellationToken.None)) != running)
            {
                leaveBehind(running);
                cancellationToken.ThrowIfCancellationRequested();
                throw new IOException(reason());
            }
        }
        try { return await running; }
        catch (OperationCanceledException) when (hasStalled && !cancellationToken.IsCancellationRequested) { throw new IOException(reason()); }
    }

    public static string Explain(TimeSpan window, string? current) => current == ""
        ? $"Alles ist gelesen, aber seit {PatienceFor(window, current).TotalMinutes:0} Minuten wird die Version nicht fertig. Antwortet das Ziel noch?"
        : $"Seit {window.TotalMinutes:0} Minuten kommen keine Daten mehr{(current is null ? "" : $" (zuletzt: {current})")}. Antworten Quelle und Ziel noch?";
}
