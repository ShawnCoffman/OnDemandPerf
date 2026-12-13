using System.Diagnostics;

namespace OnDemandPerf.Core;

public static class DiskBenchmark
{
    internal const int BlockBytes = 1024 * 1024;
    /// <summary>
    /// Up to 1 GiB of 1 MiB writes. Deliberately small: an 8 GiB trial filled the SLC cache of a QLC, DRAM-less NVMe drive, and
    /// back-to-back runs then measured 3,442, 74 and 1,635 MB/s sequential writes and lower reads, so a retest made the PC look
    /// slow. At 1 GiB fast drives finish in a fraction of a second (a burst figure), but the read results stay repeatable.
    /// </summary>
    internal const int SeqWriteMaxOperations = 1024;
    internal const int SeqWriteMilliseconds = 2000;
    internal const int SeqReadMilliseconds = 6000;
    internal const int RandomBlockBytes = 4096;
    internal const int RandomWriteMaxOperations = 16384;
    internal const int RandomWriteMilliseconds = 2000;
    internal const int ObservationWindowMilliseconds = 16000;
    internal const int BudgetSeconds = 22;
    internal const uint RandomWriteSeed = 0x12345678;
    /// <summary>Deliberately different from the write seed: reusing it made the first 16,384 reads hit just-written blocks.</summary>
    internal const uint RandomReadSeed = 0x9E3779B9;
    public static string Profile { get; } = ProfileHash.Compute("disk-qd1-v3", BlockBytes, SeqWriteMaxOperations, SeqWriteMilliseconds,
        SeqReadMilliseconds, RandomBlockBytes, RandomWriteMaxOperations, RandomWriteMilliseconds, ObservationWindowMilliseconds,
        RandomWriteSeed, RandomReadSeed);
    public static string DefaultDirectory => Path.Combine(ResultStore.DefaultDirectory, "TestData");
    /// <summary>Free space the test always leaves on the volume; the test file shrinks to respect it.</summary>
    internal const long ReserveFreeBytes = 512L * 1024 * 1024;
    /// <summary>Smallest useful test file: it must hold the 64 MiB random-write range.</summary>
    internal const long MinimumFileBytes = 64L * 1024 * 1024;
    /// <summary>Time kept back after the random-read window for its verification and the end of the stage.</summary>
    internal const int RandomReadReserveMilliseconds = 500;

