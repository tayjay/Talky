using System;
using System.Collections.Generic;
using System.Threading;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles.FirstPersonControl.Thirdperson.Subcontrollers;
using Talky.Behaviours;
using Talky.Voice;
using UnityEngine;

namespace Talky.Api;

/// <summary>Authored speech presentation only. This API never sends audible audio.</summary>
public static class AuthoredNarration
{
    public const int ApiVersion = 1;
    public static bool IsAvailable => Plugin.Instance?.Runtime?.IsUnityThread == true;
    private static readonly Dictionary<uint, AuthoredNarrationSession> Sessions = new Dictionary<uint, AuthoredNarrationSession>();
    private static readonly List<AuthoredNarrationSession> Sweep = new List<AuthoredNarrationSession>();

    /// <summary>Call on the server Unity thread after assigning the dummy's private audience and role.</summary>
    public static bool TryBegin(ReferenceHub actor, ReferenceHub audience, object token,
        Func<bool> isCurrent, out AuthoredNarrationSession session, AuthoredNarrationProfile profile = null)
    {
        session = null;
        var runtime = Plugin.Instance?.Runtime;
        if (runtime?.IsUnityThread != true || !NetworkServer.active || actor == null || audience == null ||
            !actor.IsDummy || actor.netId == 0 || audience.netId == 0 || actor == audience ||
            audience.connectionToClient == null || !audience.connectionToClient.isReady || token == null || isCurrent == null)
            return false;
        if (Sessions.TryGetValue(actor.netId, out var previous))
        {
            if (previous.IsActive) return false;
            previous.Dispose();
        }
        try { if (!isCurrent()) return false; } catch { return false; }
        Player player = Player.Get(actor);
        if (player == null || player.IsDestroyed) return false;
        if (!runtime.TryGetSpeechTracker(actor.netId, out var speech))
        {
            runtime.RegisterPlayer(player);
            if (!runtime.TryGetSpeechTracker(actor.netId, out speech)) return false;
        }
        if (!ReferenceEquals(speech.Hub, actor)) return false;
        if (!runtime.TryGetLookOverride(actor.netId, out var look)) return false;
        try
        {
            session = new AuthoredNarrationSession(actor, audience, token, isCurrent,
                profile ?? new AuthoredNarrationProfile(), speech, look);
            Sessions[actor.netId] = session;
            speech.BindAuthoredSession(session);
            look.ClearOffsets();
            return true;
        }
        catch
        {
            session?.Dispose();
            session = null;
            return false;
        }
    }
    internal static void Tick()
    {
        // Callbacks may dispose other sessions; enumerate a stable snapshot.
        Sweep.Clear();
        foreach (var value in Sessions.Values) Sweep.Add(value);
        for (int i = 0; i < Sweep.Count; i++)
            if (!Sweep[i].IsActive) Sweep[i].Dispose();
        Sweep.Clear();
    }
    internal static void CancelAll()
    {
        Sweep.Clear();
        foreach (var session in Sessions.Values) Sweep.Add(session);
        for (int i = 0; i < Sweep.Count; i++) Sweep[i].Dispose();
        Sweep.Clear();
    }
    internal static void Cancel(uint actorId)
    {
        if (Sessions.TryGetValue(actorId, out var session)) session.Dispose();
    }
    internal static void Remove(AuthoredNarrationSession session)
    {
        if (Sessions.TryGetValue(session.ActorNetworkId, out var current) && ReferenceEquals(current, session))
            Sessions.Remove(session.ActorNetworkId);
    }
}

/// <summary>Snapshot when beginning a session; ignores dummy player SS preferences.</summary>
public sealed class AuthoredNarrationProfile
{
    public bool AnimateFace { get; set; } = true;
    public bool HeadBobbing { get; set; } = true;
    public EmotionPresetType IdleEmotion { get; set; } = EmotionPresetType.Neutral;
    public double LowDecibels { get; set; } = -50d;
    public double HighDecibels { get; set; } = -15d;
    /// <summary>Optional host courier: (preset, cleanup) -> delivered. Revalidate CanSendEmotion
    /// after serialization/diagnostic callbacks and immediately before the host's transport send.
    /// False or an exception never falls back to the built-in sender.</summary>
    public Func<EmotionPresetType, bool, bool> EmotionCourier { get; set; }
}

