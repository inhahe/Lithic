using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace LithicBackup.Infrastructure.FileSystem;

/// <summary>
/// Reading a source file (a file being backed up) without standing in the way
/// of the program it belongs to.
/// </summary>
/// <remarks>
/// Sharing delete access (<see cref="LithicBackup.Core.SourceFileSharing"/>) lets
/// another program rename or delete a file while Lithic reads it, but not rename
/// another file over it, as editors save, nor open it exclusively: Windows refuses
/// those while any handle is open. So the reading handle also holds an
/// opportunistic lock (a read-handle oplock), which Windows breaks when another
/// program does any of those things, holding that program back until the handle
/// closes. The read then closes it at once, the other program goes ahead, and the
/// read under way throws <see cref="SourceFileWantedException"/>: the caller reads
/// the file again, as it now is, or finds it gone.
/// <para>
/// Measured (probes, 2026-11-22): a rename, a delete, a rename over the file, an
/// exclusive open, and under <see cref="LithicBackup.Core.SourceFileSharing.Unchanging"/>
/// an open to write, each break the oplock to its read caching only, and wait. A
/// write breaks it to nothing and doesn't wait, and the read carries on: it
/// acknowledges that break at once (unacknowledged, it holds every later rename,
/// delete or exclusive open back until the read ends) and takes a new oplock.
/// Where none is granted (another program holds a byte-range lock within the
/// file) it asks again as it reads; where the file system has no oplocks, the
/// read goes ahead without one.
/// </para>
/// </remarks>
public static class SourceFile
{
    /// <summary>
    /// How many times a read let go (<see cref="SourceFileWantedException"/>) is
    /// started again before the let-go counts as a failure: a big file its program
    /// saves every few seconds could otherwise be started over for ever.
    /// </summary>
    public const int MaxStartsOver = 3;

    /// <summary>
    /// Open the file at <paramref name="path"/> for reading, sharing it as
    /// <paramref name="sharing"/> (one of <see cref="LithicBackup.Core.SourceFileSharing"/>'s),
    /// through a buffer of <paramref name="bufferSize"/> bytes. The stream reads,
    /// seeks and measures the file like a <see cref="FileStream"/>; once the file's
    /// program wants it (see <see cref="SourceFile"/>), every read throws
    /// <see cref="SourceFileWantedException"/>.
    /// </summary>
    public static Stream OpenRead(string path, FileShare sharing, int bufferSize = 81920) =>
        new BufferedStream(new SourceReadStream(path, sharing), bufferSize);

    /// <summary>
    /// Read the file at <paramref name="path"/> through <paramref name="read"/>,
    /// given a stream from <see cref="OpenRead"/>, and return what it returns. A
    /// read let go is started again from the beginning, with a new stream, up to
    /// <see cref="MaxStartsOver"/> times; then its
    /// <see cref="SourceFileWantedException"/> is thrown. So <paramref name="read"/>
    /// must start whatever it writes afresh each time. A file gone by then throws
    /// as opening a missing file does.
    /// </summary>
    public static Task<T> ReadAsync<T>(
        string path, FileShare sharing, Func<Stream, Task<T>> read, int bufferSize = 81920) =>
        StartingOverAsync(async () =>
        {
            await using var stream = OpenRead(path, sharing, bufferSize);
            return await read(stream);
        });

    /// <summary>
    /// Run <paramref name="read"/>, which reads a source file through
    /// <see cref="OpenRead"/> from its beginning, and return what it returns; let
    /// go, it is run again, up to <see cref="MaxStartsOver"/> times, as in
    /// <see cref="ReadAsync"/>.
    /// </summary>
    public static async Task<T> StartingOverAsync<T>(Func<Task<T>> read)
    {
        for (int startedOver = 0; ; startedOver++)
        {
            try
            {
                return await read();
            }
            catch (SourceFileWantedException) when (startedOver < MaxStartsOver)
            {
            }
        }
    }
}

