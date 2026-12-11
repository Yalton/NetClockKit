#nullable enable
using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NetClockKit;

public readonly record struct ClockSample(int Sequence, double RttMs, double OffsetMs, ulong ServerTick);

public static class NetworkTimeMath
{
    public static long OffsetUsec(long clientSendUsec, long clientReceiveUsec, long serverReceiveUsec)
    {
        var rttUsec = Math.Max(0, clientReceiveUsec - clientSendUsec);
        return serverReceiveUsec + rttUsec / 2 - clientReceiveUsec;
    }

    public static ulong TickAt(long serverTimeUsec, int tickRate = NetworkClock.TickRate) =>
        (ulong)Math.Max(0, serverTimeUsec * tickRate / 1_000_000);

    public static double RemainingSeconds(long deadlineUsec, long nowUsec) =>
        Math.Max(0, (deadlineUsec - nowUsec) / 1_000_000.0);

    public static float Progress(long deadlineUsec, long nowUsec, double durationSeconds) =>
        durationSeconds <= 0 ? 1f :
        Math.Clamp(1f - (float)(RemainingSeconds(deadlineUsec, nowUsec) / durationSeconds), 0f, 1f);
}

public readonly record struct NetworkDeadline(long ServerDeadlineUsec)
{
    public double RemainingSeconds =>
        NetworkTimeMath.RemainingSeconds(ServerDeadlineUsec, NetworkClock.Instance.ServerTimeUsec);
    public bool Expired => NetworkClock.Instance.ServerTimeUsec >= ServerDeadlineUsec;
    public float Progress(double durationSeconds) =>
        NetworkTimeMath.Progress(ServerDeadlineUsec, NetworkClock.Instance.ServerTimeUsec, durationSeconds);
}

/// <summary>NTP-style monotonic server clock and authoritative 60 Hz simulation timeline.</summary>
public partial class NetworkClock : Node
{
    public const int TickRate = 60;
    public const string RoundTimer = "round";
    public const string MatchTimer = "match";
    public static NetworkClock Instance { get; private set; } = null!;

    // Outward communication is by Godot [Signal], so GDScript and the editor's
    // connect panel can reach it. Godot's source generator emits a C# event of
    // the same name for each one, so C# consumers still write `clock.ProbeSent
    // += handler` with the same signature.
    //
    // Signals cannot marshal a C# record struct, so the two that carried one are
    // flattened here. The typed C# events below them survive under an `On`
    // prefix (the unprefixed name now belongs to the generated signal event) so
    // a C# consumer can still receive a ClockSample/NetworkDeadline rather than
    // loose parameters. Both surfaces are emitted from one place each — see
    // ReceiveClockSample and ApplyTimer.
    [Signal] public delegate void SampleReceivedEventHandler(int sequence, double rttMs, double offsetMs, long serverTick);
    [Signal] public delegate void ProbeSentEventHandler(int sequence, long sentUsec);
    [Signal] public delegate void TimerStartedEventHandler(string name, long serverDeadlineUsec);
    [Signal] public delegate void TimerExpiredEventHandler(string name);

    /// <summary>Typed C# counterpart of the <see cref="SignalName.SampleReceived"/> signal.</summary>
    public event Action<ClockSample>? OnSampleReceived;
    /// <summary>Typed C# counterpart of the <see cref="SignalName.TimerStarted"/> signal.</summary>
    public event Action<string, NetworkDeadline>? OnTimerStarted;

    public bool IsSynchronized => HasRealPeer() &&
        (Multiplayer.IsServer() || _receivedSamples >= 3);
    public long ServerTimeUsec => LocalUsec + (long)_smoothedOffsetUsec;
    public double ServerTimeSeconds => ServerTimeUsec / 1_000_000.0;
    public ulong AuthoritativeTick => NetworkTimeMath.TickAt(ServerTimeUsec);
    public double LastRttMs { get; private set; }

    private static long LocalUsec => (long)Time.GetTicksUsec();
    private readonly Dictionary<int, long> _pending = new();
    private readonly Dictionary<string, NetworkDeadline> _timers = new();
    private readonly List<ScheduledAction> _scheduled = new();
    private double _probeAccumulator;
    private double _smoothedOffsetUsec;
    private int _sequence;
    private int _receivedSamples;
    // Distinguishes "never networked" (genuine single-player) from "was
    // networked and lost the peer" (a real disconnect). See _Process.
    private bool _hasEverHadPeer;

    private sealed record ScheduledAction(long AtUsec, Action Callback);

    public override void _Ready()
    {
        Instance = this;
        GD.Print("[NetClockKit] live");
    }

    public override void _ExitTree()
    {
        if (Instance == this) Instance = null!;
    }

    // Godot 4.6 auto-attaches an OfflineMultiplayerPeer to every SceneTree so
    // RPC-decorated methods don't error out in single-player/no-network runs
    // (it reports HasMultiplayerPeer() == true and IsServer() == true). That
    // makes Multiplayer.HasMultiplayerPeer() alone useless as an "am I
    // actually networked" check — a demo or single-player host would appear
    // permanently synchronized against no one. Treat only a real, non-stub
    // peer as "connected".
    private bool HasRealPeer() =>
        Multiplayer.MultiplayerPeer is not null and not OfflineMultiplayerPeer;

