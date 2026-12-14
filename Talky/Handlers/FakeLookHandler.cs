using System;
using InventorySystem.Items.Firearms.Modules;
using InventorySystem.Searching;
using LabApi.Events.Arguments.PlayerEvents;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.Spectating;
using PlayerStatsSystem;
using Talky.Behaviours;
using Talky.Compatibility;
using Talky.Performance;
using Talky.Runtime;
using UnityEngine;

namespace Talky.Handlers;

public class FakeLookHandler
{
    private bool _registered;
    private int _serializedLookFailureLogged;
    private CedModLookSyncMode _syncMode = CedModLookSyncMode.CedModUnsupported;

    private TalkyRuntime Runtime => Plugin.Instance?.Runtime;

    private bool TryGetLookOverride(uint networkId, out LookOverride tracker)
    {
        TalkyRuntime runtime = Runtime;
        if (runtime != null)
            return runtime.TryGetLookOverride(networkId, out tracker);

        tracker = null;
        return false;
    }

    /// <summary>
    /// Selects the mouse-look instance consumed by outbound sync-data construction.
    /// A cached presentation-only instance carries Talky's offsets; the live movement
    /// module remains authoritative and is never modified here.
    /// </summary>
    internal FpcMouseLook SelectSerializedMouseLook(
        FpcMouseLook liveMouseLook,
        ReferenceHub receiver,
        ReferenceHub target,
        FirstPersonMovementModule movement,
        bool isInvisible,
        bool nearPositioning)
    {
        if (liveMouseLook == null)
            return null;

        TalkyPerformanceMonitor monitor = null;
        long selectorStarted = PerformanceProfiler.NotSampled;
        bool selectorInstrumented = false;
        try
        {
            if (!LookSyncSelectionPolicy.IsHarmonyModeActive(_registered, _syncMode))
                return liveMouseLook;

            bool hasReceiver = receiver != null;
            bool hasTarget = target != null;
            bool isSelf = hasReceiver && hasTarget &&
                          (ReferenceEquals(receiver, target) ||
                           receiver.netId == target.netId);
            bool targetIsLocal = hasTarget && target.isLocalPlayer;
            if (!LookSyncSelectionPolicy.IsImmediatePairEligible(
                    isInvisible,
                    nearPositioning,
                    hasReceiver,
                    hasTarget,
                    movement != null,
                    isSelf,
                    targetIsLocal))
            {
                return liveMouseLook;
            }

            Plugin plugin = Plugin.Instance;
            TalkyRuntime runtime = plugin?.Runtime;
            bool runtimeEnabled = runtime?.IsEnabled == true;
            bool hasActiveTargets = runtime?.HasActiveLookTargets == true;
            if (!LookSyncSelectionPolicy.ShouldInstrumentSelector(
                    _registered,
                    _syncMode,
                    isInvisible,
                    nearPositioning,
                    hasReceiver,
                    hasTarget,
                    movement != null,
                    isSelf,
                    targetIsLocal,
                    runtimeEnabled,
                    hasActiveTargets))
            {
                // Rejected calls are intentionally outside both measurement and
                // selector counters. Those counters describe only
                // candidate fanout while Talky has active presentation look state.
                return liveMouseLook;
            }

            monitor = plugin?.PerformanceMonitor;
            selectorStarted = monitor?.Begin(PerformanceMetric.LookSync) ?? PerformanceProfiler.NotSampled;
            selectorInstrumented = true;
            monitor?.Count(PerformanceCounter.LookSelectorCalls);
            if (!LookSyncSelectionPolicy.IsRuntimeTargetActive(
                    runtimeEnabled,
                    hasActiveTargets,
                    runtime.IsLookTargetActive(target.netId)))
            {
                return liveMouseLook;
            }

            monitor?.Count(PerformanceCounter.ActiveTargetHits);
            if (!LookSyncSelectionPolicy.IsViewerAllowed(
                    target.IsSpectatedBy(receiver),
                    monitor?.CurrentPolicy?.SpectatorHeadMovementsEnabled == true))
            {
                return liveMouseLook;
            }

            bool trackerFound = runtime.TryGetLookOverride(
                target.netId,
                out LookOverride tracker);
            bool trackerValid = trackerFound &&
                                tracker != null &&
                                !tracker.IsDisposed &&
                                ReferenceEquals(tracker.Hub, target);
            if (!trackerValid)
            {
                return liveMouseLook;
            }

            if (!tracker.TryGetSerializedLookOffsets(
                    Time.frameCount,
                    out Vector2 offset,
                    out Vector2 previousOffset))
            {
                runtime.RefreshLookActivity(tracker);
                return liveMouseLook;
            }

            IFpcRole currentRole = target.roleManager.CurrentRole as IFpcRole;
            if (!LookSyncSelectionPolicy.IsTargetStateCurrent(
                    trackerValid,
                    currentRole != null,
                    ReferenceEquals(currentRole?.FpcModule, movement),
                    ReferenceEquals(movement.MouseLook, liveMouseLook)))
            {
                return liveMouseLook;
            }

            if (!LookSyncSelectionPolicy.HasPresentationOffset(
                    offset.x,
                    offset.y,
                    previousOffset.x,
                    previousOffset.y))
            {
                return liveMouseLook;
            }

            FpcMouseLook selected = tracker.GetSerializedMouseLook(liveMouseLook, movement, offset);
            if (selected == null || ReferenceEquals(selected, liveMouseLook))
                return liveMouseLook;

            monitor?.Count(PerformanceCounter.LookSelectorRewrites);
            monitor?.Count(PerformanceCounter.Rewrites);
            if (offset == Vector2.zero && previousOffset != Vector2.zero)
            {
                tracker.MarkZeroCorrectionObserved();
                // Evidence that the selector returned Talky's zero-correction look to
                // GetNewSyncData; this does not prove later construction or delivery.
                monitor?.Count(PerformanceCounter.ZeroCorrectionRewrites);
            }
            return selected;
        }
        catch (Exception exception)
        {
            if (selectorInstrumented)
            {
                try
                {
                    monitor?.Count(PerformanceCounter.LookSelectorFailures);
                }
                catch
                {
                    // Diagnostics must never disrupt position distribution.
                }
            }

            if (System.Threading.Interlocked.Exchange(
                    ref _serializedLookFailureLogged,
                    1) == 0)
            {
                try
                {
                    LabApi.Features.Console.Logger.Error(
                        "Outbound look selection failed; live look will be serialized: " +
                        exception);
                }
                catch
                {
                    // Logging must never disrupt position distribution.
                }
            }

            return liveMouseLook;
        }
        finally
        {
            if (selectorInstrumented)
            {
                try
                {
                    monitor?.End(PerformanceMetric.LookSync, selectorStarted);
                }
                catch
                {
                    // Diagnostics must never disrupt position distribution.
                }
            }
        }
    }

