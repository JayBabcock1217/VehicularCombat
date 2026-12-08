# Airfoil Component System

**Goal:** a data-driven, editor-configurable airfoil system where each wing
section is an `Airfoil` component defined by a draggable 4-corner quad, with
configurable control surfaces (flaps / ailerons / elevators), per-airfoil
aerodynamic polar curves (Cl/Cd vs AoA), real-time AOA tracking, final
lift/drag force vectors fed into the flight model, and a `Pilot` component
whose PID "ESC" controller flies the aircraft toward the direction the player's
mouse is pointing.

Everything is configured **in the Godot editor** (no code): drop components,
drag corner nodes, edit curves and numbers in the inspector.

---

## 1. Coordinate conventions

Inherited from `VehicleComponent`:

- Vehicle forward (nose) = **+X**, up = **+Y**, vehicle's LEFT side = **+Z**.
- Airfoil quads are placed in body space roughly flat (normal pointing up).
- The airfoil's **normal is chosen so it points up in body space**
  (`NormalUp`, default on), so both wings lift "up" regardless of which side
  they are on.

## 2. `Airfoil` component (`src/shared/components/Airfoil.cs`)

### 2.1 Geometry — the draggable 4-corner quad

Each airfoil's area is a planar quad defined by **four child `Node3D`s**:

```
Airfoil (Node3D, has script)
├── Corner0   = leading edge,  inboard
├── Corner1   = trailing edge, inboard
├── Corner2   = trailing edge, outboard
└── Corner3   = leading edge,  outboard
```

- In the editor, **select a corner node and drag it with the native Transform
  tool** — the plate mesh and control-surface quads rebuild live as you drag
  (`TransformChanged`). Corner positions are saved in the `.tscn`.
- Missing corners are created at sensible defaults on ready; in the editor
  they get persisted when you save the scene.
- Derived (cached on ready / on corner change):
  - `ChordLocal` = normalize(avg(C1−C0, C2−C3))  (LE→TE)
  - `SpanLocal`  = normalize(mid(C2,C3) − mid(C0,C1))  (inboard→outboard)
  - `NormalLocal` = Span × Chord, flipped to +Y if `NormalUp`
  - `Area` = ½·|(C2−C0) × (C3−C1)| (exact for planar quads)
  - `CenterLocal` = mean of the 4 corners (center of area)

### 2.2 Control surfaces (flaps / ailerons / elevators)

`[Export] ControlSurface[] Surfaces` — each is an `AirfoilControlSurface`
resource (its own inspector block). A surface is a sub-quad of the airfoil
described by **fractions**:

- `ChordStart/ChordEnd` — 0 = leading edge → 1 = trailing edge
- `SpanStart/SpanEnd`   — 0 = inboard → 1 = outboard
- `Kind` — `Flap` | `Aileron` | `Elevator` | `Rudder`
- `MaxDeflectionDeg` / `MinDeflectionDeg` — authority limits
- `ServoRateDegPerSec` — **ESC rate limit**: the surface only *moves* toward
  its commanded deflection at this rate (servo model).
- `PilotAxis` — `None` | `Pitch` | `Roll` | `Yaw` — which pilot command drives it
- `EffectSign` — +1/−1; elevators on a normal-up tail use **−1** (pitch-up
  needs the elevator to push the tail down); a rudder on a fin whose normal
  points RIGHT (+yaw-left) uses **+1** (a positive deflection pushes the tail
  right and yaws the nose left)
- `AileronSignOverride` — 0 = auto (derived from which wing side the airfoil
  sits on), ±1 = manual

Surfaces render as colored quads on the plate (flap = amber, aileron = cyan,
elevator = green, rudder = purple) and **animate their deflection** at runtime
(mesh is rebuilt with the TE edge rotated about the leading-edge span axis).
A **rudder** lives on a *vertical* tail airfoil: its quad is drawn in the
X–Y plane (normal pointing sideways), so its "lift" is a **side force** that
yaws the aircraft about the CoM — the same force-at-offset moment math that
gives the elevator its pitch authority.

### 2.3 Aerodynamic characteristics — the polar

