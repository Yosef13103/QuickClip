using System.Diagnostics;
using System.Globalization;

namespace QuickClip.Recording.Obs;

internal enum OwnerTargetState { Idle, Pending, Held, Releasing, Faulted, Closed }

/// <summary>
/// Owner side of the opt-in target protocol. A target that passes local admission is only <see cref="OwnerTargetState.Pending"/>:
/// it counts as held solely after the host's correlated "target-held" for that exact request. Every request carries a
/// new sequence number; a reply that is malformed, names another number, arrives out of order, is unsolicited or gives
/// an unknown reason faults the owner, and so do a missing reply (<see cref="Expire"/>), host exit and stop
/// (<see cref="Close"/>). Faulted and closed are terminal: nothing is held and nothing more is sent. A revoked
/// identity is discarded and never requested again. Thread-safe; the clock is injected for tests.
/// </summary>
internal sealed class ObsTargetOwner(Func<long> nowMs, int replyTimeoutMs = 2000)
{
    private const int MaxDiscarded = 64;
    private static readonly HashSet<string> Refusals = ["discarded", "unwatched", "ambiguous", "forbidden", "process-gone", "process-reused",
        "no-window", "window-moved", "window-reused"];
    private static readonly HashSet<string> Revocations = ["window-destroyed", "process-gone", "process-reused", "no-window", "window-moved",
        "window-reused"];

    private readonly object _gate = new();
    private readonly Queue<ObsGameTarget> _discardOrder = new();
    private readonly HashSet<ObsGameTarget> _discarded = [];
    private OwnerTargetState _state;
    private ObsGameTarget _target;
    private long _lastSeq, _seq, _deadline;
    private bool _revokedWhileReleasing;
    private string _reason = "none";

    internal OwnerTargetState State { get { lock (_gate) return _state; } }

    /// <summary>Why the last request settled or the owner faulted or closed ("held", a refusal, a revocation, "timeout" ...).</summary>
    internal string Reason { get { lock (_gate) return _reason; } }

    /// <summary>True only while the host has acknowledged exactly this owner's current request.</summary>
    internal bool HostHolds(out ObsGameTarget target)
    {
        lock (_gate)
        {
            target = _state == OwnerTargetState.Held ? _target : default;
            return _state == OwnerTargetState.Held;
        }
    }

    /// <summary>
    /// The command naming <paramref name="target"/>, or null (with the reason) when nothing may be sent: the owner is
    /// busy, faulted or closed, the identity was revoked before, or local admission refuses it.
    /// </summary>
    internal string? Request(in ObsGameTarget target, IWindowTargetProbe probe, uint selfPid, out string reason)
    {
        lock (_gate)
        {
            if (_state != OwnerTargetState.Idle) reason = _state is OwnerTargetState.Faulted or OwnerTargetState.Closed ? "closed" : "busy";
            else if (_discarded.Contains(target)) reason = "discarded";
            else
            {
                TargetVerdict verdict = ObsTargetAdmission.Evaluate(target, probe, selfPid);
                reason = verdict == TargetVerdict.Admitted ? "pending" : ObsTargetAdmission.Name(verdict);
                if (verdict == TargetVerdict.Admitted)
                {
                    (_seq, _target, _state, _deadline) = (++_lastSeq, target, OwnerTargetState.Pending, nowMs() + replyTimeoutMs);
                    _reason = reason;
                    return target.ToCommand(_seq);
                }
            }
            return null;
        }
    }

    /// <summary>The release for the held target, or null when the host holds nothing of this owner's.</summary>
    internal string? Release()
    {
        lock (_gate)
        {
            if (_state != OwnerTargetState.Held) return null;
            (_state, _deadline, _revokedWhileReleasing) = (OwnerTargetState.Releasing, nowMs() + replyTimeoutMs, false);
            return string.Create(CultureInfo.InvariantCulture, $"{ObsTargetControl.Release} seq={_seq}");
        }
    }