/// <summary>
/// The file being read was let go so that its program could rename, replace or
/// delete it, open it exclusively, or (read unchanging) open it to write
/// (<see cref="SourceFile"/>). Read it again, as it now is, or, gone, leave it.
/// </summary>
public sealed class SourceFileWantedException(string path) : IOException(
    $"\"{path}\" was renamed, replaced, deleted or opened by its program while it was being read; " +
    "it was let go so that the program could")
{
    /// <summary>The file that was being read.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// A source file open for reading, positioned like a <see cref="FileStream"/>,
/// whose handle closes the moment its oplock says its program wants it.
/// </summary>
internal sealed class SourceReadStream : Stream
{
    private readonly string _path;
    private readonly SafeFileHandle _handle;
    private readonly ReadOplock? _oplock;     // null where the file system has none
    private long _position;
    private volatile bool _wanted;
    private volatile bool _disposed;

    public SourceReadStream(string path, FileShare sharing)
    {
        _path = path;
        _handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, sharing, FileOptions.Asynchronous);
        // On the reading handle itself, so that one close lets the file go: the
        // program held back finds no handle of Lithic's left once it goes ahead,
        // even when the close waits for a read on another thread to return (a
        // SafeHandle closes only when no call is using it), since the oplock
        // waits with it. (It may break before TryTake returns: LetGo needs only
        // the handle.)
        try
        {
            _oplock = ReadOplock.TryTake(_handle, LetGo);
        }
        catch
        {
            _handle.Dispose();
            throw;
        }
    }

    /// <summary>The file's program wants it: close the handle now, so it needn't wait.</summary>
    private void LetGo()
    {
        _wanted = true;
        _handle.Dispose();
    }

    private SourceFileWantedException Wanted() => new(_path);

    // Still readable once the file is let go, so that a read reaches Read and
    // throws SourceFileWantedException (a BufferedStream around it checks
    // CanRead first, and would throw NotSupportedException instead).
    public override bool CanRead => !_disposed;
    public override bool CanSeek => !_disposed;
    public override bool CanWrite => false;

    public override long Length
    {
        get
        {
            if (_wanted) throw Wanted();
            try { return RandomAccess.GetLength(_handle); }
            catch (Exception) when (_wanted) { throw Wanted(); }
        }
    }

    public override long Position
    {
        get => _position;
        set => _position = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        SeekOrigin.End => Length + offset,
        _ => throw new ArgumentOutOfRangeException(nameof(origin)),
    };

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_wanted) throw Wanted();
        _oplock?.TakeAgainIfDue();
        try
        {
            int read = RandomAccess.Read(_handle, buffer, _position);
            _position += read;
            return read;
        }
        catch (Exception ex) when (_wanted && ex is not SourceFileWantedException)
        {
            throw Wanted();
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_wanted) throw Wanted();
        _oplock?.TakeAgainIfDue();
        try
        {
            int read = await RandomAccess.ReadAsync(_handle, buffer, _position, ct);
            _position += read;
            return read;
        }
        catch (Exception ex) when (_wanted && ex is not SourceFileWantedException)
        {
            throw Wanted();
        }
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        _handle.Dispose();   // ends the oplock's request too
        base.Dispose(disposing);
    }
}

/// <summary>
/// A read-handle oplock held on a reading handle, which calls back when the file's
/// program wants the file (see <see cref="SourceFile"/>), and is taken again after
/// a write breaks it. It lives as long as the handle: closing the handle ends it.
/// </summary>
internal sealed class ReadOplock
{
    private const uint FsctlRequestOplock = 0x00090240;
    private const int ErrorIoPending = 997;
    private const int ErrorOplockNotGranted = 300;
    private const uint LevelCacheRead = 1, LevelCacheHandle = 2;
    private const uint FlagRequest = 1, FlagAck = 2;          // REQUEST_OPLOCK_INPUT_FLAG_*
    private const uint FlagAckRequired = 1;                   // REQUEST_OPLOCK_OUTPUT_FLAG_ACK_REQUIRED
    private const long TakeAgainEveryMs = 250;