`[Export] AirfoilPolar Polar` — an `AirfoilPolar` resource holding:

- `ClCurve` / `CdCurve` — Godot **`Curve`** resources: the inspector gives the
  full interactive **graph editor** (X = AoA in degrees, Y = coefficient).
  Default curves are pre-populated (cambered wing, stall ≈ 15°, ClMax ≈ 1.55,
  post-stall drop, stall drag spike) so the graph is ready to edit.
- Linear fallbacks (`ClSlopePerRad`, `ZeroLiftAoADeg`, `CdZero`,
  `InducedDragK`) used if a curve is empty.
- `MinAoADeg` / `MaxAoADeg` — clamp range (stall behavior lives in the curve
  shape; beyond the range the endpoint value holds).

### 2.4 Runtime per-airfoil aerodynamics

`Airfoil.ComputeAero(velocityWorld, attitude, airDensity)` (called by the
`FlightModel` every physics substep):

1. Relative wind in airfoil-local space: `W = −(basisLocalᵀ · attitudeᵀ · V)`.
2. **Angle of attack** (tracked in real time, exposed as `AoADeg`):
   project `W` onto the chord–normal plane,
   `aoa = atan2(Wp·normal, −(Wp·chord))`. Straight flight → 0°, nose-up → +.
3. Control surfaces shift the effective AoA:
   `aoa_eff = aoa + Σ δᵢ·KindFactor·AreaFracᵢ` (δ in rad) and add extra drag
   `ΔCd = Σ 0.008·δᵢ²·AreaFracᵢ`.
4. `Cl = Polar.GetCl(aoa_eff)`, `Cd = Polar.GetCd(aoa_eff) + ΔCd`,
   `q = ½ρ|W|²`.
5. **Final force vectors** (local, then rotated to world):
   `F = q·Area·(Cl·normal + Cd·Ŵ)`.
6. Moment about the body origin (CoM): `M = CenterBody × F_body` —
   aileron/elevator effects on pitch/roll arise *naturally* from the force
   acting at the wing tip / tail.

Telemetry exposed (HUD + tests): `AoADeg`, `Cl`, `Cd`, `Speed`,
`CurrentDeflections`, `TargetDeflections`.

## 3. `FlightModel` — 6-DOF-lite (`FlightModel.cs`)

Replaces the old point-mass model. State: position, world velocity,
attitude (Basis), body-frame angular velocity.

- Fixed substep **1/240 s** (accumulates render-frame delta, clamped at 0.1 s).
- Pure body-frame math with **cached geometry** (airfoil bases/areas/centers,
  engine directions) — no node reads inside the loop; the root transform is
  written once per frame.
- Forces: Σ engine thrust (body +X of each engine) + Σ airfoil lift/drag +
  parasite drag `q·S_total·CdBaseline·(−V̂)` + gravity.
- Moments: Σ airfoil `r × F` + angular damping (`−ω·AngularDamping`) +
  gyro term `ω × (Iω)`. Inertia = box estimate from the airfoil bounding box.
- Angular velocity clamped (`MaxAngularVel`), attitude re-orthonormalized.
- **Ground contact** (kept simple, Stage-0): pin y ≥ `GroundHeight`, kill
  downward vy, friction on vx/vz, and auto-level the attitude (yaw preserved)
  while grounded. Takeoff = lift exceeds weight → vy > 0 → leaves the clamp.
- Public API kept: `ThrottleTarget/Throttle`, `Velocity`, `CurrentThrust`,
  `MaybeCorrectTo`; added `Attitude`, `AngularVelocity`, `Grounded`,
  `SetState(pos, vel, attitude)`.

## 4. `Pilot` — PID "ESC" controller (`Pilot.cs`)

One `Pilot` per aircraft (also the cockpit/camera anchor, as before).

- **Input:** `SetDesiredDirection(dirWorld)` — the direction the player wants
  the aircraft to fly. The client feeds this from the mouse aim: *the aircraft
  flies the direction the camera is looking* (orbit camera, full 360°).