    /// <param name="token">User cancellation only; time limits come from the budget and <paramref name="available"/>.</param>
    /// <param name="available">Time left in the run for this stage; the stage stops at this or its own budget, whichever is sooner.</param>
    public static DiskResult Run(string directory, CancellationToken token, Action<string> progress, TimeSpan? available = null, string? expectedVolume = null)
    {
        var result = new DiskResult { TargetDirectory = Path.GetFullPath(directory) };
        var total = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var limit = StageBudget.Limit(BudgetSeconds, available);
        budget.CancelAfter(limit);
        string? path = null;
        bool owned = false;
        try
        {
            var target = TestVolume.Resolve(result.TargetDirectory);
            var drive = target.Drive;
            if (expectedVolume is not null && !drive.Name.Equals(expectedVolume, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The test volume changed since inventory. Run the test again.");
            result.Volume = drive.Name; result.FileSystem = drive.DriveFormat; result.FreeBytesBefore = drive.AvailableFreeSpace;
            if (drive.DriveType != DriveType.Fixed) throw new NotSupportedException("Only local fixed volumes are supported.");
            const int block = BlockBytes;
            // Low free space is common on slow PCs, so test with a smaller file rather than skipping, and say so.
            result.FileLimitBytes = FileLimit(result.FreeBytesBefore);
            if (result.FileLimitBytes == 0)
            {
                result.Status = "Skipped";
                result.Notes.Add(FormattableString.Invariant($"Only {result.FreeBytesBefore / 1048576} MiB free on {drive.Name}; the disk test needs {(ReserveFreeBytes + MinimumFileBytes) / 1048576} MiB so it can always leave {ReserveFreeBytes / 1048576} MiB free."));
                return result;
            }
            if (result.FileLimitBytes < (long)SeqWriteMaxOperations * block)
            {
                result.ReducedForFreeSpace = true;
                result.Notes.Add($"Low free space: the test file was limited to {result.FileLimitBytes / 1048576} MiB instead of 1 GiB. Disk numbers are not comparable with full-size runs.");
            }
            // Results may be redirected, but default testing must stay on the Windows volume.
            if (Path.GetFullPath(directory).Equals(Path.GetFullPath(DefaultDirectory), StringComparison.OrdinalIgnoreCase) &&
                !drive.Name.Equals(Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
                throw new NotSupportedException("Default test folder is not on the Windows volume; specify /diskpath explicitly.");
            Directory.CreateDirectory(target.DirectoryPath);
            var actual = TestVolume.Resolve(result.TargetDirectory);
            if (!actual.DirectoryPath.TrimEnd('\\').Equals(target.DirectoryPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The test directory changed during setup.");
            path = Path.Combine(actual.DirectoryPath, "odp-" + Guid.NewGuid().ToString("N") + ".tmp");
            var pattern = new byte[block];
            uint state = 0x87654321;
            for (int i = 0; i < pattern.Length; i++) { state ^= state << 13; state ^= state >> 17; state ^= state << 5; pattern[i] = (byte)state; }
            using (var file = new DirectFile(path, pattern))
            {
                owned = true;
                result.LogicalSectorBytes = file.LogicalSectorBytes; result.PhysicalSectorBytes = file.PhysicalSectorBytes;
                progress($"Disk sequential write: creating at most {result.FileLimitBytes / 1048576} MiB of test data...");
                var write = Measure("SequentialWrite", block, (int)(result.FileLimitBytes / block), SeqWriteMilliseconds, i => i * block, true, file, budget.Token,
                    bytes => { result.TotalBytesWritten += bytes; result.FileBytes += bytes; });
                result.FileBytes = write.BytesProcessed;
                VerifySamples(file, pattern, result.FileBytes, budget.Token);
                result.Measurements.Add(write with { Verified = true });
                if (result.FileBytes < 32L * block) throw new IOException("Too little data created for a meaningful storage sample.");
                progress("Disk sequential read: bypassing Windows file-data cache...");
                var read = Measure("SequentialRead", block, 1_000_000, SeqReadMilliseconds, i => i * block % result.FileBytes, false, file, budget.Token,
                    firstPassOperations: result.FileBytes / block);
                if (read.FilePasses is > 1.5)
                    result.Notes.Add($"Sequential read covered the {result.FileBytes / 1048576} MiB test file {read.FilePasses:F1} times; the first full pass is the conservative figure.");
                VerifySamples(file, pattern, result.FileBytes, budget.Token);
                result.Measurements.Add(read with { Verified = true });
                var originalPattern = (byte[])pattern.Clone();
                uint randomState = RandomWriteSeed;
                long lastRandomOffset = 0;
                long RandomOffset(long _) { randomState ^= randomState << 13; randomState ^= randomState >> 17; randomState ^= randomState << 5; lastRandomOffset = (randomState % (result.FileBytes / 4096)) * 4096; return lastRandomOffset; }
                progress("Disk random write: 4 KiB, queue depth 1, at most 64 MiB...");
                // Change the initial contents rather than repeatedly writing the existing bytes.
                for (int i = 0; i < pattern.Length; i++) pattern[i] ^= 0xFF;
                file.SetPattern(pattern);
                randomState = RandomWriteSeed;
                var randomWrite = Measure("RandomWrite", RandomBlockBytes, RandomWriteMaxOperations, RandomWriteMilliseconds, RandomOffset, true, file, budget.Token,
                    bytes => result.TotalBytesWritten += bytes);
                var modifiedOffsets = new HashSet<long>();
                // Replay every modified block outside timing and verify the persisted data.
                randomState = RandomWriteSeed;
                for (long i = 0; i < randomWrite.Operations; i++)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    long offset = RandomOffset(i);
                    modifiedOffsets.Add(offset);
                    file.Transfer(offset, 4096, false);
                    if (!file.Matches(pattern, (int)(offset % block), 4096)) throw new InvalidDataException("Random write verification failed.");
                }
                result.Measurements.Add(randomWrite with { Verified = true });
                // Fill the remainder of the 16-second disk observation window with useful read samples, ending early enough
                // to finish inside the stage's time limit when the run is short of time. The limit still bounds slow I/O.
                int windowEndMs = Math.Min(ObservationWindowMilliseconds, (int)limit.TotalMilliseconds - RandomReadReserveMilliseconds);
                int remainingReadMs = Math.Max(1000, windowEndMs - (int)total.ElapsedMilliseconds);
                progress($"Disk random read: 4 KiB, queue depth 1, {remainingReadMs / 1000d:F1}-second observation...");
                randomState = RandomReadSeed;
                var randomRead = Measure("RandomRead", RandomBlockBytes, 1_000_000, remainingReadMs, RandomOffset, false, file, budget.Token);
                byte[] expected = modifiedOffsets.Contains(lastRandomOffset) ? pattern : originalPattern;
                if (!file.Matches(expected, (int)(lastRandomOffset % block), 4096)) throw new InvalidDataException("Random read sample verification failed.");
                result.Measurements.Add(randomRead with { Verified = true });
                if (result.Measurements.Any(m => m.Status != "Success")) result.Status = "Partial";
            }
        }
        catch (NotSupportedException ex) { result.Status = "Unsupported"; result.Notes.Add(ex.Message); }
        catch (OperationCanceledException) { result.Status = token.IsCancellationRequested ? "Cancelled" : "TimedOut"; result.Notes.Add("Disk stage cancelled or reached its time limit; completed measurements retained."); }
        catch (Exception ex) { result.Status = "Failed"; result.Notes.Add(ex.Message); }
        finally
        {
            // Delete-on-close is the primary cleanup, including termination. Never delete a pre-existing file.
            try { if (owned && path is not null && File.Exists(path)) File.Delete(path); result.CleanupSucceeded = path is null || !File.Exists(path); }
            catch (Exception ex) { result.CleanupSucceeded = false; result.Status = "Failed"; result.Notes.Add("Cleanup: " + ex.Message); }
            result.DurationSeconds = total.Elapsed.TotalSeconds;
        }
        return result;
    }

    /// <summary>Largest test file for this much free space, always leaving <see cref="ReserveFreeBytes"/>; 0 when too small to test.</summary>
    internal static long FileLimit(long freeBytes)
    {
        long limit = Math.Min((long)SeqWriteMaxOperations * BlockBytes, (freeBytes - ReserveFreeBytes) / BlockBytes * BlockBytes);
        return limit < MinimumFileBytes ? 0 : limit;
    }

    private static DiskMeasurement Measure(string operation, int block, int maxOperations, int milliseconds,
        Func<long, long> offset, bool write, DirectFile file, CancellationToken token, Action<int>? completed = null,
        long firstPassOperations = 0)
    {
        var latencies = new List<double>(Math.Min(maxOperations, 32768));
        var timer = Stopwatch.StartNew();
        double firstPassSeconds = 0;
        for (int i = 0; i < maxOperations && timer.ElapsedMilliseconds < milliseconds; i++)
        {
            token.ThrowIfCancellationRequested();
            long location = offset(i);
            long start = Stopwatch.GetTimestamp();
            file.Transfer(location, block, write, write && block == 4096 ? (int)(location % (1024 * 1024)) : 0);
            latencies.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            completed?.Invoke(block);
            if (firstPassOperations > 0 && firstPassSeconds == 0 && latencies.Count == firstPassOperations)
                firstPassSeconds = timer.Elapsed.TotalSeconds;
        }
        timer.Stop();
        if (latencies.Count == 0) throw new IOException("No disk operations completed.");
        long bytes = (long)latencies.Count * block;
        double mean = latencies.Average();
        latencies.Sort();
        return new(operation, latencies.Count < 8 ? "InsufficientSample" : "Success", block, latencies.Count, bytes,
            timer.Elapsed.TotalSeconds, bytes / timer.Elapsed.TotalSeconds / 1_000_000,
            latencies.Count / timer.Elapsed.TotalSeconds, mean, latencies[(int)Math.Ceiling(latencies.Count * .95) - 1],
            false, latencies.Count == maxOperations ? (write ? "ByteCap" : "SampleCap") : "TimeBudget")
        {
            FirstPassMBps = firstPassSeconds > 0 ? firstPassOperations * (double)block / firstPassSeconds / 1_000_000 : null,
            FilePasses = firstPassOperations > 0 ? (double)latencies.Count / firstPassOperations : null
        };
    }
    private static void VerifySamples(DirectFile file, byte[] pattern, long length, CancellationToken token)
    {
        foreach (long offset in new[] { 0L, Math.Max(0, length / pattern.Length / 2 * pattern.Length), length - pattern.Length }.Distinct())
        {
            token.ThrowIfCancellationRequested();
            file.Transfer(offset, pattern.Length, false);
            if (!file.Matches(pattern, 0, pattern.Length)) throw new InvalidDataException("Sequential data sample verification failed.");
        }
    }
}

