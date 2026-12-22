# Wind Tunnel PID Auto-Tuner

> **⚠ STALE DOCUMENT (2026-12-18):** the files this page describes
> (`pid_tuner.tscn`, `PidTunerDriver.cs`, `SceneGainPatcher.cs`) do not exist
> in this repository. The tuning tool that actually works is
> **`src/scenes/AgentTuner.cs`** (headless, deterministic): see
> **`docs/PILOT_TUNING.md`** §4/§7 for the current workflow and results.
> The text below is kept for historical reference only.

The wind tunnel is an offline, scene-agnostic PID auto-tuner that works on ANY aircraft scene you throw at it. It combines three industrial-standard methods:

1. **Relay feedback identification** (Åström–Hägglund auto-tune) — the method inside commercial PID boxes, Betaflight, and ArduPilot
2. **Pattern-search refinement** — coordinate descent with log-spaced multipliers
3. **Multi-speed + maneuver gauntlet** — gates the result before applying gains

## Quick Start

### In the editor (button)

Open `res://src/scenes/pid_tuner.tscn` and press **F6** (or the Run Project button).
The scene shows a **Run Tuning** button in the top-left corner — click it to start.
The window stays open when the run finishes, so you can press the button again to
re-tune with different settings. Results print to the console and land in
`user://pid_results.json`.

### From the command line (headless)

Set `RunOnButton = false` (and `QuitOnFinish = true`) in the scene, or just use the
environment variables below — when `RunOnButton` is false the tuner auto-runs on
start and quits when done:

```bash
# Tune the default F-5E (scene export in pid_tuner.tscn)
godot --headless res://src/scenes/pid_tuner.tscn

# Tune a different aircraft
AIRCRAFT=res://src/vehicles/Aircraft/your_plane.tscn \
  godot --headless res://src/scenes/pid_tuner.tscn

# Apply the tuned gains to the scene file (only if gauntlet passes)
APPLY=1 godot --headless res://src/scenes/pid_tuner.tscn
```


## Environment Variables

| Variable | Default | Description |
|----------|---------|-------------|
| `AIRCRAFT` | (scene export) | Path to the aircraft .tscn to tune |
| `AXES` | `pitch,yaw,roll` | Which axes to tune (comma-separated) |
| `SPEED` | `300` | Trial airspeed (m/s) |
| `STEP` | `10` | Step size for trials (degrees) |
| `RELAY` | `1` | Enable relay identification phase (0=disable) |
| `RELAYAMP` | `8` | Relay amplitude (degrees of surface command) |
| `RULE` | `znmod` | Tuning rule: `zn` (classic ZN), `znmod` (modified, default), `tl` (Tyreus–Luyben) |
| `SEARCH` | `1` | Enable pattern-search refinement (0=disable) |
| `APPLY` | `0` | Write gains back to the scene file (1=enable, requires gauntlet pass) |
| `OUT` | `user://pid_results.json` | JSON report path |
| `QUIET` | `0` | Suppress per-trial output (1=quiet) |
| `TRACE_MANEUVER` | `0` | Per-maneuver telemetry (1=enable) |

### Scene inspector (button mode)

| Export | Default | Description |
|--------|---------|-------------|
| `RunOnButton` | `false` | When true, wait for the Run button instead of auto-running |
| `RunButton` | (auto-find) | The Button node to listen to; when null, the first Button child named "RunButton" is used |
| `QuitOnFinish` | `true` | Quit the game when the pipeline finishes (set false in button mode so the window stays open) |
| `ApplyGainsOnPass` | `true` | Write the tuned gains into the aircraft's .tscn after a run — but only if the gauntlet passed. A failed tune is never written. The `APPLY=1` env var forces this on for headless runs. |
| `ExitCodeOnPass` / `ExitCodeOnFail` | `0` / `2` | Exit codes used by QuitOnFinish |

## Exit Codes

- `0` — Success + all gauntlet gates passed
- `1` — Setup error (missing FlightModel/Pilot, invalid axes, etc.)
- `2` — Gauntlet failed (gains NOT written even with APPLY=1)

## How It Works

### Phase 1: Relay Feedback Identification (Åström–Hägglund)

For each axis, the tuner replaces the aircraft's control law with a relay (±8° of surface command, switching on the axis error with hysteresis). The loop settles into a limit cycle; from its amplitude `a` and period `Tu` the describing function gives the ultimate gain:

```
Ku = 4d / (π·a)
```

