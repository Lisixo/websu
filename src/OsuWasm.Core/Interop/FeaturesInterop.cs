using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;

namespace OsuWasm.Core.Interop;

internal static partial class FeatureBridge
{
  private const string JSPATH = "bridge/features.js";
  [SupportedOSPlatform("browser")]
  private static partial class Imports
  {
    [JSImport("openUrl", JSPATH)]
    internal static partial bool OpenUrl(string url);

    [JSImport("clipboardWriteText", JSPATH)]
    internal static partial bool ClipboardWriteText(string text);

    [JSImport("clipboardWriteImagePng", JSPATH)]
    internal static partial bool ClipboardWriteImagePng([JSMarshalAs<JSType.MemoryView>] Span<byte> pngBytes);

    [JSImport("getSatelliteAssetUrls", JSPATH)]
    internal static partial string GetSatelliteAssetUrls(string culturesCsv);

    [JSImport("fetchAssetBytes", JSPATH)]
    internal static partial Task<int> FetchAssetBytesAsync(string url);

    [JSImport("takeFetchedAssetBytes", JSPATH)]
    internal static partial int TakeFetchedAssetBytes(string url, [JSMarshalAs<JSType.MemoryView>] Span<byte> dstBytes);

    [JSImport("reloadApp", JSPATH)]
    internal static partial void ReloadApp(bool clearRendererQueryParam);

    [JSImport("downloadFile", JSPATH)]
    internal static partial bool DownloadFile(string filename, [JSMarshalAs<JSType.MemoryView>] Span<byte> dataBytes);

    [JSImport("pickLocalFiles", JSPATH)]
    internal static partial Task<int> PickLocalFilesAsync();

    [JSImport("getPickedFileName", JSPATH)]
    internal static partial string GetPickedFileName(int index);

    [JSImport("getPickedFileSize", JSPATH)]
    internal static partial int GetPickedFileSize(int index);

    [JSImport("copyPickedFileBytes", JSPATH)]
    internal static partial int CopyPickedFileBytes(int index, [JSMarshalAs<JSType.MemoryView>] Span<byte> dstBytes);

    [JSImport("clearPickedFiles", JSPATH)]
    internal static partial void ClearPickedFiles();

    [JSImport("toggleFullscreen", JSPATH)]
    internal static partial bool ToggleFullscreen();

    [JSImport("isFullscreen", JSPATH)]
    internal static partial bool IsFullscreen();
  }

  public static bool OpenUrl(string url)
    => OperatingSystem.IsBrowser() && Imports.OpenUrl(url);

  public static bool ClipboardWriteText(string text)
    => OperatingSystem.IsBrowser() && Imports.ClipboardWriteText(text);

  public static bool ClipboardWriteImagePng(Span<byte> pngBytes)
    => OperatingSystem.IsBrowser() && pngBytes.Length > 0 && Imports.ClipboardWriteImagePng(pngBytes);

  public static string GetSatelliteAssetUrls(string culturesCsv)
    => OperatingSystem.IsBrowser() && !string.IsNullOrWhiteSpace(culturesCsv)
      ? Imports.GetSatelliteAssetUrls(culturesCsv)
      : string.Empty;

  public static Task<int> FetchAssetBytesAsync(string url)
    => OperatingSystem.IsBrowser() && !string.IsNullOrWhiteSpace(url)
      ? Imports.FetchAssetBytesAsync(url)
      : Task.FromResult(0);

  public static int TakeFetchedAssetBytes(string url, Span<byte> dstBytes)
    => OperatingSystem.IsBrowser() && !string.IsNullOrWhiteSpace(url) && dstBytes.Length > 0
      ? Imports.TakeFetchedAssetBytes(url, dstBytes)
      : 0;

  public static void ReloadApp(bool clearRendererQueryParam = false)
  {
    if (OperatingSystem.IsBrowser())
      Imports.ReloadApp(clearRendererQueryParam);
  }

  public static bool DownloadFile(string filename, Span<byte> dataBytes)
    => OperatingSystem.IsBrowser()
      && !string.IsNullOrWhiteSpace(filename)
      && Imports.DownloadFile(filename, dataBytes);

  public static Task<int> PickLocalFilesAsync()
    => OperatingSystem.IsBrowser()
      ? Imports.PickLocalFilesAsync()
      : Task.FromResult(0);

  public static string GetPickedFileName(int index)
    => OperatingSystem.IsBrowser() ? Imports.GetPickedFileName(index) : string.Empty;

  public static int GetPickedFileSize(int index)
    => OperatingSystem.IsBrowser() ? Imports.GetPickedFileSize(index) : 0;

  public static int CopyPickedFileBytes(int index, Span<byte> dstBytes)
    => OperatingSystem.IsBrowser() && dstBytes.Length > 0
      ? Imports.CopyPickedFileBytes(index, dstBytes)
      : 0;

  public static void ClearPickedFiles()
  {
    if (OperatingSystem.IsBrowser())
      Imports.ClearPickedFiles();
  }

  public static bool ToggleFullscreen()
    => OperatingSystem.IsBrowser() && Imports.ToggleFullscreen();

  public static bool IsFullscreen()
    => OperatingSystem.IsBrowser() && Imports.IsFullscreen();
}