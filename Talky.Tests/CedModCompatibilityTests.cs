using System;
using Talky.Compatibility;

namespace Talky.Tests;

internal static class CedModCompatibilityTests
{
    private static int _assertions;

    public static int Run()
    {
        _assertions = 0;
        TestConfigurationInspection();
        TestLoaderSelection();
        TestModeResolution();
        TestLookSyncSelectionPolicy();
        return _assertions;
    }

    private static void TestConfigurationInspection()
    {
        Equal(
            CedModPluginState.NotPresent,
            CedModCompatibilityPolicy.Inspect(null),
            "Missing CedMod is not present");
        Equal(
            CedModPluginState.StockSync,
            CedModCompatibilityPolicy.Inspect(() => new Candidate(true).Config.CedMod.DisableFakeSyncing),
            "DisableFakeSyncing true selects stock sync");
        Equal(
            CedModPluginState.FakeSync,
            CedModCompatibilityPolicy.Inspect(() => new Candidate(false).Config.CedMod.DisableFakeSyncing),
            "DisableFakeSyncing false selects fake sync");
        Equal(
            CedModPluginState.Unreadable,
            CedModCompatibilityPolicy.Inspect(() => throw new NullReferenceException()),
            "Null CedMod config fails closed");
        Equal(
            CedModPluginState.Unreadable,
            CedModCompatibilityPolicy.Inspect(() => throw new MissingMemberException()),
            "Missing CedMod config path fails closed");
        Equal(
            CedModPluginState.Unreadable,
            CedModCompatibilityPolicy.Inspect(() => throw new InvalidCastException()),
            "Non-boolean CedMod setting fails closed");
        Equal(
            CedModPluginState.Unreadable,
            CedModCompatibilityPolicy.Inspect(() => { _ = new ThrowingCandidate().Config; return false; }),
            "Throwing CedMod getter fails closed");
    }

    private static void TestLoaderSelection()
    {
        CedModSelection selection = CedModCompatibilityPolicy.Select(
            CedModPluginState.NotPresent,
            CedModPluginState.NotPresent);
        Equal(CedModPluginState.NotPresent, selection.State, "No loader selection state");
        Equal(CedModCompatibilityReason.NotPresent, selection.Reason, "No loader selection reason");

        selection = CedModCompatibilityPolicy.Select(
            CedModPluginState.FakeSync,
            CedModPluginState.NotPresent);
        Equal(CedModPluginState.FakeSync, selection.State, "LabAPI fake sync selection");
        Equal(CedModCompatibilityReason.FakeSyncEnabled, selection.Reason, "LabAPI fake sync reason");

        selection = CedModCompatibilityPolicy.Select(
            CedModPluginState.NotPresent,
            CedModPluginState.FakeSync);
        Equal(CedModPluginState.FakeSync, selection.State, "Pure EXILED fake sync is reachable");
        Equal(CedModCompatibilityReason.FakeSyncEnabled, selection.Reason, "Pure EXILED fake sync reason");

        selection = CedModCompatibilityPolicy.Select(
            CedModPluginState.NotPresent,
            CedModPluginState.StockSync);
        Equal(CedModPluginState.StockSync, selection.State, "Pure EXILED stock sync is reachable");
        Equal(CedModCompatibilityReason.FakeSyncDisabled, selection.Reason, "Pure EXILED stock sync reason");

        selection = CedModCompatibilityPolicy.Select(
            CedModPluginState.StockSync,
            CedModPluginState.FakeSync);
        Equal(CedModPluginState.Unreadable, selection.State, "Dual loader installation fails closed");
        Equal(
            CedModCompatibilityReason.MultipleInstallations,
            selection.Reason,
            "Dual loader installation reason");

        selection = CedModCompatibilityPolicy.Select(
            CedModPluginState.Unreadable,
            CedModPluginState.NotPresent);
        Equal(CedModPluginState.Unreadable, selection.State, "Unreadable config selection");
        Equal(
            CedModCompatibilityReason.ConfigurationUnreadable,
            selection.Reason,
            "Unreadable config reason");
    }

