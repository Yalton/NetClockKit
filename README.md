# NetClockKit (Godot C# addon)

A synchronized network clock for Godot 4 / C#: NTP-style client/server time
offset estimation, an authoritative simulation tick, and deadline/timer
helpers built on top of it. Dependency-free — only `using Godot`, and every
`.Instance` reference is to the module's own singleton.

## Files

| File | Role |
|------|------|
| `NetworkClock.cs` | `ClockSample`, `NetworkTimeMath` (pure static math), `NetworkDeadline`, and `NetworkClock : Node` (the autoload that owns synchronization, ticks, and named timers). |

No `Log.cs` shim ships with this module. Nothing in `NetworkClock.cs` calls
into any logging API — the Wave 1 contract asks every module to carry its
own shim so that *if* it logs, it doesn't reach for a shared dependency, not
that every module must log. Shipping a shim nothing calls would be dead
code (RngKit, Task 2, made the same call).

## Setup

1. Copy/clone this folder to `res://addons/NetClockKit/`.
2. Register the autoload **script-first** (it's a single `Node` with no
   scene) in `project.godot`:
   ```ini
   [autoload]
   NetworkClock="*res://addons/NetClockKit/NetworkClock.cs"
   ```
3. Reference `NetClockKit.NetworkClock.Instance` from your own scripts, or
   use the pure `NetworkTimeMath` statics without any Godot node at all.

## API

```csharp
using NetClockKit;

// Pure math — no Node, no engine, testable off-thread or off-engine:
long offsetUsec = NetworkTimeMath.OffsetUsec(clientSendUsec, clientReceiveUsec, serverReceiveUsec);
ulong tick       = NetworkTimeMath.TickAt(serverTimeUsec);           // default 60 Hz
double remaining = NetworkTimeMath.RemainingSeconds(deadlineUsec, nowUsec);
float progress   = NetworkTimeMath.Progress(deadlineUsec, nowUsec, durationSeconds);

// The Node half, once registered as an autoload:
bool synced        = NetworkClock.Instance.IsSynchronized;
long serverNowUsec = NetworkClock.Instance.ServerTimeUsec;
ulong tickNow       = NetworkClock.Instance.AuthoritativeTick;

var deadline = NetworkClock.Instance.DeadlineAfter(seconds: 10.0);
if (deadline.Expired) { /* ... */ }
float p = deadline.Progress(durationSeconds: 10.0);

NetworkClock.Instance.ScheduleAfter(2.5, () => GD.Print("2.5 server-seconds later"));

// Server-authoritative named timers (server calls Start*, everyone reads *Remaining):
NetworkClock.Instance.StartRoundTimer(90.0);
double left = NetworkClock.Instance.RoundSecondsRemaining;
```

`NetworkTimeMath.OffsetUsec` is standard NTP-style offset: it estimates the
one-way network delay as half the observed round trip, then reports how far
the server's timestamp for the request sits from the client's own midpoint
of that round trip. A positive result means the server clock reads ahead of
the client; negative means it reads behind. This was verified against the
implementation, not assumed — see Porting caveats.

## Porting caveats

`NetworkTimeMath` is pure static math over `long` microseconds and is
testable off the engine; `NetworkClock` is the `Node` that owns sync. The
clock is *mostly* inert without a *real* multiplayer peer — `IsSynchronized`
returns false and `ServerTimeUsec` falls back to local time — but two
scheduling paths are not simply inert offline; see the two bullets below.
`TickRate` is a `const` (60): a project needing a different rate must pass
one explicitly to `TickAt`, or fork the constant. The named timers
`RoundTimer`/`MatchTimer` are conveniences, not a fixed vocabulary.

**Offline scheduling/timer behaviour is worse than a no-op — read before porting to single-player.**
`_Process` early-returns on `!HasRealPeer()`, and that gate sits above both
`RunScheduledActions()` and `CheckTimers()`. This is left as-is by design
(whether the scheduler should run on local time without a peer is a call
for a consumer to make, not this module) but it has two consequences a
porter needs to know about:
- `ScheduleAfter`/`ScheduleAtServerTime` accept work unconditionally and
  append it to an internal list that is **never drained offline** — an
  unbounded list, not merely a no-op. Scheduling repeatedly in a
  single-player session leaks memory for the life of the scene.
- `StartTimer` (and therefore `StartRoundTimer`/`StartMatchTimer`) guards
  on `!Multiplayer.IsServer()`, which reads `true` offline (see the
  `OfflineMultiplayerPeer` note below), so it proceeds and calls
  `Rpc(nameof(ApplyTimer), ...)`. Because `ApplyTimer` is `CallLocal = true`,
  that invocation runs locally even with no real peer, `_timers[name]` is
  set, and the `TimerStarted` event **does fire** offline. But
  `CheckTimers()` — the only place that raises `TimerExpired` and removes
  the entry — never runs offline, because it sits below the same
  `!HasRealPeer()` gate. A single-player consumer that starts a timer gets
  the start signal and then waits forever; the timer never expires and the
  entry never leaves `_timers`.

**Godot 4.6 auto-attaches an `OfflineMultiplayerPeer`.** Every `SceneTree`
now starts with a non-null `Multiplayer.MultiplayerPeer` (an
`OfflineMultiplayerPeer`) so RPC-decorated methods don't error in
single-player/no-network runs — it reports `HasMultiplayerPeer() == true`,
`IsServer() == true`, and `GetConnectionStatus() == Connected`. That makes
`Multiplayer.HasMultiplayerPeer()` alone useless as an "am I actually
networked" check: a demo or offline host would read as permanently
synchronized against no one, which is exactly the class of bug this module
exists to prevent. `NetworkClock` checks `Multiplayer.MultiplayerPeer is
not null and not OfflineMultiplayerPeer` instead, in both `_Process` and
`IsSynchronized`, so the clock stays honestly unsynchronized until a real
peer (ENet, WebSocket, etc.) is assigned. If you host on an older Godot 4.x
where no default peer is attached, this check still holds — `MultiplayerPeer`
is simply `null` there instead.
