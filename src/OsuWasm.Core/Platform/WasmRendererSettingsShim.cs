using osu.Framework.Configuration;
using osu.Framework.Extensions;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Localisation;

namespace OsuWasm.Core.Platform;

/// <summary>
/// Provides browser-specific renderer options, display labels, and framework.ini parsing
/// for osu.Game's Graphics -> Renderer settings dropdown.
/// </summary>
public static class WasmRendererSettingsShim
{
    public static bool IsWebGPUSupported { get; set; } = true;

    public static void SetRendererDropdownItems(Dropdown<RendererType> dropdown, IEnumerable<RendererType> _)
    {
        var items = new List<RendererType>
        {
            RendererType.Automatic,
            RendererType.OpenGL,
        };

        if (IsWebGPUSupported || dropdown.Current?.Value == RendererType.Vulkan)
            items.Add(RendererType.Vulkan);

        dropdown.Items = items;
    }

    public static LocalisableString GetRendererItemText(Dropdown<RendererType> dropdown, RendererType item)
    {
        return item switch
        {
            RendererType.OpenGL => "WebGL",
            RendererType.Vulkan => "WebGPU (Experimental)",
            _ => item.GetLocalisableDescription(),
        };
    }

    public static string GetRendererDescription(object value)
    {
        if (value is RendererType renderer)
        {
            return renderer switch
            {
                RendererType.OpenGL => "WebGL",
                RendererType.Vulkan => "WebGPU (Experimental)",
                _ => renderer.GetDescription(),
            };
        }

        return value.GetDescription();
    }

    public static RendererType? TryReadSavedRenderer(string storageRoot, string gameName)
    {
        try
        {
            string iniPath = Path.Combine(storageRoot, gameName, "framework.ini");
            if (!File.Exists(iniPath))
                return null;

            foreach (string rawLine in File.ReadLines(iniPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
                    continue;

                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;

                string key = line[..eq].Trim();
                if (!key.Equals("Renderer", StringComparison.OrdinalIgnoreCase))
                    continue;

                string val = line[(eq + 1)..].Trim();
                if (Enum.TryParse<RendererType>(val, ignoreCase: true, out var parsed))
                    return parsed;
            }
        }
        catch
        {
            // Ignore IO / parsing errors and fall back to default renderer selection.
        }

        return null;
    }
}
