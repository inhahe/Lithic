using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using LithicBackup.Core;
using LithicBackup.Core.Exceptions;
using LithicBackup.Core.Interfaces;
using LithicBackup.Core.Models;

namespace LithicBackup.Infrastructure.Burning;

/// <summary>
/// <see cref="IDiscBurner"/> implementation using IMAPI2 COM interop.
///
/// All COM property/method access uses <c>dynamic</c> late-binding to avoid
/// vtable ordering issues inherent in manual COM interop. Long-running
/// operations run on dedicated STA threads.
/// </summary>
public class Imapi2DiscBurner : IDiscBurner
{
    // -------------------------------------------------------------------
    // GetRecorderIds
    // -------------------------------------------------------------------

    public IReadOnlyList<string> GetRecorderIds()
    {
        // Use dynamic / IDispatch late-binding like the rest of this class.
        // The previously strongly-typed IDiscMaster2 interop was missing
        // get__NewEnum (the first method in the IDL), which made the vtable
        // slots line up wrong — Count was actually calling get_Item, etc.
        try
        {
            dynamic master = new MsftDiscMaster2();
            int count = (int)master.Count;
            var ids = new List<string>(count);
            for (int i = 0; i < count; i++)
                ids.Add((string)master[i]);
            return ids;
        }
        catch (COMException)
        {
            return [];
        }
    }

    // -------------------------------------------------------------------
    // GetMediaInfoAsync
    // -------------------------------------------------------------------

    /// <summary>
    /// Whether the medium <paramref name="format2Data"/> is set to holds nothing:
    /// physically blank, or (a formatted rewritable disc, never physically blank)
    /// blank as far as IMAPI's tools can tell. <paramref name="fallback"/> is the
    /// answer when the drive answers neither.
    /// </summary>
    private static bool IsMediaBlank(dynamic format2Data, bool fallback)
    {
        bool? physically = null, heuristically = null;
        try { physically = (bool)format2Data.MediaPhysicallyBlank; } catch { }
        try { heuristically = (bool)format2Data.MediaHeuristicallyBlank; } catch { }
        return physically == true || heuristically == true
            || (physically is null && heuristically is null && fallback);
    }

    public Task<MediaInfo> GetMediaInfoAsync(string recorderId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        return StaThread.RunAsync(() =>
        {
            dynamic recorder = new MsftDiscRecorder2();
            recorder.InitializeDiscRecorder(recorderId);

            string recorderName;
            try
            {
                string vendor = recorder.VendorId ?? "";
                string product = recorder.ProductId ?? "";
                recorderName = $"{vendor.Trim()} {product.Trim()}".Trim();
            }
            catch
            {
                recorderName = recorderId;
            }

            dynamic format2Data = new MsftDiscFormat2Data();

            // Check if the recorder is supported at all.
            if (!(bool)format2Data.IsRecorderSupported((object)recorder))
            {
                return new MediaInfo
                {
                    MediaType = MediaType.Unknown,
                    RecorderName = recorderName,
                };
            }

            format2Data.Recorder = (object)recorder;

            // Check if usable media is inserted.
            bool mediaSupported;
            try
            {
                mediaSupported = (bool)format2Data.IsCurrentMediaSupported((object)recorder);
            }
            catch (COMException)
            {
                // No media inserted or unreadable media.
                return new MediaInfo
                {
                    MediaType = MediaType.Unknown,
                    RecorderName = recorderName,
                };
            }

            if (!mediaSupported)
            {
                return new MediaInfo
                {
                    MediaType = MediaType.Unknown,
                    RecorderName = recorderName,
                };
            }

            var physicalType = (ImapiMediaPhysicalType)(int)format2Data.CurrentPhysicalMediaType;
            int totalSectors = (int)format2Data.TotalSectorsOnMedia;
            int freeSectors = (int)format2Data.FreeSectorsOnMedia;

            bool isBlank = IsMediaBlank(format2Data, freeSectors == totalSectors);

            // Estimate session count from sector addresses.
            int sessionCount = 0;
            if (!isBlank)
            {
                try
                {
                    int prevStart = (int)format2Data.StartAddressOfPreviousSession;
                    sessionCount = prevStart > 0 ? 1 : 0;
                    // Rough estimate — IMAPI2 doesn't directly expose session count.
                    // A more precise count would need IDiscFormat2Data's session info.
                    if (totalSectors > freeSectors && freeSectors > 0)
                        sessionCount = Math.Max(sessionCount, 1);
                }
                catch { sessionCount = isBlank ? 0 : 1; }
            }

            return new MediaInfo
            {
                MediaType = MapMediaType(physicalType),
                IsBlank = isBlank,
                TotalCapacityBytes = (long)totalSectors * Imapi2Constants.SectorSize,
                FreeSpaceBytes = (long)freeSectors * Imapi2Constants.SectorSize,
                SessionCount = sessionCount,
                RecorderName = recorderName,
            };
        });
    }

