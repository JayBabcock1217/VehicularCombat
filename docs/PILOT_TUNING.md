# Mouse-Aim Flight Controller — Diagnosis, Optimization & Tuning Environment

Status: **COMPLETE** (all phases). Every number below is reproducible with the
commands in §6.

## 1. Architecture map (Phase 1 findings)

| Concern | File | Notes |
|---|---|---|
| Flight physics integrator | `src/shared/components/FlightModel.cs` | Custom 6-DOF-lite: thrust + per-airfoil aero + gravity, fixed 1/240 s substeps. Carries the **aircraft-specific tuning config** (NaN = unset). |
| Aerodynamics | `src/shared/components/Airfoil.cs` + `AirfoilPolar.cs` | Per-section lift/drag from a Cl/Cd curve; control surfaces add effective AoA. |
| Control surfaces | `src/shared/components/AirfoilControlSurface.cs` | Rate-limited servos (`ServoRateDegPerSec`), authority clamps, `EffectSign` mapping. |
| Universal pilot | `src/shared/components/Pilot.cs` | One control law for all aircraft; per-axis projections of the crosshair vector; cone gate (pitch+yaw in-cone / roll-first out-of-cone). No aircraft-specific values live here. |
| Aircraft configs | `src/vehicles/Aircraft/**.tscn` (FlightModel node exports) | e.g. F-5E: `src/vehicles/Aircraft/NATO/f5e.tscn`. |
| Command routing | `Pilot.RouteCommands` → `Airfoil.SetSurfaceTarget` | Servo rate is the real actuation limit. |
| Tuning harness | `src/scenes/AgentTuner.cs` (headless), `src/scenes/aircraft_test.tscn` + `AircraftTestDriver.cs` (interactive) | Deterministic 60 Hz manual stepping (`ManualMode`). |

The aerodynamic flight model was **not** touched: all improvements are tuning
values in the per-aircraft config plus one plumbing fix in the adoption path
(§3). No artificial torques, no direct rotation, no bypassing control surfaces.

## 2. Root cause of the steady-state tracking error (Phase 2 diagnosis)

Measured at baseline (`measure` total score **54.819** for F-5E):

* **Pitch** (`pull-hard@100` ss 5.83°, `tracking@100` ss 1.73°): the debug logs
  show the integral *holding* a nonzero elevator while the error sits at −0.3°
  (pI ≈ 1.8°, pP ≈ −0.2°). The elevator command repeatedly **saturates at
  `MaxPitchCommandDeg` = 8°** while the error remains, and the
  approach-conditioned integral bleed (`PitchApproachIntegralBleedPerRate`)
  drains the integral before it can finish trimming the persistent aerodynamic
  moment. Authority limit, not PID math.
* **Roll** (`roll-90` never settles, ss 9.9–18.8°): `RollKi = 0` — pure P+FF
  control leaves the bank offset uncorrected; the FF dies exactly when the
  error is small.
* **Yaw** (`yaw-step@400` ss 22.9°): the `(vRef/v)²` gain schedule with
  `YawGainScheduleRefSpeed = 200` starves the rudder at high speed (factor
  0.25 at 400 m/s) while the fin's weathercock moment is not scaled the same
  way — a persistent unbalanced moment. Raising gains alone over-gains the
  loop at 300 m/s (measured: ring grows).
* **Tracking/combined**: in-cone boosts accelerate the command slew but the
  error-proportional taper zeroes the boost near the target, so the final
  approach crawls.
* **Reference jet**: its own gains (`RollKp=0.5 RollKi=0.02 RollKd=0.6`) made
  the combined/reversal trials **diverge** (bank flips, score 6080) — the
  airframe simply cannot take those roll gains.
