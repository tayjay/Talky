using System;
using System.Runtime.CompilerServices;

namespace Talky.Performance;

/// <summary>Disjoint timed work charged to the adaptive governor's frame budget.</summary>
public enum PerformanceMetric
{
    VoicePacket,
    FaceBatch,
    LookBatch,
    LookSync,
    SchedulerOverhead,
    Count,
}

public enum PerformanceCounter
{
    VoicePackets,
    DecodedSamples,
    VoiceDecodeSuccesses,
    VoiceDecodeFailures,
    EmotionWrites,
    ActiveTargetHits,
    Rewrites,
    GlanceSelections,
    LookTicks,
    LookSelectorCalls,
    LookSelectorRewrites,
    LookSelectorFailures,
    RuntimeUpdateFailures,
    CleanupFailures,
    ManualLookDetections,
    ManualLookSuppressedTicks,
    ZeroCorrectionRewrites,
    Count,
}

public static class PerformanceMetricCatalog
{
    public const int VoiceSampleEvery = 8;
    public const int SyncSampleEvery = 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int DefaultSampleEvery(PerformanceMetric metric) => metric switch
    {
        PerformanceMetric.VoicePacket => VoiceSampleEvery,
        PerformanceMetric.LookSync => SyncSampleEvery,
        PerformanceMetric.FaceBatch or PerformanceMetric.LookBatch or PerformanceMetric.SchedulerOverhead => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(metric)),
    };
}
