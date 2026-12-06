# 05 — Session Lifecycle & Deterministic State Machine

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [01 - System Architecture & End-to-End Pipeline](./01-system-architecture-and-pipeline.md), [06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./06-scrcpy-execution-uhid-input-and-streams.md), [09 - Desktop UI Architecture (Avalonia MVVM) & CLI Reference](./09-desktop-ui-design-system-and-cli.md)

---

## 1. Lifecycle Subsystem Overview

To prevent race conditions when a user clicks Start/Stop repeatedly, unplugs a USB cable mid-activation, or closes the `scrcpy` window via the OS, ScrcpyDeX governs all session operations through a deterministic, thread-safe finite state machine (`SessionStateMachine`), paired with an asynchronous lock (`SemaphoreSlim _sessionLock = new(1, 1)` in `MainWindowViewModel`).

Files under `src/ScrcpyDex.Core/Lifecycle/`:
- `SessionState.cs`: Defines the `SessionState` and `SessionTrigger` enums and `SessionStateTransitionEventArgs`.
- `SessionStateMachine.cs`: Defines the `ISessionStateMachine` contract and `SessionStateMachine` implementation.

---

## 2. States & Triggers (`SessionState.cs`)

### 2.1 The 7 Session States (`SessionState`)

| State | Description | UI Button States |
| :--- | :--- | :--- |
| **`Idle`** | Default resting state. No session or activation in progress. | **Start** enabled (if a device is connected); **Stop** disabled. |
| **`DeviceConnecting`** | Verifying ADB connectivity and device authorization prior to deployment. | Busy / Transitioning (**Stop** enabled to cancel). |
| **`ServerDeploying`** | Pushing `scrcpydex-server.jar` and running `Server activate` (or preparing Display `0` mirroring). | Busy / Transitioning (**Stop** enabled to cancel). |
| **`DisplayNegotiating`** | Display ID acquired; launching `scrcpy` and waiting for video renderer initialization. | Busy / Transitioning (**Stop** enabled to cancel). |
| **`StreamingActive`** | `scrcpy` window open and actively rendering frames. | **Start** disabled; **Stop** enabled. |
| **`Teardown`** | Terminating `scrcpy`, executing `Server disconnect`, and sending desktop mode exit broadcasts. | Busy / Transitioning. |
| **`Error`** | Critical failure during connection, activation, or streaming. | Error overlay shown; returns to `Idle` on reset or retry. |

### 2.2 The 9 Transition Triggers (`SessionTrigger`)
- `TriggerStart`: User requested session start.
- `DeviceReady`: Device verified online and authorized.
- `ServerDeployed`: Virtual DeX display ID allocated (or Display `0` selected in mirroring mode).
- `StreamingStarted`: `scrcpy` reported renderer/texture initialization or remained alive past the 600ms startup probe.
- `UserStop`: User clicked Stop or requested cancellation.
- `DeviceLost`: USB cable unplugged or ADB transport lost during session.
- `ProcessExited`: External `scrcpy` window closed by user (`Alt+F4` / `[X]`) or exited.
- `ErrorOccurred`: Unrecoverable failure at any stage.
- `Reset`: Teardown finished or error state cleared back to `Idle`.

---

## 3. State Transition Diagram

```mermaid
stateDiagram-v2
    [*] --> Idle

    Idle --> DeviceConnecting : TriggerStart

    DeviceConnecting --> ServerDeploying : DeviceReady
    DeviceConnecting --> Teardown : UserStop
    DeviceConnecting --> Error : DeviceLost / ErrorOccurred

    ServerDeploying --> DisplayNegotiating : ServerDeployed
    ServerDeploying --> Teardown : UserStop
    ServerDeploying --> Error : ErrorOccurred

    DisplayNegotiating --> StreamingActive : StreamingStarted
    DisplayNegotiating --> Teardown : UserStop
    DisplayNegotiating --> Error : ErrorOccurred

    StreamingActive --> Teardown : UserStop / DeviceLost / ProcessExited
    StreamingActive --> Error : ErrorOccurred

    Teardown --> Idle : Reset / ProcessExited
    Teardown --> Error : ErrorOccurred

    Error --> Idle : Reset
```

---

## 4. Transition Matrix & Concurrency Invariants

### 4.1 Complete Transition Table (`GetNextState`)

| Current State | Trigger (`SessionTrigger`) | Next State | Invalid Trigger Behavior |
| :--- | :--- | :--- | :--- |
| `Idle` | `TriggerStart` | `DeviceConnecting` | Returns `false` (no-op) |
| `DeviceConnecting` | `DeviceReady` | `ServerDeploying` | Returns `false` (no-op) |
| `DeviceConnecting` | `UserStop` | `Teardown` | |
| `DeviceConnecting` | `DeviceLost`, `ErrorOccurred` | `Error` | |
| `ServerDeploying` | `ServerDeployed` | `DisplayNegotiating` | Returns `false` (no-op) |
| `ServerDeploying` | `UserStop` | `Teardown` | |
| `ServerDeploying` | `ErrorOccurred` | `Error` | |
| `DisplayNegotiating` | `StreamingStarted` | `StreamingActive` | Returns `false` (no-op) |
| `DisplayNegotiating` | `UserStop` | `Teardown` | |
| `DisplayNegotiating` | `ErrorOccurred` | `Error` | |
| `StreamingActive` | `UserStop`, `DeviceLost`, `ProcessExited` | `Teardown` | Returns `false` (no-op) |
| `StreamingActive` | `ErrorOccurred` | `Error` | |
| `Teardown` | `Reset`, `ProcessExited` | `Idle` | Returns `false` (no-op) |
| `Teardown` | `ErrorOccurred` | `Error` | |
| `Error` | `Reset` | `Idle` | Returns `false` (no-op) |

### 4.2 Concurrency Design (`SessionStateMachine.cs`)
1. **Event Dispatch Outside Lock**: Inside `FireAsync(SessionTrigger trigger, string? message, CancellationToken ct)`, `_syncRoot` is held **only** while evaluating `GetNextState(previous, trigger)` and updating `_currentState`. `StateChanged?.Invoke(...)` is always invoked **outside** the `lock` block, preventing deadlocks between Avalonia's `Dispatcher.UIThread` and background stream reader threads.
2. **Unconditional Emergency Halt (`EmergencyHaltAsync`)**: Forces `_currentState = SessionState.Error` from any state and raises `SessionTrigger.ErrorOccurred` as a safety net for unhandled exceptions.
3. **Automatic Recovery from `Error` on Retry**: In `MainWindowViewModel.StartSessionAsync`, if `_stateMachine.CurrentState` is `SessionState.Error` or `SessionState.Teardown`, the ViewModel automatically fires `SessionTrigger.Reset` before `TriggerStart`, allowing one-click retry.
