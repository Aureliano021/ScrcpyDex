# ScrcpyDeX Documentation

This directory contains the technical, operational, user, and legal documentation for **ScrcpyDeX**.

---

## Authoritative Engineering Knowledge Base (For Contributors & AI Agents)

Start at **[Engineering Knowledge Base — Map of Content](./knowledge-base/00-index.md)** for complete subsystem specifications, architectural invariants, UI Design System tokens/constraints, localization parity rules, and build/testing guides:

- [00 - Index & Map of Content](./knowledge-base/00-index.md)
- [01 - System Architecture & End-to-End Pipeline](./knowledge-base/01-system-architecture-and-pipeline.md)
- [02 - Android Server & RTSP Loopback Activation](./knowledge-base/02-android-server-and-rtsp-loopback.md)
- [03 - ADB Transport, Device Tracking & Resilience](./knowledge-base/03-adb-transport-tracking-and-resilience.md)
- [04 - Compatibility Detection & Dual-Mode Flow](./knowledge-base/04-compatibility-detection-and-dual-mode.md)
- [05 - Session Lifecycle & Deterministic State Machine](./knowledge-base/05-session-lifecycle-and-state-machine.md)
- [06 - Scrcpy Execution, UHID Input & Stream Diagnostics](./knowledge-base/06-scrcpy-execution-uhid-input-and-streams.md)
- [07 - Cross-Platform Process Containment & OS Integration](./knowledge-base/07-cross-platform-process-containment.md)
- [08 - Configuration Persistence & Localization Engine](./knowledge-base/08-configuration-persistence-and-localization.md)
- [09 - Desktop UI Architecture (Avalonia MVVM) & CLI Reference](./knowledge-base/09-desktop-ui-design-system-and-cli.md)
- [10 - Contributor, Agent, Build & Testing Guide](./knowledge-base/10-contributor-agent-build-and-testing-guide.md)
- [11 - Device Physical Design & Vector Asset Reference](./knowledge-base/11-device-physical-design-and-vector-assets.md)

---

## Executive Overview & User Guides

- **[ARCHITECTURE.md](./ARCHITECTURE.md)** — High-level executive architecture summary.
- **[LINUX_SETUP_GUIDE.md](./LINUX_SETUP_GUIDE.md)** — Linux setup, udev rules, VA-API hardware decoding, and CLI usage.
- **[TROUBLESHOOTING_FAQ.md](./TROUBLESHOOTING_FAQ.md)** — Diagnostic flowchart and common runtime troubleshooting.

---

## Legal & Compliance

- **[DISCLAIMER.md](./DISCLAIMER.md)** — Project disclaimers and scope.
- **[LEGAL_AND_LICENSING.md](./LEGAL_AND_LICENSING.md)** — Licensing terms and clean-room interoperability statement.
- **[THIRD_PARTY_NOTICES.md](./THIRD_PARTY_NOTICES.md)** — Attribution notices for upstream components (`scrcpy`, `.NET`, `Avalonia`, etc.).

---

## Historical Archive (Superseded)

> [!NOTE]
> The documents below are kept strictly as historical records from the `v1.x` prototype and Phase 0 Linux feasibility baseline. They are **superseded** by [`docs/knowledge-base/`](./knowledge-base/00-index.md) and [`ARCHITECTURE.md`](./ARCHITECTURE.md).

- [`archive/PROTOCOL-legacy-v1.md`](./archive/PROTOCOL-legacy-v1.md) — Legacy `v1.x` custom TCP `27183`/`27184` protocol specification.
- [`reports/`](./reports/01_server_core_and_video.md) — Early technical reports (`01`–`06`) documenting `v1.x` prototypes and Phase 0 Linux hardware validation.