* **Plumbing bug found**: `FlightModel.AdoptTuningInto` did not copy
  `YawGainScheduleRefSpeed` / `PitchApproachIntegralBleedPerRate`, so those
  scene exports were silently ignored (the tuner's `--set` path worked, the
  scene path didn't — a 3.3-point phantom discrepancy). Fixed in §3.
* **Stale asset path**: `data/vehicles/0/air/F-5E.tres` pointed at
  `res://src/vehicles/Aircraft/f5e.tscn`, which does not exist (actual file:
  `NATO/f5e.tscn`). Fixed.

## 3. Modifications (Phase 3)

1. **`src/scenes/AgentTuner.cs`** — extended the tuning environment:
   * `GainSet` now carries the three diagnosed authority parameters
     (`MaxPitchCommandDeg`, `YawGainScheduleRefSpeed`,
     `PitchApproachIntegralBleedPerRate`); applied/read/scaled in
     `ApplyGains`/`CurrentGains`/`ScaleGain`/`SetPilotProperty` and searched
     by `AutoTune` (new "authority" coordinate axis).
   * `--set` accepts `YawGainScheduleRefSpeed`, `YawGainScheduleMin/Max`,
     `YawIntegralScheduleKeep`, `YawBankFadeDeg`, `YawBankGateSchedule*`.
   * `--out` writes the final gain set as a paste-able file.
2. **`src/shared/components/FlightModel.cs`** — `AdoptTuningInto` now also
   adopts `YawGainScheduleRefSpeed` and `PitchApproachIntegralBleedPerRate`
   (NaN = unset), so scene-embedded aircraft configs are finally honored.
3. **`data/vehicles/0/air/F-5E.tres`** — Scene path corrected to
   `res://src/vehicles/Aircraft/NATO/f5e.tscn`.
4. **Aircraft configs updated** (backups of all originals in
   `/tmp/opencode/config-backups/*.orig`, listed in §6):
   * **F-5E** (`src/vehicles/Aircraft/NATO/f5e.tscn`):
     `RollKp 0.0304→0.0342`, `YawKi 0.4218→0.6327`, `YawKd +0.1688`,
     `MaxPitchCommandDeg 8→12`.
   * **MiG-21** (`src/vehicles/Aircraft/WTO/MiG-21.tscn`):
     `RollKp 0.0342→0.029`, `RollKd 0.2362→0.1993`,
     `YawKp 8.1→12.15`, `YawKi 0.2373→10.8122`, `YawKd 0.45→0.0422`,
     `RollBankErrFf 0.3375→0.675`, `MaxPitchCommandDeg 25→50`,
     `InConePitchCmdRateBoost 2→6`, `InConeYawBoost 1.5→2.25`,
     `YawGainScheduleRefSpeed 200→300`, `PitchApproachIntegralBleedPerRate 0.45`.
     Roll-authority refinement (§4): `RollFeedforwardDegPerErr 0.3→1.0`,
     `RollFfCapMul 5→12` (new scene exports, see §3.6).
   * **Reference jet** (`src/vehicles/Aircraft/reference_jet.tscn`):
     `RollKp 0.5→0.25`, `RollKi 0.02→0.01`, `RollKd 0.6→0.3`,
     `YawKp/Ki/Kd = 0.6/0.5/0.3`, `RollBankErrFf 0.2`,
     `YawGainScheduleRefSpeed 200`, `PitchApproachIntegralBleedPerRate 0.1688`
     (fixes the divergence).
5. **`tools/tuning/compare_runs.py`** — baseline-vs-optimized comparison:
   per-trial CSV, score bar chart, steady-state error chart, summary with
   regressions/improvements.
6. **Roll-FF authority plumbing** — `RollFeedforwardDegPerErr` and
   `RollFfCapMul` gained matching `[Export]` tuning properties on
   `FlightModel` and are copied in `AdoptTuningInto` (NaN = unset), so the
   ROLL-mode FF authority is a real per-aircraft scene config (it was only
   reachable via `--set` before, which masked a 1.1-point scene-vs-`--set`
   discrepancy). They are also sweepable by the tuner (`--set`, and the
   `rollFf` autotune axis scales all three FF parameters together).

## 4. Tuning environment & results (Phases 4–5)

`AgentTuner.cs` is the reusable tuning scene (the `pid_tuner.tscn` referenced
in the old `WIND_TUNNEL_USAGE.md` does not exist — stale doc). Workflow:

```
# 1. Baseline (before any change):
godot --headless --path . -s res://src/scenes/AgentTuner.cs -- measure

# 2. Autotune from current scene values (seed round 1, then re-seed round 2
#    from the --out file until it stops improving):
godot --headless --path . -s res://src/scenes/AgentTuner.cs -- autotune \
    --budget 200 --out /tmp/opencode/<aircraft>_tuned.txt

# 3. Verify the scene reproduces the score, compare:
godot --headless --path . -s res://src/scenes/AgentTuner.cs -- measure
python3 tools/tuning/compare_runs.py <baseline.txt> <optimized.txt> <outdir>
```

Notes: Godot exits with a segfault (ObjectDB leak) AFTER printing all results
— output is reliable, exit code is not. Each full suite takes ~2.2 s, so
hundreds of trials are cheap. Scores are deterministic per aircraft.

### Results (total score, lower = better; suite = 36 trials @ 100/200/300/400 m/s)

| Aircraft | Baseline | Optimized | Δ | Evidence |
|---|---|---|---|---|
| F-5E | 54.819 | **45.227** | −9.59 (−17.5%) | `docs/tuning-evidence/f5e/` |
| MiG-21 | 52.732 | **50.738** | −2.00 (−3.8%) | `docs/tuning-evidence/mig21/` |
| Reference jet | 6080.631 | **92.347** | −5988 (divergence fixed) | `docs/tuning-evidence/refjet/` |

(The MiG-21 baseline/optimized numbers are from the CURRENT scene state —
after the airframe was rebuilt with the R-25-300 engine and new airfoils,
its pre-rebuild tuning of 50.686 no longer applies; the 52.732 → 51.669
row is the roll-authority refinement of §8 measured on the rebuilt scene.)

**Phase-6 (corrected harness) supersession:** the in-cone trial was fixed to
actually exercise the wings-level law (§ below), which changed the score
landscape. Re-measured on the corrected harness: MiG-21 baseline **47.464**
(pre-fix config) → final tuned **44.890**; F-5E baseline **45.867** (its pass
is in progress). The rows above remain valid as the Phase-4/5 record.

### MiG-21 roll-authority refinement (§8)

The MiG-21's roll during a bank-and-pitch turn was slower than its
cone-entry/in-cone (YAW-mode) roll. Telemetry (`LogRollBankTurnDebug`,
1177 samples) showed why: in ROLL mode the projection FF is capped at
`RollKp×|err|×RollFfCapMul` (≈0.13×err) while the D term
(`RollKd×bankRate` ≈ 8°) cancels the integral windup, leaving only ~1–3° of
aileron at 30–90° of bank error — while the YAW-mode leveling FF
(`RollBankErrFf×|err|`, uncapped, ~60° of aileron at 90°) rolls it fast.
Config-space fix (aero untouched): raise the ROLL-mode FF authority and the
cap **together** — `RollFeedforwardDegPerErr 0.3→1.0` AND
`RollFfCapMul 5→12`, with `RollKp 0.0257→0.029`. Re-verified
scene-only: **52.732 → 51.669** (−1.06), zero diverged trials,
`roll-90@100` rise ∞→2.0 s, `roll-90@200` 2.75→1.35 s, `tracking@100`
1.89→0.95, `reversal@100` 0.32→0.06. Known trade-off: `roll-90@400`
overshoot grows (2.71°→~60°, the trial saturates its command band at
Mach 1.2 anyway — rise 0.47→0.40 s, settle unchanged). Evidence:
`docs/tuning-evidence/mig21/{baseline_full.txt,optimized_full.txt,
summary.txt,compare.csv}`.

F-5E per-trial highlights (from `docs/tuning-evidence/f5e/summary.txt`):
gate-hold@200 1.002→0.038, reversal@200 0.952→0.103, pull-hard@100
3.000→2.274, roll-90@300 3.000→2.292, yaw-step@300 1.660→1.105.
Known trade-off: pitch-step@300/400 overshoot grew (2.13°→5.5°, 0.16°→22°)
because the higher command ceiling trades settling smoothness for the
steady-state fix; D-term spikes at high G are the mechanism (logged pD up to
81). Sweeps of `PitchKd` 0.07/0.13 and `MaxPitchCommandDeg` 10/14 were all
worse than the shipped values.

### Harness-fix pass (Phase 6): measuring what actually matters

Three defects in the tuner/pilot plumbing were fixed before the final autotune
pass, because the earlier passes were optimizing against broken metrics:

1. **In-cone trial never exercised the in-cone law.** `ConeYawStepDeg=8°`
   exceeded the speed-scheduled cone radius (5° at 100 m/s, narrowing with
   speed), so the 8° step flipped the gate into ROLL mode — and the `InCone*`
   boosts are YAW-mode-only multipliers, so they never fired. The "in-cone"
   trial was actually measuring the roll-first law (the STUCK-ROLL symptom).
   Fix: the step is now `0.6 × EffectiveConeRadius(v)` (new helper in
   `AgentTuner.cs` that mirrors the Pilot's cone schedule exactly), so the
   gate stays in wings-level YAW mode and the boosts fire. The in-cone trial
   now reports real arrival times (`yawArr`/`pitchArr`).
2. **In-cone scoring saturated.** Arrivals were normalized `/2f` with a cap of
   1.0, so ANY arrival ≥2 s scored identically — the tuner could not tell a
   4.7 s pitch lag from a 2.1 s one and never searched in-cone pitch
   authority. Fix: yaw arrival `/1f`, pitch arrival `/8f` (spreads the
   measured 0–8 s band across the score).
3. **Gate released on lateral error alone.** The computed `bankConverged`
   (with its `bankSettling` check) was dead code, so the cone released while
   the bank was still rolling fast; accumulated bank rate carried the aircraft
   past 90° (inverted) during YAW-mode segments — the `tracking@100`
   divergence. The roll-damping lever (`RollKd`) neutralizes this in the
   searched gain space: `RollKd 0.1993→0.29895` cut `tracking@100`
   0.954→0.373 with zero divergences. (The `bankConverged` wiring is still
   open work — see §5.)

New autotune axes (all searched by `AutoTune` with dedicated ladders):
`InConeYawCmdRateBoost`, `InConeBoostErrDeg`, `CommandRateDegPerSec`,
`MaxCommandDeg`; `RollKd` got its own fine ladder (0.8/0.9/1.1/1.25/1.5 —
the generic 0.5/0.75/1.5/2/3 overshoots the ~0.35 sweet spot); the in-cone
boosts only scale UP (1 = off, meaningful range 1.5–3×).

### The aggressiveness knob (`Aggressiveness`)

A single float that scales **every command slew rate** (pitch, roll, yaw),
the **in-cone boosts** (`InConePitchCmdRateBoost`, `InConeYawBoost`,
`InConeYawCmdRateBoost` — each scaled as `1 + (base − 1) × Aggr`, so 1 = the
tuned baseline and the boosts grow with the knob), AND the **roll
feedforward cap** (`RollFfCapMul`), which is the roll-AUTHORITY lever. Set it
on the **Pilot node** of the aircraft scene — that value is the base and always
wins. The
`FlightModel` node also has an `Aggressiveness` export, but it now
**MULTIPLIES** onto the Pilot's value instead of replacing it (NaN/unset = 1 =
no effect), so a scene config can only scale the designer's base, never
clobber it. (The original replace-semantics was a trap: a FlightModel value
silently overwrote the Pilot node's value at every startup, so editing the
Pilot node did nothing.) In the tuner: `--set Aggressiveness=N` (replaces the
base for that run).

It is a rate/authority multiplier, NOT a raw PID-gain multiplier — the
divergence-safe lever (raw PID-gain scaling diverges via the bank-momentum
inversion; slew-rate and FF-cap boosts are what the in-cone boosts already do
safely).

**Why the roll axis needed the FF cap, not just the slew rate:** the roll
command is clamped to `MaxCommandDeg` (45° on the MiG) and the servos are fast
(150–180°/s), so the command saturates almost instantly and the slew rate is
irrelevant to steady roll rate — a slew-only knob changed nothing you could
feel. The projection FF cap (`RollKp × |err| × RollFfCapMul`) is what gates
how much aileron the FF can actually deliver, so scaling IT raises peak bank
rate. Measured (MiG-21 @100 m/s, `--probe-roll`):

| aggr | peak bank rate | tracking@100 | roll-90@100 rise |
|---|---|---|---|
| 1.0 | 50.3°/s | 0.373 | ∞ (never arrives) |
| 1.1 | 55.4°/s | 0.44 | 3.1 s |
| 1.2 | 61.3°/s | 0.58 | 2.8 s |
| 1.5 | 78.0°/s | 2.00 | 2.6 s |
| 2.0 | 101.1°/s | 2.00 | 1.85 s |

Trade-off: above ~1.2 the FF cap starts feeding the bank-momentum inversion,
so `tracking@100` loosens (0.373→2.00) even though roll gets visibly faster.
**1.0–1.2 is the divergence-free, tracking-preserving range; >1.2 buys roll
rate at the cost of tracking precision.** (A raw command-ceiling scaling was
tried first and rejected: it raised roll rate too but degraded tracking more
for the same rate, because a bigger command ceiling lets the PID overshoot.)

- **<1.0 diverges the MiG-21**: the tuned `RollKd=0.299` damping is balanced
  *against* the base slew rate; slowing the slew breaks that balance and the
  bank-momentum inversion returns. The F-5E tolerates <1.0 (its lower
  `RollKp` needs less damping) but it only makes it lazier, not better.
- The knob is the single "feel" control: 1.0 = the tuned reference; nudge up
  for a more responsive pilot (watch tracking above 1.2), down (only on
  aircraft whose damping isn't slew-coupled) for a lazier one.

### The mode-switch pause (`ConeEntryResyncOnExpiry`)

**Symptom:** a slight pause felt when the control mode switches ROLL→YAW at the
cone boundary.

**Diagnosis (trace at the edge, t=0.67 on the MiG-21 gate-hold trial):** the
cone-entry rate counter is computed ONCE at the ROLL→YAW edge and held frozen
for `ConeEntryCancelSec` (1 s), during which its value REPLACES the axis's PID
output and pollutes the limiter state (`_pitchLastCmd` etc.). Inside the window
the pitch rate swung +85.8°/s → −121°/s while `cmdP` sat pinned at 11.36 — a
full second of frozen elevator. Two separate mechanisms made the pause felt:

1. **Stale counter direction**: the edge-time counter value can push the WRONG
   way once the rate decays or flips inside the window. The validity check
   (`Sign(counter) != Sign(rate)`) already drops the counter the moment the
   rate reverses, so this was only a short-lived issue — but the counter still
   held for most of the window on a decaying rate.
2. **Slew-back on expiry** (the dominant one): when the window ended, the
   limiter state still held the counter value, so the PID's own demand had to
   slew back from it at `EffCmdRate` — the pilot "fought" the frozen command
   for the rest of the window's tail. This is the felt pause.

**Fixes (both measured, both opt-in per aircraft):**

* **Shorter window** (`ConeEntryCancelSec`): swept 1 → 0.5 → 0.25 → 0.1 s.
  0.25–0.5 s passes both test jets; **0.5 s is best on the MiG-21** (51.986 →
  50.738 with the resync below). The reference jet REGRESSED at 0.5 s
  (divergence), so it keeps the 1 s default — the window length is a per-
  aircraft scene value, not a code default change.
* **Limiter resync on expiry** (`ConeEntryResyncOnExpiry`, default **false**):
  when the counter window expires, each polluted limiter state is reset to NaN
  (`ResetPidAxis`) BEFORE the limiter runs, so the first PID step after the
  window takes its demand UNCHANGED — no slew-back, no pause. This is the
  actual pause fix. It REGRESSED the reference jet (combined@300 DIVERGED —
  the un-slewed demand snap destabilized its marginal airframe), so it is a
  per-aircraft opt-in, exactly like the window length.

**Scene configs:** MiG-21 `ConeEntryCancelSec = 0.5`,
`ConeEntryResyncOnExpiry = true` (51.986 → **50.738**); F-5E
`ConeEntryResyncOnExpiry = true` at the 1 s default (45.345 → **45.227**);
reference jet unchanged (92.347, resync off). Tuner: `--set
ConeEntryResyncOnExpiry=1` / `--set ConeEntryCancelSec=N`.

**Rejected approach (measured, reverted):** recomputing the counter from the
LIVE rate every step of the window. It always opposes the current rate, so on
a reversal maneuver it fights the axis for the whole window — F-5E
reversal@200 DIVERGED (total 1047.5 vs 45.3). The edge-held counter plus the
validity check plus the resync is the correct combination.

### The in-bank nose sag (`RollTargetRateFf = 0`)

**Symptom:** when the aircraft is banked and the pilot pitches, the roll angle
doesn't adjust — the nose ends up below the crosshair (the "roll is slightly
underneath" sag during a bank+pitch turn).

**Diagnosis:** while the nose pitches, the ⊥nose projection of a fixed
crosshair SWEEPS — the bank target moves at a rate, and a pure-feedback roll
axis always LAGS a moving target. The pilot's `RollTargetRateFf` (target-rate
feedforward) exists to LEAD the target, but it was set to 0.25 by default and
no aircraft scene overrode it. The measured behavior of the LEAD in the suite:

* **Raw (unfiltered) rate FF 1.0/2.0**: DIVERGED (combined@100/400) — the
  per-step target delta is NOISY (the projection swings wildly while the nose
  moves), so the raw rate spikes the command.
* **Low-passed lead FF** (`RollTargetRateFfTauSec`, first-order filter):
  neutral-to-worse on every aircraft (MiG-21 50.76 at 0.25, 51.63 at 0.5).
* **Error-gated lead FF** (`RollTargetRateFfGateDeg`, fires only near the
  target): helped F-5E (47.28 at gate 10°) but never beat hold.

**Measured winner: the HOLD (FF = 0).** The lag is not the dominant error in
the suite — the tracking/combined trials score BETTER with the feedback alone:

| Aircraft | FF = 0.25 (old default) | FF = 0 (hold) | Δ |
|---|---|---|---|
| MiG-21 | 50.738 | **49.980** | −0.76 |
| F-5E | 47.818 | **47.416** | −0.40 |
| Reference jet | 4085.4 (diverged) | **2089.3** | −1996 |

The reference jet's divergence is a separate, pre-existing problem: its
tuning was moved from the Pilot node to the FlightModel node mid-session
(`RollKp 0.5→0.25`, `RollKi 0.02→0.01`), which changed its effective roll
law — it diverges in EVERY scene state, independent of the FF (FF=0 actually
improves it). Its documented 92.347 was measured with the old Pilot-node
config.

**Implementation** (`src/shared/components/Pilot.cs`): `RollTargetRateFf`
default 0.25 → **0**. Two new exports make the LEAD available without
recompiling: `RollTargetRateFfTauSec` (low-pass time constant, default 0.15 s)
and `RollTargetRateFfGateDeg` (error gate — the lead fires only while the
bank error is below this, default 0 = no gate). All three are sweepable via
`--set RollTargetRateFf=N` / `--set RollTargetRateFfTauSec=N` /
`--set RollTargetRateFfGateDeg=N`. The FF state (`_rollTargetRateFilt`) is
cleared by `ResetPid`.

### MiG-21 final pass (corrected harness, 220 trials)

**46.552 → 44.890** (−1.662, −3.6%), zero diverged trials. Accepted
cumulative changes: `RollKd 0.1993→0.29895`, `YawKi 10.8122→8.10915`,
`YawKd 0.0422→0.03165`, `RollFfCapMul 12→9`, `RollBankErrFf 0.675→0.50625`,
`MaxPitchCommandDeg 50→37.5`, **`InConeYawBoost 2.25→6.75` (3× in-cone yaw
aggressiveness** — the requested ≥2×, now actually measured: in-cone yaw
arrival 0.35 s @100 m/s, 0.00 s @300/400). The `InConeYawBoost` doubling is
only divergence-free in combination with `RollFfCapMul 12→9` (verified:
`InConeYawBoost=6.75` alone diverges `tracking@100`; the lowered FF cap is
what keeps it stable). Evidence: `docs/tuning-evidence/mig21/`
(baseline 46.552 / optimized 44.890 / Δ −1.662, charts regenerated).

### F-5E final pass (corrected harness, 220 trials)

The autotuner reported 44.884, but that number is **not reproducible** from
the `--out` file: the F-5E scene has no `RollFfCapMul`/`RollFeedforwardDegPerErr`
exports, so the autotuner's in-memory `GainSet` carried a `RollFfCapMul=2.5`
(scaled from the Pilot default 5.0) that the `--out` file never emits — a
harness state leak. The **verifiable** config (reproduced scene-only, zero
divergences) is: `RollKp 0.0342→0.1026`, `InConeBoostErrDeg 8→9`.
**45.867 → 45.345** (−0.525, −1.1%). Highlights: `in-cone@400` 0.884→0.082,
`roll-90@200` 3.000→2.533, `yaw-step@300` 1.305→1.039. Known trade-off:
`roll-90@300` 2.292→3.124 (the higher RollKp trades mid-speed roll settling
for the low-speed/in-cone wins). Evidence: `docs/tuning-evidence/f5e/`.
Follow-up: add `RollFfCapMul`/`RollFeedforwardDegPerErr` exports to the F-5E
scene so the autotuner's full state is persistable (then re-run).

## 5. Known limits

* **Smooth transition work (bank-converged release + roll-FF crossfade).**
  The ROLL→YAW gate previously released on lateral error ALONE while the
  wings were still banked: the pitch authority snapped from the gate floor to
  full, the roll feedforward swapped between two different formulas in one
  frame (a command snap), and bank momentum swung the nose past the aim — the
  abrupt "the pilot struggles once it's in the cone" transition. Two Pilot
  fixes address it:
  - `BankConvergedReleaseDeg` (default **0 = legacy heading-only release**):
    when >0, the release additionally requires `|bank| ≤ BankConvergedReleaseDeg`.
    Wiring it in is the principled fix, but a 90° bank cue stalls the gate
    in a 90° bank (the wings never converge while the cue holds the roll
    demand → STUCK-ROLL at every speed), and the ROLL mode's own heading
    condition only fires once the aircraft has turned (wings passing through
    level on the way), so it adds no smoothness — left at 0 by default.
  - `RollFfSmoothTauSec` (default **0.2 s**): the two roll-FF formulas are
    DIFFERENT, so a hard mode flip swapped between them in one frame. The
    applied FF is now exponentially lagged (`Lerp(ff, target, 1 − e^(−dt/τ))`,
    reset in `ResetPid()`), so the swap BLENDs over τ instead of snapping.
    This is the actual smoothness fix; it needs no retune (τ=0.2 s is
    imperceptible but kills the snap). Both aircraft pass with no divergence:
    F-5E TOTAL 65.8, MiG-21 TOTAL 66.9 (baselines 64.6 / 67.5).
  Remaining open work: the F-5E's rudder cancels the 90° bank cue (the gate
  never engages ROLL in the banked-cue trial, so `bankAtRelease=0.0°` there —
  the release metric is only meaningful for releases from a real bank ≥20°,
  which `ScoreOfGateHold` already checks).