    private void OnShoot(PlayerShotWeaponEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if (ev.FirearmItem.Base.TryGetModule(out IAdsModule module) && module.AdsTarget) return;

        if (TryGetLookOverride(ev.Player.ReferenceHub.netId, out var lookOverride) && lookOverride != null)
            lookOverride.LastBusyTime = Time.time + 1f;
    }

    private void ToggleAds(PlayerAimedWeaponEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if (!TryGetLookOverride(ev.Player.ReferenceHub.netId, out var lookOverride) || lookOverride == null)
            return;

        if (ev.Aiming)
            lookOverride.ClearOffsets();
        else
            lookOverride.LastBusyTime = Math.Max(lookOverride.LastBusyTime, Time.time);
    }

    private void OnStartUsingItem(PlayerUsingItemEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if (TryGetLookOverride(ev.Player.ReferenceHub.netId, out var lookOverride) && lookOverride != null)
            lookOverride.LastBusyTime = Time.time + ev.UsableItem.UseDuration;
    }

    private void OnFinishUsedItem(PlayerUsedItemEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if (TryGetLookOverride(ev.Player.ReferenceHub.netId, out var lookOverride) && lookOverride != null)
            lookOverride.LastBusyTime = Time.time;
    }

    private void OnCancelUseItem(PlayerCancelledUsingItemEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if (TryGetLookOverride(ev.Player.ReferenceHub.netId, out var lookOverride) && lookOverride != null)
            lookOverride.LastBusyTime = Time.time;
    }

