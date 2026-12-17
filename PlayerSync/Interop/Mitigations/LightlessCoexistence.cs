using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PlayerSync.Interop.Mitigations;

/// <summary>
/// Lightless Sync installs its own guards on the same Havok functions that the skeleton mapping fix
/// and the animation bind guard hook (SetupSkeletonMapping and the animation bind/cache function).
/// Lightless validates and rejects bindings without calling the next hook in the chain, while the
/// skeleton mapping fix resizes them, so with both chained the result depends on hook order and
/// modded animations can freeze, T-pose or fall back to vanilla. Lightless already guards both
/// crash cases, so while it is loaded these two mitigations step aside and are restored from the
/// saved settings when it unloads.
/// </summary>
public sealed class LightlessCoexistence : IHostedService, IDisposable
{
    public const string LightlessInternalName = "LightlessSync";

    private readonly ILogger<LightlessCoexistence> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly MareConfigService _configService;
    private readonly MitigationsManager _mitigations;

    public LightlessCoexistence(ILogger<LightlessCoexistence> logger, IDalamudPluginInterface pluginInterface, IFramework framework,
        MareConfigService configService, MitigationsManager mitigations)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        _framework = framework;
        _configService = configService;
        _mitigations = mitigations;
    }

    /// <summary>True while Lightless is loaded and the overlapping mitigations are handed over to it.</summary>
    public bool IsYielding { get; private set; }

    public bool LightlessLoaded => IIpcCaller.IsPluginLoaded(_pluginInterface, LightlessInternalName);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        Reevaluate();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
    }

    private void OnActivePluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.AffectedInternalNames.Any(n => string.Equals(n, LightlessInternalName, StringComparison.OrdinalIgnoreCase)))
        {
            Reevaluate();
        }
    }

    /// <summary>Applies the current state. Call after the yield setting or a mitigation setting changes.</summary>
    public void Reevaluate()
    {
        _ = _framework.RunOnFrameworkThread(Apply);
    }

    private void Apply()
    {
        try
        {
            var yield = _configService.Current.YieldMitigationsToLightless && LightlessLoaded;
            var config = _configService.Current;

            _mitigations.SkeletonMappingFix.TrySetEnabled(!yield && config.EnableSkeletonMappingFix);
            _mitigations.AnimationBindGuard.TrySetEnabled(!yield && config.EnableAnimationBindGuard);

            if (yield != IsYielding)
            {
                _logger.LogInformation(yield
                    ? "Lightless Sync is loaded: skeleton mapping fix and animation bind guard handed over to Lightless."
                    : "Skeleton mapping fix and animation bind guard restored from settings.");
            }

            IsYielding = yield;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not apply Lightless coexistence state.");
        }
    }
}