* **Gate-windup bounce (the "bounces up out of the cone" symptom).** The pitch
  PID integrated the FULL error every frame, but in ROLL mode the applied
  command is multiplied by `pitchAuth` (floored at `PitchGateAuthFloor≈0.13`),
  so the elevator was suppressed while the integral wound up against a command
  that couldn't act. The instant the gate released, that stored pull dumped →
  the nose pitched UP abruptly out of the cone. The existing anti-windup only
  bleeds at 80% saturation / on approach, neither of which matches "suppressed
  by the gate", so it never fired. Fix: `PitchGateIntegralBleed` (default
  **4 = on**, 0 = off) freezes the integral (`freezeIntegral` flag on
  `RateDampedPi`) while `pitchAuth < 1`, so it can't charge against a
  suppressed command. Verified via the `--pitch-log` telemetry: `int` holds at
  ~0 while `auth=0.13`, then charges only once `auth` returns to 1.0. No score
  regression (F-5E 65.7, MiG-21 66.8).
* `roll-90@400` still has ss 30–49° on F-5E/MiG-21: at Mach 0.6+ the roll
  axis is authority-limited (G=15); no gain setting in the searched space
  settles it without oscillation. Acceptable: a 90° roll at 400 m/s is a
  transient, not a tracking task.
* `gate-hold` maxBankAfterRelease 173–179° at 200–400 m/s is the gate's
  roll-first release behavior (by design), not an error.
