using System;
using Talky.Voice;

namespace Talky.Tests;

internal static class AuthoredPcmStreamTests
{
    public static int Run()
    {
        int assertions = 0;
        void Check(bool value, string message) { assertions++; if (!value) throw new Exception(message); }
        object actor = new object(), audience = new object(), actorConnection = new object(),
            audienceConnection = new object(), role = new object(), token = new object();
        var stream = new AuthoredPcmStreamState(actor, audience, actorConnection, audienceConnection, role, token);
        Check(stream.Matches(actor, audience, actorConnection, audienceConnection, role), "Exact captured identities accepted");
        Check(ReferenceEquals(token, stream.Token), "Caller token retained by identity");
        Check(!stream.Matches(new object(), audience, actorConnection, audienceConnection, role), "Actor replacement rejected");
        Check(!stream.Matches(actor, new object(), actorConnection, audienceConnection, role), "Audience replacement rejected");
        Check(!stream.Matches(actor, audience, new object(), audienceConnection, role), "Actor connection replacement rejected");
        Check(!stream.Matches(actor, audience, actorConnection, new object(), role), "Audience reconnect rejected");
        Check(!stream.Matches(actor, audience, actorConnection, audienceConnection, new object()), "Role recycling rejected");
        float[] samples = { 0f, 0.2f, -0.3f, 1f, -1f, 0f };
        Check(stream.TryConsume(samples, 1, 3, 0), "Nonzero array offset accepted");
        Check(stream.ConsumedSamples == 3, "Clock measures consumed mono samples");
        Check(stream.ConsumedFrames == 1, "Accepted frame count is independent of sample count");
        Check(!stream.TryConsume(samples, 0, 2, 0), "Duplicate or stale frame rejected");
        Check(!stream.TryConsume(samples, 0, 2, 4), "Skipped frame rejected");
        Check(!stream.TryConsume(samples, -1, 2, 3), "Negative offset rejected");
        Check(!stream.TryConsume(samples, 5, 2, 3), "Out of buffer range rejected");
        Check(!stream.TryConsume(samples, 0, 0, 3), "Empty frame rejected");
        Check(!stream.TryConsume(null, 0, 1, 3), "Null frame rejected");
        Check(!stream.TryConsume(new[] { float.NaN }, 0, 1, 3), "NaN rejected atomically");
        Check(!stream.TryConsume(new[] { float.PositiveInfinity }, 0, 1, 3), "Infinity rejected atomically");
        Check(!stream.TryConsume(new[] { 1.1f }, 0, 1, 3), "Clipping rejected atomically");
        Check(!stream.TryConsume(new float[48001], 0, 48001, 3), "Unbounded per-call work rejected");
        Check(stream.ConsumedSamples == 3, "Rejected frames never move clock");
        Check(stream.ConsumedFrames == 1, "Rejected frames never increment accepted frame count");
        stream.Pause();
        Check(stream.IsPaused && !stream.IsDisposed, "Pause retains ownership");
        Check(!stream.TryConsume(samples, 0, 2, 3), "Paused stream consumes no audio");
        stream.Resume();
        Check(!stream.IsPaused && stream.TryConsume(samples, 3, 2, 3), "Resume continues at exact sample ordinal");
        Check(stream.ConsumedSamples == 5, "Pause does not rewind clock");
        stream.Dispose(); stream.Dispose(); stream.Resume();
        Check(stream.IsDisposed && stream.IsPaused, "Disposal is terminal and idempotent");
        Check(!stream.TryConsume(samples, 0, 1, 5), "Disposed stream rejects delayed frame");
        Check(!stream.Matches(actor, audience, actorConnection, audienceConnection, role), "Disposed owner cannot present");
        var successor = new AuthoredPcmStreamState(actor, audience, actorConnection, audienceConnection, role, new object());
        Check(successor.TryConsume(samples, 0, 1, 0), "Replacement stream starts independently at zero");
        Check(successor.ConsumedSamples == 1 && stream.ConsumedSamples == 5, "Disposed token cannot reset successor clock");
        object invalidToken = new object();
        var invalidated = new AuthoredPcmStreamState(actor, audience, actorConnection, audienceConnection, role, invalidToken);
        Check(invalidated.TryConsume(samples, 0, 2, 0), "Cue starts before caller invalidation");
        invalidated.Invalidate();
        Check(invalidated.IsInvalidated, "Caller lease failure is terminal");
        Check(!invalidated.Matches(actor, audience, actorConnection, audienceConnection, role), "Invalidated cue cannot present");
        Check(!invalidated.TryConsume(samples, 0, 2, 2), "Invalidated cue rejects delayed consumed frame");
        Check(invalidated.MatchesForCleanup(actor, audience, actorConnection, audienceConnection, role),
            "Attempt invalidation before Dispose still permits private idle cleanup");
        Check(!invalidated.MatchesForCleanup(actor, audience, actorConnection, new object(), role),
            "Reconnect prevents cleanup reaching replacement connection");
        Check(!invalidated.MatchesForCleanup(actor, audience, actorConnection, audienceConnection, new object()),
            "Role reuse prevents stale cleanup");
        invalidated.Resume();
        Check(!invalidated.TryConsume(samples, 0, 2, 2), "Resume cannot revive invalidated cue");
        invalidated.Dispose();
        Check(!invalidated.MatchesForCleanup(actor, audience, actorConnection, audienceConnection, role),
            "Disposed handle cannot reset a successor");
        Check(successor.TryConsume(samples, 1, 1, 1), "Old cue cleanup does not invalidate successor");
        return assertions;
    }
}
