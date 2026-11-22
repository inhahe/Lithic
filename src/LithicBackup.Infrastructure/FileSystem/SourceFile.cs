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
/// those while any handle is open. So the read also holds an opportunistic lock
/// (a read-handle oplock), which Windows breaks when another program does any of
/// those things, holding that program back until the handle is closed. The read
/// then closes at once, the other program goes ahead, and the read under way
/// throws <see cref="SourceFileWantedException"/>: the caller reads the file again,
/// as it now is, or finds it gone. Measured: a rename, a delete, a rename over the
/// file and an exclusive open each break the oplock keeping its read caching only;
/// a write breaks it entirely and doesn't wait for the reader, which reads on, as
/// it would without an oplock. Where no oplock is granted (another program has
/// the file open for writing; a file system without oplocks), the read goes ahead
/// without one.
/// </remarks>
public static class SourceFile
{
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
}

/// <summary>
/// The file being read was let go so that its program could rename, replace or
/// delete it, or open it exclusively (<see cref="SourceFile"/>). Read it again,
/// as it now is, or, gone, leave it.
/// </summary>
public sealed class SourceFileWantedException(string path) : IOException(
    $"\"{path}\" was renamed, replaced or deleted, or opened by its program for itself alone, while it was being read; " +
    "it was let go so that the program could")
{
    /// <summary>The file that was being read.</summary>
    public string Path { get; } = path;
}

/// <summary>
/// A source file open for reading through a handle of its own, positioned like a
/// <see cref="FileStream"/>, which lets the file go the moment its oplock says its
/// program wants it.
/// </summary>
internal sealed class SourceReadStream : Stream
{
    private readonly string _path;
    private readonly ReadOplock? _oplock;     // null where none was granted
    // Null only while the constructor opens it; the oplock may break meanwhile.
    private volatile SafeFileHandle? _opened;
    private long _position;
    private volatile bool _wanted;
    private volatile bool _disposed;
    private int _closed;

    public SourceReadStream(string path, FileShare sharing)
    {
        _path = path;
        // The oplock first: once it is held, nothing can take the file without
        // the read hearing of it. Opening the reading handle doesn't break it.
        _oplock = ReadOplock.TryRequest(path, LetGo);
        try
        {
            _opened = File.OpenHandle(path, FileMode.Open, FileAccess.Read, sharing, FileOptions.Asynchronous);
        }
        catch
        {
            _oplock?.Dispose();
            throw;
        }
        if (_wanted)       // it broke before the reading handle was open
            CloseHandles();
    }

    private SafeFileHandle Handle => _opened!;

    /// <summary>The file's program wants it: close both handles now, so it needn't wait.</summary>
    private void LetGo()
    {
        _wanted = true;
        if (_opened is not null)
            CloseHandles();
    }

    private void CloseHandles()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        // The reading handle before the oplock's: the other program is held back
        // until the oplock's handle closes, and must then find no handle open.
        _opened?.Dispose();
        _oplock?.Dispose();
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
            try { return RandomAccess.GetLength(Handle); }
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
        try
        {
            int read = RandomAccess.Read(Handle, buffer, _position);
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
        try
        {
            int read = await RandomAccess.ReadAsync(Handle, buffer, _position, ct);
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
        CloseHandles();
        base.Dispose(disposing);
    }
}

/// <summary>
/// A read-handle oplock on a file, held through a handle of its own, that calls
/// back when the file's program wants it (see <see cref="SourceFile"/>).
/// </summary>
internal sealed class ReadOplock : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint ShareAll = 7;                   // read | write | delete
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint FsctlRequestOplock = 0x00090240;
    private const int ErrorIoPending = 997;
    private const uint LevelCacheRead = 1, LevelCacheHandle = 2;
    private const uint FlagRequest = 1;
    private const int InputSize = 12;                  // REQUEST_OPLOCK_INPUT_BUFFER
    private const int OutputSize = 24;                 // REQUEST_OPLOCK_OUTPUT_BUFFER
    private const int NewLevelOffset = 8;              // its NewOplockLevel

