namespace LithicBackup.Core;

/// <summary>
/// How Lithic shares a source file while it reads it (a file being backed up,
/// not a copy it stored): so that the program the file belongs to can go on
/// saving, renaming and deleting it.
/// </summary>
/// <remarks>
/// Both modes include <see cref="FileShare.Delete"/>. Without it, no other
/// process can rename or delete the file while it is read wherever no oplock lets
/// the read go first (see SourceFile, in Infrastructure): git, which renames each
/// pack file into place the moment it is written, failed (known-issues.md,
/// 2026-11-22). Renaming or deleting the file doesn't change what is read: the
/// open handle keeps reading the same file.
/// </remarks>
public static class SourceFileSharing
{
    /// <summary>
    /// For copying a file whose program may still be writing it (a note open
    /// in KeyNote NF): others may write, rename and delete it meanwhile. The
    /// copy is the file as it was read; the size and time recorded with it come
    /// from the scan, from before the read, so a file written meanwhile shows as
    /// changed to the next scan, which backs it up again.
    /// </summary>
    public const FileShare WhileInUse = FileShare.ReadWrite | FileShare.Delete;

    /// <summary>
    /// For reading a file that must not change while it is read, such as for a
    /// hash kept against its size and time, or to stage a copy of an exact
    /// size: no writer can open it meanwhile. One that tries makes the read let
    /// the file go, as a rename over it does, so that its program needn't wait,
    /// and the reader starts again (SourceFile.ReadAsync).
    /// </summary>
    public const FileShare Unchanging = FileShare.Read | FileShare.Delete;
}
