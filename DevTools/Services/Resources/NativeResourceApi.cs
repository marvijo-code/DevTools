using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DevTools.Services.Resources;

/// <summary>Machine-wide counters captured in a single pass.</summary>
internal readonly record struct SystemCounters(
    long IdleTicks,
    long KernelTicks,
    long UserTicks,
    long PhysicalTotalBytes,
    long PhysicalAvailableBytes,
    long CommitTotalBytes,
    long CommitLimitBytes,
    int ProcessCount,
    int ThreadCount,
    int HandleCount);

/// <summary>Raw per-process counters as reported by the kernel in one snapshot.</summary>
internal readonly record struct RawProcessCounters(
    int ProcessId,
    int ParentProcessId,
    string ImageName,
    DateTimeOffset StartTime,
    long CpuTicks,
    long WorkingSetBytes,
    long CommitBytes,
    long ReadBytes,
    long WriteBytes,
    long OtherBytes,
    int ThreadCount,
    int HandleCount,
    long HardFaultCount);

/// <summary>
/// Thin P/Invoke layer for the resource monitor. All of it is deliberately allocation-light and
/// syscall-light: the monitor samples once a second, so it must never become the thing it is measuring.
/// Per-process data comes from a single <c>NtQuerySystemInformation</c> call rather than opening a handle
/// per process, which would cost hundreds of syscalls per tick and fail on protected processes.
/// </summary>
internal static class NativeResourceApi
{
    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    // Field offsets inside SYSTEM_PROCESS_INFORMATION (x64). Parsed by offset rather than declared as a
    // struct so a layout mistake shows up as obviously wrong data instead of memory corruption.
    private const int OffsetNextEntry = 0x00;
    private const int OffsetThreadCount = 0x04;
    private const int OffsetHardFaultCount = 0x10;
    private const int OffsetCreateTime = 0x20;
    private const int OffsetUserTime = 0x28;
    private const int OffsetKernelTime = 0x30;
    private const int OffsetImageNameLength = 0x38;
    private const int OffsetImageNameBuffer = 0x40;
    private const int OffsetProcessId = 0x50;
    private const int OffsetParentProcessId = 0x58;
    private const int OffsetHandleCount = 0x60;
    private const int OffsetWorkingSetSize = 0x90;
    private const int OffsetPagefileUsage = 0xB8;
    private const int OffsetReadTransferCount = 0xE8;
    private const int OffsetWriteTransferCount = 0xF0;
    private const int OffsetOtherTransferCount = 0xF8;
    private const int MinimumEntrySize = 0x100;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long lpIdleTime, out long lpKernelTime, out long lpUserTime);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        IntPtr systemInformation,
        int systemInformationLength,
        out int returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalCommit;
        public ulong AvailableCommit;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong Reserved;
    }

    internal static long? ReadMemoryHeadroom()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return null;
        }

        // The available commit value also respects any limit on this process.
        var available = Math.Min(status.AvailablePhysical, Math.Min(status.AvailableCommit, status.AvailableVirtual));
        return (long)Math.Min(available, (ulong)long.MaxValue);
    }

    internal static long? ReadCommitHeadroom()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return null;
        }

        // Commit/virtual headroom allows large short-lived in-memory tables (e.g. NTFS MFT) even when
        // Windows keeps free physical RAM low via Standby cache on a 16 GB laptop.
        var available = Math.Min(status.AvailableCommit, status.AvailableVirtual);
        return (long)Math.Min(available, (ulong)long.MaxValue);
    }

    /// <summary>
    /// Reads machine-wide CPU time, physical memory and commit charge.
    /// Physical/commit values come from GlobalMemoryStatusEx, which reports the same totals as
    /// psapi GetPerformanceInfo (verified field-for-field) in ~0 ms instead of ~7 ms per call.
    /// Process/thread/handle counts are intentionally left zero: callers that need them sum the
    /// per-process snapshot they already fetched (ResourceMonitor), avoiding a second kernel sweep.
    /// </summary>
    internal static SystemCounters ReadSystemCounters()
    {
        if (!GetSystemTimes(out var idleTicks, out var kernelTicks, out var userTicks))
        {
            idleTicks = 0;
            kernelTicks = 0;
            userTicks = 0;
        }

        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
        {
            return new SystemCounters(idleTicks, kernelTicks, userTicks, 0, 0, 0, 0, 0, 0, 0);
        }

        // TotalCommit is the commit limit and AvailableCommit the uncommitted headroom, so the
        // committed charge is their difference (GetPerformanceInfo's CommitTotal).
        var commitTotal = status.TotalCommit >= status.AvailableCommit
            ? status.TotalCommit - status.AvailableCommit
            : 0;

        return new SystemCounters(
            idleTicks,
            kernelTicks,
            userTicks,
            (long)Math.Min(status.TotalPhysical, (ulong)long.MaxValue),
            (long)Math.Min(status.AvailablePhysical, (ulong)long.MaxValue),
            (long)Math.Min(commitTotal, (ulong)long.MaxValue),
            (long)Math.Min(status.TotalCommit, (ulong)long.MaxValue),
            0,
            0,
            0);
    }

    /// <summary>
    /// Snapshots every process in one kernel call. Returns an empty list if the query fails, which the
    /// caller treats as "skip this tick" rather than as zeroed usage.
    /// </summary>
    internal static IReadOnlyList<RawProcessCounters> ReadProcessCounters()
    {
        var bufferSize = 1024 * 1024;

        for (var attempt = 0; attempt < 6; attempt++)
        {
            // Query straight into a pinned pooled array and parse it in place. The previous
            // AllocHGlobal + Marshal.Copy round-trip cost ~4 ms per call on top of the ~14 ms
            // kernel query, which matters on the once-per-second sampler tick.
            var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            var pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);

            try
            {
                var status = NtQuerySystemInformation(
                    SystemProcessInformation,
                    pin.AddrOfPinnedObject(),
                    bufferSize,
                    out var returnLength);

                if (status == StatusInfoLengthMismatch)
                {
                    // The process list grew between sizing and reading; retry with headroom.
                    bufferSize = Math.Max(returnLength, bufferSize * 2) + (256 * 1024);
                    continue;
                }

                if (status < 0)
                {
                    return [];
                }

                var length = returnLength > 0 ? Math.Min(returnLength, bufferSize) : bufferSize;
                return ParseProcessCounters(buffer.AsSpan(0, length));
            }
            finally
            {
                pin.Free();
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        return [];
    }

    private static List<RawProcessCounters> ParseProcessCounters(ReadOnlySpan<byte> span)
    {
        var results = new List<RawProcessCounters>(512);
        var offset = 0;

        while (offset >= 0 && offset + MinimumEntrySize <= span.Length)
        {
            var entry = span.Slice(offset);
            var nextEntryOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(OffsetNextEntry, 4));

            var processId = (int)BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetProcessId, 8));
            var parentProcessId = (int)BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetParentProcessId, 8));
            var userTime = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetUserTime, 8));
            var kernelTime = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetKernelTime, 8));
            var workingSet = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetWorkingSetSize, 8));
            var commit = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetPagefileUsage, 8));
            var readBytes = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetReadTransferCount, 8));
            var writeBytes = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetWriteTransferCount, 8));
            var otherBytes = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetOtherTransferCount, 8));
            var threadCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(OffsetThreadCount, 4));
            var handleCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(OffsetHandleCount, 4));
            // Hard faults (not the total page-fault count) are the ones that hit the disk, which is
            // the signal that matters when commit charge has outgrown physical RAM.
            var hardFaults = BinaryPrimitives.ReadUInt32LittleEndian(entry.Slice(OffsetHardFaultCount, 4));

            var imageName = ReadImageName(entry);
            var createTime = BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetCreateTime, 8));

            results.Add(new RawProcessCounters(
                processId,
                parentProcessId,
                imageName,
                ToStartTime(createTime),
                kernelTime + userTime,
                workingSet,
                commit,
                readBytes,
                writeBytes,
                otherBytes,
                threadCount,
                handleCount,
                hardFaults));

            if (nextEntryOffset <= 0)
            {
                break;
            }

            offset += nextEntryOffset;
        }

        return results;
    }

    /// <summary>
    /// Converts a FILETIME create time to local time. The System and Idle processes report zero, and a
    /// value outside the representable range would throw, so both fall back to <see cref="DateTimeOffset.MinValue"/>.
    /// </summary>
    private static DateTimeOffset ToStartTime(long fileTime)
    {
        if (fileTime <= 0)
        {
            return DateTimeOffset.MinValue;
        }

        try
        {
            return DateTimeOffset.FromFileTime(fileTime).ToLocalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static string ReadImageName(ReadOnlySpan<byte> entry)
    {
        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(entry.Slice(OffsetImageNameLength, 2));
        var namePointer = (IntPtr)BinaryPrimitives.ReadInt64LittleEndian(entry.Slice(OffsetImageNameBuffer, 8));

        if (namePointer == IntPtr.Zero || nameLength == 0 || nameLength > 1024)
        {
            // The idle process and a few protected processes report no image name.
            return string.Empty;
        }

        try
        {
            return Marshal.PtrToStringUni(namePointer, nameLength / 2) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }
}
