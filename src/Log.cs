namespace ConnectObserver;

/// <summary>
/// Lines on stderr. Pairing codes, tokens and the account's name never go in:
/// a container's log is read by more people than its volume.
/// </summary>
internal sealed class Log(TextWriter to)
{
    private readonly TextWriter _to = TextWriter.Synchronized(to);

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message, Exception? e = null) =>
        Write("WARN", e is null ? message : $"{message}: {Describe(e)}");

    private static string Describe(Exception e) =>
        e.InnerException is { } inner && !e.Message.Contains(inner.Message, StringComparison.Ordinal)
            ? $"{e.Message} ({inner.Message})"
            : e.Message;

    private void Write(string level, string message) =>
        _to.WriteLine($"time={DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz} level={level} msg=\"{message.ReplaceLineEndings(" ").Replace("\"", "'")}\"");
}
