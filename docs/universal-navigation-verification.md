# Universal navigation verification status

Updated: 2026-12-13. Branch: `feat/universal-nav-fishing-patrol`.

## Stage A and Stage B checkpoints

| Commit | Scope |
| --- | --- |
| `1c42696` | Round 3 coastal navigation and pose tracking checkpoint |
| `d379f16` | Verified step landing and map pose telemetry |
| `a9bef3e` | Predicted ROI pyramid registration |
| `fe6cccf` | Fast registration scale accuracy |

Evidence names refer to the original local verification archive. Diagnostics and runner scripts are local only and excluded from commits. No island identity or fixed route is required by production navigation.

| Verification | Observed result | Evidence |
| --- | --- | --- |
| Round 6 five coastal trials | 6/6 each, 30/30 total; 7/7/8/11/9 map opens; 133.38/75.23/161.93/105.67/114.63 seconds; all WorldPlayable, OWNED_KEYS=0 | `r6_coast6_01.log` through `r6_coast6_05.log` |
| Round 7 full coastal loop 1 | 25/26, one skipped, 665.24 seconds, 51 map opens, six stalls, ReturnedToStart=true; Succeeded=false because one stop was skipped | `r7_coast_full_01.log` |
| Round 7 full coastal loop 2 | 24/26, two skipped, 846.96 seconds, 66 measured map opens, ReturnedToStart=false; WorldPlayable, OWNED_KEYS=0 | `r7_coast_full_02.log` |
| Measured step jump pair | 0.6 -> 0.0 -> 0.6 m; down 2.59 cells, up 2.43 cells; both succeeded on first attempt, Space prompt detected; WorldPlayable, OWNED_KEYS=0 | `r4_jump_01.log` |
| Earlier two-pond harness | 2/2, initial and final height 0.6 m; WorldPlayable, OWNED_KEYS=0 | `r4_inland_01.log` |
| Round 8 InlandPatrolExecutor | 2/2 measured dry banks, water facing, WorldPlayable, OWNED_KEYS=0; blue local nameplate required; movement-only dry run | `r8_inland_04.log` |

Round 8 inland diagnostics: `diagnostics/20261213_114712_inland_patrol_dryrun/` contains `inland_plan.json`, per-pond arrival measurements and facing frames, and `inland_summary.json`. Live runner scene evidence is in sibling `20261213_114653_LIVE_ponds/`. Coastal evidence is in sibling `20261213_102007_coast_patrol_dryrun/` and `20261213_103321_coast_patrol_dryrun/`.

## Phase 4 closure

`InlandPatrolExecutor` shares bounded cache navigation with the coastal executor. It validates a shallow recovery corridor when starting outside walkable topology, verifies dry pond arrivals and elevation, and releases its input owner in `finally`. Round 8 adds guarded forward alignment before assuming zero body offset, bounded observation retries, and per-arrival diagnostics. Stale dynamic obstacle records were backed up before resetting the local runner cache.

The first Round 8 attempt reached 1/2 then rejected the final bank observation. The next diagnostic trial reported 2/2, but was superseded by the rebuilt final trial after strengthening arrival validation. A further trial stopped at the bounded obstacle retry limit. These are retained in `r8_inland_01.log` through `r8_inland_03.log`; all restored WorldPlayable with OWNED_KEYS=0.

Validation performed:

- Requested application build: 0 errors (initial run also 0 warnings). Rebuilt final runner and referenced application: 0 errors; existing nullable warnings in `MusicReferenceSkinCatalog.cs` appeared on recompilation.
- Requested MapScanner/Navigation filter: 178 passed, 11 skipped, 0 failed.
- Focused FishingPatrolTest after observation retry change: 16 passed, 0 skipped, 0 failed.
- Final rebuilt live inland trial: 2/2, WorldPlayable, OWNED_KEYS=0.

Full coastal reliability remains below 26/26. Stage C integration still requires its own build and focused tests; unattended live casting has not been verified in Round 8.

## Round 9 Phase 5 / Stage C

AutoFishingPage selects stationary, inland or coastal mode. Blue local identity is optional (CN default off). Patrol uses measured bank handoffs, the existing fishing engine, a shared trigger lease, bounded stop policy and global F12. The route is derived from read-only island inputs. Runtime diagnostics remain separate.

- Requested x64 build passed with four existing nullable warnings in MusicReferenceSkinCatalog (two repeated during WPF compilation). Filtered MapScanner/Navigation/Fishing tests passed 204, skipped 17, failed 0. After a label contrast fix the application was rebuilt and the offscreen layout rerun at 520x440, 900x700 and 1600x1000. All three mode bindings routed correctly. Evidence in `r9_c_finalbuild.log`, `r9_c_test.log`, `r9_ui.log` and `r9_ui_*.png`.
- [LIVE] Single Session 1 game, 1920x1080, blue identity required. AutoFishingService ran the inland coordinator to the first verified dry bank (1 of 2 planned). DirectML was unavailable. The fishing_v1.onnx CPU scan reported one initial candidate. With casting and hooking disabled, NextStop fired after 5.41 s idle, zero completed rounds. The harness cancelled on that decision. Both service and independent capture reported FINAL_SCENE=WorldPlayable and OWNED_KEYS=0. No manual F12, full fishing tour, or live catch was tested.
- Evidence in `r9_c_live_01.log` and `diagnostics/` under `20261213_135955_LIVE_patrol` and `20261213_140000_inland_patrol_dryrun` (pond_2_arrival.json, pond_2.json, inland_summary.json).