A published rule converts `(Ku, Tu)` into PID seeds:
- **znmod** (default): `Kp=0.33Ku  Ki=1.2Ku/Tu  Kd=0.11Ku·Tu`
- **zn** (classic): `Kp=0.6Ku  Ki=1.2Ku/Tu  Kd=0.075Ku·Tu`
- **tl** (Tyreus–Luyben): `Kp=Ku/2.2  Ki=0.29Ku/Tu  Kd=0.071Ku·Tu`

**Polarity detection**: The tuner automatically detects whether a positive command raises or lowers the measured value (airframes differ in surface sign conventions) and flips the relay law if needed.

### Phase 2: Pattern-Search Refinement

The seeds are refined by coordinate descent with log-spaced multipliers (×0.6, ×0.8, ×1.25, ×1.6) of each gain's current value. Two passes, stop when a pass improves nothing. The search is aircraft-agnostic: multipliers probe RELATIVE changes, so the same ladder works for an F-5E and for whatever you add tomorrow.

Cost function: settle time + overshoot + steady wobble + steady offset + command saturation, with hard rejects on NaN/divergence/wobble/oscillation/saturation.

### Phase 3: Gauntlet

Multi-speed step trials (150, 250, 300, 400 m/s) plus the flight-task regimen:
- **G-ceiling**: demand above the ceiling, verify the limiter clamps
- **Sustained pull**: commit to a high-G pull, verify sustained G ≥ floor
- **Maneuvers M1–M6**: coordinated turn, split-S, rolling recovery, roll reversal, turn+pitch, sustained turn

The gauntlet gates the result: if any gate fails, APPLY=1 refuses to write the gains.

### Phase 4: Output

The winning gains are always written to a JSON report (`user://pid_results.json` by default). When `APPLY=1` AND the gauntlet passes, the gains are patched into the aircraft's own .tscn file via `SceneGainPatcher` (generic — located from the scene's own path, never a baked-in id).

## Example Runs

```bash
# Tune pitch only, conservative rule, quiet output
AXES=pitch RULE=tl QUIET=1 godot --headless res://src/scenes/pid_tuner.tscn

# Tune all axes at 400 m/s with larger relay amplitude
SPEED=400 RELAYAMP=12 godot --headless res://src/scenes/pid_tuner.tscn

# Tune and apply (only writes if gauntlet passes)
APPLY=1 godot --headless res://src/scenes/pid_tuner.tscn

# Custom output path
OUT=/tmp/my_tuning.json godot --headless res://src/scenes/pid_tuner.tscn
```

## Adding a New Aircraft

1. Create your aircraft scene (e.g., `res://src/vehicles/Aircraft/my_plane.tscn`)
2. Ensure it has a `FlightModel` node and a `Pilot` node (anywhere in the tree)
3. Run the tuner:
   ```bash
   AIRCRAFT=res://src/vehicles/Aircraft/my_plane.tscn \
     godot --headless res://src/scenes/pid_tuner.tscn
   ```
4. If the gauntlet passes and you want to apply the gains:
   ```bash
   APPLY=1 AIRCRAFT=res://src/vehicles/Aircraft/my_plane.tscn \
     godot --headless res://src/scenes/pid_tuner.tscn
   ```

The tuner discovers the Pilot node by walking the tree (no hardcoded resource ids), and patches the scene file atomically (temp file + rename).

## Troubleshooting

**"no usable limit cycle" warning**: The relay couldn't find a sustained oscillation on that axis. The tuner keeps the scene's own gains as seeds for that axis. Try increasing `RELAYAMP` (e.g., `RELAYAMP=12`).

**"APPLY requested but the gauntlet FAILED"**: The tuned gains didn't pass all gates. The gains are NOT written. Check the JSON report for which gates failed and adjust the trial conditions or tuning rule.

**Scene gains read as 0**: The Pilot node in your scene may not have the gain properties set. The tuner will use the scene's authored values (or 0 if missing) as seeds.

## Architecture

- `src/scenes/PidTunerDriver.cs` — The main tuner pipeline (Phases 1–4)
- `src/scenes/SceneGainPatcher.cs` — Generic .tscn gain writer (finds Pilot node, patches or injects gain lines)
- `src/shared/components/Pilot.cs` — Flight control component (has `SetRelayCommand`/`ClearRelayCommand` hooks for the relay test)
- `src/scenes/pid_tuner.tscn` — The tuner scene (exports `AircraftScene` for scene-based tuning)

The system is fully scene-agnostic: nothing about a specific plane is hardcoded. Point it at a scene and it discovers the FlightModel + Pilot in the tree, tunes, and patches THAT scene file back.
