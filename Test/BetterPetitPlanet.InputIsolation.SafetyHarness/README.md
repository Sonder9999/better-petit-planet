# Input isolation safety harness

This console executable source-links the explicit production allowlist in its
project file. It has no PackageReference, ProjectReference, WPF or application
startup. Local managed definitions replace Vanara input/window operations and
logging. SendInput and PostMessage update only in-process event lists and key sets.
No GUI, real Hook, game, capture, OCR or system input test is run.

Production HardwareInputSimulator contains native window-identity bindings, but
every runner reset replaces WindowIdentityProvider with a managed identity source
before any route is exercised. MusicInputHookNative.cs is excluded: a local class
with that name throws if used. Observer tests pass an explicit MemoryHook adapter.
Marshal metadata/error access in linked code does not submit keyboard input.

The fake follows KEYEVENTF_SCANCODE: foreground keyboard identity is scan code plus
the submitted extended flag. VK is metadata, not an additional identity component.
Background message identity uses VK and the original target; mouse ownership is
tracked separately. No keyboard-layout translation, Windows Hook delivery,
multi-keyboard behavior, actual HWND lifecycle or game consumption is simulated.

Actual linked logic includes InputOwnershipRegistry, HardwareInputSimulator,
AutoPickInputChannel/Trigger, MusicKeyboardNative, KeyInputTransports, Scheduler,
PlaybackService, NotificationQueue, MusicInputObserver/PhysicalKeyboardState,
InputShutdownCoordinator and ShutdownReportWriter. The test transport forwards
actual lease receipts and native-prefix results without implementing ownership
policy. External configuration, score normalization, target coordinates, capture,
OCR, process services and the session logger use limited replacements. Therefore
these tests do not validate their algorithms or live service integration.

The original 34 scenarios and seven first-stage P1 regressions remain reported as
41 individual validations. Some timing assertions now respect the shared bounded
native retry budget, and confirmed completion may be reconciled immediately.
Eight additional second-stage groups exercise exhausted-release reconciliation,
old lease receipts, Hook fault/recovery epochs and callback lock independence,
known-invalid original routes and mouse obligations, shutdown deadlines and report
serialization failures, rapid same-key/Pause/Resume/Stop, and Closing with a blocked
native substitute plus late AutoPick work. A group's subcases are not counted as
additional independent tests.

Barrier workers are bounded and awaited. The final Closing scenario permanently
closes the process-local HardwareInputSimulator; there is no production reset of
its admission barrier. Runner cleanup clears only local ledgers and fakes. Test
bodies intentionally call production release/shutdown paths against those fakes.
Report serialization uses a MemoryStream; persistence failure uses a failing
writer. The actual filesystem's failure/latency behavior is not established.

App/MainWindow, Coordinator, Presenter admission fences, Hotkey, Capture, target
activation, actual native Hook adapter and full WPF shutdown wiring are reviewed
statically and checked by compilation. They are not executed by this harness.
Successful native submission is not proof of Windows delivery or game handling.
Initial NoDownSeen remains distinct from observed Released; it does not prove a
key was not already physically held before observation began.

After reviewing the explicit Compile allowlist, run:

```powershell
dotnet run --project Test/BetterPetitPlanet.InputIsolation.SafetyHarness/BetterPetitPlanet.InputIsolation.SafetyHarness.csproj --configuration Release
```

Do not substitute an unreviewed full dotnet test run or launch the production app.
