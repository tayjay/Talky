using System;
using System.Diagnostics;
using System.Text;
using LabApi.Features.Console;
using Talky.Settings;

namespace Talky.Performance;

/// <summary>
/// Adapts runtime measurements to the profiler, adaptive governor, and periodic summaries.
/// </summary>
public sealed class TalkyPerformanceMonitor : IDisposable
{
    private const double FloorWarningIntervalSeconds = 300d;

    private Config _config;
    private PerformanceProfiler _profiler;
    private AdaptivePerformanceGovernor _governor;
    private EffectivePerformancePolicy _currentPolicy;
    private readonly PerformanceSummaryAccumulator _summary =
        new PerformanceSummaryAccumulator();

    private double _lastNowSeconds;
    private bool _hasTimeOrigin;
    private bool _windowHasFrames;
    private bool _windowHealthEligible;
    private bool _profilingEnabled;
    private bool _frozen;
    private bool _disposed;
    private bool _failureLogged;

    private double _lastFloorWarningAt = double.NegativeInfinity;
    public TalkyPerformanceMonitor(Config config)
        : this(config, 0d, false)
    {
    }

    public TalkyPerformanceMonitor(Config config, double nowSeconds)
        : this(config, nowSeconds, true)
    {
    }

    private TalkyPerformanceMonitor(Config config, double nowSeconds, bool hasTimeOrigin)
    {
        if (config == null)
            throw new ArgumentNullException(nameof(config));

        _config = config;
        _hasTimeOrigin = hasTimeOrigin && IsFinite(nowSeconds);
        _lastNowSeconds = _hasTimeOrigin ? nowSeconds : 0d;
        _profiler = CreateProfiler(config);
        _governor = new AdaptivePerformanceGovernor(config.Performance, _lastNowSeconds);
        _profilingEnabled = _governor.Settings.Mode != PerformanceMode.Disabled;
        RefreshCurrentPolicy();
        ResetWindowGate();
        _summary.Reset(_lastNowSeconds);
    }

    /// <summary>Cached policy derived from configured feature limits and the current tier.</summary>
    public EffectivePerformancePolicy CurrentPolicy => _currentPolicy;

    public PerformanceTier Tier => _governor.CurrentTier;

    public bool IsFrozen => _frozen || _governor.IsFrozen;

    internal bool IsDurationRecordingEnabled =>
        !_frozen && !_governor.IsFrozen && _profilingEnabled;

    /// <summary>
    /// Starts a sampled measurement using the metric catalog cadence unless overridden.
    /// A negative result means the invocation was not sampled.
    /// </summary>
    public long Begin(PerformanceMetric metric, int sampleEvery = 0)
    {
        if (!IsDurationRecordingEnabled)
            return PerformanceProfiler.NotSampled;

        if (sampleEvery <= 0)
            sampleEvery = PerformanceMetricCatalog.DefaultSampleEvery(metric);

        return _profiler.BeginSample(metric, sampleEvery);
    }

    public void End(PerformanceMetric metric, long started)
    {
        if (_frozen || !_profilingEnabled || started < 0L)
            return;

        _profiler.EndSample(metric, started);
    }

    public void Count(PerformanceCounter counter)
    {
        Count(counter, 1L);
    }

    public void Count(PerformanceCounter counter, long amount)
    {
        if (_frozen || !_profilingEnabled || amount == 0L)
            return;

        if (_config.Debug || (_governor.Settings.SummaryLogIntervalSeconds > 0 &&
            (counter == PerformanceCounter.VoicePackets || counter == PerformanceCounter.VoiceDecodeFailures)))
            _profiler.Increment(counter, amount);
    }

    /// <summary>
    /// Records a server frame; ineligible frames remain diagnostic and cannot drive governor changes.
    /// </summary>
    public void OnFrame(
        double now,
        double deltaMilliseconds,
        double smoothDeltaMilliseconds,
        int serverTickrate,
        bool idle,
        bool roundActive,
        int players,
        int recentSpeakers,
        int activeLooks)
    {
        if (_disposed)
            return;

        ObserveTime(now);
        if (_frozen || !_profilingEnabled)
            return;

        try
        {
            if (!RecordFrame(
                    deltaMilliseconds,
                    smoothDeltaMilliseconds,
                    serverTickrate,
                    idle,
                    roundActive,
                    players,
                    recentSpeakers,
                    activeLooks))
            {
                return;
            }

            if (!_profiler.TryCloseWindow(Stopwatch.GetTimestamp(), out PerformanceWindow window))
                return;

            EvaluateWindow(window);
        }
        catch (Exception exception)
        {
            FreezeAfterFailure("internal error: " + exception.GetType().Name);
        }
    }

