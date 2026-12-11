# NetClockKit (Godot C# addon)

A synchronized network clock for Godot 4 / C#: NTP-style client/server time
offset estimation, an authoritative simulation tick, and deadline/timer
helpers built on top of it. Dependency-free — only `using Godot`, and every
`.Instance` reference is to the module's own singleton.

## Files

| File | Role |
|------|------|
| `NetworkClock.cs` | `ClockSample`, `NetworkTimeMath` (pure static math), `NetworkDeadline`, and `NetworkClock : Node` (the autoload that owns synchronization, ticks, and named timers). |
| `Log.cs` | Minimal `GD.PushWarning` shim, tagged `[NetClockKit]`. One call site — the refused-schedule warning described under **Porting caveats**. |

## Install

```bash
git submodule add git@repo.billbert.co:artifactory/NetClockKit.git addons/NetClockKit
```

Submodule only: do not copy or edit the kit's files. If you already committed the
folder inline, `git rm -r --cached addons/NetClockKit` first; `git submodule add`
refuses a path that is already in the index.

## Wiring

Register the autoload in `project.godot`:

```ini
[autoload]
NetworkClock="*res://addons/NetClockKit/NetworkClock.cs"
```

Then read server time and run server-authoritative timers from any script:

```csharp
using Godot;
using NetClockKit;

public partial class Match : Node
{
    public override void _Ready()
    {
        var clock = NetworkClock.Instance;   // the autoload printed "[NetClockKit] live"
        if (Multiplayer.IsServer()) clock.StartRoundTimer(90.0);
        clock.ScheduleAfter(2.5, () => GD.Print("2.5 server-seconds later"));
    }

    public override void _Process(double delta)
    {
        var clock = NetworkClock.Instance;
        if (clock.IsSynchronized)
            GD.Print($"round ends in {clock.RoundSecondsRemaining:0.0}s");
    }
}
```

Running the game prints `[NetClockKit] live` once, when the autoload enters the
tree.

## Setup

1. Install the submodule (see Install).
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

### Signals

Four, all reachable from GDScript and the editor's connect panel. Godot's
source generator also emits a C# event of the same name for each, so
`clock.ProbeSent += handler` works from C# without `Connect`.

| Signal | Parameters |
|--------|-----------|
| `SampleReceived` | `int sequence, double rttMs, double offsetMs, long serverTick` |
| `ProbeSent` | `int sequence, long sentUsec` |
| `TimerStarted` | `string name, long serverDeadlineUsec` |
| `TimerExpired` | `string name` |

`SampleReceived` and `TimerStarted` are **flattened**: Godot signals cannot
marshal a C# `record struct`, so `ClockSample` and `NetworkDeadline` are
unpacked into their fields. `serverTick` is declared `long` rather than the
`ulong` of `AuthoritativeTick`, since a signal parameter must be a Variant
type — cast back if you need the unsigned value.

Two typed C# events survive alongside them for consumers that want the
struct back, under an `On` prefix because the unprefixed names now belong to
the generated signal events:

```csharp
NetworkClock.Instance.OnSampleReceived += (ClockSample s) => { /* ... */ };
NetworkClock.Instance.OnTimerStarted   += (string name, NetworkDeadline d) => { /* ... */ };
```

Each pair is emitted from a single place in the source (`ReceiveClockSample`
and `ApplyTimer`) so the two surfaces cannot drift apart.

`NetworkTimeMath.OffsetUsec` is standard NTP-style offset: it estimates the
one-way network delay as half the observed round trip, then reports how far
the server's timestamp for the request sits from the client's own midpoint
of that round trip. A positive result means the server clock reads ahead of
the client; negative means it reads behind. This was verified against the
implementation, not assumed — see Porting caveats.

## Porting caveats

`NetworkTimeMath` is pure static math over `long` microseconds and is
testable off the engine; `NetworkClock` is the `Node` that owns sync. The
clock is inert without a *real* multiplayer peer — `IsSynchronized` returns
false and `ServerTimeUsec` falls back to local time — except that the
scheduler and the named timers deliberately keep running in genuine
single-player; see the next section. `TickRate` is a `const` (60): a project
needing a different rate must pass one explicitly to `TickAt`, or fork the
constant. The named timers `RoundTimer`/`MatchTimer` are conveniences, not a
fixed vocabulary.

**Offline scheduling and timers: single-player works, a dropped peer goes inert.**
The module distinguishes two states that look identical to
`HasRealPeer()`, using a `_hasEverHadPeer` flag set the first time a real
peer is seen:

- **No peer, and none ever seen — genuine single-player.**
  `RunScheduledActions()` and `CheckTimers()` run every frame. The smoothed
  offset is zero, so `ServerTimeUsec` *is* the local monotonic clock, which
  is the right timeline for a session with no one else in it.
  `ScheduleAfter` callbacks fire, and a timer started with `StartTimer`
  raises `TimerExpired` when its deadline passes. (`StartTimer` guards on
  `!Multiplayer.IsServer()`, which reads `true` offline — see the
  `OfflineMultiplayerPeer` note below — so it proceeds, and `ApplyTimer`'s
  `CallLocal = true` runs it locally.)
- **A peer existed and is gone — a real disconnect.** `_Process` returns
  early and nothing drains. Firing callbacks and timers now would run them
  against a smoothed offset nobody else shares, which is worse than not
  firing them. `ScheduleAtServerTime` (and therefore `ScheduleAfter`)
  **refuses and warns** in this state rather than appending to a list that
  will never drain — an unbounded list, not a delayed callback. A consumer
  that schedules across a brief reconnect gap loses those callbacks; the
  warning is how you find out.

Earlier revisions gated both drains on `HasRealPeer()` unconditionally, so a
single-player consumer received `TimerStarted` and then waited forever, and
`_scheduled` grew without bound. Both are covered by the demo's smoke gate.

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
