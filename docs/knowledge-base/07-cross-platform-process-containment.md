# 07 — Cross-Platform Process Containment & OS Integration

> **Main Index:** [00 - Index & Map of Content](./00-index.md)  
> **Related Notes:** [01 - System Architecture & End-to-End Pipeline](./01-system-architecture-and-pipeline.md), [06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./06-scrcpy-execution-uhid-input-and-streams.md), [10 - Contributor, Agent, Build & Testing Guide](./10-contributor-agent-build-and-testing-guide.md)

---

## 1. Orphan Process Problem & Scoping Invariant

ScrcpyDeX launches external native binaries (`scrcpy` and `adb`). If the GUI or CLI crashes, is terminated via Task Manager, or receives `kill -9`:
- An orphan `adb shell ... Server activate` process would leave the DeX virtual display active on the phone.
- An orphan `scrcpy` process would keep occupying the ADB tunnel or video decoder.

At the same time, **blanket process termination commands (`taskkill /F /IM scrcpy.exe` or `pkill scrcpy` on the host) are strictly prohibited**, because users may have unrelated `scrcpy` or `adb` sessions running for other Android devices.

ScrcpyDeX enforces this through `IProcessLifetimeManager`, scoping termination strictly to the child process tree spawned by the current instance.

---

## 2. Platform Abstraction (`IProcessLifetimeManager`)

Defined in `src/ScrcpyDex.Core/Platform/`:
- **`IProcessLifetimeManager.cs`**:
  ```csharp
  public interface IProcessLifetimeManager : IDisposable
  {
      void AssignProcess(Process process);
  }
  ```
- **`PlatformLifetimeManager.cs`**: Resolves `IProcessLifetimeManager.Default` at runtime:
  - On Windows (`OperatingSystem.IsWindows()`): instantiates `WindowsJobObjectLifetimeManager`.
  - On Linux/macOS: instantiates `PosixProcessLifetimeManager` (or `LinuxProcessLifetimeManager` in `ScrcpyDex.Platform.Linux`).

---

## 3. Windows Implementation: Win32 Job Objects (`WindowsJobObjectLifetimeManager.cs`)

On Windows, ScrcpyDeX uses NT kernel **Job Objects** (`kernel32.dll` via P/Invoke) wrapped in a `SafeJobHandle` (`SafeHandleZeroOrMinusOneIsInvalid`):

```mermaid
flowchart LR
    subgraph HostProcess ["ScrcpyDex.App.exe / scrcpy-dex.exe"]
        Mgr["WindowsJobObjectLifetimeManager"]
        Handle["SafeJobHandle\n(CreateJobObject)"]
        Mgr --> Handle
    end

    subgraph NTKernel ["Windows NT Kernel"]
        Job["Kernel Job Object\nLimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE (0x2000)"]
    end

    subgraph ChildProcesses ["Assigned Child Processes"]
        P1["adb.exe (Server activate)"]
        P2["scrcpy.exe (--display-id=N)"]
        P3["Grandchild Processes"]
        P1 --> P3
    end

    Handle -- "SetInformationJobObject\n(JobObjectExtendedLimitInformation = 9)" --> Job
    Mgr -- "AssignProcessToJobObject(hJob, process.Handle)" --> Job
    Job -. "Controls Lifetime" .-> P1
    Job -. "Controls Lifetime" .-> P2
    Job -. "Automatic Inheritance" .-> P3
```

### Windows Technical Mechanics
1. **Creation & Configuration**:
   - Calls `CreateJobObject(IntPtr.Zero, jobName)`.
   - Allocates `JOBOBJECT_EXTENDED_LIMIT_INFORMATION` in unmanaged memory (`Marshal.AllocHGlobal`), sets `BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE (0x00002000)`, and applies via `SetInformationJobObject(..., JobObjectExtendedLimitInformation = 9, ...)`.
2. **Immediate Binding**:
   - Immediately after `process.Start()` in `AdbService`, `AdbResilienceService`, and `ScrcpyExecutionService`, `_jobTracker.AssignProcess(process)` calls `AssignProcessToJobObject(_jobHandle, process.Handle)`.
   - If the process already exited before assignment (Win32 error `5` `ERROR_ACCESS_DENIED` with `process.HasExited == true`), the benign race is safely ignored.
3. **Kernel-Enforced Cleanup**:
   - Even if `ScrcpyDex.App.exe` is forcibly killed via Task Manager (`TerminateProcess`), the Windows kernel closes the last handle to `SafeJobHandle`, atomically terminating all assigned child processes (`scrcpy.exe`, `adb.exe`) and their descendants.

---

## 4. Linux Implementation: POSIX Process Groups (`LinuxProcessLifetimeManager.cs`)

Located in `src/ScrcpyDex.Platform.Linux/`:
- **`Libc.cs`**: P/Invoke bindings for `libc` (`setpgid`, `getpgid`, `getpgrp`, `kill`, with `SIGINT = 2`, `SIGTERM = 15`, `SIGKILL = 9`).
- **`LinuxProcessLifetimeManager.cs`**:
  1. **Process Group Isolation (`AssignProcess`)**:
     - When a child process starts, calls `Libc.setpgid(pid, pid)` to place it in its own process group (`pgid = pid`), preventing signals sent to the child group from affecting the parent ScrcpyDeX process (`hostPgid = Libc.getpgrp()`).
     - Tracks active processes in `ConcurrentDictionary<int, TrackedProcessEntry>` and removes entries automatically on `process.Exited`.
  2. **POSIX Signal Interception (`RegisterPosixSignals`)**:
     - Registers handlers via `PosixSignalRegistration` for `SIGINT`, `SIGTERM`, and `SIGHUP`, plus `AppDomain.CurrentDomain.ProcessExit`.
  3. **Three-Phase Staged Teardown (`TerminateAllProcesses`)**:
     - **Phase 0 (Pre-Termination Cleanup Callbacks)**: Runs registered async callbacks (such as `StopDeXSessionAsync`) with a `1500ms` timeout to unregister the DeX display on the phone before closing ADB.
     - **Phase 1 (`SIGTERM`)**: Sends `Libc.kill(-entry.Pgid, Libc.SIGTERM)` to each isolated process group.
     - **Phase 2 (Grace Period)**: Polls `entry.Process.HasExited` every `50ms` up to `gracePeriodMs` (default `2000ms`).
     - **Phase 3 (`SIGKILL` Escalation)**: Any surviving process group receives `Libc.kill(-entry.Pgid, Libc.SIGKILL)` followed by `entry.Process.Kill(entireProcessTree: true)`.

---

## 5. Linux Environment Diagnostics (`LinuxSetupChecker.cs`)

`ScrcpyDex.Platform.Linux/LinuxSetupChecker.cs` audits prerequisites on desktop Linux distributions (Ubuntu, Debian, Linux Mint, Fedora, Arch):
- Checks for `adb` and `scrcpy` and parses `scrcpy --version` to verify `>= 2.4` (required for `--mouse=uhid`).
- Inspects `/dev/uhid` permissions and udev rules (`/etc/udev/rules.d/51-android.rules`) for `plugdev` group access without `sudo`.
- Checks display server environment variables (`DISPLAY`, `WAYLAND_DISPLAY`) and OpenGL/VA-API support.
