using System;
using System.Collections.Generic;
using Talky.Performance;
using Talky.Settings;
using Talky.Voice;

namespace Talky.Tests;

internal static class Program
{
    private static int _assertions;
    private static double _measurementSink;

    private static int Main()
    {
        try
        {
            TestRollingVoiceEnergy();
            _assertions += RollingSpeechPercentilesTests.Run();
            _assertions += CedModCompatibilityTests.Run();
            TestVoicePresentationState();
            TestConfigurationAndPolicy();
            TestRecentSpeakerExpiry();
            TestGlanceSelectionEquivalence();
            TestGovernor();
            TestGovernorModesAndBoundaries();
            TestGovernorRecoveryHysteresis();
            TestGovernorRecoveryProbeLifecycle();
            TestGovernorFullRecoverySequence();
            TestProfiler();
            TestMetricCatalogAndSummary();

            Console.WriteLine("PASS: " + _assertions + " deterministic assertions.");
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine("FAIL: " + exception);
            return 1;
        }
    }

    private static void TestRollingVoiceEnergy()
    {
        const int capacity = 4800;
        RollingVoiceEnergy rolling = new RollingVoiceEnergy(capacity);
        float[] reference = new float[capacity];
        float[] packet = new float[480];
        Random random = new Random(1337);
        int writeIndex = 0;

        Equal(capacity, rolling.Capacity, "RMS capacity");
        Equal(0, rolling.ValidSampleCount, "RMS starts without valid samples");
        True(!rolling.IsWindowFull, "RMS starts with an incomplete window");
        Near(0d, rolling.MeanSquare, 0d, "Initial mean square");
        Near(0d, rolling.RootMeanSquare, 0d, "Initial RMS");
        Near(0d, rolling.PresentationMeanSquare, 0d, "Initial presentation mean square");
        Near(0d, rolling.PresentationRootMeanSquare, 0d, "Initial presentation RMS");
        True(double.IsNegativeInfinity(rolling.Decibels), "Silence is negative infinity dB");

        for (int packetIndex = 0; packetIndex < 80; packetIndex++)
        {
            int count = 80 + random.Next(packet.Length - 79);
            for (int i = 0; i < count; i++)
                packet[i] = (float)(random.NextDouble() * 2d - 1d);

            rolling.Write(packet, count);
            for (int i = 0; i < count; i++)
            {
                float value = packet[i];
                reference[writeIndex] = value * value;
                writeIndex++;
                if (writeIndex == capacity)
                    writeIndex = 0;
            }

            double sum = 0d;
            for (int i = 0; i < reference.Length; i++)
                sum += reference[i];
            AssertRollingEnergy(sum, capacity, rolling, "Random rolling equivalence");
        }

        rolling.Reset();
        Near(0d, rolling.SumSquares, 0d, "Sum reset");
        Near(0d, rolling.MeanSquare, 0d, "Mean square reset");
        Near(0d, rolling.RootMeanSquare, 0d, "RMS reset");
        Equal(0, rolling.ValidSampleCount, "Reset clears valid sample count");
        True(!rolling.IsWindowFull, "Reset clears full-window state");

        for (int i = 0; i < packet.Length; i++)
            packet[i] = 0.25f;
        rolling.Write(packet, packet.Length);
        Equal(480, rolling.ValidSampleCount, "Partial window tracks valid samples");
        True(!rolling.IsWindowFull, "One packet does not fill the presentation window");
        Near(0.00625d, rolling.MeanSquare, 1e-10d, "Calibration mean square retains zero-filled divisor");
        Near(0.0625d, rolling.PresentationMeanSquare, 1e-10d, "Presentation mean square uses valid samples");
        Near(0.25d, rolling.PresentationRootMeanSquare, 1e-10d, "Presentation RMS has no gap ramp");
        for (int packetIndex = 1; packetIndex < 10; packetIndex++)
            rolling.Write(packet, packet.Length);
        Equal(capacity, rolling.ValidSampleCount, "Ten packets fill the rolling window");
        True(rolling.IsWindowFull, "Full-window state is exposed");
        Near(rolling.MeanSquare, rolling.PresentationMeanSquare, 0d, "Full presentation and calibration means converge");
        rolling.Reset();

        Throws<ArgumentNullException>(() => rolling.Write(null, 0), "RMS rejects null samples");
        Throws<ArgumentOutOfRangeException>(() => rolling.Write(packet, -1), "RMS rejects negative count");
        Throws<ArgumentOutOfRangeException>(
            () => rolling.Write(packet, -1, 1),
            "RMS rejects negative offset");
        Throws<ArgumentOutOfRangeException>(
            () => rolling.Write(packet, 1, packet.Length),
            "RMS rejects offset/count overflow");
        rolling.Write(packet, packet.Length, 0);

        VerifyRollingEnergyMixedWrites(1);
        VerifyRollingEnergyMixedWrites(479);
        VerifyRollingEnergyMixedWrites(480);
        VerifyRollingEnergyMixedWrites(481);
        VerifyRollingEnergyMixedWrites(960);
        VerifyRollingEnergyMixedWrites(4800);
        VerifyRollingEnergyResetIsolation();
        VerifyRollingEnergyGenerationWrap();

        rolling.Write(packet, packet.Length);
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            rolling.Write(packet, packet.Length);
            _measurementSink += rolling.RootMeanSquare;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Equal(0L, allocated, "Rolling RMS steady-state allocation");
    }

    private static void VerifyRollingEnergyMixedWrites(int capacity)
    {
        int[] counts =
        {
            0, 1, Math.Min(479, capacity + 7), 480, 120, 360,
            2, Math.Max(1, capacity * 2 + 17), 479, 1, 480,
        };
        int largestCount = 0;
        for (int i = 0; i < counts.Length; i++)
            largestCount = Math.Max(largestCount, counts[i]);

        const int offset = 3;
        float[] input = new float[largestCount + offset];
        float[] reference = new float[capacity];
        RollingVoiceEnergy rolling = new RollingVoiceEnergy(capacity);
        Random random = new Random(9000 + capacity);
        int writeIndex = 0;
        for (int operation = 0; operation < counts.Length; operation++)
        {
            int count = counts[operation];
            for (int i = 0; i < count; i++)
            {
                double value = random.NextDouble() * 2d - 1d;
                input[offset + i] = (float)value;
            }

            rolling.Write(input, offset, count);
            for (int i = 0; i < count; i++)
            {
                float sample = input[offset + i];
                reference[writeIndex] = sample * sample;
                writeIndex++;
                if (writeIndex == capacity)
                    writeIndex = 0;
            }

            double expectedSum = 0d;
            for (int i = 0; i < reference.Length; i++)
                expectedSum += reference[i];
            AssertRollingEnergy(
                expectedSum,
                capacity,
                rolling,
                "Mixed rolling equivalence capacity=" + capacity + " operation=" + operation);
        }
    }

    private static void VerifyRollingEnergyResetIsolation()
    {
        const int capacity = 4800;
        RollingVoiceEnergy rolling = new RollingVoiceEnergy(capacity);
        float[] high = new float[480];
        for (int i = 0; i < high.Length; i++)
            high[i] = 1f;
        for (int i = 0; i < capacity / high.Length + 3; i++)
            rolling.Write(high, high.Length);

        for (int reset = 0; reset < 8; reset++)
        {
            rolling.Reset();
            Near(0d, rolling.SumSquares, 0d, "O(1) reset hides stale sum");
            float[] quiet = new float[480];
            int count = reset % 3 == 0 ? 1 : reset % 3 == 1 ? 479 : 480;
            for (int i = 0; i < count; i++)
                quiet[i] = 0.01f * (i % 2 == 0 ? 1f : -1f);
            rolling.Write(quiet, 0, count);

            double expectedSum = 0d;
            for (int i = 0; i < count; i++)
                expectedSum += quiet[i] * quiet[i];
            AssertRollingEnergy(
                expectedSum,
                capacity,
                rolling,
                "O(1) reset ignores stale samples cycle=" + reset);
        }

        float[] steadyPacket = new float[480];
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            rolling.Reset();
            rolling.Write(steadyPacket, steadyPacket.Length);
            _measurementSink += rolling.MeanSquare;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Equal(0L, allocated, "Rolling RMS reset path allocation");
    }