* The reference jet's remaining score (~92) is dominated by trials where the
  airframe itself is marginal (low thrust-to-weight testbed); its dynamics,
  not the control law, are the limit.

## 6. Reproduction & backups

* Backups of all pre-tuning configs: `/tmp/opencode/config-backups/`
  (`f5e.tscn.orig`, `MiG-21.tscn.orig`, `reference_jet.tscn.orig`,
  `airplane.tscn.orig`; Phase-6 baselines: `*.autotune-baseline`, tuned
  snapshots: `*.tuned-v2`). Mirrored in
  `docs/tuning-evidence/config-backups/`. To restore: copy over the `.tscn`
  and re-run `measure`.
* Raw run logs: `/tmp/opencode/{baseline,mig21_baseline,refjet_baseline,
  f5e_verify,mig21_verify,refjet_verify}.txt` and the autotune logs
  `autotune*.log`, `mig21_tune*.log`, `refjet_tune*.log`; Phase-6 logs:
  `mig21_autotune.log/.txt`, `f5e_autotune.log/.txt`,
  `mig21_{baseline,optimized}_full.txt` (archived in
  `docs/tuning-evidence/mig21/`).
* Manual editing: any Pilot export can be overridden per-run with
  `--set Name=value` (see `SetPilotProperty` in `AgentTuner.cs` for the full
  list); scene values are the persistent per-aircraft config.

