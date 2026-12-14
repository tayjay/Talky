using System;
using System.Runtime.CompilerServices;

namespace Talky.Performance;

/// <summary>
/// Accumulates periodic report data without allocating until formatting.
/// </summary>
public sealed class PerformanceSummaryAccumulator
{
    private readonly FrameHistogramAccumulator _frameHistogram = new FrameHistogramAccumulator();
    private long _voicePackets;
    private long _decodeFailures;

    private double _durationSeconds;
    private double _talkyMilliseconds;
    private double _smoothDeltaMilliseconds;
    private double _targetTickrate;
    private long _frames;
    private long _windows;
    private long _smoothSamples;
    private long _populationSamples;
    private long _players;
    private long _recentSpeakers;
    private long _activeLooks;
    private bool _hasTierObservations;
    private PerformanceTier _firstObservedTier;
    private PerformanceTier _lastObservedTier;
    private long _policyChanges;

    public double StartedAt { get; private set; }
    public long WindowCount => _windows;
    public long FrameCount => _frames;
    public bool HasWindows => _windows != 0L;
    public double DurationSeconds => _durationSeconds;
    public double TotalTalkyMilliseconds => _talkyMilliseconds;
    public double TalkyMillisecondsPerFrame =>
        _frames > 0L ? _talkyMilliseconds / _frames : 0d;
    public double TalkyMillisecondsPerSecond =>
        _durationSeconds > 0d ? _talkyMilliseconds / _durationSeconds : 0d;
    public double FrameAverageMilliseconds => _frameHistogram.AverageMilliseconds;
    public double FrameP50Milliseconds => _frameHistogram.P50Milliseconds;
    public double FrameP95Milliseconds => _frameHistogram.P95Milliseconds;
    public double FrameP99Milliseconds => _frameHistogram.P99Milliseconds;
    public double FrameMaxMilliseconds => _frameHistogram.MaxMilliseconds;
    public double AveragePlayers =>
        _populationSamples > 0L ? (double)_players / _populationSamples : 0d;
    public double AverageRecentSpeakers =>
        _populationSamples > 0L ? (double)_recentSpeakers / _populationSamples : 0d;
    public double AverageActiveLooks =>
        _populationSamples > 0L ? (double)_activeLooks / _populationSamples : 0d;
    public double SmoothTickrate
    {
        get
        {
            double averageDelta = _smoothSamples > 0L
                ? _smoothDeltaMilliseconds / _smoothSamples
                : 0d;
            return averageDelta > 0d ? 1000d / averageDelta : 0d;
        }
    }
    public double TargetTickrate =>
        _smoothSamples > 0L ? _targetTickrate / _smoothSamples : 0d;
    public bool HasTierObservations => _hasTierObservations;
    public PerformanceTier FirstObservedTier => _firstObservedTier;
    public PerformanceTier LastObservedTier => _lastObservedTier;
    public long PolicyChangeCount => _policyChanges;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ObserveTier(PerformanceTier tier)
    {
        if (tier < PerformanceTier.Full || tier > PerformanceTier.FaceOnlyReducedRate)
            throw new ArgumentOutOfRangeException(nameof(tier));

        if (!_hasTierObservations)
        {
            _hasTierObservations = true;
            _firstObservedTier = tier;
            _lastObservedTier = tier;
            return;
        }

        if (_lastObservedTier != tier)
        {
            _lastObservedTier = tier;
            _policyChanges++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void RecordEligibleFrame(
        int players,
        int recentSpeakers,
        int activeLooks,
        double smoothDeltaMilliseconds,
        int serverTickrate,
        bool hasTickrateSample)
    {
        _populationSamples++;
        _players += NonNegative(players);
        _recentSpeakers += NonNegative(recentSpeakers);
        _activeLooks += NonNegative(activeLooks);

        if (hasTickrateSample)
        {
            _smoothSamples++;
            _smoothDeltaMilliseconds += smoothDeltaMilliseconds;
            _targetTickrate += serverTickrate;
        }
    }

    public void AddWindow(PerformanceWindow window)
    {
        if (window == null)
            throw new ArgumentNullException(nameof(window));

        _windows++;
        _durationSeconds += window.DurationSeconds;
        _frames += window.FrameCount;
        _talkyMilliseconds += window.TotalTalkyMilliseconds;
        _frameHistogram.Add(window);
        _voicePackets += window.GetCounter(PerformanceCounter.VoicePackets);
        _decodeFailures += window.GetCounter(PerformanceCounter.VoiceDecodeFailures);
    }

    public string CreateLogMessage(PerformanceMode mode, PerformanceTier tier, bool probing)
    {
        string state = probing ? " (recovery probe)" : string.Empty;
        string changes = _policyChanges > 0 ? $", tier changes={_policyChanges}" : string.Empty;
        return $"Performance {mode}/{tier}{state} over {_durationSeconds:F0}s{changes}, " +
               $"Talky {TalkyMillisecondsPerFrame:F3} ms/frame, server p95 {FrameP95Milliseconds:F2} ms, " +
               $"TPS {SmoothTickrate:F1}/{TargetTickrate:F0}, players {AveragePlayers:F1}, " +
               $"speakers {AverageRecentSpeakers:F1}, active looks {AverageActiveLooks:F1}, " +
               $"voice packets {_voicePackets}, decode failures {_decodeFailures}.";
    }

    public void Reset(double nowSeconds)
    {
        StartedAt = nowSeconds;
        _durationSeconds = 0d;
        _talkyMilliseconds = 0d;
        _smoothDeltaMilliseconds = 0d;
        _targetTickrate = 0d;
        _frames = 0L;
        _windows = 0L;
        _smoothSamples = 0L;
        _populationSamples = 0L;
        _players = 0L;
        _recentSpeakers = 0L;
        _activeLooks = 0L;
        _hasTierObservations = false;
        _firstObservedTier = PerformanceTier.Full;
        _lastObservedTier = PerformanceTier.Full;
        _policyChanges = 0L;
        _voicePackets = 0L;
        _decodeFailures = 0L;
        _frameHistogram.Reset();
    }

    private static long NonNegative(int value)
    {
        return value > 0 ? value : 0L;
    }

}
