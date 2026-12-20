using osu.Framework.Platform;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Emscripten MEMFS-backed osu.Framework Storage with async OPFS/IndexedDB write-through persistence.
/// Inherits NativeStorage so non-virtual Storage.CreateFileSafely (FileStream + Move)
/// operates on the exact same virtual filesystem and automatically triggers OPFS persistence.
/// </summary>
public sealed class WasmStorage : NativeStorage
{
    public WasmStorage(string path, GameHost? host = null)
        : base(EnsureDirectory(path), host)
    {
    }

    private static string EnsureDirectory(string path)
    {
        string normalized = string.IsNullOrWhiteSpace(path) ? "/wasm-storage" : path.Replace('\\', '/');
        Directory.CreateDirectory(normalized);
        return normalized;
    }

    public override void Move(string from, string to)
    {
        string fullFrom = GetFullPath(from);
        string fullTo = GetFullPath(to);
        base.Move(from, to);
        WasmPersistence.NotifyFileMoved(fullFrom, fullTo);
    }

    public override void Delete(string path)
    {
        string full = GetFullPath(path);
        base.Delete(path);
        WasmPersistence.NotifyFileDeleted(full);
    }

    public override void DeleteDirectory(string path)
    {
        string full = GetFullPath(path);
        base.DeleteDirectory(path);
        WasmPersistence.NotifyDirectoryDeleted(full);
    }

    public override Stream GetStream(string path, FileAccess access = FileAccess.Read, FileMode mode = FileMode.OpenOrCreate)
    {
        var inner = base.GetStream(path, access, mode);
        if (inner == null || access == FileAccess.Read || WasmPersistence.IsVfsMounted)
            return inner!;

        string full = GetFullPath(path);
        return new WriteThroughStream(inner, full);
    }

    public override IEnumerable<string> GetDirectories(string path)
    {
        string full = GetFullPath(path);
        return Directory.Exists(full) ? base.GetDirectories(path) : Array.Empty<string>();
    }

    public override IEnumerable<string> GetFiles(string path, string pattern = "*")
    {
        string full = GetFullPath(path);
        return Directory.Exists(full) ? base.GetFiles(path, pattern) : Array.Empty<string>();
    }

    public override bool OpenFileExternally(string filename) => false;

    public override bool PresentFileExternally(string filename) => false;

    private sealed class WriteThroughStream : Stream
    {
        private readonly Stream inner;
        private readonly string fullPath;
        private bool disposed;

        public WriteThroughStream(Stream inner, string fullPath)
        {
            this.inner = inner;
            this.fullPath = fullPath;
        }

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

        protected override void Dispose(bool disposing)
        {
            if (disposed)
                return;

            disposed = true;
            if (disposing)
            {
                inner.Dispose();
                WasmPersistence.NotifyFileWritten(fullPath);
            }
            base.Dispose(disposing);
        }
    }
}