    private bool RecordFrame(
        double deltaMilliseconds,
        double smoothDeltaMilliseconds,
        int serverTickrate,
        bool idle,
        bool roundActive,
        int players,
        int recentSpeakers,
        int activeLooks)
    {
        if (!IsFinite(deltaMilliseconds) || deltaMilliseconds < 0d)
        {
            FreezeAfterFailure("invalid raw frame sample");
            return false;
        }

        bool validSmooth =
            IsFinite(smoothDeltaMilliseconds) && smoothDeltaMilliseconds > 0d;

        bool healthEligible = !idle && roundActive && players > 0;

        _profiler.RecordFrameMilliseconds(deltaMilliseconds);

        if (!_windowHasFrames)
        {
            _windowHasFrames = true;
            _windowHealthEligible = healthEligible;
        }
        else
        {
            // Any ineligible frame makes the full window ineligible for server-health decisions.
            _windowHealthEligible &= healthEligible;
        }

        if (healthEligible && _governor.Settings.SummaryLogIntervalSeconds > 0)
        {
            _summary.RecordEligibleFrame(
                players,
                recentSpeakers,
                activeLooks,
                smoothDeltaMilliseconds,
                serverTickrate,
                validSmooth && serverTickrate > 0);
        }

        return true;
    }

    private void EvaluateWindow(PerformanceWindow window)
    {
        bool profilingValid =
            window != null &&
            window.DurationSeconds > 0d &&
            window.FrameCount > 0L &&
            IsFinite(window.TalkyMillisecondsPerFrame) &&
            IsFinite(window.FrameP95Milliseconds);

        bool serverHealthEligible = profilingValid && _windowHasFrames && _windowHealthEligible;
        ResetWindowGate();

        if (!profilingValid)
        {
            FreezeAfterFailure("invalid completed profiler window");
            return;
        }

        PerformanceTier observedTier = Tier;
        GovernorSample sample = new GovernorSample(
            window.TalkyMillisecondsPerFrame,
            window.FrameP95Milliseconds,
            serverHealthEligible,
            true,
            window.DurationSeconds);

        GovernorDecision decision = _governor.Evaluate(sample, _lastNowSeconds);
        if (decision.Changed)
        {
            RefreshCurrentPolicy();
            string state = _governor.IsRecoveryProbeActive ? " (recovery probe)" : string.Empty;
            Logger.Warn(
                $"Performance tier {decision.PreviousTier} -> {decision.CurrentTier}{state} " +
                $"({decision.Reason}), Talky {window.TalkyMillisecondsPerFrame:F3} ms/frame, " +
                $"server p95 {window.FrameP95Milliseconds:F2} ms.");
        }
        else if (decision.PressureAtFloor &&
                 _lastNowSeconds - _lastFloorWarningAt >= FloorWarningIntervalSeconds)
        {
            _lastFloorWarningAt = _lastNowSeconds;
            Logger.Warn(
                $"Performance pressure remains at the facial-animation floor " +
                $"({PressureSource(window, serverHealthEligible)}): " +
                $"talky={window.TalkyMillisecondsPerFrame:F3} ms/frame, " +
                $"server_p95={window.FrameP95Milliseconds:F2} ms. " +
                "Voice-driven facial animation remains enabled.");
        }

        if (_governor.Settings.SummaryLogIntervalSeconds > 0)
        {
            _summary.ObserveTier(observedTier);
            _summary.AddWindow(window);
            TryLogSummary(_lastNowSeconds);
        }

        if (_config.Debug)
            LogWindowCounters(window);
    }

    // FacilityMind reads these counters in functional runs. No per-method timing dump.
    private static void LogWindowCounters(PerformanceWindow window)
    {
        StringBuilder builder = new StringBuilder(448);
        builder.Append("Window detail: frames=").Append(window.FrameCount);
        for (int index = 0; index < (int)PerformanceCounter.Count; index++)
        {
            PerformanceCounter counter = (PerformanceCounter)index;
            builder.Append("; ").Append(counter).Append('=').Append(window.GetCounter(counter));
        }

        Logger.Debug(builder.ToString(), true);
    }