- **Control law** (per frame, in the air and at speed > 3 m/s):
  - `e = desiredDir − V̂` (velocity direction), rotated into body frame.
  - `pitchErr = e_body.y` (positive = want nose up),
    `rollErr = e_body.z` (positive = want to roll left).
  - Pitch, roll and yaw **PIDs** (Kp/Ki/Kd exported, anti-windup integral,
    live-rate damping) output **surface deflection commands** (deg), clamped to
    `MaxCommandDeg` and to each surface's authority. The yaw loop holds the
    actual heading (the nose/forward vector's horizontal heading) at the desired
    direction's heading by deflecting the rudder — bank/roll does the turning,
    the rudder keeps the nose on the commanded heading (weathervane + trim).
  - Command routing: surfaces with `PilotAxis = Pitch` get the pitch command ×
    their `EffectSign`; `Roll` surfaces get the roll command × wing-side sign
    (left airfoil → −, right → +) × `EffectSign`; `Yaw` surfaces get the yaw
    command × their `EffectSign` (no wing-side sign — there is one fin).
- **ESC/servo layer:** commands are *targets*; each `ControlSurface` moves its
  actual deflection toward the target at `ServoRateDegPerSec` (rate-limited
  servos) — the airfoil's `StepDeflections` does this each frame.
- Disengages on the ground (the ground handler owns attitude) and at very low
  speed (nothing to steer with).
- Runs on client + fly-test (any non-server mode); never on the headless
  server (the server only reads `Stats`).

## 5. Client / HUD wiring

- `Client._Process`: pushes the mouse aim direction into the `Pilot` while in
  game mode; `ThrottleTarget` still comes from Shift/Ctrl.
- `Hud` aircraft block: adds **AoA / airspeed / surface deflections** lines
  read live from the airfoils + pilot.

## 6. F-5E demo scene

`f5e.tscn` now carries the system end-to-end:

| Airfoil node  | Shape                          | Surfaces                        |
|---------------|--------------------------------|---------------------------------|
| `Wing-L`      | swept delta section, left side | `Aileron` (outer span, Roll)    |
| `Wing-R`      | swept delta section, right     | `Aileron` (outer span, Roll)    |
| `Tailplane`   | full-span tail quad            | `Elevator` (EffectSign −1, Pitch) |

`reference_jet.tscn` (the tuning scene) adds the **yaw axis** end-to-end: a
vertical tail airfoil (a small fin in the X–Y plane, normal pointing right)
carrying a `Rudder` surface (`PilotAxis = Yaw`, `EffectSign = +1`). It gives the
aircraft yaw authority so the Pilot's heading-hold loop has a surface to drive:

| Airfoil node  | Shape                            | Surfaces                        |
|---------------|----------------------------------|---------------------------------|
| `Wing-L` / `Wing-R` | flat wing sections       | `Aileron` (outer span, Roll)    |
| `Tailplane`   | full-span tail quad              | `Elevator` (EffectSign −1, Pitch) |
| `V_Tail`      | vertical fin (normal → right)    | `Rudder` (EffectSign +1, Yaw)   |

## 7. Flight test harness

`res://src/scenes/flytest.tscn` + `FlyTestDriver` — a headless, no-network
check of the whole loop. It spawns the F-5E at 60 m with 60 m/s forward
velocity, full-throttle option, and runs 90 s through phases: level →
left turn → level → climb, with 2.5 s direction blends. Every second it
prints telemetry (position, speed, AoA, commands, attitude) and ends with a
**PASS/FAIL** verdict: no NaNs, altitude within bounds, turn executed
(heading change ≥ 30°). Run:

```sh
godot --headless res://src/scenes/flytest.tscn
```

## 8. Known limitations (next iterations)

- No fuselage/structure drag model beyond parasite Cd on total area.
- AOA is per-airfoil from rigid-body velocity only (no rotational-rate
  correction: `α = aoa + (ω × r)·normal / V`).
- No flap-induced pitching moments beyond force-at-offset.
- Ground handling is a clamp + auto-level, not a full landing model.
- Pilot is attitude/flight-path only: no auto-throttle, no G-limits, no
  coordinated-turn bias yet.
