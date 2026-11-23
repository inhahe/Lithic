using LithicBackup.Core.Interfaces;

namespace LithicBackup.Services;

/// <summary>
/// First-fit-decreasing bin packer: sorts files largest-first, places
/// each in the first disc that has room. Typically achieves 90%+ utilization.
/// </summary>
public class BinPacker : IBinPacker
{
    public IReadOnlyList<DiscAllocation> Pack(IReadOnlyList<ScannedFile> files, long discCapacity)
    {
        return Pack(files, new[] { discCapacity });
    }

    public IReadOnlyList<DiscAllocation> Pack(IReadOnlyList<ScannedFile> files, IReadOnlyList<long> discCapacities)
    {
        if (discCapacities.Count == 0)
            throw new ArgumentException("At least one disc capacity is required.", nameof(discCapacities));

        foreach (var cap in discCapacities)
        {
            if (cap <= 0)
                throw new ArgumentOutOfRangeException(nameof(discCapacities), "All disc capacities must be positive.");
        }

        // Sort largest first
        var sorted = files.OrderByDescending(f => f.SizeBytes).ToList();

        // Working bins track their running usage as files are added, so first-fit
        // sees each bin's REMAINING space. (DiscAllocation.FreeBytes is init-only
        // and cannot be decremented in place, so packing state is kept here and the
        // immutable allocations are built at the end.)
        var bins = new List<Bin>();

        foreach (var file in sorted)
        {
            // Find the first disc that still has room for this file.
            Bin? target = null;
            foreach (var bin in bins)
            {
                if (bin.Free >= file.SizeBytes)
                {
                    target = bin;
                    break;
                }
            }

            // Open discs in turn until one holds the file: a small first disc (what
            // an open disc has free) is no place for a file a fresh one holds
            // whole. A file bigger than every capacity takes a disc of the last.
            while (target is null)
            {
                int discIndex = bins.Count;
                long capacity = discIndex < discCapacities.Count
                    ? discCapacities[discIndex]
                    : discCapacities[^1];
                var bin = new Bin { Capacity = capacity };
                bins.Add(bin);
                if (capacity >= file.SizeBytes || discIndex >= discCapacities.Count - 1)
                    target = bin;
            }

            target.Files.Add(file);
            target.Used += file.SizeBytes;
        }

        // A disc holding only empty files (they fit anywhere, so the small first
        // disc every other file skipped takes them) is no disc to burn: they join
        // the next disc holding anything.
        for (int i = 0; i < bins.Count - 1; i++)
        {
            if (bins[i].Used > 0 || bins[i].Files.Count == 0)
                continue;
            var next = bins.Skip(i + 1).FirstOrDefault(b => b.Used > 0);
            if (next is null)
                break;
            next.Files.AddRange(bins[i].Files);
            bins[i].Files.Clear();
        }

        return bins.Where(b => b.Files.Count > 0).Select((b, i) => new DiscAllocation
        {
            CapacityIndex = Math.Min(bins.IndexOf(b), discCapacities.Count - 1),
            DiscSequence = i + 1,
            Files = b.Files,
            TotalBytes = b.Used,
            FreeBytes = b.Capacity - b.Used,
        }).ToList();
    }

    /// <summary>Mutable packing state for one disc while allocating files.</summary>
    private sealed class Bin
    {
        public List<ScannedFile> Files { get; } = [];
        public long Capacity { get; init; }
        public long Used { get; set; }
        public long Free => Capacity - Used;
    }
}
