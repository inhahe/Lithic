using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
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
    /// How long to wait before starting a read over when it has been started over
    /// <paramref name="startedOver"/> times already (0 to <see cref="MaxStartsOver"/>
    /// - 1): 100 ms, then 300, then 900. Opened again at once, the file would be held again before the
    /// operation it was let go for had run: a rename over it, resumed when the
    /// handle closed, could meet the new handle before its oplock, and fail; and
    /// a program that saves in steps (renames the file away, then a new one into
    /// place) would be caught between them, the file looking gone.
    /// </summary>
    public static TimeSpan StartOverDelay(int startedOver) =>
        TimeSpan.FromMilliseconds(100 * Math.Pow(3, startedOver));

    /// <summary>
    /// The last-write time of the file <paramref name="stream"/>, from
    /// <see cref="OpenRead"/>, is reading: of the file it has open, which may no
    /// longer be the one at its path (renamed away where no oplock let it go).
    /// </summary>
    public static DateTime LastWriteTimeUtc(Stream stream) =>
        stream is BufferedStream { UnderlyingStream: SourceReadStream source }
            ? source.LastWriteTimeUtc
            : throw new ArgumentException("not a stream from SourceFile.OpenRead", nameof(stream));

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
    /// read let go is started again from the beginning, with a new stream, after
    /// <see cref="StartOverDelay"/>, up to <see cref="MaxStartsOver"/> times; then
    /// its <see cref="SourceFileWantedException"/> is thrown. So
    /// <paramref name="read"/> must start whatever it writes afresh each time. A
    /// file gone by then throws as opening a missing file does.
    /// </summary>
    public static Task<T> ReadAsync<T>(
        string path, FileShare sharing, Func<Stream, Task<T>> read, CancellationToken ct,
        int bufferSize = 81920) =>
        StartingOverAsync(async () =>
        {
            await using var stream = OpenRead(path, sharing, bufferSize);
            return await read(stream);
        }, ct);

    /// <summary>
    /// Run <paramref name="read"/>, which reads a source file through
    /// <see cref="OpenRead"/> from its beginning, and return what it returns; let
    /// go, it is run again, as in <see cref="ReadAsync"/>.
    /// </summary>
    public static async Task<T> StartingOverAsync<T>(Func<Task<T>> read, CancellationToken ct)
    {
        for (int startedOver = 0; ; startedOver++)
        {
            try
            {
                return await read();
            }
            catch (SourceFileWantedException) when (startedOver < MaxStartsOver)
            {
                await Task.Delay(StartOverDelay(startedOver), ct);
            }
        }
    }
}