    private static void TestModeResolution()
    {
        Equal(1, (int)CedModLookSyncMode.CedModFakeSync, "CedMod fake sync enum value");
        Equal(2, (int)CedModLookSyncMode.CedModUnsupported, "Unsupported enum value");
        Equal(3, (int)CedModLookSyncMode.StockHarmony, "Stock Harmony enum value");

        foreach (CedModPluginState labApi in Enum.GetValues(typeof(CedModPluginState)))
        foreach (CedModPluginState exiled in Enum.GetValues(typeof(CedModPluginState)))
        {
            CedModSelection selection = CedModCompatibilityPolicy.Select(labApi, exiled);
            bool ambiguous = labApi != CedModPluginState.NotPresent && exiled != CedModPluginState.NotPresent;
            bool unreadable = ambiguous || labApi == CedModPluginState.Unreadable || exiled == CedModPluginState.Unreadable;
            bool fake = labApi == CedModPluginState.FakeSync || exiled == CedModPluginState.FakeSync;
            string label = $"LabAPI={labApi}, EXILED={exiled}";
            CedModLookSyncPlan plan = CedModCompatibilityPolicy.Resolve(selection, true);
            Equal(unreadable ? CedModLookSyncMode.CedModUnsupported :
                fake ? CedModLookSyncMode.CedModFakeSync : CedModLookSyncMode.StockHarmony,
                plan.Mode, label + " selects only a validated patch");
            Equal(selection.Reason, plan.Reason, label + " preserves loader reason");
            plan = CedModCompatibilityPolicy.Resolve(selection, false);
            Equal(CedModLookSyncMode.CedModUnsupported, plan.Mode, label + " never uses an event fallback");
            Equal(unreadable ? selection.Reason : CedModCompatibilityReason.PatchUnavailable,
                plan.Reason, label + " preserves failure cause");
        }

        foreach (CedModSelection invalid in new[]
        {
            new CedModSelection((CedModPluginState)99, CedModCompatibilityReason.NotPresent),
            new CedModSelection(CedModPluginState.FakeSync, CedModCompatibilityReason.FakeSyncDisabled),
            new CedModSelection(CedModPluginState.StockSync, CedModCompatibilityReason.NotPresent),
            new CedModSelection(CedModPluginState.NotPresent, (CedModCompatibilityReason)99)
        })
        {
            CedModLookSyncPlan plan = CedModCompatibilityPolicy.Resolve(invalid, true);
            Equal(CedModLookSyncMode.CedModUnsupported, plan.Mode, "Invalid selection fails closed");
            Equal(CedModCompatibilityReason.ConfigurationUnreadable, plan.Reason, "Invalid selection reason");
        }
    }

