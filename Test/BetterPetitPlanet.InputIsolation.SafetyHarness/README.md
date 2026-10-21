# Input isolation safety harness

This executable source-links a deliberate allowlist of production input logic. It has
no package references, project references, WPF, GUI entry point, hooks, native library
bindings, or references to the production Windows input assembly. `Vanara.PInvoke`
and `Microsoft.Extensions.Logging` here are local managed definitions; their names
do not load the similarly named external packages.

`User32.SendInput` and `PostMessage` only append to an in-process event list and update
an in-process key set. Foreground and physical key guards are explicit memory-only
delegates. Test setup and cleanup clear memory directly, without invoking release or
Dispose paths. The linked `HardwareInputSimulator` does use `Marshal.SizeOf` and
`Marshal.GetLastWin32Error`; neither injects input or calls a native DLL.

The fake follows `KEYEVENTF_SCANCODE`: foreground identity is scan code plus the
actual extended flag, with VK retained only as event metadata. Window-message
identity instead uses VK and the original target. The fake does not model Windows
keyboard-layout translation, multiple keyboards, Hook delivery, or game consumption.

The original regression exercised actual `AutoPickInputChannel.ForceReleaseAll`
against a legacy-tracked simulated Hold and failed before the fix. The expanded
harness additionally exercises actual `MusicKeyboardNative`, `MusicNoteScheduler`,
`AutoPickTrigger`, channel and ownership registry implementations. Only external
capture/OCR/process/data/logging/diagnostics types are substituted. Unexercised
capture, OCR and process operations throw if reached.

The scheduler's test transport adapts the actual native boundary's prefix result to
`MusicInputResult`; it implements no ownership policy. Actual ownership and input
decisions remain in production source. Physical state and visual state classes are
source-linked independently; the keyboard-hook observer is deliberately excluded.

Runner setup/cleanup clear the process-local ledger and fake boundary directly.
Each asynchronous worker is awaited before cleanup. Test bodies deliberately call
production release/Dispose operations against the same fake boundary. No real
window handles or capture objects are created; `42` is an in-memory route label.

Pause/Stop/Readiness/Coordinator integration is checked statically by the supervisor;
this harness executes the scheduler/native safety-release primitives, not the WPF
playback-service or coordinator constructors. Do not infer service integration or
real Windows/game behavior solely from these results.

The runner retains the original 34 scenarios and reports them separately from seven
P1 regression groups. Three original physical-protection assertions now require
retained ownership and a later completed Up, replacing the unsafe expectation that
a skipped Up could discard its lease. The new groups cover scan/VK layout aliases,
extended identity and actual flags, deferred scheduler ownership and retry budgeting,
blocked batch suffixes, original routes after failure, stale lease tickets, lock-free
ticket capture, and deterministic first-publication/re-arm wakeup races.

Deferred ticket execution and the one-shot missed-event catch-up use managed code
and the same fake native boundary. Barrier workers are bounded and awaited. No
Hook is installed. Observer flag classification and production transport/service
wiring are reviewed statically, rather than represented as executed integration tests.
`ObservingNoDownSeen` is deliberately distinct from `ObservedReleased`: a successful
Hook installation cannot establish whether a key was already held before observation.

Run only after reviewing this project and every explicit Compile input:

```powershell
dotnet run --project Test/BetterPetitPlanet.InputIsolation.SafetyHarness/BetterPetitPlanet.InputIsolation.SafetyHarness.csproj --configuration Release
```

This is a focused console harness, not the existing xUnit/WPF test project. Never
substitute an unreviewed full `dotnet test` run.