    private readonly SafeFileHandle _handle;
    private readonly Action _onWanted;
    private readonly object _gate = new();
    // Set while none is held because the last request was refused (another
    // program holds a byte-range lock within the file): reads ask again, at most
    // every TakeAgainEveryMs.
    private volatile bool _refused;
    private long _nextTryMs;

    private ReadOplock(SafeFileHandle handle, Action onWanted)
    {
        _handle = handle;
        _onWanted = onWanted;
    }

    /// <summary>
    /// Take a read-handle oplock on <paramref name="handle"/>, an open overlapped
    /// handle; null where the file system grants none. <paramref name="onWanted"/>
    /// runs, on a thread-pool thread, when the oplock breaks because another
    /// program wants the file (not when a write breaks it, nor when the handle
    /// closes). Refused for now (a byte-range lock), it is asked for again as the
    /// file is read (<see cref="TakeAgainIfDue"/>).
    /// </summary>
    public static ReadOplock? TryTake(SafeFileHandle handle, Action onWanted)
    {
        var oplock = new ReadOplock(handle, onWanted);
        lock (oplock._gate)
            return oplock.Request() == Outcome.Unsupported ? null : oplock;
    }

    /// <summary>Ask again for an oplock refused earlier, if it is time to.</summary>
    public void TakeAgainIfDue()
    {
        if (!_refused || Environment.TickCount64 < Volatile.Read(ref _nextTryMs))
            return;
        lock (_gate)
        {
            if (_refused)
                Request();
        }
    }

    private enum Outcome { Held, Refused, Unsupported }

    /// <summary>Request the oplock. Under <see cref="_gate"/>.</summary>
    private Outcome Request()
    {
        var call = Call.Issue(_handle, LevelCacheRead | LevelCacheHandle, FlagRequest, OnRequestEnded);
        // Refused for now, or (not seen) over at once: ask again later.
        _refused = !call.Pending && call.Error is ErrorOplockNotGranted or 0;
        if (_refused)
            Volatile.Write(ref _nextTryMs, Environment.TickCount64 + TakeAgainEveryMs);
        return call.Pending ? Outcome.Held : _refused ? Outcome.Refused : Outcome.Unsupported;
    }

    /// <summary>A request ended: the oplock broke, or the handle closed.</summary>
    private void OnRequestEnded(Call call)
    {
        if (call.Status != 0)
            return;   // STATUS_OPLOCK_HANDLE_CLOSED: the read is over
        if (call.NewLevel != 0)
        {
            // Its handle caching lost, and its program held back until the
            // handle closes: let go.
            _onWanted();
            return;
        }
        // A write: it didn't wait, and the read carries on. Acknowledge the break,
        // or everything that would break the oplock further waits for the read to
        // end, and take a new one.
        lock (_gate)
        {
            if ((call.Flags & FlagAckRequired) != 0)
                Call.Issue(_handle, 0, FlagAck, onEnded: null);
            Request();
        }
    }

    /// <summary>
    /// One FSCTL_REQUEST_OPLOCK call on a handle, and the native memory the
    /// kernel writes its result into. That memory is freed once the call has
    /// ended (the wait on its event fires), never sooner, or the kernel would
    /// write into freed memory; a call that doesn't stay pending is over when
    /// DeviceIoControl returns.
    /// </summary>
    private sealed class Call
    {
        private const int InputSize = 12;      // REQUEST_OPLOCK_INPUT_BUFFER
        private const int OutputSize = 24;     // REQUEST_OPLOCK_OUTPUT_BUFFER
        private const int NewLevelOffset = 8, FlagsOffset = 12;