/// <summary>A single exact dummy, audience connection and lesson token. All methods are Unity-thread only.</summary>
public sealed class AuthoredNarrationSession : IDisposable
{
    private readonly ReferenceHub _actor, _audience;
    private readonly uint _audienceId;
    private readonly NetworkConnectionToClient _connection;
    private readonly Func<bool> _isCurrent;
    private readonly Func<EmotionPresetType, bool, bool> _emotionCourier;
    private readonly SpeechTracker _speech;
    private readonly LookOverride _look;
    private readonly AuthoredPcmStreamState _state;
    private readonly int _thread;
    internal AuthoredNarrationSession(ReferenceHub actor, ReferenceHub audience, object token,
        Func<bool> isCurrent, AuthoredNarrationProfile profile, SpeechTracker speech, LookOverride look)
    {
        if (double.IsNaN(profile.LowDecibels) || double.IsInfinity(profile.LowDecibels) ||
            double.IsNaN(profile.HighDecibels) || double.IsInfinity(profile.HighDecibels) ||
            profile.LowDecibels < -120 || profile.HighDecibels > 0 || profile.HighDecibels <= profile.LowDecibels)
            throw new ArgumentOutOfRangeException(nameof(profile));
        _actor = actor; _audience = audience; ActorNetworkId = actor.netId; _audienceId = audience.netId;
        _connection = audience.connectionToClient; _isCurrent = isCurrent; _speech = speech; _look = look;
        _emotionCourier = profile.EmotionCourier;
        _thread = Thread.CurrentThread.ManagedThreadId;
        _state = new AuthoredPcmStreamState(actor, audience, actor.connectionToClient,
            _connection, actor.roleManager.CurrentRole, token);
        AnimateFace = profile.AnimateFace; HeadBobbing = profile.HeadBobbing;
        IdleEmotion = profile.IdleEmotion; LowDecibels = profile.LowDecibels; HighDecibels = profile.HighDecibels;
    }
    public object Token => _state.Token;
    public uint ActorNetworkId { get; }
    public long ConsumedSamples => _state.ConsumedSamples;
    public long ConsumedFrames => _state.ConsumedFrames;
    public bool IsPaused => _state.IsPaused;
    public bool IsActive
    {
        get
        {
            if (_state.IsDisposed || _state.IsInvalidated || Thread.CurrentThread.ManagedThreadId != _thread)
                return false;
            bool valid;
            try
            {
                valid = HasCurrentScope() && _isCurrent() &&
                    !_state.IsDisposed && !_state.IsInvalidated && HasCurrentScope();
            }
            catch { valid = false; }
            if (!valid) _state.Invalidate();
            return valid;
        }
    }
    // The ownership callback can synchronously dispose this session or replace its native scope.
    // Recheck without invoking host code again, before any consumed-clock/presentation mutation.
    private bool HasCurrentScope() =>
        Plugin.Instance?.Runtime?.IsEnabled == true && _actor != null && _audience != null &&
        _actor.netId == ActorNetworkId && _audience.netId == _audienceId && _actor.IsDummy &&
        _connection.isReady && _state.Matches(_actor, _audience, _actor.connectionToClient,
            _audience.connectionToClient, _actor.roleManager.CurrentRole);
    internal bool AnimateFace { get; }
    internal bool HeadBobbing { get; }
    internal EmotionPresetType IdleEmotion { get; }
    internal double LowDecibels { get; }
    internal double HighDecibels { get; }
    /// <summary>sampleOffset is the start ordinal (0, then previous+count), never source decode/read-ahead position.</summary>
    public bool TryFeed(float[] mono48k, int offset, int count, long sampleOffset)
    {
        if (!IsActive || _speech.IsDisposed || !ReferenceEquals(_speech.AuthoredSession, this))
        { Dispose(); return false; }
        // Unity-thread only: no host callbacks may run between consume and signal presentation.
        if (!_state.TryConsume(mono48k, offset, count, sampleOffset)) return false;
        _speech.FeedAuthoredPcm(mono48k, offset, count, Time.time);
        return true;
    }
    public void Pause()
    {
        if (!IsActive) { Dispose(); return; }
        _state.Pause(); ResetPresentation();
    }
    public void Resume()
    {
        if (!IsActive) { Dispose(); return; }
        _state.Resume();
    }
    public void Dispose()
    {
        if (_state.IsDisposed || Thread.CurrentThread.ManagedThreadId != _thread) return;
        // Reset while the captured audience is still eligible, then revoke all future writes.
        try { ResetPresentation(); }
        catch (Exception exception)
        {
            LabApi.Features.Console.Logger.Debug("Authored narration reset failed: " + exception,
                Plugin.Instance?.Config?.Debug == true);
        }
        finally
        {
            _state.Dispose();
            AuthoredNarration.Remove(this);
        }
    }
    private void ResetPresentation()
    {
        if (!ReferenceEquals(_speech.AuthoredSession, this)) return;
        _speech.ResetAuthoredSignal(false);
        // Cleanup may run after attempt invalidation or runtime disable. It is still restricted
        // to the original hub/connection/role and current tracker owner; never reset a successor.
        try
        {
            SendEmotion(IdleEmotion, true);
        }
        finally
        {
            _look.ClearOffsets();
            Plugin.Instance?.Runtime?.RefreshLookActivity(_look);
        }
    }
    internal bool AllowsViewer(ReferenceHub receiver) => IsActive && ReferenceEquals(receiver, _audience) &&
        ReferenceEquals(receiver.connectionToClient, _connection);
    /// <summary>Repeat this guard after any serializer/diagnostic callbacks and immediately before
    /// sending. Cleanup skips only the caller cue validity, preserving exact native scope and owner.</summary>
    public bool CanSendEmotion(bool cleanup)
    {
        if (Thread.CurrentThread.ManagedThreadId != _thread || (!cleanup && !IsActive)) return false;
        try
        {
            return ReferenceEquals(_speech.AuthoredSession, this) && _actor != null && _audience != null &&
                _actor.netId == ActorNetworkId && _audience.netId == _audienceId && _actor.IsDummy &&
                _connection.isReady && _state.MatchesForCleanup(_actor, _audience, _actor.connectionToClient,
                    _audience.connectionToClient, _actor.roleManager.CurrentRole);
        }
        catch { return false; }
    }
    internal bool TryWriteEmotion(EmotionPresetType preset) => SendEmotion(preset, false);
    private bool SendEmotion(EmotionPresetType preset, bool cleanup)
    {
        if (!CanSendEmotion(cleanup)) return false;
        if (_emotionCourier != null)
        {
            try
            {
                if (!_emotionCourier(preset, cleanup)) return false;
            }
            catch { return false; }
        }
        else
        {
            // Standalone hosts may use the native sender. Hosts with callback-driven visibility
            // must provide the courier and repeat CanSendEmotion at their final transport boundary.
            _connection.Send(new EmotionSync.EmotionSyncMessage { HubNetId = ActorNetworkId, Data = preset });
        }
        Plugin.Instance?.Runtime?.RecordEmotionWrite();
        return true;
    }
}
