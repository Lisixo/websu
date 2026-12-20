using System.Text.RegularExpressions;
using OsuWasm.Core.Interop;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Manages startup OPFS/IndexedDB hydration into Emscripten VFS and coalesced async write-through persistence.
/// </summary>
public static partial class WasmPersistence
{
    private const string storage_prefix = "/wasm-storage/";
    private static readonly object syncLock = new();
    private static bool hydrated;
    private static readonly HashSet<string> persistedPaths = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^_.+_[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafeWriteTempPattern();

    public static bool IsVfsMounted { get; private set; }

    public static void HydrateToMemfs()
    {
        if (hydrated || !OperatingSystem.IsBrowser())
            return;

        hydrated = true;
        IsVfsMounted = FileSystemBridge.PersistIsVfsMounted();
        int count = FileSystemBridge.PersistGetHydratedCount();

        if (IsVfsMounted)
        {
            FileSystemBridge.PersistClearHydratedCache();
            return;
        }

        byte[]? scratch = null;

        for (int i = 0; i < count; i++)
        {
            string path = NormalizePath(FileSystemBridge.PersistGetHydratedPath(i));
            int size = FileSystemBridge.PersistGetHydratedSize(i);
            if (string.IsNullOrEmpty(path) || !ShouldPersist(path))
                continue;

            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            if (size <= 0)
            {
                File.WriteAllBytes(path, Array.Empty<byte>());
            }
            else
            {
                if (scratch == null || scratch.Length < size)
                    scratch = new byte[size];

                int copied = FileSystemBridge.PersistCopyHydratedBytes(i, scratch.AsSpan(0, size));
                using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                fs.Write(scratch, 0, Math.Clamp(copied, 0, size));
            }

            lock (syncLock)
                persistedPaths.Add(path);
        }

        FileSystemBridge.PersistClearHydratedCache();
    }

    public static bool ShouldPersist(string fullPath)
    {
        string norm = NormalizePath(fullPath);
        if (!norm.StartsWith(storage_prefix, StringComparison.Ordinal))
            return false;

        if (norm.Contains("/cache/", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith("/cache", StringComparison.OrdinalIgnoreCase))
            return false;

        if (norm.Contains("/logs/", StringComparison.OrdinalIgnoreCase) ||
            norm.EndsWith("/logs", StringComparison.OrdinalIgnoreCase))
            return false;

        string filename = Path.GetFileName(norm);
        if (string.IsNullOrEmpty(filename) || filename.Equals(".persist_probe", StringComparison.Ordinal))
            return false;

        if (filename.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            filename.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
            filename.EndsWith(".note", StringComparison.OrdinalIgnoreCase) ||
            filename.EndsWith(".management", StringComparison.OrdinalIgnoreCase))
            return false;

        if (SafeWriteTempPattern().IsMatch(filename))
            return false;

        return true;
    }

    public static void NotifyFileWritten(string fullPath)
    {
        if (!OperatingSystem.IsBrowser() || IsVfsMounted)
            return;

        string norm = NormalizePath(fullPath);
        if (!ShouldPersist(norm) || !File.Exists(norm))
            return;

        try
        {
            byte[] bytes = File.ReadAllBytes(norm);
            lock (syncLock)
                persistedPaths.Add(norm);
            WasmMainThread.Post(() => FileSystemBridge.PersistWriteFile(norm, bytes.AsSpan()));
        }
        catch
        {
        }
    }

    public static void NotifyFileMoved(string fullFrom, string fullTo)
    {
        if (!OperatingSystem.IsBrowser() || IsVfsMounted)
            return;

        string normFrom = NormalizePath(fullFrom);
        string normTo = NormalizePath(fullTo);

        bool removed;
        lock (syncLock)
            removed = persistedPaths.Remove(normFrom);

        if (removed && ShouldPersist(normFrom))
            WasmMainThread.Post(() => FileSystemBridge.PersistDeleteFile(normFrom));

        NotifyFileWritten(normTo);
    }

    public static void NotifyFileDeleted(string fullPath)
    {
        if (!OperatingSystem.IsBrowser() || IsVfsMounted)
            return;

        string norm = NormalizePath(fullPath);
        lock (syncLock)
            persistedPaths.Remove(norm);
        if (ShouldPersist(norm))
            WasmMainThread.Post(() => FileSystemBridge.PersistDeleteFile(norm));
    }

    public static void NotifyDirectoryDeleted(string fullPath)
    {
        if (!OperatingSystem.IsBrowser() || IsVfsMounted)
            return;

        string norm = NormalizePath(fullPath).TrimEnd('/');
        string prefix = norm + "/";
        lock (syncLock)
            persistedPaths.RemoveWhere(p => p == norm || p.StartsWith(prefix, StringComparison.Ordinal));

        if (ShouldPersist(prefix))
            WasmMainThread.Post(() => FileSystemBridge.PersistDeleteDirectory(norm));
    }

    public static void FlushNow()
    {
        if (!OperatingSystem.IsBrowser())
            return;

        if (WasmMainThread.IsMainThread)
        {
            WasmMainThread.DrainPending(maxActions: 4096);
            FileSystemBridge.PersistFlushNow();
        }
        else
        {
            WasmMainThread.Post(FileSystemBridge.PersistFlushNow);
        }
    }

    private static string NormalizePath(string path)
        => string.IsNullOrWhiteSpace(path) ? string.Empty : path.Replace('\\', '/');
}
