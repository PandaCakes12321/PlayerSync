using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using MareSynchronos.Interop.Ipc;
using MareSynchronos.MareConfiguration;
using MareSynchronos.PlayerData.Pairs;
using MareSynchronos.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PlayerSync.Interop.Mitigations;

/// <summary>
/// Keeps PlayerSync and Lightless Sync from fighting.
///
/// Hooks: Lightless installs its own guards on the same Havok functions that the skeleton mapping fix
/// and the animation bind guard hook (SetupSkeletonMapping and the animation bind/cache function).
/// Lightless validates and rejects bindings without calling the next hook in the chain, while the
/// skeleton mapping fix resizes them, so with both chained the result depends on hook order and
/// modded animations can freeze, T-pose or fall back to vanilla. Lightless already guards both
/// crash cases, so while it is loaded these two mitigations step aside and are restored from the
/// saved settings when it unloads.
///
/// Characters: when someone is paired on both, each plugin locks their Glamourer state with its own key.
/// PlayerSync gives up quietly when refused, but Lightless retries and redraws the character every few
/// seconds, which makes them flash. So PlayerSync hands over any character Lightless reports handling
/// (LightlessSync.GetHandledAddresses), releasing its lock and collection, and takes them back with its
/// cached data once Lightless lets go.
/// </summary>
public sealed class LightlessCoexistence : IHostedService, IDisposable
{
    public const string LightlessInternalName = "LightlessSync";
    private const string LightlessHandledAddressesIpc = "LightlessSync.GetHandledAddresses";
    private const long CheckIntervalMs = 1000;
    private const int ReclaimAfterMissedChecks = 5;
    private readonly Dictionary<string, int> _reclaimMisses = new(StringComparer.Ordinal);

    private readonly ILogger<LightlessCoexistence> _logger;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IFramework _framework;
    private readonly MareConfigService _configService;
    private readonly MitigationsManager _mitigations;
    private readonly PairManager _pairManager;
    private readonly DalamudUtilService _dalamudUtil;
    private readonly ICallGateSubscriber<List<nint>> _lightlessHandledAddresses;
    private long _nextCheckTick;

    public LightlessCoexistence(ILogger<LightlessCoexistence> logger, IDalamudPluginInterface pluginInterface, IFramework framework,
        MareConfigService configService, MitigationsManager mitigations, PairManager pairManager, DalamudUtilService dalamudUtil)
    {
        _logger = logger;
        _pluginInterface = pluginInterface;
        _framework = framework;
        _configService = configService;
        _mitigations = mitigations;
        _pairManager = pairManager;
        _dalamudUtil = dalamudUtil;
        _lightlessHandledAddresses = pluginInterface.GetIpcSubscriber<List<nint>>(LightlessHandledAddressesIpc);
    }

    /// <summary>Number of characters currently handed over to Lightless.</summary>
    public int YieldedCharacterCount { get; private set; }

    /// <summary>True while Lightless is loaded and the overlapping mitigations are handed over to it.</summary>
    public bool IsYielding { get; private set; }

    public bool LightlessLoaded => IIpcCaller.IsPluginLoaded(_pluginInterface, LightlessInternalName);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _pluginInterface.ActivePluginsChanged += OnActivePluginsChanged;
        _framework.Update += OnFrameworkUpdate;
        Reevaluate();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        _framework.Update -= OnFrameworkUpdate;
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _pluginInterface.ActivePluginsChanged -= OnActivePluginsChanged;
        _framework.Update -= OnFrameworkUpdate;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < _nextCheckTick)
        {
            return;
        }

        _nextCheckTick = now + CheckIntervalMs;

        if (!_dalamudUtil.IsLoggedIn || _dalamudUtil.IsZoning || _dalamudUtil.IsInGpose)
        {
            return;
        }

        try
        {
            UpdateCharacterOwnership();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Lightless character ownership check failed");
        }
    }

    private void UpdateCharacterOwnership()
    {
        HashSet<nint> lightlessHandled = [];
        HashSet<string> activeUids = [];
        bool lightlessLoadedForYield = _configService.Current.YieldCharactersToLightless && LightlessLoaded;
        if (lightlessLoadedForYield)
        {
            try
            {
                lightlessHandled.UnionWith(_lightlessHandledAddresses.InvokeFunc());
            }
            catch (Exception ex)
            {
                // Lightless not ready yet, or the IPC is gone: treat as handling nobody.
                _logger.LogTrace(ex, "Could not read Lightless handled addresses");
            }
        }

        int yielded = 0;
        foreach (var pair in _pairManager.EnumerateOnlinePairs().ToList())
        {
            if (!pair.HasCachedPlayer)
            {
                if (pair.YieldedToOtherSync && !lightlessLoadedForYield)
                {
                    pair.ReclaimFromOtherSync();
                }

                continue;
            }

            activeUids.Add(pair.UserData.UID);
            bool present = _dalamudUtil.TryGetPlayerAddressAndIndexOnFrameworkByContentId(pair.ContendId, out var address, out _);
            bool lightlessHas = present && lightlessHandled.Contains(address);

            if (lightlessHas)
            {
                _reclaimMisses.Remove(pair.UserData.UID);
                if (!pair.YieldedToOtherSync)
                {
                    _logger.LogInformation("{pair} is handled by Lightless Sync, handing over", pair.PairUIDName);
                    pair.YieldToOtherSyncOnFramework();
                }

                yielded++;
            }
            else if (pair.YieldedToOtherSync)
            {
                // Stay handed over while the character is out of range, and give Lightless a few checks to pick
                // them up again after they come back, so the two never race for a returning character.
                if (!present || !lightlessLoadedForYield)
                {
                    if (!lightlessLoadedForYield)
                    {
                        Reclaim(pair, present);
                    }
                    else
                    {
                        yielded++;
                    }

                    continue;
                }

                var misses = _reclaimMisses.TryGetValue(pair.UserData.UID, out var m) ? m + 1 : 1;
                if (misses < ReclaimAfterMissedChecks)
                {
                    _reclaimMisses[pair.UserData.UID] = misses;
                    yielded++;
                    continue;
                }

                Reclaim(pair, present);
            }
        }

        foreach (var uid in _reclaimMisses.Keys.ToList())
        {
            if (!activeUids.Contains(uid))
            {
                _reclaimMisses.Remove(uid);
            }
        }

        YieldedCharacterCount = yielded;
    }

    private void Reclaim(Pair pair, bool present)
    {
        _reclaimMisses.Remove(pair.UserData.UID);
        _logger.LogInformation("{pair} is no longer handled by Lightless Sync, taking back", pair.PairUIDName);
        pair.ReclaimFromOtherSync();
        var visibility = present ? _dalamudUtil.GetFrameworkCharacterVisibilityByContentId(pair.ContendId) : null;
        pair.UpdateVisibility(visibility?.Visible == true);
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
