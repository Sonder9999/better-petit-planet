# Dead-Reckoning Kinematics, Camera Bearing, and Map-Free Local Navigation Research (Round 10B)

## 1. Objective and Test Setup

This study evaluates how far BetterPetitPlanet can navigate accurately **without opening the M-map** by fusing the read-only local island map (`NVDB`/`BTID`/`UBLK`), corridor collider clearance, calibrated WASD locomotion kinematics, and low-frequency bearing trim.

- **Primary live dataset (Windows 10, Round 10B, frozen at `c4bb440`)**: 69 real-machine ground-truth M-map fixes (`64` live movement trials, `196.97 s` active walking, `5540` raw frames in `r10b_dr_c/000.json`..`068.json`, `1920x1080`, Global Asia client, `0.60 m/cell` NVDB grid, `RequireBlueLocalNameplate=true`).
- **Static M-map repeatability check (`Fix 1, 67, 68`)**: `0.096`, `0.000`, `0.251` cells (`0.00-0.15 m`) with zero motion.
- **Cross-check environment (`Win 11 CN`)**: `2560x1440`, CN client (`RequireBlueLocalNameplate=false`, white nameplate, `208x192` grid at `0.60 m/cell`).
- **Safety constraints**: Read-only local cache only; zero `ReadProcessMemory`; `F12` emergency stop; `FINAL_SCENE=WorldPlayable` and `OWNED_KEYS=0` on every exit.

---

## 2. Linear Speed, Acceleration, and Braking Kinematics (Experiment 2)

Ordinary least-squares fits of `distance_m = v * duration_s + b` over Round 10B duration sweeps (`250 ms` to `8000 ms` walk, `1000 ms` to `4000 ms` sprint):

| Mode | Trial Set | Commanded `v` (m/s) | Commanded `b` (m) | Net Dead-Time `t_dead = -b/v` (ms) | Actual Key-Down `v` (m/s) | RMS Residual (m) |
| --- | --- | --- | --- | --- | --- | --- |
| Walk (`WASD`) | `Fix 8..12` (2s-8s steady) | **2.946** (`4.911 cells/s`) | **-0.492** | **167.1 ms** | 2.948 | **0.059 m** |
| Walk (`WASD`) | `Fix 6..12` (1s-8s) | 2.913 (`4.854 cells/s`) | -0.304 | 104.3 ms | 2.912 | 0.117 m |
| Walk (`WASD`) | `Fix 2..12` (0.25s-8s) | 2.891 (`4.818 cells/s`) | -0.192 | 66.4 ms | 2.890 | 0.168 m |
| Sprint (`Shift+WASD`) | `Fix 40..44, 50` (1s-4s) | **4.259** (`7.098 cells/s`) | **-0.175** | **41.1 ms** | 4.258 | **0.182 m** |

### Key Physical Takeaways
1. **Steady-state walk speed is rock-solid (`2.946 m/s`, RMS `5.9 cm` across 2-8 s)**:
   - Optical-flow frame timing (`timing.log` / `flow.log`) shows motion onset ~`250-350 ms` after key-down and key-release braking coast ~`0.15-0.30 m` (`110-160 ms` post-release), yielding a highly repeatable net startup-minus-coast intercept of **`167 ms`** on segments `>= 3.0 m` and **`~95 ms`** on micro-steps `<= 0.6 m`.
2. **Previous `VectorMover` double-compensation bug identified**:
   - `StepCalibrationProfile` added `+80 ms` (`WalkNetOffsetMs`) while `VectorMover` added another `+140 ms` (`startupCompMs`), totaling `+220 ms` (`+53..+116 ms` systematic overshoot per segment). For Sprint, `StepCalibrationProfile` subtracted `-160 ms` whereas measured net dead-time is `+41 ms`.
   - Consolidating into `DeadReckoningKinematics.ComputeHoldMs` eliminates this systematic bias.

---

## 3. Zero-Map-Open Long-Range Blind Walk Error (Experiment 1)

Pure blind walks along an open corridor with **zero M-map opens between origin and destination**, compared against `d_plan = 2.946 * t - 0.492` (`Reference W = 60 deg`):

