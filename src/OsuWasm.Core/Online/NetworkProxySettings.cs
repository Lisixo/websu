using System.Reflection;
using osu.Game.Overlays;
using osu.Game.Overlays.Settings;
using osu.Game.Overlays.Settings.Sections;
using OsuWasm.Core.Screens;
#if ENABLE_DANGEROUS_FEATURES
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Localisation;
using osu.Game.Graphics.UserInterfaceV2;
using OsuWasm.Core.Config;
#endif

namespace OsuWasm.Core.Online;

#if ENABLE_DANGEROUS_FEATURES
/// <summary>
/// Subsection added to <see cref="OnlineSection"/> with a "Proxy" header and "Configure" button
/// that opens <see cref="NetworkProxyPanel"/>.
/// </summary>
public partial class ProxySettingsSubsection : SettingsSubsection
{
    protected override LocalisableString Header => "Proxy";

    public ProxySettingsSubsection(NetworkProxyPanel panel)
    {
        Children = new Drawable[]
        {
            new SettingsButtonV2
            {
                Text = "Configure",
                TooltipText = "Configure network, proxy, and server URLs",
                Action = panel.ToggleVisibility,
                Height = 40,
            }
        };
    }
}

/// <summary>
/// Settings sub-panel for browser-wasm network, proxy, and custom endpoint configuration.
/// </summary>
public partial class NetworkProxyPanel : SettingsSubPanel
{
    protected override Drawable CreateHeader() => new FillFlowContainer
    {
        RelativeSizeAxes = Axes.X,
        AutoSizeAxes = Axes.Y,
        Direction = FillDirection.Vertical,
        Children = new Drawable[]
        {
            new SettingsHeader(
                "Network & Proxy",
                "Configure online requests, proxy server, and custom endpoints."),
            new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Padding = SettingsPanel.CONTENT_PADDING,
                Child = new SettingsNote
                {
                    RelativeSizeAxes = Axes.X,
                    Current =
                    {
                        Value = new SettingsNote.Data(
                            "Disclaimer: Unblocking requests and using custom endpoints or proxies are at your own risk. The author is not responsible for account bans, restrictions, or any other consequences.",
                            SettingsNote.Type.Warning),
                    },
                },
            },
        },
    };

    [BackgroundDependencyLoader]
    private void load()
    {
        AddSection(new NetworkSettingsSection());
        AddSection(new ProxySettingsSection());
    }
}

/// <summary>
/// "Network" category inside <see cref="NetworkProxyPanel"/>.
/// </summary>
public partial class NetworkSettingsSection : SettingsSection
{
    public override LocalisableString Header => "Network";

    public override Drawable CreateIcon() => new SpriteIcon { Icon = FontAwesome.Solid.Globe };

    public NetworkSettingsSection()
    {
        Children = new Drawable[]
        {
            new NetworkSettingsSubsection()
        };
    }

    private partial class NetworkSettingsSubsection : SettingsSubsection
    {
        protected override LocalisableString Header => "Network";

        [BackgroundDependencyLoader]
        private void load()
        {
            var config = NetworkConfig.Instance;

            Children = new Drawable[]
            {
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = "Unlock requests",
                    HintText = "Allow the game to perform HTTP/API requests in the browser.",
                    Current = config.UnlockRequests,
                })
                {
                    Keywords = new[] { "unlock", "requests", "network", "online", "cors" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "API URL",
                    PlaceholderText = NetworkConfig.DefaultApiUrl,
                    Current = config.APIUrl,
                })
                {
                    Keywords = new[] { "api", "url", "endpoint" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Website URL",
                    PlaceholderText = NetworkConfig.DefaultWebsiteUrl,
                    Current = config.WebsiteUrl,
                })
                {
                    Keywords = new[] { "website", "url", "endpoint" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Assets URL",
                    PlaceholderText = NetworkConfig.DefaultAssetsUrl,
                    Current = config.AssetsUrl,
                })
                {
                    Keywords = new[] { "assets", "cdn", "url", "endpoint" },
                },
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = "Allow custom assets domain",
                    HintText = "Allow online resource lookups from the domain (and subdomains) configured in Assets URL.",
                    Current = config.AllowCustomAssetsDomain,
                })
                {
                    Note =
                    {
                        Value = new SettingsNote.Data(
                            "Use only if you trust the custom domain configured in Assets URL.",
                            SettingsNote.Type.Warning),
                    },
                    Keywords = new[] { "assets", "domain", "trusted", "allow", "custom", "override", "cdn" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Spectator URL",
                    PlaceholderText = NetworkConfig.DefaultSpectatorUrl,
                    Current = config.SpectatorUrl,
                })
                {
                    Keywords = new[] { "spectator", "url", "endpoint" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Multiplayer URL",
                    PlaceholderText = NetworkConfig.DefaultMultiplayerUrl,
                    Current = config.MultiplayerUrl,
                })
                {
                    Keywords = new[] { "multiplayer", "url", "endpoint" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Metadata URL",
                    PlaceholderText = NetworkConfig.DefaultMetadataUrl,
                    Current = config.MetadataUrl,
                })
                {
                    Keywords = new[] { "metadata", "url", "endpoint" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Beatmap Submission URL",
                    PlaceholderText = NetworkConfig.DefaultBeatmapSubmissionServiceUrl,
                    Current = config.BeatmapSubmissionServiceUrl,
                })
                {
                    Keywords = new[] { "bss", "beatmap", "submission", "url", "endpoint" },
                },
            };
        }
    }
}