        private readonly IntPtr _overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        private readonly IntPtr _input = Marshal.AllocHGlobal(InputSize);
        private readonly IntPtr _output = Marshal.AllocHGlobal(OutputSize);
        private readonly ManualResetEvent _ended = new(false);
        private readonly Action<Call>? _onEnded;
        private RegisteredWaitHandle? _wait;
        private int _finished;

        /// <summary>Whether it is still pending: an oplock granted (or an acknowledgment under way).</summary>
        public bool Pending { get; private set; }
        /// <summary>The Win32 error it failed with at once; 0 when pending or done.</summary>
        public int Error { get; private set; }
        /// <summary>Once ended: its NTSTATUS (0 when the oplock broke), the level it broke to, its output flags.</summary>
        public long Status { get; private set; }
        public uint NewLevel { get; private set; }
        public uint Flags { get; private set; }

        private Call(Action<Call>? onEnded) => _onEnded = onEnded;

        /// <summary>
        /// Issue the call on <paramref name="handle"/>; <paramref name="onEnded"/>
        /// runs on a thread-pool thread when a call that stayed pending ends.
        /// </summary>
        public static Call Issue(SafeFileHandle handle, uint level, uint flags, Action<Call>? onEnded)
        {
            var call = new Call(onEnded);
            call.Start(handle, level, flags);
            return call;
        }

        private void Start(SafeFileHandle handle, uint level, uint flags)
        {
            // The low bit of the event keeps the completion off the completion
            // port .NET binds the handle to for its own reads, whose callback
            // would take this OVERLAPPED for one of its own.
            IntPtr eventHandle = _ended.SafeWaitHandle.DangerousGetHandle() | 1;
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = eventHandle }, _overlapped, false);
            Marshal.WriteInt16(_input, 0, 1);                       // StructureVersion
            Marshal.WriteInt16(_input, 2, InputSize);               // StructureLength
            Marshal.WriteInt32(_input, 4, (int)level);              // RequestedOplockLevel
            Marshal.WriteInt32(_input, 8, (int)flags);
            for (int i = 0; i < OutputSize; i += 4)
                Marshal.WriteInt32(_output, i, 0);

            bool done;
            try
            {
                done = DeviceIoControl(handle, FsctlRequestOplock, _input, InputSize, _output, OutputSize,
                                       IntPtr.Zero, _overlapped);
                Error = done ? 0 : Marshal.GetLastWin32Error();
            }
            catch (ObjectDisposedException)
            {
                // The handle closed first (the read is over): nothing was issued.
                done = false;
                Error = -1;
            }
            if (!done && Error == ErrorIoPending)
            {
                Error = 0;
                Pending = true;
                var wait = ThreadPool.RegisterWaitForSingleObject(
                    _ended, (_, _) => End(), null, Timeout.Infinite, executeOnlyOnce: true);
                _wait = wait;
                if (Volatile.Read(ref _finished) != 0)   // it ended before _wait was set
                    wait.Unregister(null);
                return;
            }
            // Not pending, so nothing writes here any more; a call that succeeded
            // at once has signalled its event already.
            if (done)
                _ended.WaitOne();
            Free();
        }

        private void End()
        {
            if (Interlocked.Exchange(ref _finished, 1) != 0)
                return;
            Status = Marshal.ReadIntPtr(_overlapped).ToInt64();     // OVERLAPPED.Internal
            NewLevel = (uint)Marshal.ReadInt32(_output, NewLevelOffset);
            Flags = (uint)Marshal.ReadInt32(_output, FlagsOffset);
            _wait?.Unregister(null);
            Free();
            _onEnded?.Invoke(this);
        }

        private void Free()
        {
            Marshal.FreeHGlobal(_overlapped);
            Marshal.FreeHGlobal(_input);
            Marshal.FreeHGlobal(_output);
            _ended.Dispose();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize,
        IntPtr returned, IntPtr overlapped);
}
