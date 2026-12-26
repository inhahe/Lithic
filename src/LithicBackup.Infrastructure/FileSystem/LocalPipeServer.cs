using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace LithicBackup.Infrastructure.FileSystem;

/// <summary>
/// The serving side of a named pipe the background service keeps for the app:
/// accepting connections, and who may make one. What is said over it is the
/// caller's (<see cref="VolumeFlushPipe"/>, <c>BackgroundRunPipe</c>).
/// </summary>
internal static class LocalPipeServer
{
    private const int AcceptFailuresBeforeBackOff = 10;

    /// <summary>
    /// Serve the pipe until <paramref name="ct"/> is cancelled: each connection is
    /// answered on a task of its own while the next one is awaited, and hung up
    /// when <paramref name="answer"/> returns.
    /// </summary>
    /// <param name="answer">Told of each connection; what it throws goes to <paramref name="onError"/>.</param>
    /// <param name="onError">Told of a pipe that could not be set up, or a connection that failed.</param>
    public static async Task ServeAsync(
        string pipeName, Func<NamedPipeServerStream, Task> answer, Action<Exception>? onError, CancellationToken ct)
    {
        int acceptFailures = 0;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, Security());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                onError?.Invoke(ex);
                if (!await BackOffAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false))
                    return;
                continue;
            }

            try
            {
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return;
                // A client that hung up before it was answered fails this too, so
                // only a run of failures is the pipe itself failing, which would
                // fail again at once: say so, and wait.
                if (++acceptFailures < AcceptFailuresBeforeBackOff)
                    continue;
                acceptFailures = 0;
                onError?.Invoke(ex);
                if (!await BackOffAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false))
                    return;
                continue;
            }
            acceptFailures = 0;
            _ = Task.Run(async () =>
            {
                await using (server)
                {
                    try
                    {
                        await answer(server).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        onError?.Invoke(ex);
                    }
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>Wait before trying a failing pipe again; false when told to stop meanwhile.</summary>
    private static async Task<bool> BackOffAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Every authenticated local user may connect (<see cref="PipeAccessRights.ReadWrite"/>
    /// does not take in creating instances); nobody over the network; SYSTEM,
    /// administrators and the account serving it own it. The last is SYSTEM in
    /// the service, and must be named for a server in a test, which needs to
    /// create every instance after the first.
    /// </summary>
    private static PipeSecurity Security()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        using var self = WindowsIdentity.GetCurrent();
        if (self.User is not null)
            security.AddAccessRule(new PipeAccessRule(self.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
