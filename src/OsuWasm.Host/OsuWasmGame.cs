using osu.Framework.Allocation;
using osu.Framework.Configuration;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Localisation;
using osu.Framework.Testing;
using osu.Game;
using osu.Game.Online;
using osu.Game.Overlays.Toolbar;
using osu.Game.Rulesets;
using osu.Game.Screens;
using osu.Game.Skinning;
using OsuWasm.Core.Config;
using OsuWasm.Core.Platform;
using OsuWasm.Core.Screens;

namespace OsuWasm.Host;

/// <summary>
/// Full osu!lazer (OsuGame) host running inside browser-wasm with patched osu.Framework,
/// osu.Game, all four official rulesets (Osu, Taiko, Catch, Mania), Web Audio API,
/// and OPFS-persisted pure-managed Realm.
/// </summary>
public partial class OsuWasmGame : OsuGame
{
    private IDisposable? wasmLocalisationSubscription;

    // Ensure IsDeployedBuild is false in browser-wasm so SentryLogger does not initialise native crash hooks.
    public override Version AssemblyVersion => new(0, 0, 0);

    public override EndpointConfiguration CreateEndpoints()
    {
        var endpoints = base.CreateEndpoints();
        NetworkConfig.Instance.ApplyToEndpoints(endpoints);
        return endpoints;
    }

    protected override void LoadComplete()
    {
        base.LoadComplete();

#if ENABLE_DANGEROUS_FEATURES
        var networkConfig = NetworkConfig.Instance;
        networkConfig.AttachStorage(Storage);
        applyEndpointsToApi();

        networkConfig.EnableProxy.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.ProxyIp.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.ProxyPort.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.APIUrl.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.WebsiteUrl.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.SpectatorUrl.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.MultiplayerUrl.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.MetadataUrl.ValueChanged += _ => applyEndpointsToApi();
        networkConfig.BeatmapSubmissionServiceUrl.ValueChanged += _ => applyEndpointsToApi();
#endif

        wasmLocalisationSubscription = WasmLocalisation.Attach(
            Dependencies.Get<LocalisationManager>(),
            Dependencies.Get<FrameworkConfigManager>(),
            Scheduler);

        if (Toolbar != null)
        {
            if (Toolbar.IsLoaded)
                attachFullscreenButton(Toolbar);
            else
                Toolbar.OnLoadComplete += attachFullscreenButton;
        }

        var rulesets = Dependencies.Get<IRulesetStore>();
        var skins = Dependencies.Get<SkinManager>();
        string rulesetNames = string.Join(", ", rulesets.AvailableRulesets.Select(r => r.ShortName));
        Console.WriteLine(
            $"[OsuWasmGame] Full OsuGame LoadComplete (Rulesets={rulesets.AvailableRulesets.Count()} [{rulesetNames}], Skin={skins.CurrentSkinInfo.Value.Value.Name}).");
    }

#if ENABLE_DANGEROUS_FEATURES
    private void applyEndpointsToApi()
    {
        if (API?.Endpoints is EndpointConfiguration endpoints)
            NetworkConfig.Instance.ApplyToEndpoints(endpoints);
    }
#endif

    private static void attachFullscreenButton(Drawable toolbar)
    {
        var newsButton = toolbar.ChildrenOfType<ToolbarNewsButton>().FirstOrDefault();
        if (newsButton?.Parent is not FillFlowContainer rightFlow)
            return;

        if (rightFlow.Children.OfType<ToolbarFullscreenButton>().Any())
            return;

        rightFlow.Insert(-1, new ToolbarFullscreenButton());
    }

    protected override void ScreenChanged(IOsuScreen? current, IOsuScreen? newScreen)
    {
        base.ScreenChanged(current, newScreen);
        Console.WriteLine($"[OsuWasmGame] Screen -> {newScreen?.GetType().Name ?? "none"}");
    }

    public void FlushLocalConfig()
    {
        try { LocalConfig?.Save(); } catch { }
    }

    public override void AttemptExit()
    {
        FlushLocalConfig();

        if (Host is WasmGameHost wasmHost)
        {
            wasmHost.RequestBrowserReload(clearRendererQueryParam: true);
            return;
        }

        base.AttemptExit();
    }

    protected override void Dispose(bool isDisposing)
    {
        wasmLocalisationSubscription?.Dispose();
        wasmLocalisationSubscription = null;
        base.Dispose(isDisposing);
    }
}
