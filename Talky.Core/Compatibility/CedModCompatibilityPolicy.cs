using System;

namespace Talky.Compatibility;

public enum CedModPluginState
{
    NotPresent = 0,
    StockSync = 1,
    FakeSync = 2,
    Unreadable = 3,
}

public enum CedModLookSyncMode
{
    CedModFakeSync = 1,
    CedModUnsupported = 2,
    StockHarmony = 3,
}

public enum CedModCompatibilityReason
{
    NotPresent = 0,
    FakeSyncDisabled = 1,
    FakeSyncEnabled = 2,
    ConfigurationUnreadable = 3,
    MultipleInstallations = 4,
    PatchUnavailable = 5,
}

public readonly struct CedModSelection
{
    public CedModSelection(CedModPluginState state, CedModCompatibilityReason reason)
    {
        State = state;
        Reason = reason;
    }

    public CedModPluginState State { get; }
    public CedModCompatibilityReason Reason { get; }
}

public readonly struct CedModLookSyncPlan
{
    public CedModLookSyncPlan(CedModLookSyncMode mode, CedModCompatibilityReason reason)
    {
        Mode = mode;
        Reason = reason;
    }

    public CedModLookSyncMode Mode { get; }
    public CedModCompatibilityReason Reason { get; }
}

public static class CedModCompatibilityPolicy
{
    public static CedModPluginState Inspect(Func<bool> readDisableFakeSyncing)
    {
        if (readDisableFakeSyncing == null)
            return CedModPluginState.NotPresent;

        try
        {
            return readDisableFakeSyncing()
                ? CedModPluginState.StockSync
                : CedModPluginState.FakeSync;
        }
        catch
        {
            return CedModPluginState.Unreadable;
        }
    }

    public static CedModSelection Select(
        CedModPluginState labApi,
        CedModPluginState exiled)
    {
        if (!IsKnown(labApi) || !IsKnown(exiled))
        {
            return new CedModSelection(
                CedModPluginState.Unreadable,
                CedModCompatibilityReason.ConfigurationUnreadable);
        }

        bool labApiPresent = labApi != CedModPluginState.NotPresent;
        bool exiledPresent = exiled != CedModPluginState.NotPresent;
        if (labApiPresent && exiledPresent)
        {
            return new CedModSelection(
                CedModPluginState.Unreadable,
                CedModCompatibilityReason.MultipleInstallations);
        }

        CedModPluginState selected = labApiPresent ? labApi : exiled;
        switch (selected)
        {
            case CedModPluginState.NotPresent:
                return new CedModSelection(
                    selected,
                    CedModCompatibilityReason.NotPresent);
            case CedModPluginState.StockSync:
                return new CedModSelection(
                    selected,
                    CedModCompatibilityReason.FakeSyncDisabled);
            case CedModPluginState.FakeSync:
                return new CedModSelection(
                    selected,
                    CedModCompatibilityReason.FakeSyncEnabled);
            default:
                return new CedModSelection(
                    CedModPluginState.Unreadable,
                    CedModCompatibilityReason.ConfigurationUnreadable);
        }
    }

    public static CedModLookSyncPlan Resolve(
        CedModSelection selection,
        bool patchApplied)
    {
        if (!IsCoherent(selection))
        {
            return new CedModLookSyncPlan(
                CedModLookSyncMode.CedModUnsupported,
                CedModCompatibilityReason.ConfigurationUnreadable);
        }

        if (selection.State == CedModPluginState.Unreadable)
            return new CedModLookSyncPlan(CedModLookSyncMode.CedModUnsupported, selection.Reason);

        if (!patchApplied)
        {
            return new CedModLookSyncPlan(
                CedModLookSyncMode.CedModUnsupported,
                CedModCompatibilityReason.PatchUnavailable);
        }

        CedModLookSyncMode mode = selection.State == CedModPluginState.FakeSync
            ? CedModLookSyncMode.CedModFakeSync
            : CedModLookSyncMode.StockHarmony;
        return new CedModLookSyncPlan(mode, selection.Reason);
    }

    private static bool IsKnown(CedModPluginState state) =>
        state >= CedModPluginState.NotPresent &&
        state <= CedModPluginState.Unreadable;

    private static bool IsCoherent(CedModSelection selection)
    {
        switch (selection.State)
        {
            case CedModPluginState.NotPresent:
                return selection.Reason == CedModCompatibilityReason.NotPresent;
            case CedModPluginState.StockSync:
                return selection.Reason == CedModCompatibilityReason.FakeSyncDisabled;
            case CedModPluginState.FakeSync:
                return selection.Reason == CedModCompatibilityReason.FakeSyncEnabled;
            case CedModPluginState.Unreadable:
                return selection.Reason == CedModCompatibilityReason.ConfigurationUnreadable ||
                       selection.Reason == CedModCompatibilityReason.MultipleInstallations;
            default:
                return false;
        }
    }
}