    private static void VerifyRollingEnergyGenerationWrap()
    {
        RollingVoiceEnergy rolling = new RollingVoiceEnergy(480);
        System.Reflection.FieldInfo generation = typeof(RollingVoiceEnergy).GetField(
            "_generation",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        True(generation != null, "Rolling RMS generation field is discoverable for wrap test");
        generation.SetValue(rolling, int.MaxValue);
        rolling.Reset();

        float[] packet = new float[480];
        for (int i = 0; i < packet.Length; i++)
            packet[i] = 0.25f;
        rolling.Write(packet, packet.Length);
        AssertRollingEnergy(30d, 480, rolling, "Generation wrap resets block metadata");
    }

    private static void AssertRollingEnergy(
        double expectedSum,
        int capacity,
        RollingVoiceEnergy rolling,
        string name)
    {
        double sumTolerance = Math.Max(1e-10d, Math.Abs(expectedSum) * 1e-8d);
        Near(expectedSum, rolling.SumSquares, sumTolerance, name + " sum");
        double expectedMeanSquare = expectedSum / capacity;
        double meanTolerance = Math.Max(
            1e-12d,
            Math.Abs(expectedMeanSquare) * 1e-8d);
        Near(expectedMeanSquare, rolling.MeanSquare, meanTolerance, name + " mean square");
        double expectedRms = Math.Sqrt(expectedMeanSquare);
        Near(expectedRms, rolling.RootMeanSquare, 1e-8d, name + " RMS");
        double expectedDecibels = expectedRms > 0d
            ? 20d * Math.Log10(expectedRms)
            : double.NegativeInfinity;
        if (double.IsNegativeInfinity(expectedDecibels))
            True(double.IsNegativeInfinity(rolling.Decibels), name + " dB silence");
        else
            Near(expectedDecibels, rolling.Decibels, 1e-7d, name + " dB");
    }

    private static void TestVoicePresentationState()
    {
        VoicePresentationState presentation = new VoicePresentationState();

        Near(0d, presentation.RootMeanSquare, 0d, "Voice presentation starts silent");
        Near(0d, presentation.MeanSquare, 0d, "Voice presentation starts with zero mean square");
        Near(-1d, presentation.LastActivitySeconds, 0d, "Voice presentation starts inactive");
        True(!presentation.WasRecentlyActive(0d, 500d), "Empty voice presentation is inactive");

        True(!presentation.TryPresent(0, 0.9d, 9d), "Failed decode does not refresh presentation");
        Near(0d, presentation.RootMeanSquare, 0d, "Failed decode leaves presentation silent");
        Near(-1d, presentation.LastActivitySeconds, 0d, "Failed decode leaves activity unchanged");

        True(presentation.TryPresent(480, 0.125d, 10d), "Decoded packet presents voice");
        Near(0.125d, presentation.RootMeanSquare, 0d, "Presentation copies decoded RMS");
        Near(0.015625d, presentation.MeanSquare, 0d, "Legacy presentation derives mean square");
        Near(10d, presentation.LastActivitySeconds, 0d, "Presentation copies packet time");
        True(presentation.WasRecentlyActive(10.499d, 500d), "Voice presentation active inside expiry");
        True(!presentation.WasRecentlyActive(10.501d, 500d), "Voice presentation expires outside duration");

        True(presentation.TryPresent(480, 0.75d, 11d), "Second source presents voice");
        Near(0.75d, presentation.RootMeanSquare, 0d, "Latest source snapshot wins shared proxy");
        Near(11d, presentation.LastActivitySeconds, 0d, "Latest source timestamp wins shared proxy");

        VoicePresentationState oldProxy = new VoicePresentationState();
        VoicePresentationState newProxy = new VoicePresentationState();
        oldProxy.TryPresent(480, 0.25d, 20d);
        newProxy.TryPresent(480, 0.5d, 20.1d);
        Near(0.25d, oldProxy.RootMeanSquare, 0d, "Old proxy retains its final snapshot");
        Near(0.5d, newProxy.RootMeanSquare, 0d, "New proxy receives the next snapshot");
        True(!oldProxy.WasRecentlyActive(20.501d, 500d), "Old proxy naturally expires");

        True(
            presentation.TryPresentMeanSquare(480, 0.0625d, 21d),
            "Mean-square presentation accepts decoded voice");
        Near(0.0625d, presentation.MeanSquare, 0d, "Presentation copies mean square");
        Near(0.25d, presentation.RootMeanSquare, 0d, "Presentation lazily derives public RMS");
        True(
            !presentation.TryPresentMeanSquare(480, double.NaN, 22d),
            "Mean-square presentation rejects non-finite energy");
        True(
            !presentation.TryPresentMeanSquare(480, -0.1d, 22d),
            "Mean-square presentation rejects negative energy");
        Near(0.0625d, presentation.MeanSquare, 0d, "Rejected mean square keeps prior snapshot");

        presentation.TryPresent(480, 0.1d, 30d);
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            presentation.TryPresent(480, (i & 1) == 0 ? 0.1d : 0.9d, i);
            if (presentation.WasRecentlyActive(i, 500d))
                _measurementSink += presentation.RootMeanSquare;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Equal(0L, allocated, "Voice presentation steady-state allocation");

        allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            presentation.TryPresentMeanSquare(
                480,
                (i & 1) == 0 ? 0.01d : 0.81d,
                i);
            _measurementSink += presentation.MeanSquare;
            if ((i & 3) == 0)
                _measurementSink += presentation.RootMeanSquare;
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Equal(0L, allocated, "Mean-square presentation steady-state allocation");

        presentation.Reset();
        Near(0d, presentation.MeanSquare, 0d, "Voice presentation reset clears mean square");
        Near(0d, presentation.RootMeanSquare, 0d, "Voice presentation reset clears RMS");
        Near(-1d, presentation.LastActivitySeconds, 0d, "Voice presentation reset clears activity");
    }

    private static void TestConfigurationAndPolicy()
    {
        PerformanceConfig defaults = new PerformanceConfig();
        Equal(PerformanceMode.Automatic, defaults.Mode, "Default mode");
        Equal(PerformanceTier.Full, defaults.FixedTier, "Default fixed tier");
        Near(1d, defaults.TalkyBudgetMsPerFrame, 0d, "Default soft budget");
        Near(3d, defaults.HardTalkyBudgetMsPerFrame, 0d, "Default hard budget");
        Near(25d, defaults.ServerP95DegradeMs, 0d, "Default server degrade");
        Near(33.3d, defaults.ServerP95EmergencyMs, 0d, "Default server emergency");
        Near(20d, defaults.ServerP95RecoveryMs, 0d, "Default server recovery");
        Equal(2, defaults.EvaluationWindowSeconds, "Default window");
        Equal(3, defaults.ConsecutiveBreachWindows, "Default soft windows");
        Equal(2, defaults.EmergencyBreachWindows, "Default emergency windows");
        Equal(15, defaults.WarmupSeconds, "Default warmup");
        Equal(20, defaults.TransitionCooldownSeconds, "Default transition cooldown");
        Equal(90, defaults.RecoveryHealthySeconds, "Default recovery duration");
        Near(0.5d, defaults.RecoveryBudgetRatio, 0d, "Default recovery ratio");
        Equal(60, defaults.RecoveryCooldownSeconds, "Default recovery cooldown");
        Equal(10, defaults.RecoveryProbeSeconds, "Default recovery probe");
        Equal(20, defaults.EconomyFaceHz, "Default economy face rate");
        Equal(10, defaults.EconomyGlanceHz, "Default economy glance rate");
        Equal(30, defaults.EconomyLookHz, "Default economy look rate");
        Equal(15, defaults.MinimumFaceHz, "Default minimum face rate");
        Equal(300, defaults.SummaryLogIntervalSeconds, "Default summary interval");

        PerformanceConfig invalid = new PerformanceConfig
        {
            TalkyBudgetMsPerFrame = double.NaN,
            HardTalkyBudgetMsPerFrame = -1d,
            ServerP95DegradeMs = 30d,
            ServerP95EmergencyMs = 10d,
            ServerP95RecoveryMs = 100d,
            EvaluationWindowSeconds = 0,
            RecoveryBudgetRatio = 2d,
            RecoveryProbeSeconds = 1,
            EconomyFaceHz = 8,
            MinimumFaceHz = 60,
            SummaryLogIntervalSeconds = -1,
        };
        PerformanceConfigValidationResult validation = PerformanceConfigValidator.Validate(invalid);
        True(validation.WasCorrected, "Invalid config reports corrections");
        True(validation.CorrectionSummary.Contains(nameof(invalid.TalkyBudgetMsPerFrame)), "Correction names budget");
        Near(1d, validation.Config.TalkyBudgetMsPerFrame, 0d, "NaN budget fallback");
        True(validation.Config.HardTalkyBudgetMsPerFrame >= validation.Config.TalkyBudgetMsPerFrame, "Hard >= soft");
        True(validation.Config.ServerP95EmergencyMs >= validation.Config.ServerP95DegradeMs, "Emergency >= degrade");
        True(validation.Config.ServerP95RecoveryMs <= validation.Config.ServerP95DegradeMs, "Recovery <= degrade");
        True(validation.Config.MinimumFaceHz <= validation.Config.EconomyFaceHz, "Floor rate <= economy");
        True(validation.Config.MinimumFaceHz >= 15, "Face floor cannot be configured below 15Hz");
        True(validation.Config.EconomyFaceHz >= 15, "Economy face rate cannot undercut hard floor");
        Equal(10, validation.Config.RecoveryProbeSeconds, "Recovery probe enforces ten-second minimum");
        Equal(0, validation.Config.SummaryLogIntervalSeconds, "Invalid summary interval falls back off");
        PerformanceConfig customProbe = new PerformanceConfig { RecoveryProbeSeconds = 45 };
        Equal(45, customProbe.Clone().RecoveryProbeSeconds, "Recovery probe clone preserves custom value");
        Equal(
            45,
            PerformanceConfigValidator.Validate(customProbe).Config.RecoveryProbeSeconds,
            "Recovery probe validation preserves in-range custom value");
        Equal(
            60,
            PerformanceConfigValidator.Validate(
                new PerformanceConfig { RecoveryProbeSeconds = 61 }).Config.RecoveryProbeSeconds,
            "Recovery probe respects its configured time limit");

        Config root = new Config();
        True(!TalkyConfigValidator.ValidateAndApply(root).WasCorrected, "Default root config requires no corrections");
        Config migrated = new Config { PreferHarmonyLookSync = false };
        True(TalkyConfigValidator.ValidateAndApply(migrated).CorrectionSummary.Contains("prefer_harmony_look_sync"),
            "Legacy opt-out reports the change to Harmony");
        True(!TalkyConfigValidator.ValidateAndApply(migrated).WasCorrected,
            "Legacy migration warning runs once per loaded configuration");

        Config invalidRoot = new Config
        {
            LowDbThreshold = double.NaN,
            HighDbThreshold = double.NegativeInfinity,
            EmotionResetTime = -1,
            SpeechUpdateInterval = float.NaN,
            MiniumDamageForReaction = -5,
            HeadBobAmount = -10f,
            GlaceRange = -7f,
            GlaceFov = 500f,
            GlaceGain = float.PositiveInfinity,
            GlanceMaxYaw = -40f,
            GlanceMaxPitch = 120f,
            GlanceMaxDuration = -1,
        };
        TalkyConfigValidationResult rootValidation =
            TalkyConfigValidator.ValidateAndApply(invalidRoot);
        True(rootValidation.WasCorrected, "Invalid root config reports corrections");
        True(rootValidation.CorrectionSummary.Contains(nameof(invalidRoot.GlanceMaxYaw)), "Root correction names yaw");
        Near(-80d, invalidRoot.LowDbThreshold, 0d, "Invalid low dB uses default");
        Near(-30d, invalidRoot.HighDbThreshold, 0d, "Invalid high dB uses default");
        Equal(0, invalidRoot.EmotionResetTime, "Negative emotion reset clamps to zero");
        Near(0.033d, invalidRoot.SpeechUpdateInterval, 1e-7d, "Invalid speech interval uses default");
        Equal(0, invalidRoot.MiniumDamageForReaction, "Negative damage threshold clamps to zero");
        Near(0d, invalidRoot.HeadBobAmount, 0d, "Negative head bob clamps to zero");
        Near(0d, invalidRoot.GlaceRange, 0d, "Negative glance range clamps to zero");
        Near(360d, invalidRoot.GlaceFov, 0d, "Glance FOV respects angular domain");
        Near(1.5d, invalidRoot.GlaceGain, 0d, "Invalid glance gain uses default");
        Near(0d, invalidRoot.GlanceMaxYaw, 0d, "Negative glance yaw clamps to zero");
        Near(90d, invalidRoot.GlanceMaxPitch, 0d, "Glance pitch respects angular domain");
        Equal(0L, invalidRoot.GlanceMaxDuration, "Negative glance duration clamps to zero");
        EffectivePerformancePolicy full = EffectivePerformancePolicy.Create(root, PerformanceTier.Full);
        True(full.FaceAnimationEnabled && full.DecodeVoiceEnabled, "Full face and decode");
        True(full.HeadBobbingEnabled && full.GlancingEnabled, "Full configured head features");
        Near(0.033d, full.FaceIntervalSeconds, 1e-7d, "Full configured face interval");
        Near(0.05d, full.GlanceIntervalSeconds, 1e-7d, "Full glance interval");
        Near(0d, full.LookIntervalSeconds, 0d, "Full look runs per frame");

        EffectivePerformancePolicy economy = EffectivePerformancePolicy.Create(root, PerformanceTier.Economy);
        Near(0.05d, economy.FaceIntervalSeconds, 1e-7d, "Economy face at most 20Hz");
        Near(0.10d, economy.GlanceIntervalSeconds, 1e-7d, "Economy glance at most 10Hz");
        Near(1d / 30d, economy.LookIntervalSeconds, 1e-7d, "Economy look at most 30Hz");
        True(!economy.SpectatorHeadMovementsEnabled, "Economy suppresses spectator delivery");

        EffectivePerformancePolicy noGlance = EffectivePerformancePolicy.Create(root, PerformanceTier.NoGlancing);
        True(!noGlance.GlancingEnabled && noGlance.HeadBobbingEnabled, "NoGlancing preserves head bob");

        EffectivePerformancePolicy faceOnly = EffectivePerformancePolicy.Create(root, PerformanceTier.FaceOnly);
        True(!faceOnly.HeadMovementEnabled, "FaceOnly suppresses head movement");
        True(faceOnly.FaceAnimationEnabled, "FaceOnly preserves face");

        EffectivePerformancePolicy floor = EffectivePerformancePolicy.Create(root, PerformanceTier.FaceOnlyReducedRate);
        Near(1d / 15d, floor.FaceIntervalSeconds, 1e-7d, "Face floor is 15Hz");
        True(floor.FaceAnimationEnabled && floor.DecodeVoiceEnabled, "Floor preserves face decode");

        Config invalidFloorRoot = new Config();
        invalidFloorRoot.Performance.EconomyFaceHz = 1;
        invalidFloorRoot.Performance.MinimumFaceHz = 1;
        Near(
            1d / 15d,
            EffectivePerformancePolicy.Create(invalidFloorRoot, PerformanceTier.FaceOnlyReducedRate).FaceIntervalSeconds,
            1e-7d,
            "Effective policy enforces 15Hz even before corrected config is applied");

        root.EnableHeadBobbing = false;
        root.EnableGlancing = false;
        root.EnabledSpectatorHeadMovements = false;
        root.EnableReactionOnHurt = false;
        root.EnableEmoteOnConsumables = false;
        full = EffectivePerformancePolicy.Create(root, PerformanceTier.Full);
        True(!full.HeadBobbingEnabled && !full.GlancingEnabled, "Policy never re-enables configured-off features");

        foreach (PerformanceTier tier in Enum.GetValues(typeof(PerformanceTier)))
        {
            EffectivePerformancePolicy policy = EffectivePerformancePolicy.Create(root, tier);
            True(policy.FaceAnimationEnabled && policy.DecodeVoiceEnabled, tier + " preserves voice-driven faces");
            True(!policy.HeadBobbingEnabled, tier + " does not re-enable head bob");
            True(!policy.GlancingEnabled, tier + " does not re-enable glancing");
            True(!policy.SpectatorHeadMovementsEnabled, tier + " does not re-enable spectator delivery");
            True(!policy.FaceReactionsEnabled, tier + " does not re-enable reactions");
            True(!policy.ConsumableEmotesEnabled, tier + " does not re-enable consumable emotes");
        }

        root.EnabledSpectatorHeadMovements = true;
        True(
            EffectivePerformancePolicy.Create(root, PerformanceTier.Full).SpectatorHeadMovementsEnabled,
            "Full tier respects configured spectator delivery");
        True(
            !EffectivePerformancePolicy.Create(root, PerformanceTier.Economy).SpectatorHeadMovementsEnabled,
            "Economy suppresses configured spectator delivery");
    }

    private static void TestRecentSpeakerExpiry()
    {
        const double now = 10d;
        const double durationMilliseconds = 1000d;

        True(!IsRecentSpeech(-1d, now, durationMilliseconds), "Never-spoken player is not recent");
        True(IsRecentSpeech(9d, now, durationMilliseconds), "Exact expiry boundary remains recent");
        True(!IsRecentSpeech(8.999d, now, durationMilliseconds), "Speaker expires immediately beyond boundary");
        True(IsRecentSpeech(9.75d, now, durationMilliseconds), "Speaker inside window remains recent");

        TestRecentSpeakerSet set = new TestRecentSpeakerSet();
        TestSpeaker exactBoundary = new TestSpeaker(1, 9d);
        TestSpeaker expired = new TestSpeaker(2, 8.999d);
        TestSpeaker newest = new TestSpeaker(3, 9.75d);
        TestSpeaker never = new TestSpeaker(4, -1d);

        True(set.Add(exactBoundary), "Recent set adds a speaker");
        True(set.Add(expired), "Recent set adds expired entry before pruning");
        True(set.Add(newest), "Recent set adds newest speaker");
        True(set.Add(never), "Recent set adds never-spoken entry before pruning");
        True(!set.Add(newest), "Recent set rejects duplicate speaker");

        set.Prune(now, durationMilliseconds);
        Equal(2, set.Count, "Prune keeps only recent speakers");
        True(set.Contains(exactBoundary) && set.Contains(newest), "Prune keeps boundary and newest speakers");
        Equal(-1, expired.Index, "Prune clears expired dense index");
        Equal(-1, never.Index, "Prune clears never-spoken dense index");
        set.AssertDenseIndices();

        exactBoundary.LastPacketSeconds = 8d;
        set.Prune(now, durationMilliseconds);
        Equal(1, set.Count, "Second prune expires prior boundary speaker");
        True(set.Contains(newest), "Swap removal preserves remaining speaker");
        Equal(0, newest.Index, "Swap removal repairs moved dense index");
        Equal(-1, exactBoundary.Index, "Swap removal clears removed dense index");
    }

    private static void TestGlanceSelectionEquivalence()
    {
        const double now = 20d;
        const double recentMilliseconds = 1000d;
        Random random = new Random(8128);

        for (int scene = 0; scene < 80; scene++)
        {
            int playerCount = 4 + random.Next(37);
            GlancePlayer[] players = new GlancePlayer[playerCount];
            for (int i = 0; i < players.Length; i++)
            {
                double x = random.NextDouble() * 18d - 9d;
                double y = random.NextDouble() * 4d - 2d;
                double z = random.NextDouble() * 18d - 9d;
                bool recent = random.Next(4) == 0;
                players[i] = new GlancePlayer(
                    i + 1,
                    x,
                    y,
                    z,
                    x,
                    y + 1.6d,
                    z,
                    recent ? now - random.NextDouble() * 0.999d : now - 1.001d - random.NextDouble(),
                    true);
            }

            int[] recentIndices = BuildRecentIndices(players, now, recentMilliseconds);
            for (int viewer = 0; viewer < players.Length; viewer++)
            {
                GlanceSelection brute = SelectGlanceBruteForce(
                    players,
                    viewer,
                    now,
                    recentMilliseconds,
                    7d,
                    140d);
                GlanceSelection indexed = SelectGlanceIndexed(
                    players,
                    recentIndices,
                    viewer,
                    now,
                    recentMilliseconds,
                    7d,
                    140d);

                Equal(brute.PlayerId, indexed.PlayerId, "Indexed glance chooses brute-force target");
                Near(brute.Score, indexed.Score, 1e-12d, "Indexed glance preserves target score");
                True(
                    indexed.CandidateVisits <= brute.CandidateVisits,
                    "Indexed glance never visits more candidates than brute force");
            }
        }

        GlancePlayer[] boundary =
        {
            new GlancePlayer(1, 0d, 0d, 0d, 0d, 1.6d, 0d, now, true),
            new GlancePlayer(2, 0d, 0d, 4d, 0d, 1.6d, 4d, now - 1d, true),
            new GlancePlayer(3, 0d, 0d, -2d, 0d, 1.6d, -2d, now, true),
            new GlancePlayer(4, 8d, 0d, 1d, 8d, 1.6d, 1d, now, true),
            new GlancePlayer(5, 1d, 0d, 3d, 1d, 1.6d, 3d, now - 1.001d, true),
        };
        int[] boundaryRecent = BuildRecentIndices(boundary, now, recentMilliseconds);
        GlanceSelection boundaryBrute = SelectGlanceBruteForce(
            boundary, 0, now, recentMilliseconds, 7d, 140d);
        GlanceSelection boundaryIndexed = SelectGlanceIndexed(
            boundary, boundaryRecent, 0, now, recentMilliseconds, 7d, 140d);
        Equal(2, boundaryBrute.PlayerId, "Boundary scene selects exact-expiry frontal speaker");
        Equal(boundaryBrute.PlayerId, boundaryIndexed.PlayerId, "Boundary indexed selection matches");
    }

    private static void TestGovernor()
    {
        PerformanceConfig config = FastGovernorConfig();
        AdaptivePerformanceGovernor governor = new AdaptivePerformanceGovernor(config, 0d);
        GovernorSample soft = new GovernorSample(1.1d, 16d, true);

        True(!governor.Evaluate(soft, 2d).Changed, "Soft breach 1 waits");
        True(!governor.Evaluate(soft, 4d).Changed, "Soft breach 2 waits");
        GovernorDecision decision = governor.Evaluate(soft, 6d);
        True(decision.Changed, "Soft breach 3 degrades");
        Equal(PerformanceTier.Economy, governor.CurrentTier, "Soft degradation one tier");
        Equal(GovernorReason.SoftTalkyBudget, decision.Reason, "Talky attribution");

        governor = new AdaptivePerformanceGovernor(config, 0d);
        decision = governor.Evaluate(new GovernorSample(3.1d, 16d, true), 2d);
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Hard Talky jump");
        Equal(GovernorReason.HardTalkyBudget, decision.Reason, "Hard Talky reason");
        decision = governor.Evaluate(new GovernorSample(3.1d, 16d, true), 4d);
        Equal(PerformanceTier.FaceOnlyReducedRate, governor.CurrentTier, "Continued hard pressure reaches face rate floor");
        decision = governor.Evaluate(new GovernorSample(3.1d, 16d, true), 6d);
        True(decision.PressureAtFloor && !decision.Changed, "Pressure at hard face floor is reported");

        governor = new AdaptivePerformanceGovernor(config, 0d);
        True(!governor.Evaluate(new GovernorSample(0.1d, 34d, true), 2d).Changed, "Server emergency waits one");
        decision = governor.Evaluate(new GovernorSample(0.1d, 34d, true), 4d);
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Server emergency jump");
        Equal(GovernorReason.ServerEmergency, decision.Reason, "Server-only attribution");

        governor.ResetForRound(10d);
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Round reset preserves tier");

        GovernorSample healthy = new GovernorSample(0.25d, 16d, true);
        True(!governor.Evaluate(healthy, 12d).Changed, "Recovery healthy window 1");
        decision = governor.Evaluate(healthy, 14d);
        True(decision.Changed, "Recovery probe starts after configured healthy duration");
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Recovery probe restores one tier");
        Equal(PerformanceTier.FaceOnly, governor.CommittedTier, "Recovery probe retains committed tier");
        True(governor.IsRecoveryProbeActive, "Recovery remains provisional during observation");

        governor.Evaluate(healthy, 16d);
        governor.Evaluate(healthy, 18d);
        governor.Evaluate(healthy, 20d);
        governor.Evaluate(healthy, 22d);
        decision = governor.Evaluate(healthy, 24d);
        Equal(GovernorReason.RecoveryProbeSucceeded, decision.Reason, "Recovery probe success event");
        True(!decision.Changed, "Committing a recovery probe does not reapply its policy");
        Equal(PerformanceTier.NoGlancing, governor.CommittedTier, "Successful probe commits restored tier");
        True(!governor.IsRecoveryProbeActive, "Successful probe clears provisional state");

        governor.Evaluate(new GovernorSample(double.NaN, 0d, false), 26d);
        True(governor.IsFrozen, "Invalid profiler sample freezes governor");
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Freeze preserves tier");

        config.Mode = PerformanceMode.Fixed;
        config.FixedTier = PerformanceTier.NoGlancing;
        governor.Reconfigure(config, 30d);
        True(!governor.IsFrozen, "Reconfigure clears fault freeze");
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Fixed mode applies tier");
        Equal(GovernorReason.FixedTier, governor.Evaluate(soft, 32d).Reason, "Fixed mode does not adapt");
    }

    private static void TestGovernorModesAndBoundaries()
    {
        GovernorSample hard = new GovernorSample(3.01d, 16d, true);

        PerformanceConfig warmupConfig = FastGovernorConfig();
        warmupConfig.WarmupSeconds = 4;
        AdaptivePerformanceGovernor governor = new AdaptivePerformanceGovernor(warmupConfig, 0d);
        Equal(GovernorReason.Warmup, governor.Evaluate(hard, 3.999d).Reason, "Warmup suppresses emergency transition");
        Equal(PerformanceTier.Full, governor.CurrentTier, "Warmup preserves full tier");
        True(governor.Evaluate(hard, 4d).Changed, "Warmup ends exactly at configured boundary");
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Post-warmup hard pressure jumps");

        governor.ResetForRound(5d);
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Round reset preserves degraded tier");
        Equal(GovernorReason.Warmup, governor.Evaluate(hard, 8d).Reason, "Round reset restarts warmup");
        governor.Evaluate(hard, 9d);
        Equal(PerformanceTier.FaceOnlyReducedRate, governor.CurrentTier, "Round warmup boundary allows further protection");

        PerformanceConfig disabled = FastGovernorConfig();
        disabled.Mode = PerformanceMode.Disabled;
        governor = new AdaptivePerformanceGovernor(disabled, 0d);
        Equal(GovernorReason.ModeDisabled, governor.Evaluate(hard, 100d).Reason, "Disabled mode reports disabled");
        Equal(PerformanceTier.Full, governor.CurrentTier, "Disabled mode never adapts");

        PerformanceConfig observe = FastGovernorConfig();
        observe.Mode = PerformanceMode.ObserveOnly;
        governor = new AdaptivePerformanceGovernor(observe, 0d);
        for (int i = 0; i < 10; i++)
            Equal(GovernorReason.ObserveOnly, governor.Evaluate(hard, i * 2d).Reason, "Observe-only mode reports observation");
        Equal(PerformanceTier.Full, governor.CurrentTier, "Observe-only mode never adapts");

        PerformanceConfig fixedConfig = FastGovernorConfig();
        fixedConfig.Mode = PerformanceMode.Fixed;
        fixedConfig.FixedTier = PerformanceTier.NoGlancing;
        governor = new AdaptivePerformanceGovernor(fixedConfig, 0d);
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Fixed mode starts at configured tier");
        for (int i = 0; i < 5; i++)
            governor.Evaluate(i % 2 == 0 ? hard : new GovernorSample(0d, 1d, true), i * 2d);
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Fixed mode ignores both pressure and health");

        PerformanceConfig serverConfig = FastGovernorConfig();
        governor = new AdaptivePerformanceGovernor(serverConfig, 0d);
        GovernorSample softServer = new GovernorSample(0.1d, 25.01d, true);
        governor.Evaluate(softServer, 2d);
        governor.Evaluate(softServer, 4d);
        GovernorDecision decision = governor.Evaluate(softServer, 6d);
        Equal(PerformanceTier.Economy, governor.CurrentTier, "Sustained soft server pressure degrades one tier");
        Equal(GovernorReason.SoftServerBudget, decision.Reason, "Soft server pressure remains server-attributed");

        governor = new AdaptivePerformanceGovernor(serverConfig, 0d);
        GovernorSample ineligibleServer = new GovernorSample(0.1d, 100d, false);
        for (int i = 1; i <= 6; i++)
            governor.Evaluate(ineligibleServer, i * 2d);
        Equal(PerformanceTier.Full, governor.CurrentTier, "Ineligible server frames never drive degradation");

        governor = new AdaptivePerformanceGovernor(serverConfig, 0d);
        decision = governor.Evaluate(
            new GovernorSample(serverConfig.HardTalkyBudgetMsPerFrame, 16d, true),
            2d);
        True(!decision.Changed, "Exact hard Talky threshold is not an emergency");
        Equal(GovernorReason.SoftTalkyBudget, decision.Reason, "Exact hard threshold remains a soft breach");

        governor = new AdaptivePerformanceGovernor(serverConfig, 0d);
        GovernorSample exactServerEmergency = new GovernorSample(
            0.1d,
            serverConfig.ServerP95EmergencyMs,
            true);
        governor.Evaluate(exactServerEmergency, 2d);
        governor.Evaluate(exactServerEmergency, 4d);
        Equal(PerformanceTier.Full, governor.CurrentTier, "Exact server emergency threshold does not emergency-jump");

        PerformanceConfig cooldown = FastGovernorConfig();
        cooldown.TransitionCooldownSeconds = 10;
        governor = new AdaptivePerformanceGovernor(cooldown, 0d);
        GovernorSample softTalky = new GovernorSample(1.1d, 16d, true);
        governor.Evaluate(softTalky, 2d);
        governor.Evaluate(softTalky, 4d);
        governor.Evaluate(softTalky, 6d);
        Equal(PerformanceTier.Economy, governor.CurrentTier, "Initial normal transition");
        governor.Evaluate(softTalky, 8d);
        governor.Evaluate(softTalky, 10d);
        decision = governor.Evaluate(softTalky, 12d);
        Equal(GovernorReason.Cooldown, decision.Reason, "Transition cooldown blocks second normal transition");
        Equal(PerformanceTier.Economy, governor.CurrentTier, "Cooldown holds tier");
        decision = governor.Evaluate(softTalky, 16d);
        True(decision.Changed, "Transition allowed exactly at cooldown boundary");
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Cooldown transition advances one tier");
    }

    private static void TestGovernorRecoveryHysteresis()
    {
        PerformanceConfig config = FastGovernorConfig();
        config.RecoveryHealthySeconds = 6;
        config.RecoveryCooldownSeconds = 4;
        AdaptivePerformanceGovernor governor = new AdaptivePerformanceGovernor(config, 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Recovery test begins degraded");

        governor.Evaluate(new GovernorSample(0.5d, 16d, true), 2d);
        governor.Evaluate(new GovernorSample(0.1d, 20d, true), 4d);
        governor.Evaluate(new GovernorSample(0.1d, 16d, false), 6d);
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Recovery thresholds are strict and require eligible server health");

        GovernorSample healthy = new GovernorSample(0.49d, 19.99d, true);
        governor.Evaluate(healthy, 8d);
        governor.Evaluate(healthy, 10d);
        governor.Evaluate(new GovernorSample(0.6d, 16d, true), 12d);
        governor.Evaluate(healthy, 14d);
        governor.Evaluate(healthy, 16d);
        GovernorDecision decision = governor.Evaluate(healthy, 18d);
        True(decision.Changed, "Continuous healthy duration starts recovery after interrupted evidence resets");
        Equal(GovernorReason.Recovery, decision.Reason, "Recovery transition reason");
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Recovery probe restores exactly one tier");
        Equal(PerformanceTier.FaceOnly, governor.CommittedTier, "Probe source remains committed");

        governor.Evaluate(healthy, 20d);
        governor.Evaluate(healthy, 22d);
        governor.Evaluate(healthy, 24d);
        governor.Evaluate(healthy, 26d);
        decision = governor.Evaluate(healthy, 28d);
        Equal(GovernorReason.RecoveryProbeSucceeded, decision.Reason, "Ten healthy probe seconds commit recovery");
        Equal(PerformanceTier.NoGlancing, governor.CommittedTier, "Committed tier advances once");

        governor.Evaluate(healthy, 30d);
        governor.Evaluate(healthy, 32d);
        governor.Evaluate(healthy, 34d);
        governor.Evaluate(healthy, 36d);
        decision = governor.Evaluate(healthy, 38d);
        True(decision.Changed, "Next recovery waits for the ten-second retry gate");
        Equal(PerformanceTier.Economy, governor.CurrentTier, "Next probe restores one additional tier");

        decision = governor.Evaluate(new GovernorSample(1.1d, 16d, true), 40d);
        True(decision.Changed, "Over-budget recovery probe rolls back immediately");
        Equal(GovernorReason.RecoveryProbeFailed, decision.Reason, "Probe rollback reason");
        Equal(PerformanceTier.NoGlancing, governor.CurrentTier, "Failed probe restores committed tier");
        Equal(PerformanceTier.NoGlancing, governor.CommittedTier, "Failed probe does not commit");
        True(!governor.IsRecoveryProbeActive, "Failed probe clears provisional state");

        governor.Evaluate(healthy, 42d);
        governor.Evaluate(healthy, 44d);
        governor.Evaluate(healthy, 46d);
        True(!governor.Evaluate(healthy, 48d).Changed, "Failed probe cannot retry before ten seconds");
        True(governor.Evaluate(healthy, 50d).Changed, "Failed probe retries at ten-second boundary");
    }

    private static void TestGovernorRecoveryProbeLifecycle()
    {
        PerformanceConfig config = FastGovernorConfig();
        config.RecoveryHealthySeconds = 2;
        config.TransitionCooldownSeconds = 300;
        AdaptivePerformanceGovernor governor = new AdaptivePerformanceGovernor(config, 0d);
        GovernorSample healthy = new GovernorSample(0.25d, 16d, true, true, 2d);

        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        GovernorDecision decision = governor.Evaluate(healthy, 2d);
        True(decision.Changed && governor.IsRecoveryProbeActive, "Healthy headroom starts probe");
        Equal(PerformanceTier.FaceOnly, governor.CommittedTier, "Probe starts from committed floor");

        decision = governor.Evaluate(
            new GovernorSample(config.TalkyBudgetMsPerFrame, config.ServerP95DegradeMs, true, true, 2d),
            4d);
        Equal(GovernorReason.RecoveryProbe, decision.Reason, "Exact soft budgets remain probe-healthy");

        decision = governor.Evaluate(new GovernorSample(1.01d, 16d, true, true, 2d), 6d);
        Equal(GovernorReason.RecoveryProbeFailed, decision.Reason, "Soft probe miss bypasses ordinary cooldown");
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Soft probe miss rolls back source tier");

        governor.Evaluate(healthy, 8d);
        governor.Evaluate(healthy, 10d);
        governor.Evaluate(healthy, 12d);
        governor.Evaluate(healthy, 14d);
        True(!governor.Evaluate(healthy, 15.999d).Changed, "Retry gate is strict before ten seconds");
        decision = governor.Evaluate(healthy, 16d);
        True(decision.Changed && governor.IsRecoveryProbeActive, "Retry gate opens exactly at ten seconds");

        governor.Evaluate(healthy, 18d);
        governor.Evaluate(healthy, 20d);
        governor.Evaluate(healthy, 22d);
        governor.Evaluate(healthy, 24d);
        decision = governor.Evaluate(healthy, 26d);
        Equal(GovernorReason.RecoveryProbeSucceeded, decision.Reason, "Probe commits after ten eligible seconds");

        governor.Evaluate(healthy, 28d);
        governor.Evaluate(healthy, 30d);
        governor.Evaluate(healthy, 32d);
        governor.Evaluate(healthy, 34d);
        decision = governor.Evaluate(healthy, 36d);
        True(decision.Changed && governor.IsRecoveryProbeActive, "Next tier begins as a probe");
        PerformanceTier committedBeforeReset = governor.CommittedTier;
        governor.ResetForRound(37d);
        True(!governor.IsRecoveryProbeActive, "Round reset cancels active recovery probe");
        Equal(committedBeforeReset, governor.CurrentTier, "Round reset rolls back uncommitted tier");

        decision = governor.Evaluate(healthy, 39d);
        True(decision.Changed && governor.IsRecoveryProbeActive, "Recovery can probe again after round reset");
        governor.Freeze("test");
        True(governor.IsFrozen && !governor.IsRecoveryProbeActive, "Freeze cancels active recovery probe");
        Equal(governor.CommittedTier, governor.CurrentTier, "Freeze retains only committed tier");

        governor.Reconfigure(config, 50d);
        decision = governor.Evaluate(healthy, 52d);
        True(decision.Changed && governor.IsRecoveryProbeActive, "Reconfigure restarts recovery evidence");
        governor.Reconfigure(config, 53d);
        True(!governor.IsRecoveryProbeActive, "Reconfigure cancels active recovery probe");
        Equal(governor.CommittedTier, governor.CurrentTier, "Reconfigure rolls back provisional tier");

        governor.Evaluate(healthy, 55d);
        governor.Evaluate(healthy, 57d);
        True(governor.IsRecoveryProbeActive, "Probe restarts for ineligible-window test");
        governor.Evaluate(healthy, 59d);
        governor.Evaluate(healthy, 61d);
        governor.Evaluate(healthy, 63d);
        Equal(
            GovernorReason.RecoveryProbe,
            governor.Evaluate(new GovernorSample(0.25d, 0d, false, true, 2d), 65d).Reason,
            "Ineligible window does not commit probe");
        governor.Evaluate(healthy, 67d);
        governor.Evaluate(healthy, 69d);
        governor.Evaluate(healthy, 71d);
        governor.Evaluate(healthy, 73d);
        decision = governor.Evaluate(healthy, 75d);
        Equal(GovernorReason.RecoveryProbeSucceeded, decision.Reason, "Probe needs ten fresh eligible seconds");

        config = FastGovernorConfig();
        config.RecoveryHealthySeconds = 2;
        governor = new AdaptivePerformanceGovernor(config, 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        governor.Evaluate(healthy, 2d);
        decision = governor.Evaluate(
            new GovernorSample(0.25d, 16d, true, true, 10d),
            2.1d);
        Equal(GovernorReason.RecoveryProbe, decision.Reason, "Probe cannot commit before wall-clock minimum");
        decision = governor.Evaluate(healthy, 12d);
        Equal(GovernorReason.RecoveryProbeSucceeded, decision.Reason, "Probe requires sampled and elapsed duration");

        config = FastGovernorConfig();
        config.RecoveryHealthySeconds = 10;
        governor = new AdaptivePerformanceGovernor(config, 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        for (int windowIndex = 1; windowIndex < 5; windowIndex++)
        {
            True(
                !governor.Evaluate(healthy, windowIndex * 2d).Changed,
                "Ten-second recovery gate waits for all five windows");
        }
        decision = governor.Evaluate(healthy, 10d);
        True(decision.Changed, "Ten-second recovery gate opens on fifth window");

        config = FastGovernorConfig();
        config.RecoveryHealthySeconds = 5;
        governor = new AdaptivePerformanceGovernor(config, 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        GovernorSample shortHealthyWindow =
            new GovernorSample(0.25d, 16d, true, true, 1.25d);
        governor.Evaluate(shortHealthyWindow, 1.25d);
        governor.Evaluate(shortHealthyWindow, 2.5d);
        governor.Evaluate(shortHealthyWindow, 3.75d);
        True(
            !governor.IsRecoveryProbeActive,
            "Recovery uses measured window duration instead of configured window count");
        decision = governor.Evaluate(shortHealthyWindow, 5d);
        True(
            decision.Changed && governor.IsRecoveryProbeActive,
            "Recovery opens when measured healthy duration reaches the configured threshold");

        config = FastGovernorConfig();
        config.RecoveryHealthySeconds = 2;
        governor = new AdaptivePerformanceGovernor(config, 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        governor.Evaluate(healthy, 2d);
        GovernorSample serverEmergency =
            new GovernorSample(0.25d, 34d, true, true, 2d);
        decision = governor.Evaluate(serverEmergency, 4d);
        Equal(GovernorReason.RecoveryProbeFailed, decision.Reason, "First server emergency rejects probe");
        decision = governor.Evaluate(serverEmergency, 6d);
        Equal(GovernorReason.ServerEmergency, decision.Reason, "Emergency evidence survives probe rollback");
        Equal(PerformanceTier.FaceOnlyReducedRate, governor.CurrentTier, "Second emergency reaches floor");

        governor = new AdaptivePerformanceGovernor(config, 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        governor.Evaluate(healthy, 2d);
        decision = governor.Evaluate(new GovernorSample(3.1d, 16d, true, true, 2d), 4d);
        Equal(GovernorReason.HardTalkyBudget, decision.Reason, "Hard pressure interrupts recovery probe");
        Equal(PerformanceTier.FaceOnly, governor.CurrentTier, "Hard probe interruption commits protected tier");

        governor = new AdaptivePerformanceGovernor(config, 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        governor.Evaluate(healthy, 2d);
        decision = governor.Evaluate(
            new GovernorSample(0.25d, 16d, true, true, double.NaN),
            4d);
        Equal(GovernorReason.InvalidProfile, decision.Reason, "Invalid probe duration freezes governor");
        True(governor.IsFrozen, "Invalid probe duration enters fail-safe");
        Equal(governor.CommittedTier, governor.CurrentTier, "Invalid probe duration rolls back provisional tier");
    }

    private static void TestGovernorFullRecoverySequence()
    {
        PerformanceConfig config = FastGovernorConfig();
        config.RecoveryHealthySeconds = 2;
        AdaptivePerformanceGovernor governor = new AdaptivePerformanceGovernor(config, 0d);
        GovernorSample healthy = new GovernorSample(0.25d, 16d, true, true, 2d);

        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 0d);
        governor.Evaluate(new GovernorSample(3.1d, 16d, true), 2d);
        Equal(
            PerformanceTier.FaceOnlyReducedRate,
            governor.CommittedTier,
            "Full recovery sequence starts at facial rate floor");

        Config root = new Config
        {
            Performance = config,
            EnabledSpectatorHeadMovements = true,
        };
        PerformanceTier[] restoredTiers =
        {
            PerformanceTier.FaceOnly,
            PerformanceTier.NoGlancing,
            PerformanceTier.Economy,
            PerformanceTier.Full,
        };

        double now = 2d;
        for (int tierIndex = 0; tierIndex < restoredTiers.Length; tierIndex++)
        {
            int guard = 0;
            GovernorDecision decision;
            do
            {
                now += 2d;
                decision = governor.Evaluate(healthy, now);
                guard++;
                if (guard > 10)
                    throw new InvalidOperationException("Recovery probe did not start in bounded time.");
            }
            while (!decision.Changed);

            PerformanceTier target = restoredTiers[tierIndex];
            Equal(target, governor.CurrentTier, "Recovery sequence probes expected next tier");
            True(governor.IsRecoveryProbeActive, "Recovery sequence tier is provisional");

            for (int probeWindow = 0; probeWindow < 5; probeWindow++)
            {
                now += 2d;
                decision = governor.Evaluate(healthy, now);
            }

            Equal(
                GovernorReason.RecoveryProbeSucceeded,
                decision.Reason,
                "Recovery sequence commits after ten seconds");
            Equal(target, governor.CommittedTier, "Recovery sequence commits expected tier");

            EffectivePerformancePolicy policy =
                EffectivePerformancePolicy.Create(root, target);
            switch (target)
            {
                case PerformanceTier.FaceOnly:
                    True(!policy.HeadMovementEnabled, "FaceOnly recovery keeps head motion off");
                    Near(1d / 20d, policy.FaceIntervalSeconds, 1e-7d, "FaceOnly restores economy face rate");
                    break;
                case PerformanceTier.NoGlancing:
                    True(policy.HeadBobbingEnabled, "NoGlancing recovery restores head bob");
                    True(!policy.GlancingEnabled, "NoGlancing recovery still suppresses glancing");
                    break;
                case PerformanceTier.Economy:
                    True(policy.GlancingEnabled, "Economy recovery restores glancing");
                    True(!policy.SpectatorHeadMovementsEnabled, "Economy recovery keeps spectator sync off");
                    break;
                case PerformanceTier.Full:
                    True(policy.SpectatorHeadMovementsEnabled, "Full recovery restores configured spectator sync");
                    Near(0.033d, policy.FaceIntervalSeconds, 1e-7d, "Full recovery restores configured face rate");
                    break;
            }
        }
    }

    private static void TestProfiler()
    {
        PerformanceProfiler profiler = new PerformanceProfiler(2, 1000L, 0L);
        profiler.RecordDurationTicks(PerformanceMetric.VoicePacket, 10L);
        profiler.RecordDurationTicks(PerformanceMetric.VoicePacket, 20L);
        profiler.RecordDurationTicks(PerformanceMetric.LookSync, 5L);
        profiler.Increment(PerformanceCounter.VoicePackets, 2L);
        profiler.Increment(PerformanceCounter.DecodedSamples, 960L);
        profiler.RecordFrameMilliseconds(10d);
        profiler.RecordFrameMilliseconds(30d);

        True(!profiler.TryCloseWindow(1999L, out _), "Window remains open before duration");
        True(profiler.TryCloseWindow(2000L, out PerformanceWindow window), "Window closes on duration");
        Equal(2L, window.GetMetric(PerformanceMetric.VoicePacket).CallCount, "Profiler metric calls");
        Equal(2L, window.GetMetric(PerformanceMetric.VoicePacket).SampleCount, "Profiler metric samples");
        Near(30d, window.GetMetric(PerformanceMetric.VoicePacket).EstimatedTotalMilliseconds, 1e-9d, "Profiler total");
        Near(35d, window.TotalTalkyMilliseconds, 1e-9d, "Packet and sync budgets are counted once");
        Near(17.5d, window.TalkyMillisecondsPerFrame, 1e-9d, "Talky milliseconds per frame");
        Near(20d, window.FrameAverageMilliseconds, 1e-9d, "Frame average");
        Equal(2L, window.GetCounter(PerformanceCounter.VoicePackets), "Profiler counter");
        Equal(960L, window.GetCounter(PerformanceCounter.DecodedSamples), "Profiler decoded samples");
        True(window.FrameP95Milliseconds >= 30d, "Frame p95 histogram upper bound");
        True(ReferenceEquals(window, profiler.LatestCompleted), "Latest completed window");
        profiler.Increment(PerformanceCounter.VoicePackets, 4);
        Equal(2L, window.GetCounter(PerformanceCounter.VoicePackets), "New samples leave the last window intact");
        True(profiler.TryCloseWindow(4000L, out PerformanceWindow next), "Second window closes");
        True(!ReferenceEquals(next, window), "Windows alternate buffers");
        True(profiler.TryCloseWindow(6000L, out PerformanceWindow reused), "Third window closes");
        True(ReferenceEquals(reused, window), "Window storage is reused");
        Equal(0L, reused.GetCounter(PerformanceCounter.VoicePackets), "Reused counters are cleared");
        Equal(0L, reused.FrameCount, "Reused frame histogram has no samples");
        Near(0d, reused.TotalTalkyMilliseconds, 1e-9d, "Reused timings are cleared");

        profiler.Reset(5000L);
        True(profiler.LatestCompleted == null, "Profiler reset clears completed window");
        True(!profiler.TryCloseWindow(6999L, out _), "Profiler reset starts new duration");

        PerformanceProfiler sampled = new PerformanceProfiler(2, 1000L, 0L);
        for (int i = 0; i < 128; i++)
        {
            long started = sampled.BeginSample(PerformanceMetric.LookSync, 64);
            sampled.EndSample(PerformanceMetric.LookSync, started);
        }
        True(sampled.TryCloseWindow(2000L, out PerformanceWindow sampledWindow), "Sampled window closes");
        Equal(128L, sampledWindow.GetMetric(PerformanceMetric.LookSync).CallCount, "Sampling counts every call");
        Equal(2L, sampledWindow.GetMetric(PerformanceMetric.LookSync).SampleCount, "Sampling times one in 64");

        sampled.Reset();
        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10000; i++)
        {
            long started = sampled.BeginSample(PerformanceMetric.LookSync, 64);
            sampled.EndSample(PerformanceMetric.LookSync, started);
            sampled.Increment(PerformanceCounter.LookSelectorCalls);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Equal(0L, allocated, "Profiler steady-state allocation");

        PerformanceProfiler aggregateSource = new PerformanceProfiler(2, 1000L, 0L);
        for (int i = 0; i < 100; i++)
            aggregateSource.RecordFrameMilliseconds(10d);
        True(aggregateSource.TryCloseWindow(2000L, out PerformanceWindow denseWindow), "Dense frame window closes");
        aggregateSource.RecordFrameMilliseconds(100d);
        FrameHistogramAccumulator aggregate = new FrameHistogramAccumulator();
        aggregate.Add(denseWindow);
        double denseP95 = denseWindow.FrameP95Milliseconds;
        True(aggregateSource.TryCloseWindow(4000L, out PerformanceWindow sparseWindow), "Sparse frame window closes");
        aggregate.Add(sparseWindow);
        Equal(101L, aggregate.FrameCount, "Summary histogram weights every raw frame");
        Near((100d * 10d + 100d) / 101d, aggregate.AverageMilliseconds, 1e-9d, "Summary frame average");
        Near(10.25d, aggregate.P50Milliseconds, 1e-9d, "Summary p50 from merged bins");
        Near(10.25d, aggregate.P95Milliseconds, 1e-9d, "Summary p95 from merged bins");
        Near(10.25d, aggregate.P99Milliseconds, 1e-9d, "Summary p99 from merged bins");
        Near(100d, aggregate.MaxMilliseconds, 1e-9d, "Summary frame maximum");
        True(
            Math.Abs(aggregate.P95Milliseconds -
                     (denseP95 + sparseWindow.FrameP95Milliseconds) / 2d) > 1d,
            "Merged p95 is not an invalid average of window percentiles");

        PerformanceProfiler tailSource = new PerformanceProfiler(2, 1000L, 0L);
        for (int i = 0; i < 95; i++)
            tailSource.RecordFrameMilliseconds(129d);
        for (int i = 0; i < 5; i++)
            tailSource.RecordFrameMilliseconds(10000d);
        True(tailSource.TryCloseWindow(2000L, out PerformanceWindow tailWindow), "Tail frame window closes");
        True(
            tailWindow.FrameP95Milliseconds >= 129d &&
            tailWindow.FrameP95Milliseconds < 1000d,
            "Tail p95 is not replaced by an unrelated extreme maximum");
        True(
            tailWindow.FrameP99Milliseconds < tailWindow.FrameMaxMilliseconds,
            "Saturated percentile reports a lower bound while maximum stays separate");
        Near(10000d, tailWindow.FrameMaxMilliseconds, 1e-9d, "Tail frame maximum remains exact");

        aggregate.Reset();
        allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            aggregate.Reset();
            aggregate.Add(tailWindow);
            aggregate.Add(sparseWindow);
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        Equal(0L, allocated, "Summary histogram accumulation is allocation-free");
        Throws<ArgumentNullException>(() => aggregate.Add(null), "Summary histogram rejects null window");
    }

    private static void TestMetricCatalogAndSummary()
    {
        PerformanceProfiler profiler = new PerformanceProfiler(2, 1000L, 0L);
        for (int i = 0; i < (int)PerformanceMetric.Count; i++)
        {
            PerformanceMetric metric = (PerformanceMetric)i;
            int cadence = metric == PerformanceMetric.LookSync ? 64 :
                          metric == PerformanceMetric.VoicePacket ? 8 : 1;
            Equal(cadence, PerformanceMetricCatalog.DefaultSampleEvery(metric), metric + " sampling cadence");
            profiler.RecordDurationTicks(metric, 2L);
        }
        Throws<ArgumentOutOfRangeException>(() => PerformanceMetricCatalog.DefaultSampleEvery(PerformanceMetric.Count),
            "The metric sentinel is not measurable");
        profiler.Increment(PerformanceCounter.VoicePackets, 150L);
        profiler.Increment(PerformanceCounter.VoiceDecodeFailures, 1L);
        profiler.RecordFrameMilliseconds(10d);
        profiler.RecordFrameMilliseconds(15d);
        True(profiler.TryCloseWindow(2000L, out PerformanceWindow first), "First summary window closes");
        Near(10d, first.TotalTalkyMilliseconds, 1e-9d, "Five disjoint work categories contribute once each");

        PerformanceSummaryAccumulator summary = new PerformanceSummaryAccumulator();
        summary.Reset(3d);
        summary.ObserveTier(PerformanceTier.Full);
        summary.RecordEligibleFrame(12, 4, 2, 20d, 60, true);
        summary.AddWindow(first);
        profiler.RecordFrameMilliseconds(20d);
        profiler.RecordDurationTicks(PerformanceMetric.FaceBatch, 2L);
        profiler.Increment(PerformanceCounter.VoicePackets, 100L);
        True(profiler.TryCloseWindow(4000L, out PerformanceWindow second), "Second summary window closes");
        summary.ObserveTier(PerformanceTier.Economy);
        summary.RecordEligibleFrame(8, 2, 0, 0d, 0, false);
        summary.AddWindow(second);

        Equal(2L, summary.WindowCount, "Completed windows accumulated");
        Equal(3L, summary.FrameCount, "Frames accumulated");
        Near(4d, summary.TalkyMillisecondsPerFrame, 1e-9d, "Windows are weighted by frame count");
        Near(20.25d, summary.FrameP95Milliseconds, 1e-9d, "Merged frame p95 survives buffer reuse");
        Near(50d, summary.SmoothTickrate, 1e-9d, "Only valid smooth frame samples determine tickrate");
        Near(60d, summary.TargetTickrate, 1e-9d, "Only valid targets enter summaries");
        Near(10d, summary.AveragePlayers, 1e-9d, "Player average");
        Near(3d, summary.AverageRecentSpeakers, 1e-9d, "Recent speaker average");
        Near(1d, summary.AverageActiveLooks, 1e-9d, "Active look average");
        Equal(1L, summary.PolicyChangeCount, "Mixed-tier interval is identified");
        string message = summary.CreateLogMessage(PerformanceMode.Automatic, PerformanceTier.Economy, true);
        True(message.Contains("Automatic/Economy") && message.Contains("recovery probe"), "Policy and probe status");
        True(message.Contains("voice packets 250, decode failures 1"), "Summarizes voice counts");
        True(message.Length < 300 && !message.Contains("look_selector"), "Periodic report stays concise");
        summary.Reset(8d);
        True(!summary.HasWindows && !summary.HasTierObservations, "Summary reset clears windows and tier changes");
        Near(0d, summary.FrameP95Milliseconds, 1e-9d, "Reset clears the frame histogram");
        Near(8d, summary.StartedAt, 1e-9d, "Reset starts a fresh interval");
        Throws<ArgumentNullException>(() => summary.AddWindow(null), "Rejects missing summary data");
    }

    private static bool IsRecentSpeech(double lastPacketSeconds, double nowSeconds, double durationMilliseconds)
    {
        return lastPacketSeconds >= 0d &&
               (nowSeconds - lastPacketSeconds) * 1000d <= durationMilliseconds;
    }

    private static int[] BuildRecentIndices(
        GlancePlayer[] players,
        double nowSeconds,
        double durationMilliseconds)
    {
        int count = 0;
        for (int i = 0; i < players.Length; i++)
        {
            if (players[i].HasSnapshot &&
                IsRecentSpeech(players[i].LastPacketSeconds, nowSeconds, durationMilliseconds))
            {
                count++;
            }
        }

        int[] result = new int[count];
        int write = 0;
        for (int i = 0; i < players.Length; i++)
        {
            if (players[i].HasSnapshot &&
                IsRecentSpeech(players[i].LastPacketSeconds, nowSeconds, durationMilliseconds))
            {
                result[write++] = i;
            }
        }

        return result;
    }

    private static GlanceSelection SelectGlanceBruteForce(
        GlancePlayer[] players,
        int viewerIndex,
        double nowSeconds,
        double recentMilliseconds,
        double maxDistance,
        double fovDegrees)
    {
        int bestId = -1;
        double bestScore = double.NegativeInfinity;
        int visits = 0;
        for (int candidate = 0; candidate < players.Length; candidate++)
        {
            if (candidate == viewerIndex)
                continue;

            visits++;
            GlancePlayer value = players[candidate];
            if (!value.HasSnapshot ||
                !IsRecentSpeech(value.LastPacketSeconds, nowSeconds, recentMilliseconds))
            {
                continue;
            }

            double score;
            if (TryScoreGlance(players[viewerIndex], value, maxDistance, fovDegrees, out score) &&
                score > bestScore)
            {
                bestId = value.Id;
                bestScore = score;
            }
        }

        return new GlanceSelection(bestId, bestId < 0 ? 0d : bestScore, visits);
    }

    private static GlanceSelection SelectGlanceIndexed(
        GlancePlayer[] players,
        int[] recentIndices,
        int viewerIndex,
        double nowSeconds,
        double recentMilliseconds,
        double maxDistance,
        double fovDegrees)
    {
        int bestId = -1;
        double bestScore = double.NegativeInfinity;
        int visits = 0;
        for (int i = 0; i < recentIndices.Length; i++)
        {
            int candidate = recentIndices[i];
            if (candidate == viewerIndex)
                continue;

            visits++;
            GlancePlayer value = players[candidate];
            if (!value.HasSnapshot ||
                !IsRecentSpeech(value.LastPacketSeconds, nowSeconds, recentMilliseconds))
            {
                continue;
            }

            double score;
            if (TryScoreGlance(players[viewerIndex], value, maxDistance, fovDegrees, out score) &&
                score > bestScore)
            {
                bestId = value.Id;
                bestScore = score;
            }
        }

        return new GlanceSelection(bestId, bestId < 0 ? 0d : bestScore, visits);
    }

    private static bool TryScoreGlance(
        GlancePlayer viewer,
        GlancePlayer candidate,
        double maxDistance,
        double fovDegrees,
        out double score)
    {
        double positionX = candidate.PositionX - viewer.PositionX;
        double positionY = candidate.PositionY - viewer.PositionY;
        double positionZ = candidate.PositionZ - viewer.PositionZ;
        double distanceSquared =
            positionX * positionX + positionY * positionY + positionZ * positionZ;
        if (distanceSquared > maxDistance * maxDistance)
        {
            score = 0d;
            return false;
        }

        double cameraX = candidate.CameraX - viewer.CameraX;
        double cameraY = candidate.CameraY - viewer.CameraY;
        double cameraZ = candidate.CameraZ - viewer.CameraZ;
        double cameraDistanceSquared =
            cameraX * cameraX + cameraY * cameraY + cameraZ * cameraZ;
        if (cameraDistanceSquared <= 0.000001d)
        {
            score = 0d;
            return false;
        }

        double inverseCameraDistance = 1d / Math.Sqrt(cameraDistanceSquared);
        double frontDot = cameraZ * inverseCameraDistance;
        double minimumFrontDot = Math.Cos(0.5d * fovDegrees * Math.PI / 180d);
        if (frontDot < minimumFrontDot)
        {
            score = 0d;
            return false;
        }

        score = 0.8d * frontDot - 0.2d * (Math.Sqrt(distanceSquared) / maxDistance);
        return true;
    }

    private static PerformanceConfig FastGovernorConfig()
    {
        return new PerformanceConfig
        {
            WarmupSeconds = 0,
            TransitionCooldownSeconds = 0,
            RecoveryCooldownSeconds = 0,
            RecoveryHealthySeconds = 4,
            RecoveryProbeSeconds = 10,
            EvaluationWindowSeconds = 2,
            ConsecutiveBreachWindows = 3,
            EmergencyBreachWindows = 2,
        };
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
            throw new InvalidOperationException(name + ": expected " + expected + ", got " + actual);
    }

    private static void Near(double expected, double actual, double tolerance, string name)
    {
        _assertions++;
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException(name + ": expected " + expected + ", got " + actual);
    }

    private static void Throws<TException>(Action action, string name)
        where TException : Exception
    {
        _assertions++;
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new InvalidOperationException(name + ": expected " + typeof(TException).Name);
    }

    private sealed class TestSpeaker
    {
        public TestSpeaker(int id, double lastPacketSeconds)
        {
            Id = id;
            LastPacketSeconds = lastPacketSeconds;
        }

        public int Id { get; }
        public double LastPacketSeconds { get; set; }
        public int Index { get; set; } = -1;
    }

    private sealed class TestRecentSpeakerSet
    {
        private readonly List<TestSpeaker> _speakers = new List<TestSpeaker>();

        public int Count => _speakers.Count;

        public bool Add(TestSpeaker speaker)
        {
            if (speaker == null || speaker.Index >= 0)
                return false;

            speaker.Index = _speakers.Count;
            _speakers.Add(speaker);
            return true;
        }

        public bool Contains(TestSpeaker speaker)
        {
            int index = speaker?.Index ?? -1;
            return index >= 0 && index < _speakers.Count && ReferenceEquals(_speakers[index], speaker);
        }

        public void Prune(double nowSeconds, double durationMilliseconds)
        {
            for (int i = _speakers.Count - 1; i >= 0; i--)
            {
                if (!IsRecentSpeech(_speakers[i].LastPacketSeconds, nowSeconds, durationMilliseconds))
                    RemoveAt(i);
            }
        }

        public void AssertDenseIndices()
        {
            for (int i = 0; i < _speakers.Count; i++)
                Equal(i, _speakers[i].Index, "Recent speaker dense index");
        }

        private void RemoveAt(int index)
        {
            int lastIndex = _speakers.Count - 1;
            TestSpeaker removed = _speakers[index];
            if (index != lastIndex)
            {
                TestSpeaker moved = _speakers[lastIndex];
                _speakers[index] = moved;
                moved.Index = index;
            }

            _speakers.RemoveAt(lastIndex);
            removed.Index = -1;
        }
    }

    private readonly struct GlancePlayer
    {
        public GlancePlayer(
            int id,
            double positionX,
            double positionY,
            double positionZ,
            double cameraX,
            double cameraY,
            double cameraZ,
            double lastPacketSeconds,
            bool hasSnapshot)
        {
            Id = id;
            PositionX = positionX;
            PositionY = positionY;
            PositionZ = positionZ;
            CameraX = cameraX;
            CameraY = cameraY;
            CameraZ = cameraZ;
            LastPacketSeconds = lastPacketSeconds;
            HasSnapshot = hasSnapshot;
        }

        public int Id { get; }
        public double PositionX { get; }
        public double PositionY { get; }
        public double PositionZ { get; }
        public double CameraX { get; }
        public double CameraY { get; }
        public double CameraZ { get; }
        public double LastPacketSeconds { get; }
        public bool HasSnapshot { get; }
    }

    private readonly struct GlanceSelection
    {
        public GlanceSelection(int playerId, double score, int candidateVisits)
        {
            PlayerId = playerId;
            Score = score;
            CandidateVisits = candidateVisits;
        }

        public int PlayerId { get; }
        public double Score { get; }
        public int CandidateVisits { get; }
    }
}
