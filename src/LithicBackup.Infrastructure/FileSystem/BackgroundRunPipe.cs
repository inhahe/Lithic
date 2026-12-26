using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using LithicBackup.Core;

namespace LithicBackup.Infrastructure.FileSystem;

/// <summary>What the background service is doing with one set now.</summary>
/// <param name="SetId">The set.</param>
/// <param name="Text">What it is doing, naming the file by its full path, as the set's row shows it.</param>
public sealed record BackgroundRun(int SetId, string Text);

/// <summary>
/// The background service telling the app what it is backing up, so that a set's
/// row can show a backup the app did not start.
/// </summary>
/// <remarks>
/// <para>
/// The client connects and listens. The server sends one line at once and another
/// whenever it changes, at most every <see cref="ProgressCadence.IntervalMs"/>: a
/// JSON array of <see cref="BackgroundRun"/>, empty when nothing is running. While
/// nothing is, or nobody listens, it does nothing. Over a pipe and not in a file
/// beside the catalog, because the file would be written twice a second for as
/// long as a backup lasts, and each write is a record in the change journal that
/// the service itself reads.
/// </para>
/// <para>
/// Open to every authenticated local user, as the flush pipe is
/// (<see cref="LocalPipeServer"/>). It tells them the paths of files being backed
/// up, which the catalog, readable by the same users, lists anyway. A process that
/// took the name while the service was not running could put text of its own on the
/// rows, or feed the app without end: a nuisance any local process can be, and
/// nothing here acts on what is said.
/// </para>
/// </remarks>
public static class BackgroundRunPipe
{
    /// <summary>The service's pipe, <c>\\.\pipe\LithicBackup.BackgroundRuns</c>.</summary>
    public const string Name = "LithicBackup.BackgroundRuns";

    /// <summary>
    /// How long a client waits for the service to answer the door. Short: waiting
    /// for a pipe that does not exist is a loop of attempts, not a sleep.
    /// </summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>How long after losing the service, or not finding it, a client looks for it again.</summary>
    private static readonly TimeSpan ReconnectInterval = TimeSpan.FromSeconds(5);

    /// <summary>Tell every client what is running, until <paramref name="ct"/> is cancelled.</summary>
    /// <param name="running">What is running now; called on any thread.</param>
    /// <param name="untilRunning">Completes once something is, or at once if it already is.</param>
    /// <param name="onError">Told of a pipe that could not be set up, or a connection that failed.</param>
    /// <param name="pipeName">The pipe; another than <see cref="Name"/> only in tests.</param>
    public static Task ServeAsync(
        Func<IReadOnlyList<BackgroundRun>> running, Func<CancellationToken, Task> untilRunning,
        CancellationToken ct, Action<Exception>? onError = null, string pipeName = Name)
        => LocalPipeServer.ServeAsync(pipeName, pipe => TellAsync(pipe, running, untilRunning, ct), onError, ct);

    private static async Task TellAsync(
        NamedPipeServerStream pipe, Func<IReadOnlyList<BackgroundRun>> running,
        Func<CancellationToken, Task> untilRunning, CancellationToken ct)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hungUp = EndWhenHungUpAsync(pipe, over);
        try
        {
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
            string? told = null;
            while (true)
            {
                var runs = running();
                string line = JsonSerializer.Serialize(runs);
                if (line != told)
                {
                    await writer.WriteLineAsync(line.AsMemory(), over.Token).ConfigureAwait(false);
                    told = line;
                }
                if (runs.Count == 0)
                    await untilRunning(over.Token).ConfigureAwait(false);
                else
                    await Task.Delay(ProgressCadence.IntervalMs, over.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (over.IsCancellationRequested || ex is IOException)
        {
            // The client has gone, or the service is stopping.
        }
        finally
        {
            over.Cancel();
            await hungUp.ConfigureAwait(false);
        }
    }

    /// <summary>A client sends nothing, so a read from it ends when it hangs up; end the telling then.</summary>
    private static async Task EndWhenHungUpAsync(NamedPipeServerStream pipe, CancellationTokenSource over)
    {
        try
        {
            await pipe.ReadAsync(new byte[1], over.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Over either way.
        }
        over.Cancel();
    }

    /// <summary>
    /// Listen to the service until <paramref name="ct"/> is cancelled, whether or
    /// not it is running yet, and again when it comes back after stopping.
    /// </summary>
    /// <param name="onRuns">
    /// Told what is running each time that changes, on a pool thread; nothing, once
    /// the service is gone.
    /// </param>
    /// <param name="pipeName">The pipe; another than <see cref="Name"/> only in tests.</param>
    public static async Task FollowAsync(
        Action<IReadOnlyList<BackgroundRun>> onRuns, CancellationToken ct, string pipeName = Name)
    {
        while (!ct.IsCancellationRequested)
        {
            bool told = false;
            try
            {
                await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                await pipe.ConnectAsync(ConnectTimeout, ct).ConfigureAwait(false);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, leaveOpen: true);
                while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
                {
                    onRuns(JsonSerializer.Deserialize<List<BackgroundRun>>(line) ?? []);
                    told = true;
                }
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException
                                           or JsonException or OperationCanceledException)
            {
                // Not running, stopped, or not one that speaks this: look again later.
            }

            if (told)
                onRuns([]);
            try
            {
                await Task.Delay(ReconnectInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