    public void Reconfigure(Config config)
    {
        if (config == null)
            throw new ArgumentNullException(nameof(config));
        if (_disposed)
            return;

        _config = config;
        _frozen = false;
        _failureLogged = false;
        _governor.Reconfigure(config.Performance, _lastNowSeconds);
        _profilingEnabled = _governor.Settings.Mode != PerformanceMode.Disabled;
        RefreshCurrentPolicy();
        // Reuse storage unless the configured window size changes.
        int windowSeconds = ValidatedWindowSeconds(config);
        if (_profiler.WindowSeconds == windowSeconds)
            _profiler.Reset();
        else
            _profiler = new PerformanceProfiler(windowSeconds);
        ResetWindowGate();
        _summary.Reset(_lastNowSeconds);
        _lastFloorWarningAt = double.NegativeInfinity;
    }

    /// <summary>Clears round measurements while preserving the governor tier.</summary>
    public void ResetForRound()
    {
        if (_disposed)
            return;

        _governor.ResetForRound(_lastNowSeconds);
        RefreshCurrentPolicy();
        _profiler.Reset();
        ResetWindowGate();
        _summary.Reset(_lastNowSeconds);
        _lastFloorWarningAt = double.NegativeInfinity;
    }

    public void Freeze()
    {
        FreezeInternal("monitor frozen");
    }

    public void Freeze(string reason)
    {
        FreezeInternal(string.IsNullOrWhiteSpace(reason) ? "monitor frozen" : reason);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        FreezeInternal("monitor disposed");
    }

    private static PerformanceProfiler CreateProfiler(Config config)
    {
        return new PerformanceProfiler(ValidatedWindowSeconds(config));
    }

    private static int ValidatedWindowSeconds(Config config)
    {
        return PerformanceConfigValidator.Validate(config.Performance).Config.EvaluationWindowSeconds;
    }

    private void TryLogSummary(double nowSeconds)
    {
        int interval = _governor.Settings.SummaryLogIntervalSeconds;
        if (interval <= 0)
            return;

        if (nowSeconds - _summary.StartedAt < interval)
            return;

        if (_summary.HasWindows)
        {
            Logger.Info(_summary.CreateLogMessage(_governor.Settings.Mode, Tier, _governor.IsRecoveryProbeActive));
        }

        _summary.Reset(nowSeconds);
    }

    private void FreezeInternal(string reason)
    {
        if (_frozen)
            return;

        _frozen = true;
        _profilingEnabled = false;
        _governor?.Freeze(reason);
        if (_config != null && _governor != null)
            RefreshCurrentPolicy();
    }

    private void FreezeAfterFailure(string reason)
    {
        FreezeInternal(reason);
        if (_failureLogged)
            return;

        _failureLogged = true;
        Logger.Warn(
            $"Performance monitor froze after {reason}. " +
            "The committed tier is retained; reload the configuration to retry profiling.");
    }

    private void ObserveTime(double nowSeconds)
    {
        if (!IsFinite(nowSeconds))
            return;

        if (!_hasTimeOrigin)
        {
            _hasTimeOrigin = true;
            _lastNowSeconds = nowSeconds;
            _governor.Reconfigure(_config.Performance, nowSeconds);
            _profilingEnabled = _governor.Settings.Mode != PerformanceMode.Disabled;
            RefreshCurrentPolicy();
            _summary.Reset(nowSeconds);
            return;
        }

        if (nowSeconds >= _lastNowSeconds)
            _lastNowSeconds = nowSeconds;
    }

    private void RefreshCurrentPolicy()
    {
        _currentPolicy = EffectivePerformancePolicy.Create(_config, _governor.CurrentTier);
    }

    private void ResetWindowGate()
    {
        _windowHasFrames = false;
        _windowHealthEligible = false;
    }

    private string PressureSource(PerformanceWindow window, bool serverHealthEligible)
    {
        bool hardTalky =
            window.TalkyMillisecondsPerFrame > _governor.Settings.HardTalkyBudgetMsPerFrame;
        bool softTalky =
            window.TalkyMillisecondsPerFrame > _governor.Settings.TalkyBudgetMsPerFrame;
        bool serverEmergency =
            serverHealthEligible &&
            window.FrameP95Milliseconds > _governor.Settings.ServerP95EmergencyMs;
        bool serverSoft =
            serverHealthEligible &&
            window.FrameP95Milliseconds > _governor.Settings.ServerP95DegradeMs;

        if ((hardTalky || softTalky) && (serverEmergency || serverSoft))
            return "Talky and server";
        if (hardTalky || softTalky)
            return "Talky";
        if (serverEmergency || serverSoft)
            return "server only; non-attributive";
        return "unattributed";
    }

    private static bool IsFinite(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }

}