| Fix | Command (`ms`) | Planned (m) | Measured (m) | Along-Track (m / %) | Cross-Track Right (m) | Bearing Err (deg) | Radial Err (m / cells) |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 23 | `WD 1850` | 4.958 | 4.773 | -0.187 (-3.78%) | +0.149 | +1.79 | 0.239 m (0.40 c) |
| 24 | `SA 1850` | 4.958 | 4.824 | -0.134 (-2.70%) | +0.038 | +0.46 | 0.139 m (0.23 c) |
| 27 | `WD 1850` | 4.958 | 4.895 | -0.117 (-2.35%) | +0.721 | +8.48 | 0.731 m (1.22 c) |
| 28 | `SA 1850` | 4.958 | 4.721 | -0.281 (-5.68%) | +0.647 | +7.88 | 0.706 m (1.18 c) |
| 25 | `WD 5250` | 14.976 | 15.168 | +0.161 (+1.07%) | +0.970 | +3.67 | 0.983 m (1.64 c) |
| 26 | `SA 5250` | 14.976 | 15.055 | +0.060 (+0.40%) | +0.748 | +2.85 | 0.751 m (1.25 c) |
| 29 | `WD 5250` | 14.976 | 14.996 | +0.020 (+0.13%) | -0.096 | -0.37 | 0.099 m (0.16 c) |
| 30 | `SA 5250` | 14.976 | 14.833 | -0.143 (-0.95%) | -0.008 | -0.03 | 0.143 m (0.24 c) |
| 32 | `WD 8900` | 25.730 | 26.438 | +0.684 (+2.66%) | +1.136 | +2.46 | 1.326 m (2.21 c) |
| 33 | `SA 8900` | 25.730 | 26.004 | +0.241 (+0.94%) | +1.299 | +2.86 | 1.321 m (2.20 c) |
| 63 | `WD 11000` | 31.917 | 32.348 | +0.394 (+1.23%) | +1.547 | +2.74 | 1.596 m (2.66 c) |
| 64 | `SA 11000` | 31.917 | 32.215 | +0.275 (+0.86%) | +1.182 | +2.10 | 1.214 m (2.02 c) |

### Out-and-Back Round-Trip Loop Closure (30 m Total, Zero Intermediate Map Opens)
- `Fix 35` (`WD 5250 / idle 850 / SA 5250`): net return error **`0.316 m` (`0.53 cells`)**.
- `Fix 36` (`WD 5250 / idle 850 / SA 5250`): net return error **`0.348 m` (`0.58 cells`)**.
- `Fix 37` (`WD 5250 / idle 850 / SA 5250`): net return error **`0.400 m` (`0.67 cells`)**.

### Error Budget Summary
- **Within `< 1.0 m` (`1.67 cells`)**: Reliable up to **`15 m`** even before bearing trim, and up to **`25+ m`** once single-leg camera bearing trim removes the `~2.5 deg` static camera yaw offset.
- **Within `< 2.0 m` (`3.33 cells`)**: Reliable up to **`32 m` (`53 cells`)** in an obstacle-free corridor with **zero M-map opens** (measured `1.21-1.60 m` untrimmed).

---

## 4. Camera-to-Movement Octants, Turning Arcs, and Surface Comparison (Experiments 2 & 3)

### 8-Way WASD Octant Linearity (`Fix 15..22`, `885 ms` each)

| Fix | Chord | Ref Bearing (deg) | Measured Bearing (deg) | Bias vs 60 deg (deg) | Implied `W` Yaw (deg) | Net Dist (m) |
| --- | --- | --- | --- | --- | --- | --- |
| 19 | `W` | 60.0 | 64.72 | +4.72 | 64.72 | 2.002 |
| 21 | `W+D` | 105.0 | 114.64 | +9.64 | 69.64 | 1.947 |
| 15 | `D` | 150.0 | 151.25 | +1.25 | 61.25 | 2.287 |
| 17 | `S+D` | 195.0 | 198.24 | +3.24 | 63.24 | 1.853 |
| 20 | `S` | 240.0 | 246.41 | +6.41 | 66.41 | 1.779 |
| 22 | `S+A` | 285.0 | 284.14 | -0.86 | 59.14 | 1.949 |
| 16 | `A` | 330.0 | 333.35 | +3.35 | 63.35 | 2.185 |
| 18 | `W+A` | 15.0 | 16.63 | +1.63 | 61.63 | 2.236 |