/// <summary>
/// The file being read was let go so that its program could rename, replace or
/// delete it, open it exclusively, or (read unchanging) open it to write
/// (<see cref="SourceFile"/>). Read it again, as it now is, or, gone, leave it.
/// </summary>
/// <remarks>
/// Its <see cref="Exception.HResult"/> is a sharing violation's, so that it is
/// classed with the files another process holds (BackupErrorClassifier).
/// </remarks>
public sealed class SourceFileWantedException(string path) : IOException(
    $"\"{path}\" was renamed, replaced, deleted or opened by its program while it was being read; " +
    "it was let go so that the program could", unchecked((int)0x80070020))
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

    /// <summary>The last-write time of the file this handle has open.</summary>
    public DateTime LastWriteTimeUtc
    {
        get
        {
            if (_wanted) throw Wanted();
            try { return File.GetLastWriteTimeUtc(_handle); }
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
    private const long StatusOplockHandleClosed = 0x216;
    private const uint LevelCacheRead = 1, LevelCacheHandle = 2;
    private const uint FlagRequest = 1, FlagAck = 2;          // REQUEST_OPLOCK_INPUT_FLAG_*
    private const uint FlagAckRequired = 1;                   // REQUEST_OPLOCK_OUTPUT_FLAG_ACK_REQUIRED
    private const long TakeAgainEveryMs = 250;

    private readonly SafeFileHandle _handle;
    private readonly Action _onWanted;
    private readonly object _gate = new();
    // Set while none is held and one is to be asked for again, by a read from
    // _nextTryMs on: the last request was refused (another program holds a
    // byte-range lock within the file), or writes keep breaking it.
    private volatile bool _askAgain;
    private long _nextTryMs;
    // When the oplock was last taken again after a write, or is due to be: under _gate.
    private long _writeRetakeMs = long.MinValue / 2;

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

    /// <summary>Ask again for an oplock that is not held, if it is time to.</summary>
    public void TakeAgainIfDue()
    {
        if (!_askAgain || Environment.TickCount64 < Volatile.Read(ref _nextTryMs))
            return;
        lock (_gate)
        {
            if (_askAgain)
                Request();
        }
    }

    private enum Outcome { Held, Refused, Unsupported }

    /// <summary>
    /// Request the oplock; not granted, ask again later. Under <see cref="_gate"/>.
    /// Returns <see cref="Outcome.Unsupported"/> for a refusal other than
    /// ERROR_OPLOCK_NOT_GRANTED, which on a first request means the file system
    /// grants none (<see cref="TryTake"/>); later, the read goes on asking.
    /// </summary>
    private Outcome Request()
    {
        var call = Call.Issue(_handle, LevelCacheRead | LevelCacheHandle, FlagRequest, OnRequestEnded);
        if (call.Pending)
        {
            _askAgain = false;
            return Outcome.Held;
        }
        AskAgainIn(TakeAgainEveryMs);
        // Refused for now, or (not seen) over at once.
        return call.Error is ErrorOplockNotGranted or 0 ? Outcome.Refused : Outcome.Unsupported;
    }

    private void AskAgainIn(long ms)
    {
        Volatile.Write(ref _nextTryMs, Environment.TickCount64 + ms);
        _askAgain = true;
    }

    /// <summary>A request ended: the oplock broke, or the handle closed.</summary>
    private void OnRequestEnded(Call call)
    {
        if (call.Status == StatusOplockHandleClosed || _handle.IsClosed)
            return;   // the read is over
        if (call.Status == 0 && call.NewLevel != 0)
        {
            // Its handle caching lost, and its program held back until the
            // handle closes: let go.
            _onWanted();
            return;
        }
        lock (_gate)
        {
            if (call.Status != 0)
            {
                // Ended otherwise, the handle still open (not seen: cancelled,
                // say): it holds none, so ask again as the read goes on.
                AskAgainIn(TakeAgainEveryMs);
                return;
            }
            // A write: it didn't wait, and the read carries on. Acknowledge the
            // break, or everything that would break the oplock further waits for
            // the read to end, and take a new one: at once after a write now and
            // then, but where writes keep coming (a download, a busy log), each of
            // which would break it again, no more than every TakeAgainEveryMs.
            if ((call.Flags & FlagAckRequired) != 0)
                Call.Issue(_handle, 0, FlagAck, onEnded: null);
            long now = Environment.TickCount64;
            long wait = _writeRetakeMs + TakeAgainEveryMs - now;
            if (wait > 0)
            {
                AskAgainIn(wait);
                _writeRetakeMs = now + wait;
            }
            else
            {
                _writeRetakeMs = now;
                Request();
            }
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
            IssuingThread.Run(() => call.Start(handle, level, flags));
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

    /// <summary>
    /// The threads requests are issued on. Windows cancels a pending request when
    /// the thread that issued it exits, though the handle is bound to .NET's
    /// completion port, since its completion is kept off the port (measured: it
    /// ends with STATUS_CANCELLED, and a rename over the file then fails); and a
    /// thread-pool thread exits once it has been idle a while, which can be in
    /// the middle of a long read. These threads live as long as the process. One
    /// issues one call at a time, and its caller waits for it; a call the file
    /// system takes its time over (a contended file) holds up only its own
    /// reader, as the next caller finding every thread busy starts another.
    /// </summary>
    private static class IssuingThread
    {
        private static readonly ConcurrentBag<Issuer> Idle = new();

        /// <summary>Run <paramref name="issue"/> on an issuing thread, and return once it has.</summary>
        public static void Run(Action issue)
        {
            if (!Idle.TryTake(out var issuer))
                issuer = new Issuer();
            try
            {
                issuer.Run(issue);
            }
            finally
            {
                Idle.Add(issuer);
            }
        }

        /// <summary>One issuing thread, used by one caller at a time.</summary>
        private sealed class Issuer
        {
            private readonly AutoResetEvent _work = new(false);
            private readonly ManualResetEventSlim _done = new(false);
            private Action? _issue;
            private ExceptionDispatchInfo? _failed;

            public Issuer()
            {
                new Thread(Loop) { IsBackground = true, Name = "Lithic oplock requests" }.Start();
            }

            public void Run(Action issue)
            {
                _issue = issue;
                _failed = null;
                _done.Reset();
                _work.Set();
                _done.Wait();
                _failed?.Throw();
            }

            private void Loop()
            {
                while (true)
                {
                    _work.WaitOne();
                    try { _issue!(); }
                    catch (Exception ex) { _failed = ExceptionDispatchInfo.Capture(ex); }
                    finally
                    {
                        _issue = null;
                        _done.Set();
                    }
                }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize,
        IntPtr returned, IntPtr overlapped);
}