    /// <summary>Applies one host reply (without the host prefix). False when the owner is faulted afterwards.</summary>
    internal bool OnReply(string reply)
    {
        lock (_gate)
        {
            if (_state is OwnerTargetState.Faulted or OwnerTargetState.Closed) return _state != OwnerTargetState.Faulted;
            string[] parts = reply.Split(' ', 3);
            if (parts.Length != 3 || !ObsGameTarget.TryField(parts[1], "seq", out ulong raw) || raw != (ulong)_seq || _seq == 0)
                return Fault(_state == OwnerTargetState.Idle ? "unsolicited" : "uncorrelated");
            (string kind, string detail) = (parts[0], parts[2]);
            switch (_state)
            {
                case OwnerTargetState.Pending when kind == "target-held" && detail == ObsTargetControl.HeldDetail:
                    Settle(OwnerTargetState.Held, "held");
                    return true;
                case OwnerTargetState.Pending when kind == "target-refused" && Refusals.Contains(detail):
                    if (detail == "discarded") Discard(_target);
                    Settle(OwnerTargetState.Idle, detail);
                    return true;
                case OwnerTargetState.Held when kind == "target-revoked" && Revocations.Contains(detail):
                    Discard(_target);
                    Settle(OwnerTargetState.Idle, detail);
                    return true;
                case OwnerTargetState.Releasing when kind == "target-released" && detail == "owner" && !_revokedWhileReleasing:
                    Settle(OwnerTargetState.Idle, "released");
                    return true;
                case OwnerTargetState.Releasing when kind == "target-revoked" && Revocations.Contains(detail) && !_revokedWhileReleasing:
                    // The host revoked it before it read the release; that release is then refused as none-held.
                    Discard(_target);
                    (_revokedWhileReleasing, _reason) = (true, detail);
                    return true;
                case OwnerTargetState.Releasing when kind == "target-refused" && detail == "none-held" && _revokedWhileReleasing:
                    Settle(OwnerTargetState.Idle, _reason);
                    return true;
                default:
                    return Fault("unexpected");
            }
        }
    }

    /// <summary>Faults the owner when an awaited reply is overdue. True when it faulted now.</summary>
    internal bool Expire()
    {
        lock (_gate)
            return _state is OwnerTargetState.Pending or OwnerTargetState.Releasing && nowMs() >= _deadline && !Fault("timeout");
    }

    /// <summary>The host exited, is stopping or is disposed: nothing is held any more and nothing more is sent.</summary>
    internal void Close(string reason)
    {
        lock (_gate)
        {
            if (_state is OwnerTargetState.Faulted or OwnerTargetState.Closed) return;
            Settle(OwnerTargetState.Closed, reason);
        }
    }

    /// <summary>Waits up to <paramref name="wait"/> for a pending request or release to settle; an overdue reply faults.</summary>
    internal OwnerTargetState WaitSettled(TimeSpan wait)
    {
        var timer = Stopwatch.StartNew();
        lock (_gate)
        {
            while (_state is OwnerTargetState.Pending or OwnerTargetState.Releasing)
            {
                long untilDeadline = _deadline - nowMs();
                if (untilDeadline <= 0)
                {
                    Fault("timeout");
                    break;
                }
                long left = (long)(wait - timer.Elapsed).TotalMilliseconds;
                if (left <= 0) break;
                Monitor.Wait(_gate, (int)Math.Min(Math.Min(untilDeadline, left), int.MaxValue));
            }
            return _state;
        }
    }

    private bool Fault(string reason)
    {
        Settle(OwnerTargetState.Faulted, reason);
        return false;
    }

    private void Settle(OwnerTargetState state, string reason)
    {
        (_state, _reason) = (state, reason);
        if (state != OwnerTargetState.Held && state != OwnerTargetState.Releasing) _target = default;
        Monitor.PulseAll(_gate);
    }

    private void Discard(in ObsGameTarget target)
    {
        if (!_discarded.Add(target)) return;
        _discardOrder.Enqueue(target);
        if (_discardOrder.Count > MaxDiscarded) _discarded.Remove(_discardOrder.Dequeue());
    }
}