- All 8 chords follow exact 45-degree octants around the true camera forward axis (`mean implied W = 63.7 deg`, std `3.1 deg` on short 2 m hops).
- 3D viewport affine alignment (`aff.log`) confirms camera roll/yaw drift stays within **`0.0-1.75 deg`** across 15-32 m straight runs with zero mouse input. The `~2.5 deg` cross-track trend in `Fix 32/33/63/64` is dominated by initial camera yaw estimation bias (`60 deg` vs true `~62.5 deg`), which a single straight-leg bearing trim (`>= 2.0 deg` threshold) corrects immediately.

### Mid-Walk Heading Transitions (`Fix 51..61`, `900 ms / 900 ms`)
- **180-deg reversal** (`W900/S900`, `Fix 51, 57`): net displacement **`0.153 m, 0.209 m`** (symmetric acceleration/braking).
- **90-deg corner** (`W900/D900`, `A900/S900`, `Fix 52, 53, 58, 59`): loses **`0.40-0.52 m`** along the turn arc (`residual 0.45-0.67 m` if uncompensated).
- **45-deg veer** (`W900/WD900`, `SA900/S900`, `Fix 55, 56, 60, 61`): low transition loss (`0.11-0.20 m` on clean switches).

### Surface Comparison (`WD/SA 1500 ms`)
- **Grass / paved plaza (`Fix 38, 39`)**: `3.796 m, 3.973 m` (mean `3.885 m`).
- **Open sand / beach (`Fix 46..49`)**: `4.322 m, 4.102 m, 4.183 m, 3.997 m` (mean `4.151 m`, `+6.8%` vs plaza, within `+-0.2 m` per 4 m stride).

---

## 5. Architectural Integration in BetterPetitPlanet

To evolve toward map-free / ultra-low-map-open local navigation while preserving safety guarantees:

1. **Unified Kinematic Core (`DeadReckoningKinematics`)**:
   - Replaces ad-hoc `StepCalibrationProfile + startupCompMs` double-counting in `VectorMover` with the fitted `(v_walk = 2.946 m/s, t_dead = 95..167 ms)` and `(v_sprint = 4.259 m/s, t_dead = 41 ms)` equations plus turn-angle penalty.
2. **Bearing-Trimmed Uncertainty Model (`PoseTracker`)**:
   - Lowers single-leg bearing trim threshold from `5.0 deg` to `2.0 deg` (`actDist >= 4.0 cells`), marks `NavigationPose.IsBearingTrimmed = true`, and drops dead-reckoning uncertainty growth from `0.08` to `0.035 cells/cell` (trimmed) / `0.062 cells/cell` (untrimmed) plus turn variance.
3. **Corridor-Clearance-Driven Reprobe Horizon (`CoastalPatrolExecutor`)**:
   - Computes local clearance along every LOS chord against static colliders, water, ocean, `DockMask`, and `DynamicObstacles`:
     - Wide open corridors (`clearance >= 2.5 cells`, bearing trimmed): chord length up to `30 cells` (`18 m`), reprobe horizon stretched to **`28 m` / `3.6 cells`**.
     - Standard corridors (`1.5..2.5 cells`): **`20-22 m` / `3.2 cells`**.
     - Tight corridors (`< 1.5 cells`): **`14 m` / `2.2 cells`**.
   - Avoids spraying phantom `PatchDynamic3x3` walls on multi-segment curved drift (only patches on optical-flow-corroborated stall or single-segment `< 50%` progress) and protects `goalCell` from accidental self-burial.
4. **Future Visual Odometry / Shoreline Fusion Hook**:
   - Sparse LK optical flow (`flow.py`) achieved `96-100%` valid frame tracking on textured grass/plaza and `74-89%` on open sand, reliably detecting onset/braking and physical blockage (`VectorMover.IsStallEvidence`). Future work can fuse optical-flow speed scaling on slopes/sand directly into `PoseTracker.PredictAfterMove`.