    private static void TestLookSyncSelectionPolicy()
    {
        True(
            LookSyncSelectionPolicy.IsHarmonyModeActive(
                true,
                CedModLookSyncMode.StockHarmony),
            "Stock Harmony mode activates selector policy");
        True(
            LookSyncSelectionPolicy.IsHarmonyModeActive(
                true,
                CedModLookSyncMode.CedModFakeSync),
            "CedMod Harmony mode activates selector policy");
        True(
            !LookSyncSelectionPolicy.IsHarmonyModeActive(
                true,
                CedModLookSyncMode.CedModUnsupported),
            "Disabled sync keeps stale selector callbacks inert");
        True(
            !LookSyncSelectionPolicy.IsHarmonyModeActive(
                false,
                CedModLookSyncMode.StockHarmony),
            "Unregistered handler keeps selector inert");

        True(
            LookSyncSelectionPolicy.IsImmediatePairEligible(
                false, false, true, true, true, false, false),
            "Ordinary visible remote pair is immediately eligible");
        True(
            !LookSyncSelectionPolicy.IsImmediatePairEligible(
                true, false, true, true, true, false, false),
            "Invisible pair passes through");
        True(
            !LookSyncSelectionPolicy.IsImmediatePairEligible(
                false, true, true, true, true, false, false),
            "CedMod near-positioned pair passes through");
        True(
            !LookSyncSelectionPolicy.IsImmediatePairEligible(
                false, false, true, true, true, true, false),
            "Self pair passes through");
        True(
            !LookSyncSelectionPolicy.IsImmediatePairEligible(
                false, false, true, true, true, false, true),
            "Local target passes through");
        True(
            !LookSyncSelectionPolicy.IsImmediatePairEligible(
                false, false, false, true, true, false, false),
            "Missing receiver passes through");
        True(
            !LookSyncSelectionPolicy.IsImmediatePairEligible(
                false, false, true, false, true, false, false),
            "Missing target passes through");
        True(
            !LookSyncSelectionPolicy.IsImmediatePairEligible(
                false, false, true, true, false, false, false),
            "Missing movement module passes through");

        True(
            LookSyncSelectionPolicy.ShouldInstrumentSelector(
                true,
                CedModLookSyncMode.StockHarmony,
                false, false, true, true, true, false, false,
                true, true),
            "Active visible Harmony pair enters measured selector path");
        True(
            !LookSyncSelectionPolicy.ShouldInstrumentSelector(
                true,
                CedModLookSyncMode.CedModUnsupported,
                false, false, true, true, true, false, false,
                true, true),
            "Disabled sync is excluded from selector instrumentation");
        True(
            !LookSyncSelectionPolicy.ShouldInstrumentSelector(
                true,
                CedModLookSyncMode.StockHarmony,
                true, false, true, true, true, false, false,
                true, true),
            "Immediately ineligible pair is excluded from selector instrumentation");
        True(
            !LookSyncSelectionPolicy.ShouldInstrumentSelector(
                true,
                CedModLookSyncMode.StockHarmony,
                false, false, true, true, true, false, false,
                false, true),
            "Disabled runtime is excluded from selector instrumentation");
        True(
            !LookSyncSelectionPolicy.ShouldInstrumentSelector(
                true,
                CedModLookSyncMode.StockHarmony,
                false, false, true, true, true, false, false,
                true, false),
            "Runtime without active look targets is excluded from selector instrumentation");

        True(
            LookSyncSelectionPolicy.IsRuntimeTargetActive(true, true, true),
            "Enabled active runtime target is eligible");
        True(
            !LookSyncSelectionPolicy.IsRuntimeTargetActive(false, true, true),
            "Inactive runtime passes through");
        True(
            !LookSyncSelectionPolicy.IsRuntimeTargetActive(true, false, true),
            "Runtime without active targets passes through");
        True(
            !LookSyncSelectionPolicy.IsRuntimeTargetActive(true, true, false),
            "Stale inactive target passes through");

        True(
            LookSyncSelectionPolicy.IsViewerAllowed(false, false),
            "Ordinary receiver does not require spectator permission");
        True(
            !LookSyncSelectionPolicy.IsViewerAllowed(true, false),
            "Disallowed spectator passes through");
        True(
            LookSyncSelectionPolicy.IsViewerAllowed(true, true),
            "Allowed spectator receives presentation look");

        True(
            LookSyncSelectionPolicy.IsTargetStateCurrent(true, true, true, true),
            "Current tracker and FPC module are eligible");
        True(
            !LookSyncSelectionPolicy.IsTargetStateCurrent(false, true, true, true),
            "Missing or disposed tracker passes through");
        True(
            !LookSyncSelectionPolicy.IsTargetStateCurrent(true, false, true, true),
            "Non-FPC role passes through");
        True(
            !LookSyncSelectionPolicy.IsTargetStateCurrent(true, true, false, true),
            "Role movement-module change passes through");
        True(
            !LookSyncSelectionPolicy.IsTargetStateCurrent(true, true, true, false),
            "Stale live-look instance passes through");

        True(
            !LookSyncSelectionPolicy.HasPresentationOffset(0f, 0f, 0f, 0f),
            "Both-zero offset state passes through");
        True(
            LookSyncSelectionPolicy.HasPresentationOffset(2f, -1f, 2f, -1f),
            "Unchanged nonzero effective offset still uses presentation look");
        True(
            LookSyncSelectionPolicy.HasPresentationOffset(0f, 0f, 2f, -1f),
            "Return-to-zero state uses presentation look");
        True(
            !LookSyncSelectionPolicy.HasPresentationOffset(float.NaN, 0f, 1f, 0f),
            "Non-finite next offset passes through");
        True(
            !LookSyncSelectionPolicy.HasPresentationOffset(1f, 0f, float.PositiveInfinity, 0f),
            "Non-finite last offset passes through");
    }

    private static void True(bool condition, string name)
    {
        _assertions++;
        if (!condition)
            throw new InvalidOperationException(name);
    }

    private static void Equal<T>(T expected, T actual, string name)
    {
        _assertions++;
        if (!Equals(expected, actual))
            throw new InvalidOperationException(
                name + ": expected " + expected + ", got " + actual);
    }

    private sealed class Candidate
    {
        public Candidate(bool disableFakeSyncing)
        {
            Config = new CandidateConfig(disableFakeSyncing);
        }

        public CandidateConfig Config { get; }
    }

    private sealed class CandidateConfig
    {
        public CandidateConfig(bool disableFakeSyncing)
        {
            CedMod = new CandidateCedModConfig(disableFakeSyncing);
        }

        public CandidateCedModConfig CedMod { get; }
    }

    private sealed class CandidateCedModConfig
    {
        public CandidateCedModConfig(bool disableFakeSyncing)
        {
            DisableFakeSyncing = disableFakeSyncing;
        }

        public bool DisableFakeSyncing { get; }
    }

    private sealed class NullConfigCandidate
    {
        public object Config => null;
    }

    private sealed class MissingPathCandidate
    {
        public object SomethingElse => new object();
    }

    private sealed class WrongLeafCandidate
    {
        public WrongLeafConfig Config { get; } = new WrongLeafConfig();
    }

    private sealed class WrongLeafConfig
    {
        public WrongLeafCedModConfig CedMod { get; } = new WrongLeafCedModConfig();
    }

    private sealed class WrongLeafCedModConfig
    {
        public string DisableFakeSyncing => "false";
    }

    private sealed class ThrowingCandidate
    {
        public object Config => throw new InvalidOperationException("test getter failure");
    }
}