    private void OnPickingUp(PlayerSearchingPickupEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if (TryGetLookOverride(ev.Player.ReferenceHub.netId, out var lookOverride) && lookOverride != null)
            lookOverride.LastBusyTime = Time.time + (ev.Pickup.Base as ISearchable).SearchTimeForPlayer(ev.Player.ReferenceHub);
    }

    private void OnPickedUp(PlayerSearchedPickupEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if (TryGetLookOverride(ev.Player.ReferenceHub.netId, out var lookOverride) && lookOverride != null)
            lookOverride.LastBusyTime = Time.time;
    }

    private void OnHurt(PlayerHurtEventArgs ev)
    {
        if (!AnimationEventsEnabled()) return;
        if(!Plugin.Instance.Config.EnableReactionOnHurt) return;
        if (Plugin.Instance?.PerformanceMonitor?.CurrentPolicy?.HeadMovementEnabled != true) return;
        if(!TryGetLookOverride(ev.Player.NetworkId, out LookOverride tracker) || tracker==null)
        {
            return;
        }

        int damage = 1000;
        if (ev.DamageHandler is StandardDamageHandler standardDamageHandler)
        {
            damage = (int)Math.Floor(standardDamageHandler.DealtHealthDamage);
        }
        if(damage <=Plugin.Instance.Config.MiniumDamageForReaction ) return;

        tracker.CauseReact(damage);
    }

    private static bool AnimationEventsEnabled()
    {
        return Plugin.Instance?.Runtime?.IsEnabled == true;
    }

    public void ConfigureSyncMode(CedModLookSyncMode mode)
    {
        if (_registered)
            throw new InvalidOperationException("Cannot change Talky's sync mode while events are registered.");

        _syncMode = mode;
    }

    public void RegisterEvents()
    {
        if (_registered)
            return;

        _registered = true;
        System.Threading.Interlocked.Exchange(ref _serializedLookFailureLogged, 0);
        LabApi.Events.Handlers.PlayerEvents.ShotWeapon += OnShoot;
        LabApi.Events.Handlers.PlayerEvents.AimedWeapon += ToggleAds;
        LabApi.Events.Handlers.PlayerEvents.UsingItem += OnStartUsingItem;
        LabApi.Events.Handlers.PlayerEvents.UsedItem += OnFinishUsedItem;
        LabApi.Events.Handlers.PlayerEvents.CancelledUsingItem += OnCancelUseItem;
        LabApi.Events.Handlers.PlayerEvents.SearchingPickup += OnPickingUp;
        LabApi.Events.Handlers.PlayerEvents.SearchedPickup += OnPickedUp;
        LabApi.Events.Handlers.PlayerEvents.Hurt += OnHurt;
    }

    public void UnregisterEvents()
    {
        // Make stale patches inert before removing event subscriptions.
        _syncMode = CedModLookSyncMode.CedModUnsupported;

        if (!_registered)
            return;

        LabApi.Events.Handlers.PlayerEvents.ShotWeapon -= OnShoot;
        LabApi.Events.Handlers.PlayerEvents.AimedWeapon -= ToggleAds;
        LabApi.Events.Handlers.PlayerEvents.UsingItem -= OnStartUsingItem;
        LabApi.Events.Handlers.PlayerEvents.UsedItem -= OnFinishUsedItem;
        LabApi.Events.Handlers.PlayerEvents.CancelledUsingItem -= OnCancelUseItem;
        LabApi.Events.Handlers.PlayerEvents.SearchingPickup -= OnPickingUp;
        LabApi.Events.Handlers.PlayerEvents.SearchedPickup -= OnPickedUp;
        LabApi.Events.Handlers.PlayerEvents.Hurt -= OnHurt;
        _registered = false;
    }
}
