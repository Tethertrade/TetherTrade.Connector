using System.Net;
using TetherTrade.Connector.Protocol;

namespace TetherTrade.Connector.Agent;

/// <summary>
/// Replaces the agent's identity key over a live session (docs/protocol.md, "Key rotation"). The agent makes a new key pair, writes it to its own file, offers the new public key signed with the old key (and with the
/// new one), and switches to it only when the relay says the platform took it. It happens when a person asks for it in the Portal (<see cref="FrameType.RotateRequest"/>) and by itself when the key is older than
/// <see cref="AgentRuntime.RotateKeyAfter"/> (90 days). The relay never sends a key, code or setting: it only says that somebody asked, and the key is made here and never leaves.
/// </summary>
/// <remarks>
/// The new key is on disk before it is offered, because the answer can be lost after the platform took the key (the session broke): the agent then holds a key the platform refuses and a pending key it accepts, and
/// <see cref="AgentRunner"/> finds out at its next connection which of the two is the platform's.
/// </remarks>
internal sealed class KeyRotator(AgentRuntime runtime, MuxSession session, Welcome welcome)
{
    private readonly object _gate = new();
    private TaskCompletionSource<(RotateOutcome Outcome, string Text)>? _answer;
    private int _busy;

    /// <summary>How many rotations this session has completed (the platform took the key and the agent switched to it).</summary>
    public int Rotations { get; private set; }

    /// <summary>What the last attempt came to; null before the first.</summary>
    public RotateOutcome? LastOutcome { get; private set; }

    /// <summary>Whether this session can rotate: the relay offered it (an older relay would end the session at the frame) and the agent has somewhere to keep the new key.</summary>
    public bool CanRotate => runtime.State is not null && AgentFeatures.Offers(welcome.Features, AgentFeatures.RotateKey);

    /// <summary>The relay's answer to the key that was offered.</summary>
    public Task OnAnswer(RotateOutcome outcome, string text)
    {
        lock (_gate) _answer?.TrySetResult((outcome, text));
        return Task.CompletedTask;
    }

    /// <summary>A person asked this agent to make a new key now.</summary>
    public async Task OnRequestAsync(RotateRequestMessage request, CancellationToken cancellationToken)
    {
        AgentLog.Info($"A person asked this agent to make a new key ({request.RequestedAt:u}).");
        await RotateAsync("asked in the Portal", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Makes a new key and replaces the old one with it. Null when nothing was tried (the session cannot rotate, or one is under way); otherwise what the relay said, or null again when it said nothing in
    /// <see cref="AgentRuntime.RotationAnswerTimeout"/> (the key stays pending).
    /// </summary>
    /// <param name="reason">Why, for the log.</param>
    /// <param name="cancellationToken">Ends the wait (the session ended).</param>
    public async Task<RotateOutcome?> RotateAsync(string reason, CancellationToken cancellationToken)
    {
        if (!CanRotate)
        {
            AgentLog.Warn("This agent cannot replace its key over this session: " + (runtime.State is null ? "it has no state folder." : "the relay does not offer it."));
            return null;
        }
        if (Interlocked.Exchange(ref _busy, 1) != 0) return null;

        try
        {
            var state = runtime.State!;
            var current = runtime.Identity;
            AgentIdentity next;
            try { next = state.CreatePendingIdentity(Dns.GetHostName(), runtime.Time); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                AgentLog.Error($"A new key could not be written to the state folder, so the key was not replaced: {e.Message}");
                return null;
            }

            var answer = new TaskCompletionSource<(RotateOutcome, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _answer = answer;
            try
            {
                var message = KeyRotation.Sign(current, next, runtime.Pairing.ConnectorId, runtime.Pairing.AgentId, welcome.SessionId);
                await session.SendRotateKeyAsync(message, cancellationToken).ConfigureAwait(false);
                var (outcome, text) = await answer.Task.WaitAsync(runtime.RotationAnswerTimeout, runtime.Time, cancellationToken).ConfigureAwait(false);
                LastOutcome = outcome;
                Finish(state, next, outcome, text, reason);
                return outcome;
            }
            catch (Exception e) when (e is TimeoutException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                // The platform may have taken the key and the answer may have been lost: the pending key stays, and the next connection finds out which key the platform has.
                AgentLog.Warn("The relay's answer to the new key did not arrive; the new key is kept aside until the next connection settles which key the platform has.");
                runtime.Audit.Record(new AuditEntry(runtime.Time.GetUtcNow(), "rotate", null, null, "unanswered", 0, 0, 0, null, reason));
                return null;
            }
            finally { lock (_gate) _answer = null; }
        }
        finally { Volatile.Write(ref _busy, 0); }
    }

    private void Finish(AgentState state, AgentIdentity next, RotateOutcome outcome, string text, string reason)
    {
        if (outcome == RotateOutcome.Rotated)
        {
            state.PromotePendingIdentity();
            runtime.UseIdentity(next);
            Rotations++;
            AgentLog.Info($"The identity key was replaced ({reason}). The old key is gone from this machine and the platform refuses it.");
        }
        else
        {
            state.DiscardPendingIdentity();
            next.Dispose();
            AgentLog.Warn(outcome switch
            {
                RotateOutcome.Changed => "The platform has another key for this agent than the one that signed, so nothing was replaced. If this agent's state folder was copied from somewhere, pair it again.",
                RotateOutcome.Unavailable => "The platform could not take a new key just now; it is tried again later.",
                _ => "The platform did not take the new key, so the old one stays.",
            } + (string.IsNullOrWhiteSpace(text) ? "" : $" ({text})"));
        }
        runtime.Audit.Record(new AuditEntry(runtime.Time.GetUtcNow(), "rotate", null, null, outcome.ToString().ToLowerInvariant(), 0, 0, 0, null, reason));
    }

    /// <summary>
    /// The agent's own schedule: while the session lives, a key older than <see cref="AgentRuntime.RotateKeyAfter"/> is replaced, looked at once when the session starts (an agent that was off for months) and then every
    /// <see cref="AgentRuntime.RotationCheckEvery"/>. A rotation the platform refuses is tried again at the next look, with a new key each time.
    /// </summary>
    public async Task RunScheduleAsync(CancellationToken cancellationToken)
    {
        if (runtime.RotateKeyAfter <= TimeSpan.Zero || !CanRotate) return;
        try
        {
            using var timer = new PeriodicTimer(runtime.RotationCheckEvery, runtime.Time);
            do
            {
                var age = runtime.Time.GetUtcNow() - new DateTimeOffset(runtime.Identity.Certificate.NotBefore.ToUniversalTime());
                if (age >= runtime.RotateKeyAfter) await RotateAsync($"the key is {age.TotalDays:0} days old", cancellationToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // The session ended (or the agent is stopping): the schedule ends with it, and the next session starts a new one.
        }
    }
}