    // -------------------------------------------------------------------
    // BurnAsync
    // -------------------------------------------------------------------

    public Task BurnAsync(
        string recorderId,
        IReadOnlyList<BurnItem> items,
        BurnOptions options,
        IProgress<BurnProgress>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (items.Count == 0)
            throw new ArgumentException("No files to burn.", nameof(items));

        foreach (var item in items)
        {
            if (!File.Exists(item.SourceAbsolutePath))
                throw new ArgumentException(
                    $"Burn source file does not exist: {item.SourceAbsolutePath}");
        }

        // A name IMAPI would refuse (IMAPI_E_INVALID_VOLUME_NAME) fails before
        // the recorder is touched.
        if (options.VolumeName is { Length: > 0 } volumeName
            && DiscVolumeName.Invalid(volumeName, options.FilesystemType) is { } invalid)
            throw new BurnException($"Cannot burn the disc: {invalid}.");

        return StaThread.RunAsync(() =>
        {
            var stopwatch = Stopwatch.StartNew();

            // 1. Initialize the recorder.
            dynamic recorder = new MsftDiscRecorder2();
            recorder.InitializeDiscRecorder(recorderId);

            // 2. Set up the disc writer up front so we can query the media's
            //    multisession interfaces before building the image (needed to
            //    import a prior session below).
            dynamic format2Data = new MsftDiscFormat2Data();
            format2Data.Recorder = (object)recorder;
            format2Data.ClientName = "LithicBackup";
            format2Data.ForceMediaToBeClosed = !options.Multisession;

            // 3. Build the file system image.
            dynamic fsi = new MsftFileSystemImage();
            fsi.FileSystemsToCreate = (int)MapFsiFileSystems(options.FilesystemType);

            // Set media capacity from the device so the image doesn't exceed it.
            try { fsi.SetMaxMediaBlocksFromDevice((object)recorder); }
            catch (COMException) { /* Some devices don't support this; image will be
                                      validated at burn time instead. */ }

            // Multisession append: import the existing file system so the new
            // session carries forward every earlier session's directory entries.
            // Without this the freshly written session mounts showing ONLY its own
            // files, so files from earlier sessions become invisible on the volume
            // and unrestorable. This is the standard IMAPI2 multisession pattern
            // (set MultisessionInterfaces, then ImportFileSystem on non-blank
            // media). NOTE: hardware-untested — validated only by code review; the
            // simulated-burner path exercises the orchestration around it.
            if (options.Multisession)
            {
                try
                {
                    object? msInterfaces = format2Data.MultisessionInterfaces;
                    if (msInterfaces is not null)
                        fsi.MultisessionInterfaces = msInterfaces;

                    bool blank = IsMediaBlank(format2Data, false);

                    // Only import when there's an existing session to carry forward.
                    if (!blank && msInterfaces is not null)
                        fsi.ImportFileSystem();
                }
                catch (COMException)
                {
                    // Blank media or nothing to import — start a fresh image.
                }
            }

            // Named after the import, which could carry the earlier session's name in.
            fsi.VolumeName = options.VolumeName is { Length: > 0 } named ? named : "DISCBURN";

            // Add each file individually by its disc-relative path, reading its
            // bytes from an IStream over the source. AddFile creates any missing
            // intermediate directories. Unlike the old AddTree(stagingDir) call,
            // this lets sources live in different locations — a temp staging copy
            // for zipped/split files and the original (locked) file for burn-in-
            // place — so no single staging directory is required.
            dynamic root = fsi.Root;
            var addedStreams = new List<IStream>(items.Count);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                var stream = SHCreateStreamOnFileEx(
                    Win32LongPath(item.SourceAbsolutePath),
                    STGM_READ | STGM_SHARE_DENY_WRITE,
                    0, false, null);
                addedStreams.Add(stream);
                root.AddFile(item.DiscRelativePath, stream);
            }

            // Create the result image (IStream).
            ct.ThrowIfCancellationRequested();
            dynamic resultImage = fsi.CreateResultImage();
            dynamic imageStream = resultImage.ImageStream;
            long totalBytes = (long)(int)resultImage.TotalBlocks * (int)resultImage.BlockSize;

            // 5. Configure write speed (recorder already assigned above; -1 = max).
            try { format2Data.SetWriteSpeed(-1, false); }
            catch (COMException) { /* Device may not support speed control. */ }

            // 6. Hook up progress events via IConnectionPointContainer.
            IConnectionPoint? connectionPoint = null;
            int cookie = 0;
            BurnDataEventSink? eventSink = null;

            try
            {
                if (progress is not null)
                {
                    var container = (IConnectionPointContainer)format2Data;
                    var eventsGuid = Imapi2Guids.DDiscFormat2DataEvents;
                    container.FindConnectionPoint(ref eventsGuid, out connectionPoint!);

                    eventSink = new BurnDataEventSink(progress, stopwatch, totalBytes, ct);
                    connectionPoint.Advise(eventSink, out cookie);
                }

                // 7. Burn.
                ct.ThrowIfCancellationRequested();
                format2Data.Write((object)imageStream);
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xC0AA0002))
            {
                // E_IMAPI_REQUEST_CANCELLED — mapped from CancellationToken.
                ct.ThrowIfCancellationRequested();
                throw;
            }
            finally
            {
                // Unhook events.
                if (connectionPoint is not null && cookie != 0)
                {
                    try { connectionPoint.Unadvise(cookie); } catch { }
                }

                // Release the per-file source streams now that the burn has read
                // them (IMAPI reads them lazily while writing the image stream).
                foreach (var s in addedStreams)
                {
                    try { Marshal.ReleaseComObject(s); } catch { }
                }
            }

            // 8. Optional post-burn read-back verification, of a session already
            //    written: a cancel now is a read-back unfinished, not a burn undone
            //    (see IDiscBurner.BurnAsync).
            if (options.VerifyAfterBurn)
            {
                try
                {
                    VerifyBurnedDisc(recorder, items, totalBytes, stopwatch, progress, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw new ReadBackIncompleteException("The read-back after the burn was cancelled.", cancelled: true);
                }
            }

            // 9. Report final progress.
            stopwatch.Stop();
            progress?.Report(new BurnProgress
            {
                CurrentFile = "Complete",
                BytesWritten = totalBytes,
                TotalBytes = totalBytes,
                Percentage = 100.0,
                Elapsed = stopwatch.Elapsed,
                EstimatedRemaining = TimeSpan.Zero,
            });
        });
    }

    /// <summary>
    /// Read every file back off the freshly burned disc and confirm it matches
    /// the staging source (see <see cref="BurnVerifier"/>). The disc is ejected
    /// and reloaded first so Windows mounts the newly written filesystem instead
    /// of serving a stale (empty) view. Throws <see cref="BurnException"/> if the
    /// disc can't be remounted or any file fails to verify.
    /// </summary>
    private static void VerifyBurnedDisc(
        dynamic recorder,
        IReadOnlyList<BurnItem> items,
        long totalBytes,
        Stopwatch stopwatch,
        IProgress<BurnProgress>? progress,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        progress?.Report(new BurnProgress
        {
            CurrentFile = "Preparing to verify (reloading disc)...",
            BytesWritten = totalBytes,
            TotalBytes = totalBytes,
            Percentage = 100,
            Elapsed = stopwatch.Elapsed,
        });

        // Force a remount so the OS sees the just-written filesystem. Eject then
        // close the tray; slot/auto-loaders may ignore one or both — that's fine,
        // we fall back to polling whatever volume path the recorder reports.
        try { recorder.EjectMedia(); } catch { /* not all drives support eject */ }
        try { recorder.CloseTray(); } catch { /* slot loaders / open trays */ }

        // Wait for a readable volume mount (up to ~60s for the drive to spin up
        // and Windows to mount the new media).
        string? volumeRoot = null;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            volumeRoot = TryGetVolumePath(recorder);
            if (volumeRoot is not null && Directory.Exists(volumeRoot))
                break;
            Thread.Sleep(1000);
        }

        if (volumeRoot is null || !Directory.Exists(volumeRoot))
        {
            throw new ReadBackIncompleteException(
                "Post-burn verification could not read the disc back: the drive did not "
                + "remount the newly written media within the timeout. The burn itself "
                + "completed; re-insert the disc and run Verify Integrity to check it.", cancelled: false);
        }

        // Block on the async verifier — we're already on a dedicated STA thread.
        BurnVerifier
            .VerifyAsync(items, volumeRoot, totalBytes, stopwatch, progress, ct)
            .GetAwaiter()
            .GetResult();
    }

    // -------------------------------------------------------------------
    // Native interop for burn-in-place: open a read-only, deny-write IStream
    // directly over a source file so IMAPI can read it during the burn.
    // -------------------------------------------------------------------

    /// <summary>
    /// <paramref name="path"/> as Win32 takes it past MAX_PATH: <c>\\?\</c>-prefixed
    /// (<c>\\?\UNC\</c> for a share). <c>SHCreateStreamOnFileEx</c> refuses a long
    /// plain path in a process with .NET's default manifest, whatever the
    /// system's long-path setting; a staged copy's path, under the staging
    /// folder, can run long.
    /// </summary>
    internal static string Win32LongPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal))
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    private const uint STGM_READ = 0x00000000;
    private const uint STGM_SHARE_DENY_WRITE = 0x00000020;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern IStream SHCreateStreamOnFileEx(
        string pszFile,
        uint grfMode,
        uint dwAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool fCreate,
        IStream? pstmTemplate);

    /// <summary>
    /// Return the first mounted volume path (e.g. <c>"E:\"</c>) for the disc in
    /// <paramref name="recorder"/>, or <c>null</c> if none is reported.
    /// </summary>
    private static string? TryGetVolumePath(dynamic recorder)
    {
        try
        {
            var names = recorder.VolumePathNames;
            if (names is not null)
            {
                foreach (var name in (System.Collections.IEnumerable)names)
                {
                    string? s = name?.ToString();
                    if (!string.IsNullOrEmpty(s))
                        return s;
                }
            }
        }
        catch
        {
            // VolumePathNames can throw if no volume is mounted yet.
        }
        return null;
    }

    // -------------------------------------------------------------------
    // CanMultisessionAsync
    // -------------------------------------------------------------------

    public Task<string?> ReadDiscFileAsync(string recorderId, string discPath, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        // The mounted volume first, which is cheap; the file a caller reads (the
        // disc's identity) is in its first session, so a volume lagging a later
        // session still shows it. Without it there (a disc Windows has not
        // mounted, or mounted as it was before that session), IMAPI's import of
        // the disc's own file system, which reads the whole of it.
        return StaThread.RunAsync<string?>(() =>
        {
            dynamic recorder = new MsftDiscRecorder2();
            recorder.InitializeDiscRecorder(recorderId);
            if (TryGetVolumePath(recorder) is string volume)
            {
                try
                {
                    string path = Path.Combine(volume, discPath);
                    if (File.Exists(path))
                        return File.ReadAllText(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            return TryReadImported(recorder, discPath);
        });
    }

    /// <summary>
    /// The text of the small file at <paramref name="discPath"/> in the file
    /// system of the disc in <paramref name="recorder"/>'s drive, its sessions
    /// imported; null when there is none to import, no such file, or IMAPI will
    /// not say. Reads the whole file system: the fallback for a disc whose
    /// mounted volume lacks the file.
    /// </summary>
    private static string? TryReadImported(dynamic recorder, string discPath)
    {
        try
        {
            dynamic format2Data = new MsftDiscFormat2Data();
            if (!(bool)format2Data.IsRecorderSupported((object)recorder))
                return null;
            format2Data.Recorder = (object)recorder;
            if (IsMediaBlank(format2Data, false))
                return null;
            dynamic fsi = new MsftFileSystemImage();
            fsi.MultisessionInterfaces = format2Data.MultisessionInterfaces;
            fsi.ImportFileSystem();
            dynamic item = fsi.Root.Item[@"\" + discPath];
            var stream = (System.Runtime.InteropServices.ComTypes.IStream)item.Data;
            stream.Stat(out var stat, 1);
            if (stat.cbSize is <= 0 or > 64 * 1024)
                return null;
            var buffer = new byte[stat.cbSize];
            stream.Read(buffer, buffer.Length, IntPtr.Zero);
            return System.Text.Encoding.UTF8.GetString(buffer);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException
                                   or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    public Task<bool> CanMultisessionAsync(string recorderId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        return StaThread.RunAsync(() =>
        {
            dynamic recorder = new MsftDiscRecorder2();
            recorder.InitializeDiscRecorder(recorderId);

            dynamic format2Data = new MsftDiscFormat2Data();

            if (!(bool)format2Data.IsRecorderSupported((object)recorder))
                return false;

            format2Data.Recorder = (object)recorder;

            try
            {
                if (!(bool)format2Data.IsCurrentMediaSupported((object)recorder))
                    return false;

                // Check if there's free space and the media supports additional sessions.
                int freeSectors = (int)format2Data.FreeSectorsOnMedia;
                if (freeSectors <= 0)
                    return false;

                if (IsMediaBlank(format2Data, false))
                    return true; // Blank media can always start a multisession.

                // Non-blank media: check if the disc was left open for more sessions.
                // If NextWritableAddress is valid, multisession is possible.
                int nextWritable = (int)format2Data.NextWritableAddress;
                return nextWritable > 0;
            }
            catch (COMException)
            {
                return false;
            }
        });
    }

    // -------------------------------------------------------------------
    // Media type mapping
    // -------------------------------------------------------------------

    private static MediaType MapMediaType(ImapiMediaPhysicalType physicalType) => physicalType switch
    {
        ImapiMediaPhysicalType.CdRom or
        ImapiMediaPhysicalType.CdR or
        ImapiMediaPhysicalType.CdRw
            => MediaType.CD,

        ImapiMediaPhysicalType.DvdRom or
        ImapiMediaPhysicalType.DvdRam or
        ImapiMediaPhysicalType.DvdPlusR or
        ImapiMediaPhysicalType.DvdPlusRw or
        ImapiMediaPhysicalType.DvdPlusRDualLayer or
        ImapiMediaPhysicalType.DvdDashR or
        ImapiMediaPhysicalType.DvdDashRw or
        ImapiMediaPhysicalType.DvdDashRDualLayer or
        ImapiMediaPhysicalType.DvdPlusRwDualLayer or
        ImapiMediaPhysicalType.HdDvdRom or
        ImapiMediaPhysicalType.HdDvdR or
        ImapiMediaPhysicalType.HdDvdRam
            => MediaType.DVD,

        ImapiMediaPhysicalType.BdRom or
        ImapiMediaPhysicalType.BdR or
        ImapiMediaPhysicalType.BdRe
            => MediaType.BluRay,

        // Note: M-Disc is reported as standard BD-R or DVD+R by IMAPI2.
        // Detection requires checking the disc's media ID string, which
        // is not directly exposed. For now, M-Disc is reported as its
        // underlying media type.

        _ => MediaType.Unknown,
    };

    private static FsiFileSystems MapFsiFileSystems(FilesystemType type) => type switch
    {
        FilesystemType.ISO9660 => FsiFileSystems.ISO9660,
        FilesystemType.Joliet => FsiFileSystems.Joliet | FsiFileSystems.ISO9660,
        FilesystemType.UDF => FsiFileSystems.UDF,
        _ => FsiFileSystems.UDF,
    };

    // -------------------------------------------------------------------
    // Event sinks
    // -------------------------------------------------------------------

    /// <summary>
    /// Receives burn progress callbacks from IMAPI2 via the
    /// DDiscFormat2DataEvents connection point.
    /// </summary>
    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [Guid("4B115B81-6B1A-4E5C-B6DC-DAF9B4E5A7A3")]
    internal class BurnDataEventSink : DDiscFormat2DataEvents
    {
        private readonly IProgress<BurnProgress> _progress;
        private readonly Stopwatch _stopwatch;
        private readonly long _totalBytes;
        private readonly CancellationToken _ct;

        public BurnDataEventSink(
            IProgress<BurnProgress> progress,
            Stopwatch stopwatch,
            long totalBytes,
            CancellationToken ct)
        {
            _progress = progress;
            _stopwatch = stopwatch;
            _totalBytes = totalBytes;
            _ct = ct;
        }

        public void Update(object sender, object args)
        {
            // If cancellation was requested, cancel the write operation.
            // IMAPI2 checks for this via the event handler returning E_ABORT,
            // but we can also call CancelWrite on the sender.
            if (_ct.IsCancellationRequested)
            {
                try
                {
                    dynamic s = sender;
                    s.CancelWrite();
                }
                catch { }
                return;
            }

            try
            {
                dynamic p = args;
                int elapsedSeconds = (int)p.ElapsedTime;
                int remainingSeconds = (int)p.EstimatedRemainingTime;
                int sectorCount = (int)p.SectorCount;
                int lastWrittenLba = (int)p.LastWrittenLba;
                int startLba = (int)p.StartLba;

                int sectorsWritten = lastWrittenLba - startLba;
                long bytesWritten = (long)sectorsWritten * Imapi2Constants.SectorSize;
                double percentage = sectorCount > 0
                    ? (double)sectorsWritten / sectorCount * 100.0
                    : 0;

                _progress.Report(new BurnProgress
                {
                    CurrentFile = $"Sector {lastWrittenLba:N0}",
                    BytesWritten = bytesWritten,
                    TotalBytes = _totalBytes,
                    Percentage = Math.Min(percentage, 100.0),
                    Elapsed = _stopwatch.Elapsed,
                    EstimatedRemaining = remainingSeconds > 0
                        ? TimeSpan.FromSeconds(remainingSeconds)
                        : null,
                });
            }
            catch
            {
                // Don't let a progress reporting error kill the burn.
            }
        }
    }
}
