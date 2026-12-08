using System;

namespace Talky.Voice;

/// <summary>Identity-bound, contiguous consumed-output clock for a mono 48 kHz authored stream.</summary>
public sealed class AuthoredPcmStreamState : IDisposable
{
    private readonly object _actor, _audience, _actorConnection, _audienceConnection, _role;
    public AuthoredPcmStreamState(object actor, object audience, object actorConnection,
        object audienceConnection, object role, object token)
    {
        _actor = actor ?? throw new ArgumentNullException(nameof(actor));
        _audience = audience ?? throw new ArgumentNullException(nameof(audience));
        _actorConnection = actorConnection;
        _audienceConnection = audienceConnection ?? throw new ArgumentNullException(nameof(audienceConnection));
        _role = role ?? throw new ArgumentNullException(nameof(role));
        Token = token ?? throw new ArgumentNullException(nameof(token));
    }
    public const int SampleRate = 48000;
    public object Token { get; }
    public long ConsumedSamples { get; private set; }
    public long ConsumedFrames { get; private set; }
    public bool IsPaused { get; private set; }
    public bool IsDisposed { get; private set; }
    public bool IsInvalidated { get; private set; }
    public bool Matches(object actor, object audience, object actorConnection,
        object audienceConnection, object role) => !IsInvalidated &&
        MatchesForCleanup(actor, audience, actorConnection, audienceConnection, role);
    /// <summary>Attempt invalidation revokes signal input but still permits one exact-scope cleanup.</summary>
    public bool MatchesForCleanup(object actor, object audience, object actorConnection,
        object audienceConnection, object role) => !IsDisposed && ReferenceEquals(_actor, actor) && ReferenceEquals(_audience, audience) &&
        ReferenceEquals(_actorConnection, actorConnection) &&
        ReferenceEquals(_audienceConnection, audienceConnection) && ReferenceEquals(_role, role);

    /// <summary>Rejects stale/repeated/skipped frames atomically, including non-finite or out-of-range PCM.</summary>
    public bool TryConsume(float[] samples, int offset, int count, long sampleOffset)
    {
        if (IsDisposed || IsInvalidated || IsPaused || samples == null || offset < 0 || count <= 0 ||
            count > SampleRate || offset > samples.Length - count ||
            sampleOffset != ConsumedSamples || ConsumedSamples > long.MaxValue - count)
            return false;
        for (int i = offset; i < offset + count; i++)
            if (float.IsNaN(samples[i]) || float.IsInfinity(samples[i]) || Math.Abs(samples[i]) > 1f)
                return false;
        ConsumedSamples += count;
        ConsumedFrames++;
        return true;
    }
    public void Invalidate() { IsInvalidated = true; }
    public void Pause() { if (!IsDisposed) IsPaused = true; }
    public void Resume() { if (!IsDisposed) IsPaused = false; }
    public void Dispose() { IsDisposed = true; IsPaused = true; }
}