    public override void _Process(double delta)
    {
        if (HasRealPeer())
        {
            _hasEverHadPeer = true;
            if (!Multiplayer.IsServer())
            {
                _probeAccumulator += delta;
                if (_probeAccumulator >= 0.5)
                {
                    _probeAccumulator = 0;
                    SendProbe();
                }
            }
        }
        else if (_hasEverHadPeer)
        {
            // A peer existed and is gone: a real disconnect. Stay inert. Firing
            // timers and callbacks now would run them against a smoothed offset
            // nobody else shares, which is worse than not firing them at all.
            return;
        }

        // With no peer and none ever seen, this is genuine single-player: the
        // offset is zero, so ServerTimeUsec is the local monotonic clock and
        // draining on it is correct. Without this, a single-player consumer got
        // TimerStarted and then waited forever for TimerExpired, and _scheduled
        // grew without bound.
        RunScheduledActions();
        CheckTimers();
    }

    public NetworkDeadline DeadlineAfter(double seconds) =>
        new(ServerTimeUsec + (long)(Math.Max(0, seconds) * 1_000_000));

    public void ScheduleAtServerTime(long serverTimeUsec, Action callback)
    {
        // Refuse rather than accumulate. _Process stays inert after a peer is
        // lost, so anything queued now would never drain — an unbounded list,
        // not a delayed callback. Single-player (no peer ever) still schedules
        // normally and drains on the local clock.
        if (_hasEverHadPeer && !HasRealPeer())
        {
            Log.Warn("ScheduleAtServerTime ignored: the multiplayer peer is gone, " +
                     "so the scheduler is inert and this callback would never run.");
            return;
        }
        _scheduled.Add(new ScheduledAction(serverTimeUsec, callback));
        _scheduled.Sort((a, b) => a.AtUsec.CompareTo(b.AtUsec));
    }

    public void ScheduleAfter(double seconds, Action callback) =>
        ScheduleAtServerTime(DeadlineAfter(seconds).ServerDeadlineUsec, callback);

    public void StartTimer(string name, double durationSeconds)
    {
        if (!Multiplayer.IsServer()) return;
        Rpc(nameof(ApplyTimer), name, DeadlineAfter(durationSeconds).ServerDeadlineUsec);
    }

    public NetworkDeadline GetTimer(string name) =>
        _timers.GetValueOrDefault(name, new NetworkDeadline(ServerTimeUsec));

    public double RemainingSeconds(string name) =>
        _timers.TryGetValue(name, out var timer) ? timer.RemainingSeconds : 0;

    public void StartRoundTimer(double durationSeconds) => StartTimer(RoundTimer, durationSeconds);
    public void StartMatchTimer(double durationSeconds) => StartTimer(MatchTimer, durationSeconds);
    public double RoundSecondsRemaining => RemainingSeconds(RoundTimer);
    public double MatchSecondsRemaining => RemainingSeconds(MatchTimer);

    private void SendProbe()
    {
        var sequence = ++_sequence;
        var sent = LocalUsec;
        _pending[sequence] = sent;
        EmitSignal(SignalName.ProbeSent, sequence, sent);
        RpcId(1, nameof(RequestClockSample), sequence, sent);
    }

    [Rpc(MultiplayerApi.RpcMode.AnyPeer, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void RequestClockSample(int sequence, long clientSendUsec)
    {
        if (!Multiplayer.IsServer()) return;
        RpcId(Multiplayer.GetRemoteSenderId(), nameof(ReceiveClockSample),
            sequence, clientSendUsec, LocalUsec, AuthoritativeTick);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = false,
        TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void ReceiveClockSample(int sequence, long clientSendUsec, long serverReceiveUsec, ulong serverTick)
    {
        if (!_pending.Remove(sequence)) return;
        var received = LocalUsec;
        var rttUsec = Math.Max(0, received - clientSendUsec);
        var offsetUsec = NetworkTimeMath.OffsetUsec(clientSendUsec, received, serverReceiveUsec);
        _smoothedOffsetUsec = _receivedSamples == 0
            ? offsetUsec
            : Mathf.Lerp(_smoothedOffsetUsec, offsetUsec, 0.15);
        _receivedSamples++;
        LastRttMs = rttUsec / 1000.0;
        // One place, both surfaces — keep these two lines together so the signal
        // and the typed event cannot drift apart.
        EmitSignal(SignalName.SampleReceived, sequence, LastRttMs, offsetUsec / 1000.0, (long)serverTick);
        OnSampleReceived?.Invoke(new ClockSample(sequence, LastRttMs, offsetUsec / 1000.0, serverTick));
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, CallLocal = true,
        TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void ApplyTimer(string name, long deadlineUsec)
    {
        var timer = new NetworkDeadline(deadlineUsec);
        _timers[name] = timer;
        // One place, both surfaces — see the note on the declarations above.
        EmitSignal(SignalName.TimerStarted, name, deadlineUsec);
        OnTimerStarted?.Invoke(name, timer);
    }

    private void CheckTimers()
    {
        if (_timers.Count == 0) return;
        foreach (var (name, deadline) in _timers.ToArray())
        {
            if (!deadline.Expired) continue;
            _timers.Remove(name);
            EmitSignal(SignalName.TimerExpired, name);
        }
    }

    private void RunScheduledActions()
    {
        while (_scheduled.Count > 0 && _scheduled[0].AtUsec <= ServerTimeUsec)
        {
            var callback = _scheduled[0].Callback;
            _scheduled.RemoveAt(0);
            callback();
        }
    }
}
