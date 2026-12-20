using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OsuWasm.Core.Interop;

internal static partial class FileSystemBridge
{
  private const string JSPATH = "bridge/filesystem.js";
  [SupportedOSPlatform("browser")]
  private static partial class Imports
  {
    [JSImport("persistGetHydratedCount", JSPATH)]
    internal static partial int PersistGetHydratedCount();

    [JSImport("persistGetHydratedPath", JSPATH)]
    internal static partial string PersistGetHydratedPath(int index);

    [JSImport("persistGetHydratedSize", JSPATH)]
    internal static partial int PersistGetHydratedSize(int index);

    [JSImport("persistCopyHydratedBytes", JSPATH)]
    internal static partial int PersistCopyHydratedBytes(int index, [JSMarshalAs<JSType.MemoryView>] Span<byte> dstBytes);

    [JSImport("persistClearHydratedCache", JSPATH)]
    internal static partial void PersistClearHydratedCache();

    [JSImport("persistWriteFile", JSPATH)]
    internal static partial void PersistWriteFile(string fullPath, [JSMarshalAs<JSType.MemoryView>] Span<byte> dataBytes);

    [JSImport("persistDeleteFile", JSPATH)]
    internal static partial void PersistDeleteFile(string fullPath);

    [JSImport("persistDeleteDirectory", JSPATH)]
    internal static partial void PersistDeleteDirectory(string fullPath);

    [JSImport("persistIsVfsMounted", JSPATH)]
    internal static partial bool PersistIsVfsMounted();

    [JSImport("persistFlushNow", JSPATH)]
    internal static partial void PersistFlushNow();
  }

  public static int PersistGetHydratedCount()
      => OperatingSystem.IsBrowser() ? Imports.PersistGetHydratedCount() : 0;

  public static string PersistGetHydratedPath(int index)
      => OperatingSystem.IsBrowser() ? Imports.PersistGetHydratedPath(index) : string.Empty;

  public static int PersistGetHydratedSize(int index)
      => OperatingSystem.IsBrowser() ? Imports.PersistGetHydratedSize(index) : 0;

  public static int PersistCopyHydratedBytes(int index, Span<byte> dstBytes)
      => OperatingSystem.IsBrowser() ? Imports.PersistCopyHydratedBytes(index, dstBytes) : 0;

  public static void PersistClearHydratedCache()
  {
      if (OperatingSystem.IsBrowser()) Imports.PersistClearHydratedCache();
  }

  public static void PersistWriteFile(string fullPath, Span<byte> dataBytes)
  {
      if (OperatingSystem.IsBrowser()) Imports.PersistWriteFile(fullPath, dataBytes);
  }

  public static void PersistDeleteFile(string fullPath)
  {
      if (OperatingSystem.IsBrowser()) Imports.PersistDeleteFile(fullPath);
  }

  public static void PersistDeleteDirectory(string fullPath)
  {
      if (OperatingSystem.IsBrowser()) Imports.PersistDeleteDirectory(fullPath);
  }

  public static bool PersistIsVfsMounted()
      => OperatingSystem.IsBrowser() && Imports.PersistIsVfsMounted();

  public static void PersistFlushNow()
  {
      if (OperatingSystem.IsBrowser()) Imports.PersistFlushNow();
  }
}