    private readonly SafeFileHandle _handle;
    private readonly Action _onWanted;
    private readonly ManualResetEvent _ended = new(false);
    // Native memory the request's I/O writes to, freed once the request has
    // ended (EndRequest): when the oplock breaks, or when closing the handle
    // cancels it. Never sooner, or the kernel would write into freed memory.
    private IntPtr _overlapped, _input, _output;
    private RegisteredWaitHandle? _wait;
    private volatile bool _disposed;
    private int _requestEnded;

    private ReadOplock(SafeFileHandle handle, Action onWanted)
    {
        _handle = handle;
        _onWanted = onWanted;
    }

    /// <summary>
    /// Request a read-handle oplock on <paramref name="path"/>; null where none is
    /// granted. <paramref name="onWanted"/> runs, on a thread-pool thread, if the
    /// oplock breaks because another program wants the file (not when a write
    /// breaks it, nor when it is disposed).
    /// </summary>
    public static ReadOplock? TryRequest(string path, Action onWanted)
    {
        var handle = CreateFileW(path, GenericRead, ShareAll, IntPtr.Zero, OpenExisting, FileFlagOverlapped, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        var oplock = new ReadOplock(handle, onWanted);
        if (oplock.Request())
            return oplock;
        oplock.Dispose();
        return null;
    }

    private bool Request()
    {
        _overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
        _input = Marshal.AllocHGlobal(InputSize);
        _output = Marshal.AllocHGlobal(OutputSize);
        Marshal.StructureToPtr(new NativeOverlapped { EventHandle = _ended.SafeWaitHandle.DangerousGetHandle() }, _overlapped, false);
        Marshal.WriteInt16(_input, 0, 1);                       // StructureVersion
        Marshal.WriteInt16(_input, 2, InputSize);               // StructureLength
        Marshal.WriteInt32(_input, 4, (int)(LevelCacheRead | LevelCacheHandle));
        Marshal.WriteInt32(_input, 8, (int)FlagRequest);
        for (int i = 0; i < OutputSize; i += 4)
            Marshal.WriteInt32(_output, i, 0);

        bool done = DeviceIoControl(_handle, FsctlRequestOplock, _input, InputSize, _output, OutputSize, IntPtr.Zero, _overlapped);
        if (!done && Marshal.GetLastWin32Error() == ErrorIoPending)
        {
            var wait = ThreadPool.RegisterWaitForSingleObject(_ended, (_, _) => EndRequest(), null, Timeout.Infinite, executeOnlyOnce: true);
            _wait = wait;
            if (Volatile.Read(ref _requestEnded) != 0)   // it ended before _wait was set
                wait.Unregister(null);
            return true;   // granted: it stays pending until it breaks
        }
        // Not granted, or ended at once: no I/O is pending, so nothing writes here.
        if (done)
            _ended.WaitOne();
        FreeNative();
        _ended.Dispose();
        return false;
    }

    /// <summary>The request ended: the oplock broke, or closing the handle cancelled it.</summary>
    private void EndRequest()
    {
        if (Interlocked.Exchange(ref _requestEnded, 1) != 0)
            return;
        var overlapped = Marshal.PtrToStructure<NativeOverlapped>(_overlapped);
        bool broke = overlapped.InternalLow == IntPtr.Zero;    // its status: 0, not cancelled
        uint newLevel = (uint)Marshal.ReadInt32(_output, NewLevelOffset);
        FreeNative();
        _wait?.Unregister(null);
        _ended.Dispose();
        // Its read caching kept and its handle caching lost: a rename, a delete,
        // a rename over it, or an exclusive open, each held back until the
        // handle closes. A write takes both and doesn't wait: read on.
        if (broke && !_disposed && (newLevel & LevelCacheRead) != 0 && (newLevel & LevelCacheHandle) == 0)
            _onWanted();
    }

    private void FreeNative()
    {
        Marshal.FreeHGlobal(_overlapped);
        Marshal.FreeHGlobal(_input);
        Marshal.FreeHGlobal(_output);
        _overlapped = _input = _output = IntPtr.Zero;
    }

    /// <summary>Close the oplock's handle, which ends a request still pending (EndRequest).</summary>
    public void Dispose()
    {
        _disposed = true;
        _handle.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(
        string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle, uint code, IntPtr input, int inputSize, IntPtr output, int outputSize,
        IntPtr returned, IntPtr overlapped);
}
