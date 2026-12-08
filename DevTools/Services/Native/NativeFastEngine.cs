using System.Collections;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using DevTools.Infrastructure;
using DevTools.Services.FolderSizes;

namespace DevTools.Services.Native;

[StructLayout(LayoutKind.Sequential)]
internal struct NativeFastDeleteResult
{
    public ulong FilesDeleted;
    public ulong DirsDeleted;
    public ulong BytesFreed;
    public ulong Skipped;
    public uint RootRemoved;
    public uint LastError;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeFastMeasureResult
{
    public ulong TotalBytes;
    public ulong TotalFiles;
    public ulong TotalDirs;
    public ulong ContentHash;
    public uint Incomplete;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeWalkTreeStruct
{
    public uint FolderCount;
    public uint IncompleteCount;
    public ulong TotalBytes;
    public ulong TotalFiles;
    public ulong TreeHash;
    public IntPtr Parents;
    public IntPtr TotalBytesNodes;
    public IntPtr FileCountNodes;
    public IntPtr DirMtimeNodes;
    public IntPtr DirHashNodes;
    public IntPtr IncompleteFlags;
    public IntPtr NameOffsets;
    public IntPtr NameBlob;
    public uint NameBlobLen;
}

public readonly record struct FastDeleteOutcome(
    long FilesDeleted,
    long DirsDeleted,
    long BytesFreed,
    long Skipped,
    bool RootRemoved,
    int LastError,
    bool UsedNative,
    TimeSpan Elapsed);

public readonly record struct FastMeasureOutcome(
    long TotalBytes,
    long TotalFiles,
    long TotalDirs,
    ulong ContentHash,
    bool Incomplete,
    bool UsedNative,
    TimeSpan Elapsed);

public sealed record NativeWalkOutcome(
    FolderTree Tree,
    ulong TreeHash,
    long[] DirMtimes,
    ulong[] DirHashes);

/// <summary>
/// Bridge to the optional Rust native library (<c>devtools_native.dll</c>) for parallel Windows
/// directory scanning and fast POSIX-semantics deletion. Falls back cleanly when the DLL is absent.
/// </summary>
public static class NativeFastEngine
{
    private const string DllName = "devtools_native.dll";
    private const uint ExpectedApiVersion = 3;
    private static readonly Lazy<bool> Available = new(ProbeNativeLibrary);

    public static bool IsAvailable => OperatingSystem.IsWindows() && Available.Value;

    private static bool ProbeNativeLibrary()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, DllName);
            if (!File.Exists(candidate) && !NativeLibrary.TryLoad(DllName, out _))
            {
                return false;
            }

            var version = dt_api_version();
            if (version == ExpectedApiVersion)
            {
                AppLog.Info($"Native Rust engine loaded ({DllName}, API v{version}).");
                return true;
            }

            AppLog.Info($"Native Rust engine version mismatch: got v{version}, expected v{ExpectedApiVersion}.");
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Info($"Native Rust engine unavailable ({ex.Message}); using managed fallback.");
            return false;
        }
    }

    public static unsafe FastDeleteOutcome? TryDeleteNative(
        string path,
        bool keepRoot = false,
        int workerCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var clock = Stopwatch.StartNew();
        var cancelFlag = new byte[1];
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref cancelFlag[0], 1));
        try
        {
            fixed (char* pathPtr = path)
            {
                var raw = dt_fast_delete_path(
                    (ushort*)pathPtr,
                    (uint)path.Length,
                    keepRoot ? 1u : 0u,
                    (uint)Math.Max(0, workerCount),
                    (byte*)cancelHandle.AddrOfPinnedObject());
                clock.Stop();
                return new FastDeleteOutcome(
                    (long)raw.FilesDeleted,
                    (long)raw.DirsDeleted,
                    (long)raw.BytesFreed,
                    (long)raw.Skipped,
                    raw.RootRemoved != 0,
                    (int)raw.LastError,
                    UsedNative: true,
                    clock.Elapsed);
            }
        }
        finally
        {
            cancelHandle.Free();
        }
    }

    public static unsafe FastDeleteOutcome[]? TryDeletePathsBatchNative(
        IReadOnlyList<string> paths,
        bool keepRoot = false,
        Action<int, FastDeleteOutcome>? onItemCompleted = null,
        int workerCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || paths.Count == 0)
        {
            return null;
        }

        var count = paths.Count;
        var offsets = new uint[count + 1];
        var totalChars = 0;
        for (var i = 0; i < count; i++)
        {
            offsets[i] = (uint)totalChars;
            totalChars += paths[i]?.Length ?? 0;
        }
        offsets[count] = (uint)totalChars;

        var concat = new char[Math.Max(1, totalChars)];
        var cursor = 0;
        for (var i = 0; i < count; i++)
        {
            var p = paths[i];
            if (!string.IsNullOrEmpty(p))
            {
                p.CopyTo(0, concat, cursor, p.Length);
                cursor += p.Length;
            }
        }

        var clock = Stopwatch.StartNew();
        var rawResults = new NativeFastDeleteResult[count];
        var cancelFlag = new byte[1];
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref cancelFlag[0], 1));

        BatchDeleteProgressDelegate? cbDelegate = null;
        IntPtr cbPtr = IntPtr.Zero;
        if (onItemCompleted is not null)
        {
            cbDelegate = (index, resultPtr, _) =>
            {
                try
                {
                    if (resultPtr is not null)
                    {
                        var r = *resultPtr;
                        var itemOutcome = new FastDeleteOutcome(
                            (long)r.FilesDeleted,
                            (long)r.DirsDeleted,
                            (long)r.BytesFreed,
                            (long)r.Skipped,
                            r.RootRemoved != 0,
                            (int)r.LastError,
                            UsedNative: true,
                            clock.Elapsed);
                        onItemCompleted((int)index, itemOutcome);
                    }
                }
                catch
                {
                }
            };
            cbPtr = Marshal.GetFunctionPointerForDelegate(cbDelegate);
        }

        try
        {
            fixed (char* concatPtr = concat)
            fixed (uint* offsetsPtr = offsets)
            fixed (NativeFastDeleteResult* resultsPtr = rawResults)
            {
                dt_fast_delete_paths_batch(
                    (ushort*)concatPtr,
                    (uint)totalChars,
                    offsetsPtr,
                    (uint)count,
                    keepRoot ? 1u : 0u,
                    (uint)Math.Max(0, workerCount),
                    (byte*)cancelHandle.AddrOfPinnedObject(),
                    resultsPtr,
                    cbPtr,
                    IntPtr.Zero);
            }

            GC.KeepAlive(cbDelegate);
            clock.Stop();

            var outcomes = new FastDeleteOutcome[count];
            for (var i = 0; i < count; i++)
            {
                var r = rawResults[i];
                outcomes[i] = new FastDeleteOutcome(
                    (long)r.FilesDeleted,
                    (long)r.DirsDeleted,
                    (long)r.BytesFreed,
                    (long)r.Skipped,
                    r.RootRemoved != 0,
                    (int)r.LastError,
                    UsedNative: true,
                    clock.Elapsed);
            }

            return outcomes;
        }
        finally
        {
            cancelHandle.Free();
        }
    }

    public static unsafe FastMeasureOutcome? TryMeasureDirectoryNative(
        string path,
        int workerCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var clock = Stopwatch.StartNew();
        var cancelFlag = new byte[1];
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref cancelFlag[0], 1));
        try
        {
            fixed (char* pathPtr = path)
            {
                var raw = dt_fast_measure_dir(
                    (ushort*)pathPtr,
                    (uint)path.Length,
                    (uint)Math.Max(0, workerCount),
                    (byte*)cancelHandle.AddrOfPinnedObject());
                clock.Stop();
                cancellationToken.ThrowIfCancellationRequested();
                return new FastMeasureOutcome(
                    (long)raw.TotalBytes,
                    (long)raw.TotalFiles,
                    (long)raw.TotalDirs,
                    raw.ContentHash,
                    raw.Incomplete != 0,
                    UsedNative: true,
                    clock.Elapsed);
            }
        }
        finally
        {
            cancelHandle.Free();
        }
    }

    public static unsafe NativeWalkOutcome? TryWalkTreeNative(
        string rootPath,
        int workerCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        var fullRoot = Path.GetFullPath(rootPath);
        var driveRoot = FolderTree.NormalizeRoot(fullRoot);
        var clock = Stopwatch.StartNew();

        var cancelFlag = new byte[1];
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref cancelFlag[0], 1));
        IntPtr treePtr = IntPtr.Zero;
        try
        {
            fixed (char* pathPtr = fullRoot)
            {
                treePtr = dt_fast_walk_tree(
                    (ushort*)pathPtr,
                    (uint)fullRoot.Length,
                    (uint)Math.Max(0, workerCount),
                    (byte*)cancelHandle.AddrOfPinnedObject());
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (treePtr == IntPtr.Zero)
            {
                return null;
            }

            var native = Marshal.PtrToStructure<NativeWalkTreeStruct>(treePtr);
            var nativeCount = (int)native.FolderCount;
            if (nativeCount <= 0)
            {
                return null;
            }

            var nativeParents = new int[nativeCount];
            var nativeTotals = new long[nativeCount];
            var nativeFiles = new long[nativeCount];
            var nativeMtimes = new long[nativeCount];
            var nativeHashes = new ulong[nativeCount];
            var nativeIncomplete = new byte[nativeCount];
            var nativeOffsets = new int[nativeCount + 1];
            var nativeBlob = native.NameBlobLen > 0 ? new byte[native.NameBlobLen] : [];

            Marshal.Copy(native.Parents, nativeParents, 0, nativeCount);
            Marshal.Copy(native.TotalBytesNodes, nativeTotals, 0, nativeCount);
            Marshal.Copy(native.FileCountNodes, nativeFiles, 0, nativeCount);
            Marshal.Copy(native.DirMtimeNodes, nativeMtimes, 0, nativeCount);
            if (native.DirHashNodes != IntPtr.Zero)
            {
                var tmp = new long[nativeCount];
                Marshal.Copy(native.DirHashNodes, tmp, 0, nativeCount);
                Buffer.BlockCopy(tmp, 0, nativeHashes, 0, nativeCount * sizeof(ulong));
            }
            Marshal.Copy(native.IncompleteFlags, nativeIncomplete, 0, nativeCount);
            Marshal.Copy(native.NameOffsets, nativeOffsets, 0, nativeCount + 1);
            if (nativeBlob.Length > 0)
            {
                Marshal.Copy(native.NameBlob, nativeBlob, 0, nativeBlob.Length);
            }

            // Build ancestor prefix chain if fullRoot is a subfolder under driveRoot.
            var trimmedRoot = Path.TrimEndingDirectorySeparator(fullRoot);
            var trimmedDrive = Path.TrimEndingDirectorySeparator(driveRoot);
            string[] prefixParts = [];
            if (!string.Equals(trimmedRoot, trimmedDrive, StringComparison.OrdinalIgnoreCase) &&
                trimmedRoot.Length > trimmedDrive.Length)
            {
                var relative = trimmedRoot[trimmedDrive.Length..].Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                prefixParts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            }

            var prefixLen = prefixParts.Length;
            var totalCount = prefixLen + nativeCount;
            var parents = new int[totalCount];
            var names = new string[totalCount];
            var totals = new long[totalCount];
            var files = new long[totalCount];
            var mtimes = new long[totalCount];
            var hashes = new ulong[totalCount];
            BitArray? incompleteBits = native.IncompleteCount > 0 ? new BitArray(totalCount) : null;

            names[0] = string.Empty;
            parents[0] = 0;

            if (prefixLen > 0)
            {
                var subtreeBytes = nativeTotals[0];
                var subtreeFiles = nativeFiles[0];
                totals[0] = subtreeBytes;
                files[0] = subtreeFiles;
                if (incompleteBits is not null && nativeIncomplete[0] != 0)
                {
                    incompleteBits[0] = true;
                }

                for (var p = 0; p < prefixLen; p++)
                {
                    var nodeIdx = p + 1;
                    parents[nodeIdx] = p;
                    names[nodeIdx] = prefixParts[p];
                    totals[nodeIdx] = subtreeBytes;
                    files[nodeIdx] = subtreeFiles;
                    if (incompleteBits is not null && nativeIncomplete[0] != 0)
                    {
                        incompleteBits[nodeIdx] = true;
                    }
                }

                // Node `prefixLen` IS native node 0 (the scanned folder itself).
                mtimes[prefixLen] = nativeMtimes[0];
                hashes[prefixLen] = nativeHashes[0];

                for (var i = 1; i < nativeCount; i++)
                {
                    var dst = prefixLen + i;
                    parents[dst] = prefixLen + nativeParents[i];
                    names[dst] = DecodeName(nativeBlob, nativeOffsets[i], nativeOffsets[i + 1]);
                    totals[dst] = nativeTotals[i];
                    files[dst] = nativeFiles[i];
                    mtimes[dst] = nativeMtimes[i];
                    hashes[dst] = nativeHashes[i];
                    if (incompleteBits is not null && nativeIncomplete[i] != 0)
                    {
                        incompleteBits[dst] = true;
                    }
                }
            }
            else
            {
                Array.Copy(nativeParents, parents, nativeCount);
                Array.Copy(nativeTotals, totals, nativeCount);
                Array.Copy(nativeFiles, files, nativeCount);
                Array.Copy(nativeMtimes, mtimes, nativeCount);
                Array.Copy(nativeHashes, hashes, nativeCount);
                for (var i = 1; i < nativeCount; i++)
                {
                    names[i] = DecodeName(nativeBlob, nativeOffsets[i], nativeOffsets[i + 1]);
                }

                if (incompleteBits is not null)
                {
                    for (var i = 0; i < nativeCount; i++)
                    {
                        if (nativeIncomplete[i] != 0)
                        {
                            incompleteBits[i] = true;
                        }
                    }
                }
            }

            clock.Stop();
            var tree = new FolderTree(
                driveRoot,
                parents,
                names,
                totals,
                files,
                "Rust fast walk",
                clock.Elapsed,
                incompleteSubtrees: incompleteBits,
                incompleteDirectoryCount: (int)native.IncompleteCount);

            return new NativeWalkOutcome(tree, native.TreeHash, mtimes, hashes);
        }
        finally
        {
            if (treePtr != IntPtr.Zero)
            {
                dt_free_walk_tree(treePtr);
            }
            cancelHandle.Free();
        }
    }

    private static string DecodeName(byte[] blob, int start, int end)
    {
        if (end <= start || start < 0 || end > blob.Length)
        {
            return string.Empty;
        }

        return Encoding.UTF8.GetString(blob, start, end - start);
    }

    public static unsafe IReadOnlyList<NativeDiscoveredRepo>? TryDiscoverWorktreesNative(
        string rootPath,
        int workerCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(rootPath))
        {
            return null;
        }

        var cancelFlag = new byte[1];
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref cancelFlag[0], 1));
        IntPtr bufPtr = IntPtr.Zero;
        try
        {
            fixed (char* pathPtr = rootPath)
            {
                bufPtr = dt_fast_discover_worktrees(
                    (ushort*)pathPtr,
                    (uint)rootPath.Length,
                    (uint)Math.Max(0, workerCount),
                    (byte*)cancelHandle.AddrOfPinnedObject());
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (bufPtr == IntPtr.Zero)
            {
                return null;
            }

            var data = ReadNativeByteBuffer(bufPtr);
            return ParseDiscoveredRepos(data);
        }
        finally
        {
            if (bufPtr != IntPtr.Zero)
            {
                dt_free_byte_buffer(bufPtr);
            }
            cancelHandle.Free();
        }
    }

    public static unsafe NativeRepoRefs? TryReadRepoRefsNative(string repoPath)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(repoPath))
        {
            return null;
        }

        IntPtr bufPtr = IntPtr.Zero;
        try
        {
            fixed (char* pathPtr = repoPath)
            {
                bufPtr = dt_fast_read_repo_refs((ushort*)pathPtr, (uint)repoPath.Length);
            }

            if (bufPtr == IntPtr.Zero)
            {
                return null;
            }

            var data = ReadNativeByteBuffer(bufPtr);
            return ParseRepoRefs(data);
        }
        finally
        {
            if (bufPtr != IntPtr.Zero)
            {
                dt_free_byte_buffer(bufPtr);
            }
        }
    }

    public static unsafe FastBatchMeasureOutcome[]? TryMeasureDirectoriesBatchNative(
        IReadOnlyList<string> paths,
        Action<int, long>? onItemCompleted = null,
        int workerCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || paths.Count == 0)
        {
            return null;
        }

        var count = paths.Count;
        var offsets = new uint[count + 1];
        var totalChars = 0;
        for (var i = 0; i < count; i++)
        {
            offsets[i] = (uint)totalChars;
            totalChars += paths[i]?.Length ?? 0;
        }
        offsets[count] = (uint)totalChars;

        var concat = new char[Math.Max(1, totalChars)];
        var cursor = 0;
        for (var i = 0; i < count; i++)
        {
            var p = paths[i];
            if (!string.IsNullOrEmpty(p))
            {
                p.CopyTo(0, concat, cursor, p.Length);
                cursor += p.Length;
            }
        }

        var rawResults = new NativeFastBatchMeasureItem[count];
        var cancelFlag = new byte[1];
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref cancelFlag[0], 1));

        BatchMeasureProgressDelegate? cbDelegate = null;
        IntPtr cbPtr = IntPtr.Zero;
        if (onItemCompleted is not null)
        {
            cbDelegate = (index, bytes, _) =>
            {
                try
                {
                    onItemCompleted((int)index, (long)bytes);
                }
                catch
                {
                }
            };
            cbPtr = Marshal.GetFunctionPointerForDelegate(cbDelegate);
        }

        try
        {
            fixed (char* concatPtr = concat)
            fixed (uint* offsetsPtr = offsets)
            fixed (NativeFastBatchMeasureItem* resultsPtr = rawResults)
            {
                dt_fast_measure_dirs_batch(
                    (ushort*)concatPtr,
                    (uint)totalChars,
                    offsetsPtr,
                    (uint)count,
                    (uint)Math.Max(0, workerCount),
                    (byte*)cancelHandle.AddrOfPinnedObject(),
                    resultsPtr,
                    cbPtr,
                    IntPtr.Zero);
            }

            GC.KeepAlive(cbDelegate);
            cancellationToken.ThrowIfCancellationRequested();

            var outcomes = new FastBatchMeasureOutcome[count];
            for (var i = 0; i < count; i++)
            {
                outcomes[i] = new FastBatchMeasureOutcome(
                    (long)rawResults[i].TotalBytes,
                    (long)rawResults[i].TotalFiles,
                    (long)rawResults[i].TotalDirs,
                    rawResults[i].ContentHash,
                    rawResults[i].Incomplete != 0);
            }
            return outcomes;
        }
        finally
        {
            cancelHandle.Free();
        }
    }

    public static unsafe NativeWorktreeScanOutcome[]? TryScanWorktreesBatchNative(
        IReadOnlyList<NativeWorktreeScanSpec> specs,
        Action<int, long, int, bool>? onItemCompleted = null,
        int workerCount = 0,
        CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || specs.Count == 0)
        {
            return null;
        }

        var specBytes = EncodeScanSpecs(specs);
        var count = specs.Count;
        var rawResults = new NativeFastWorktreeScanResult[count];
        var cancelFlag = new byte[1];
        var cancelHandle = GCHandle.Alloc(cancelFlag, GCHandleType.Pinned);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref cancelFlag[0], 1));

        WorktreeScanProgressDelegate? cbDelegate = null;
        IntPtr cbPtr = IntPtr.Zero;
        if (onItemCompleted is not null)
        {
            cbDelegate = (index, bytes, dirtyCount, resolved, _) =>
            {
                try
                {
                    onItemCompleted((int)index, (long)bytes, dirtyCount, resolved != 0);
                }
                catch
                {
                }
            };
            cbPtr = Marshal.GetFunctionPointerForDelegate(cbDelegate);
        }

        try
        {
            fixed (byte* specPtr = specBytes)
            fixed (NativeFastWorktreeScanResult* resultsPtr = rawResults)
            {
                dt_fast_scan_worktrees_batch(
                    specPtr,
                    (uint)specBytes.Length,
                    (uint)count,
                    (uint)Math.Max(0, workerCount),
                    (byte*)cancelHandle.AddrOfPinnedObject(),
                    resultsPtr,
                    cbPtr,
                    IntPtr.Zero);
            }

            GC.KeepAlive(cbDelegate);
            cancellationToken.ThrowIfCancellationRequested();

            var outcomes = new NativeWorktreeScanOutcome[count];
            for (var i = 0; i < count; i++)
            {
                outcomes[i] = new NativeWorktreeScanOutcome(
                    (long)rawResults[i].TotalBytes,
                    (long)rawResults[i].TotalFiles,
                    (long)rawResults[i].TotalDirs,
                    rawResults[i].Incomplete != 0,
                    rawResults[i].DirtyCount,
                    rawResults[i].StatusResolved != 0,
                    rawResults[i].FallbackReason);
            }
            return outcomes;
        }
        finally
        {
            cancelHandle.Free();
        }
    }

    private static byte[] ReadNativeByteBuffer(IntPtr bufPtr)
    {
        var header = Marshal.PtrToStructure<NativeByteBufferStruct>(bufPtr);
        if (header.Data == IntPtr.Zero || header.Len == 0)
        {
            return [];
        }

        var bytes = new byte[header.Len];
        Marshal.Copy(header.Data, bytes, 0, (int)header.Len);
        return bytes;
    }

    private static byte[] EncodeScanSpecs(IReadOnlyList<NativeWorktreeScanSpec> specs)
    {
        using var ms = new MemoryStream(specs.Count * 256);
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write((uint)specs.Count);
        foreach (var s in specs)
        {
            WriteUtf8Str(writer, s.WorktreePath);
            WriteUtf8Str(writer, s.RepoGitDir);
            WriteUtf8Str(writer, s.IndexPath);
            WriteUtf8Str(writer, s.HeadTreeSha);
            uint flags = 0;
            if (s.MeasureSize) flags |= 1u << 0;
            if (s.CheckStatus) flags |= 1u << 1;
            if (s.AutoCrlf) flags |= 1u << 2;
            writer.Write(flags);
        }
        writer.Flush();
        return ms.ToArray();
    }

    private static void WriteUtf8Str(BinaryWriter writer, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            writer.Write(0u);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadUtf8Str(BinaryReader reader)
    {
        var len = reader.ReadUInt32();
        if (len == 0)
        {
            return string.Empty;
        }

        var bytes = reader.ReadBytes((int)len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static List<NativeDiscoveredRepo> ParseDiscoveredRepos(byte[] data)
    {
        if (data.Length < 4)
        {
            return [];
        }

        using var ms = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(ms, Encoding.UTF8);
        var repoCount = reader.ReadUInt32();
        var repos = new List<NativeDiscoveredRepo>((int)repoCount);
        for (var r = 0; r < repoCount; r++)
        {
            var repoPath = ReadUtf8Str(reader);
            var repoName = ReadUtf8Str(reader);
            var baseRef = ReadUtf8Str(reader);
            var baseTipSha = ReadUtf8Str(reader);
            var remoteOriginUrl = ReadUtf8Str(reader);
            var autoCrlf = reader.ReadByte() != 0;
            var needsGitFallback = reader.ReadByte() != 0;

            var originBranchCount = reader.ReadUInt32();
            var originBranches = new HashSet<string>((int)originBranchCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < originBranchCount; i++)
            {
                originBranches.Add(ReadUtf8Str(reader));
            }

            var refShaCount = reader.ReadUInt32();
            var allRefShas = new HashSet<string>((int)refShaCount, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < refShaCount; i++)
            {
                allRefShas.Add(ReadUtf8Str(reader));
            }

            var wtCount = reader.ReadUInt32();
            var worktrees = new List<NativeDiscoveredWorktree>((int)wtCount);
            for (var i = 0; i < wtCount; i++)
            {
                var adminName = ReadUtf8Str(reader);
                var adminDir = ReadUtf8Str(reader);
                var path = ReadUtf8Str(reader);
                var headSha = ReadUtf8Str(reader);
                var branch = ReadUtf8Str(reader);
                var isDetached = reader.ReadByte() != 0;
                var isLocked = reader.ReadByte() != 0;
                var isMissing = reader.ReadByte() != 0;
                var remoteBranchExists = reader.ReadByte() != 0;
                worktrees.Add(new NativeDiscoveredWorktree(
                    adminName,
                    adminDir,
                    path,
                    headSha,
                    branch,
                    isDetached,
                    isLocked,
                    isMissing,
                    remoteBranchExists));
            }

            repos.Add(new NativeDiscoveredRepo(
                repoPath,
                repoName,
                baseRef,
                baseTipSha,
                remoteOriginUrl,
                autoCrlf,
                needsGitFallback,
                originBranches,
                allRefShas,
                worktrees));
        }

        return repos;
    }

    private static NativeRepoRefs? ParseRepoRefs(byte[] data)
    {
        if (data.Length < 4)
        {
            return null;
        }

        using var ms = new MemoryStream(data, writable: false);
        using var reader = new BinaryReader(ms, Encoding.UTF8);
        var baseRef = ReadUtf8Str(reader);
        var baseTipSha = ReadUtf8Str(reader);
        var remoteOriginUrl = ReadUtf8Str(reader);
        var autoCrlf = reader.ReadByte() != 0;
        var needsGitFallback = reader.ReadByte() != 0;

        var originBranchCount = reader.ReadUInt32();
        var originBranches = new HashSet<string>((int)originBranchCount, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < originBranchCount; i++)
        {
            originBranches.Add(ReadUtf8Str(reader));
        }

        var refShaCount = reader.ReadUInt32();
        var allRefShas = new HashSet<string>((int)refShaCount, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < refShaCount; i++)
        {
            allRefShas.Add(ReadUtf8Str(reader));
        }

        return new NativeRepoRefs(baseRef, baseTipSha, remoteOriginUrl, autoCrlf, needsGitFallback, originBranches, allRefShas);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate void BatchDeleteProgressDelegate(uint index, NativeFastDeleteResult* result, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void BatchMeasureProgressDelegate(uint index, ulong totalBytes, IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void WorktreeScanProgressDelegate(uint index, ulong totalBytes, int dirtyCount, uint statusResolved, IntPtr userData);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint dt_api_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe NativeFastDeleteResult dt_fast_delete_path(
        ushort* pathPtr,
        uint pathLen,
        uint keepRoot,
        uint workerCount,
        byte* cancelPtr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void dt_fast_delete_paths_batch(
        ushort* pathsUtf16,
        uint totalU16Len,
        uint* pathOffsets,
        uint count,
        uint keepRoot,
        uint workerCount,
        byte* cancelPtr,
        NativeFastDeleteResult* resultsOut,
        IntPtr progressCb,
        IntPtr userData);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe IntPtr dt_fast_walk_tree(
        ushort* pathPtr,
        uint pathLen,
        uint workerCount,
        byte* cancelPtr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void dt_free_walk_tree(IntPtr treePtr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe NativeFastMeasureResult dt_fast_measure_dir(
        ushort* pathPtr,
        uint pathLen,
        uint workerCount,
        byte* cancelPtr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern void dt_free_byte_buffer(IntPtr ptr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe IntPtr dt_fast_discover_worktrees(
        ushort* rootPtr,
        uint rootLen,
        uint workerCount,
        byte* cancelPtr);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe IntPtr dt_fast_read_repo_refs(
        ushort* repoPtr,
        uint repoLen);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void dt_fast_measure_dirs_batch(
        ushort* pathsUtf16,
        uint totalU16Len,
        uint* pathOffsets,
        uint count,
        uint workerCount,
        byte* cancelPtr,
        NativeFastBatchMeasureItem* resultsOut,
        IntPtr progressCb,
        IntPtr userData);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void dt_fast_scan_worktrees_batch(
        byte* specPtr,
        uint specLen,
        uint count,
        uint workerCount,
        byte* cancelPtr,
        NativeFastWorktreeScanResult* resultsOut,
        IntPtr progressCb,
        IntPtr userData);
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeByteBufferStruct
{
    public IntPtr Data;
    public uint Len;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeFastBatchMeasureItem
{
    public ulong TotalBytes;
    public ulong TotalFiles;
    public ulong TotalDirs;
    public ulong ContentHash;
    public uint Incomplete;
    public uint Pad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeFastWorktreeScanResult
{
    public ulong TotalBytes;
    public ulong TotalFiles;
    public ulong TotalDirs;
    public uint Incomplete;
    public int DirtyCount;
    public uint StatusResolved;
    public uint FallbackReason;
}

public readonly record struct FastBatchMeasureOutcome(
    long TotalBytes,
    long TotalFiles,
    long TotalDirs,
    ulong ContentHash,
    bool Incomplete);

public sealed record NativeDiscoveredWorktree(
    string AdminName,
    string AdminDir,
    string Path,
    string HeadSha,
    string Branch,
    bool IsDetached,
    bool IsLocked,
    bool IsMissing,
    bool RemoteBranchExists);

public sealed record NativeDiscoveredRepo(
    string RepoPath,
    string RepoName,
    string BaseRef,
    string BaseTipSha,
    string RemoteOriginUrl,
    bool AutoCrlf,
    bool NeedsGitFallback,
    HashSet<string> OriginBranches,
    HashSet<string> AllRefShas,
    IReadOnlyList<NativeDiscoveredWorktree> Worktrees);

public sealed record NativeRepoRefs(
    string BaseRef,
    string BaseTipSha,
    string RemoteOriginUrl,
    bool AutoCrlf,
    bool NeedsGitFallback,
    HashSet<string> OriginBranches,
    HashSet<string> AllRefShas);

public sealed record NativeWorktreeScanSpec(
    string WorktreePath,
    string RepoGitDir,
    string IndexPath,
    string HeadTreeSha,
    bool MeasureSize,
    bool CheckStatus,
    bool AutoCrlf);

public readonly record struct NativeWorktreeScanOutcome(
    long TotalBytes,
    long TotalFiles,
    long TotalDirs,
    bool Incomplete,
    int DirtyCount,
    bool StatusResolved,
    uint FallbackReason);