## Round 9 Stage D / arrow-free motion

Phase 5 was committed as `95983a9` before this work. Runtime localization now uses the same scaled nameplate anchor with or without a marker. It rejects orange detections inside the avatar and declines ambiguous unlabelled identity matches. A registered short straight move supplies motion evidence from a ring of terrain patches outside the sprite. The tracker removes viewport translation and accounts for different horizontal and vertical grid pitch. Scale changes, weak correlation, insufficient texture, inconsistent votes and large bearing disagreements can suppress the measurement. The observation identifies arrow, registered motion, prediction or unavailable heading.

A stationary label by itself cannot establish absolute yaw. A patrol requesting forward alignment can try one 480 ms W probe after checking a flat, dry, unobstructed four-cell radius and the foreground world scene. Otherwise it stops without selecting a route. The guarded cold-start branch was not independently forced live. F12 remains the only emergency hotkey.

### Live measurements

Single existing Session 1 game, 1920x1080, strict blue label. In the final run the harness issued paired 490 ms WASD moves over an automatically selected flat area. For each capture it covered the sprite and arrow on a copy with a 96x80 rectangle, reran localization and cache registration, and measured motion against the preceding masked capture. The reference is the initial W-aligned map yaw (59.93 degrees) plus the exact camera-relative key offset. It is a command reference, subject to calibration error and turning lag. The raw arrow estimate is a separate comparison. The position check compares the nameplate-derived anchor with the manually boxed sprite centre on the unmodified frame. This approximates image-space error only. No game-internal position or heading was read.

| Nearest requested direction | Reference (deg) | Masked estimate (deg) | Absolute error (deg) | Difference from raw arrow (deg) | Sprite centre error (px, approx.) |
| --- | ---: | ---: | ---: | ---: | ---: |
| N | 14.93 | 18.32 | 3.39 | 10.97 | 2.1 |
| NE | 59.93 | 56.79 | 3.14 | 0.16 | 3.6 |
| E | 104.93 | 105.98 | 1.05 | 8.17 | 4.3 |
| SE | 149.93 | 146.00 | 3.93 | no detection | 5.7 |
| S | 194.93 | 209.30 | 14.37 | 24.29 | 5.7 |
| SW | 239.93 | 232.01 | 7.92 | 7.42 | 4.9 |
| W | 284.93 | 283.16 | 1.77 | 10.64 | 4.5 |
| NW | 329.93 | 332.15 | 2.22 | 1.65 | 1.9 |

- Final masked hit rate 8/8, mean absolute error 4.72 degrees, maximum 14.37. All eight were within 22.5 degrees of their commanded bearing. The south estimate crossed the fixed S/SW compass boundary. Mean difference from the seven raw arrow estimates was 9.04 degrees. On the unmodified SE capture the marker was visible but the detector missed it. The actual tracker returned `cache_avatar_motion` at 146.00 degrees and preserved camera yaw. This was the only unmodified fallback event in that run.
- Mean sprite centre difference approximately 4.1 px. Masking changed the registered position by 0 px and 0 cells on all eight pairs. This measures repeatability, with no claim of zero absolute position error. Other islands, outfits and clients were not sampled live.
- Earlier masked trial 8/8, mean 8.81 degrees and maximum 22.19. A subsequent trial stopped before sampling for insufficient northward clearance. The final harness required a larger starting area and retained the directional clearance checks. Both completed trials and the clearance stop exited with FINAL_SCENE=WorldPlayable and OWNED_KEYS=0.
- Stationary viewport sweeps exposed projection drift near the lower HUD. In the first sweep 3/7 frames lacked a usable label. Max offset from the centred reference was 3.13 cells. The final south-facing sweep returned no fix for two fully obscured frames, then 7/7 detections with the label in view. Error was 2.47 cells at y=716, 0.33 at y=391 and 1.37 at y=228. Both sweeps restored WorldPlayable and released all keys. Fast acceptance now excludes the lower HUD band. Repeated initial misses shorten the fade wait. Average over ten opens went from 6.29 to 5.58 s (eight directional opens from 5.71 to 4.95 s). These were separate live trials. The 2.5 s target remains open.

### Local evidence

- `r9_d_live_01.log`, `r9_d_live_02.log`, `r9_d_live_03.log`, `r9_d_edge_01.log`, `r9_d_edge_02.log`, `r9_d_grid.png`, `r9_d_sprite_check.json`. Baseline and setup attempts are in `r9_d_sample_01.log` through `r9_d_sample_04.log`.
- Under `diagnostics/` the final trial is `20261213_142117_LIVE_octants/` (original reprobes, raw crops, masked frames, sample and stress JSON). Earlier trial `20261213_141332_LIVE_octants/`. Edge evidence `20261213_141608_LIVE_edge/` and `20261213_142018_LIVE_edge/`.
- Final x64 application build 0 errors, 4 existing nullable warnings in MusicReferenceSkinCatalog. Focused motion, pose and locator tests 41 passed, 2 skipped, 0 failed. Final MapScanner/Navigation/Fishing filter on the rebuilt binaries 216 passed, 17 skipped, 0 failed. See `r9_d_build.log`, `r9_d_focus.log` and `r9_d_test.log`.
