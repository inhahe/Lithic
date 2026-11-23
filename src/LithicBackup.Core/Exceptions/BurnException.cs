namespace LithicBackup.Core.Exceptions;

public class BurnException : Exception
{
    public BurnException() { }
    public BurnException(string message) : base(message) { }
    public BurnException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// A burn whose session was written, and whose read-back found it not matching
/// its sources: the disc holds the session, and is not to be trusted.
/// </summary>
public class ReadBackFailedException(string message) : BurnException(message);

/// <summary>
/// A burn whose session was written, and whose read-back did not finish: it was
/// cancelled (<see cref="Cancelled"/>), or the disc could not be read back to
/// check. The disc holds the session, unverified.
/// </summary>
public class ReadBackIncompleteException(string message, bool cancelled) : BurnException(message)
{
    public bool Cancelled { get; } = cancelled;
}

public class MediaFullException : BurnException
{
    public long RequiredBytes { get; }
    public long AvailableBytes { get; }

    public MediaFullException(long requiredBytes, long availableBytes)
        : base($"Not enough space on disc: need {requiredBytes:N0} bytes, only {availableBytes:N0} available.")
    {
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
    }
}

public class IncompatiblePathException : BurnException
{
    public string FilePath { get; }
    public string Reason { get; }

    public IncompatiblePathException(string filePath, string reason)
        : base($"Path incompatible with disc filesystem: {filePath} ({reason})")
    {
        FilePath = filePath;
        Reason = reason;
    }
}