/// <summary>
/// "Proxy" category inside <see cref="NetworkProxyPanel"/>.
/// </summary>
public partial class ProxySettingsSection : SettingsSection
{
    public override LocalisableString Header => "Proxy";

    public override Drawable CreateIcon() => new SpriteIcon { Icon = FontAwesome.Solid.Server };

    public ProxySettingsSection()
    {
        Children = new Drawable[]
        {
            new ProxySettingsSubsectionContent()
        };
    }

    private partial class ProxySettingsSubsectionContent : SettingsSubsection
    {
        protected override LocalisableString Header => "Proxy";

        [BackgroundDependencyLoader]
        private void load()
        {
            var config = NetworkConfig.Instance;

            Children = new Drawable[]
            {
                new SettingsItemV2(new FormCheckBox
                {
                    Caption = "Enable proxy",
                    HintText = "Route API and asset requests through a reverse HTTP proxy.",
                    Current = config.EnableProxy,
                })
                {
                    Keywords = new[] { "proxy", "enable" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Proxy IP",
                    PlaceholderText = "e.g. 127.0.0.1 or http://127.0.0.1",
                    Current = config.ProxyIp,
                })
                {
                    Keywords = new[] { "proxy", "ip", "host", "address" },
                },
                new SettingsItemV2(new FormTextBox
                {
                    Caption = "Proxy Port",
                    PlaceholderText = "e.g. 8080",
                    Current = config.ProxyPort,
                })
                {
                    Keywords = new[] { "proxy", "port" },
                },
            };
        }
    }
}
#endif

/// <summary>
/// IL-patched shim invoked from <c>SettingsOverlay.load</c> when adding sections,
/// attaching <see cref="ProxySettingsSubsection"/> to <see cref="OnlineSection"/>
/// and registering <see cref="NetworkProxyPanel"/> as a sub-panel.
/// </summary>
public static class SettingsOverlayProxyShim
{
#if ENABLE_DANGEROUS_FEATURES
    private static readonly MethodInfo? createSubPanelMethod =
        typeof(SettingsOverlay).GetMethod("createSubPanel", BindingFlags.Instance | BindingFlags.NonPublic);
#endif

    private static readonly MethodInfo? addSectionMethod =
        typeof(SettingsPanel).GetMethod("AddSection", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    public static void AddSectionWithProxyPanel(SettingsPanel panel, SettingsSection section)
    {
#if ENABLE_DANGEROUS_FEATURES
        if (panel is SettingsOverlay overlay && section is OnlineSection onlineSection)
        {
            var proxyPanel = new NetworkProxyPanel();
            createSubPanelMethod?.MakeGenericMethod(typeof(NetworkProxyPanel)).Invoke(overlay, [proxyPanel]);
            onlineSection.Add(new ProxySettingsSubsection(proxyPanel));
        }
        else if (panel is SettingsOverlay && section is MaintenanceSection maintenanceSection)
#else
        if (panel is SettingsOverlay && section is MaintenanceSection maintenanceSection)
#endif
        {
            maintenanceSection.Add(new FileExplorerSettingsSubsection());
        }

        addSectionMethod?.Invoke(panel, [section]);
    }
}
