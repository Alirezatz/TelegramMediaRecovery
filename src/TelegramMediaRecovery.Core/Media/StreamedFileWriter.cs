using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using TelegramMediaRecovery.Core.Cache;

namespace TelegramMediaRecovery.Core.Media;

/// <summary>Writes verified ranges with at most one source value in memory, then hashes the actual output.</summary>
public static class StreamedFileWriter
{
    /// <summary>Rechecks a plan and publishes a new file only after all its winning fragments verify.</summary>
    /// <exception cref="InvalidDataException">There are no verified ranges, or a required fragment changed.</exception>
    public static string Write(StreamedFilePlan plan, string destination, CancellationToken cancellationToken = default, bool computeHash = true) =>
        Write(plan, destination, out _, cancellationToken, computeHash);

    internal static string Write(StreamedFilePlan plan, string destination, out CacheValueSource? firstSource,
        CancellationToken cancellationToken, bool computeHash)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.CachedBytes == 0) { throw new InvalidDataException("No verified stream bytes are available."); }
        var target = Path.GetFullPath(destination);
        if (File.Exists(target)) { throw new IOException($"The file '{target}' already exists."); }
        var directory = Path.GetDirectoryName(target) ?? throw new IOException($"Expected a file path: {target}");

        using var staging = new StagedFile(Path.Combine(directory, "stream"));
        string digest;
        using (var stream = staging.Create(computeHash ? FileAccess.ReadWrite : FileAccess.Write))
        {
            if (plan.HasGaps) { TryEnableSparse(stream); }
            firstSource = CopyTo(plan, stream, cancellationToken);
            digest = computeHash ? ContentDigest.Compute(stream, cancellationToken) : string.Empty;
        }
        staging.Publish(target, cancellationToken);
        return digest;
    }

    internal static StreamedWriteResult Recover(IEnumerable<CacheEntry> entries, Func<CacheEntry, CacheValueLease?> open,
        Func<FileStream> createOutput, long minimumSize, bool skipPartialFiles, bool computeHash, CancellationToken cancellationToken,
        Func<StreamedFilePlan, bool>? acceptPlan = null, long maximumSize = long.MaxValue, long minimumExpectedSize = 0,
        CacheEntry? priorRawTail = null)
    {
        FileStream? stream = null;
        long highestWritten = 0;
        var sparseRequested = false;
        var canStage = maximumSize > 0;
        try
        {
            var plan = StreamedFilePlanner.BuildVerifiedPlan(entries, open, canStage ? new(WriteRange, ReadRange) : null,
                    cancellationToken, priorRawTail, Math.Max(minimumSize, minimumExpectedSize))
                .WithPriorExtent(minimumSize, minimumExpectedSize);
            cancellationToken.ThrowIfCancellationRequested();
            var accepted = acceptPlan?.Invoke(plan) ?? true;
            if (!accepted || stream is null || skipPartialFiles && (plan.HasGaps || plan.InspectionLimited) || plan.FileSize > maximumSize)
            {
                return new StreamedWriteResult(plan, string.Empty);
            }
            PrepareGap(stream, plan.FileSize);
            stream.SetLength(plan.FileSize);
            return new StreamedWriteResult(plan, computeHash ? ContentDigest.Compute(stream, cancellationToken) : string.Empty);
        }
        finally { stream?.Dispose(); }

        bool WriteRange(StreamedPart part, ReadOnlyMemory<byte> bytes)
        {
            if (part.End > maximumSize) { return false; }
            stream ??= createOutput();
            PrepareGap(stream, part.Offset);
            stream.Position = part.Offset;
            stream.Write(bytes.Span);
            highestWritten = Math.Max(highestWritten, part.End);
            return true;
        }

        bool ReadRange(long offset, Span<byte> bytes) => TryReadWritten(stream, offset, bytes);

        void PrepareGap(FileStream output, long offset)
        {
            if (offset <= highestWritten || sparseRequested) { return; }
            sparseRequested = true;
            TryEnableSparse(output);
        }
    }

    private static CacheValueSource? CopyTo(StreamedFilePlan plan, Stream output, CancellationToken token)
    {
        CacheValueSource? firstSource = null;
        output.SetLength(plan.FileSize);
        foreach (var group in plan.Ranges.GroupBy(p => p.Fragment))
        {
            token.ThrowIfCancellationRequested();
            using var value = group.Key.Open();
            firstSource ??= value.SourceOf(group.Key.Entry);
            foreach (var part in group)
            {
                token.ThrowIfCancellationRequested();
                output.Position = part.Offset;
                output.Write(value.Memory.Span.Slice(part.ValueOffset, part.Length));
            }
        }
        return firstSource;
    }

    // The planner only calls this for verified, normalized ranges that it has already written.
    internal static bool TryReadWritten(Stream? stream, long offset, Span<byte> bytes)
    {
        if (stream is null) { return false; }
        stream.Position = offset;
        return stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) == bytes.Length;
    }

    private static void TryEnableSparse(FileStream stream)
    {
        // Unix creates holes on a seek or truncate. Windows requires FSCTL_SET_SPARSE before
        // stretching the file. Volumes without sparse support can still store the recovered bytes.
        if (OperatingSystem.IsWindows())
        {
            const uint setSparse = 0x000900C4;
            _ = DeviceIoControl(stream.SafeFileHandle, setSparse, 0, 0, 0, 0, out _, 0);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, nint input, uint inputSize,
        nint output, uint outputSize, out uint bytesReturned, nint overlapped);
}

internal sealed record StreamedWriteResult(StreamedFilePlan Plan, string Sha256);
