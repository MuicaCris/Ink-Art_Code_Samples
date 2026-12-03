# Ink & Art: Gameplay Code Samples (Unity, C#)

<!-- Replace this line with a gameplay GIF, e.g. ![Gameplay](gameplay.gif) -->

Two gameplay scripts from **Ink & Art**, a co-op game I'm developing in Unity 6 with Netcode for GameObjects. The full project is private; these files are shared as code samples.

| File | What it is |
|---|---|
| [`src/PlayerController.cs`](src/PlayerController.cs) | Physics-based first-person player controller (Rigidbody) |
| [`src/CrumpleAI.cs`](src/CrumpleAI.cs) | Enemy AI built as a finite state machine |

---

## CrumpleAI: enemy state machine

The Crumple is a crumpled sheet of paper that looks like scenery until a player gets close.

```
Dormant ──(player too close / LiDAR alarm)──▶ Unfolding ──(timer)──▶ Attacking
   ▲                                                                     │
   └─────────────(timer)───── Refolding ◀──(target lost / out of range)──┘
```

**Design decisions**
- **One state, one method.** `Update()` only dispatches to `TickDormant()`, `TickUnfolding()`, `TickAttacking()` and `TickRefolding()`. All transitions go through `SetState()`, which also resets the state timer, so no state can leak a stale timer into the next one.
- **Server-authoritative.** The AI runs only on the server. Clients get just the current state as a single `byte` in a `NetworkVariable`, and the visual component animates from that. One small value is synced instead of a position stream plus animation flags.
- **Stalks only while unwatched.** While dormant, it rolls towards the nearest player but freezes whenever any player is looking at it. The check is a dot product between the player's flattened look direction and the direction to the enemy, compared against a tunable cone (`watchedDot`).
- **Jerky, broken movement.** Instead of steady chasing, it lunges in short hops (`lungeDistance`, `lungeDuration`, `lungePause`) with an ease-out curve, so it reads as something with broken limbs rather than a sliding NavMesh agent.
- **Systems talk to each other.** A LiDAR alarm elsewhere in the game can wake it from far away (`alarmWakeRange`), and an alarm-marked target is never dropped for being out of range.

## PlayerController: physics-based movement

- **Rigidbody movement** with rotation frozen, interpolation and continuous collision detection.
- **Robust ground check**: five downward raycasts (centre plus four offsets) instead of one, so the player doesn't count as airborne on ledges and uneven terrain.
- **No sticking to walls**: wall contacts are read in `OnCollisionStay`, and the part of the input pushing into the wall is projected out, so the player slides along walls instead of grinding against them.
- **Heavier fall**: an extra gravity multiplier while airborne, for a snappier jump arc.
- **Fall damage** measured from the highest point of the fall, with a safe distance, per-metre damage and a cap.
- **Gameplay modifiers** stack multiplicatively on speed: sprint, crouch, items, being "washed out" in water, speed ink.
- **Multiplayer**: only the owning client simulates its player; crouch state and look pitch are synced through `NetworkVariable`s.

---

*These files depend on other systems from the main project (health, input gate, map generator, items), so they won't compile on their own.*