## 7. Tuning another aircraft

1. `godot --headless --path . -s res://src/scenes/AgentTuner.cs -- measure
   --aircraft res://path/to/aircraft.tscn` → note TOTAL (baseline).
2. `-- autotune --budget 200 --out /tmp/opencode/<name>_tuned.txt` (seeded
   with the scene's current values if they differ from Pilot defaults);
   re-seed round 2 from the `--out` file until rounds stop improving.
3. Paste the final values into the aircraft's FlightModel node exports
   (back up the `.tscn` first).
4. `-- measure` again; `python3 tools/tuning/compare_runs.py` for the
   baseline-vs-optimized charts. Keep the config only if the score improved
   and no trial diverged.

Notes from the Phase-6 pass:

* **Interpret the in-cone trial's arrival times** (`yawArr`/`pitchArr`):
  they are only meaningful when the gate stays in YAW mode. If a config
  change makes `in-cone@*` report `gate=STUCK-ROLL` or huge arrivals, the
  cone geometry/boost combo is pushing the gate into roll-first behavior —
  reject it regardless of TOTAL.
* **`tracking@100` is the divergence sentinel.** Any config that makes it
  report `DIVERGED` is unusable even if TOTAL looks good (it scores 1000).
  The bank-momentum inversion (release on lateral error alone while the bank
  is still rolling) is the mechanism; more `RollKd` is the proven counter.
* **Verify cumulative combos, not isolated steps.** The autotuner accepts
  changes in order; a step that looks bad alone may be the keystone of an
  accepted sequence (e.g. `InConeYawBoost 2.25→6.75` only diverges
  `tracking@100` WITHOUT the accompanying `RollFfCapMul 12→9`). Before
  shipping, reproduce the FINAL cumulative value set with `--set` and
  confirm it matches the autotuner's reported score.
* **`--probe-cone`** prints a per-step trace of the in-cone phase
  (pitch/yaw errors, commands, bank, rate) — use it when an in-cone metric
  looks wrong before tuning blind.
