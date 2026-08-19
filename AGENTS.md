# Architectural Specification: Driverless User-Space Virtual Storage Engine (C# Core API)

## 1. System Intent & Constraints
This framework provides an isolated, high-performance, dynamic virtual filesystem capsule on Windows operating systems tailored for multi-gigabyte applications and 3D games. The solution is strictly bound by the following technical constraints:
* **Zero Administrative Privileges (No-Admin)**: Must execute entirely within an unprivileged user token context. No Windows User Account Control (UAC) prompts are permitted during initialization, mounting, deployment, or execution.
* **Zero Performance Loss**: Applications must interact with physical CPU cores, DirectX pipelines, and graphics hardware directly. No hardware-level emulation or traditional Hypervisor virtualization overhead is permitted.
* **Encapsulated Self-Containment**: Host machine storage arrays (`C:\`) must remain pristine. All application write operations, caches, saves, telemetry logs, and updates must be trapped within a single designated capsule directory loop.
* **Dynamic Storage Ingestion**: Heavy multi-gigabyte payloads must be deployed efficiently without requiring arbitrary staging folders or local intermediate disk compression footprints.

---

## 2. Core Architectural Breakthroughs

### A. The Network-Loopback File Projection (WebDAV Bypass)
Standard Windows virtual hard disk engines (VHDX, VMDK, ISO) rely on the Windows **Virtual Disk Service (VDS)** and kernel-mode storage filter drivers to synthesize block devices and assign drive letters. Because Windows strictly bars non-administrative accounts from registering storage services or filter drivers, standard system calls like `Mount-DiskImage` or third-party emulators (Pismo, ImDisk, VeraCrypt) will trigger a UAC block.

To resolve this limitation, this engine shifts the virtualization layer from a **hardware-level illusion to a network-level illusion**. 
1. The C# runtime hosts an internal, in-memory micro-server via an open-source WebDAV implementation (`NWebDav.Server`) bound to an arbitrary unprivileged TCP port (e.g., `54321`, or any user-space port above `1023`).
2. The C# core fires an unprivileged native execution to `net use`, pointing Windows to the local memory socket loopback address: `http://localhost:[port]/`.
3. Because the Windows native WebDAV client redirection layer (`davclnt.dll`) is pre-trusted and approved out-of-the-box by Microsoft for standard user accounts, Windows maps a native drive letter (e.g., `Z:\`) instantly with **zero administrative prerequisites**.
4. Data transfers occur through system memory loops rather than disk controllers, ensuring high-bandwidth throughput with zero latency degradation for graphics rendering pipelines.

### B. Windows Environment Inversion (Memory-Level AppData Spoofing)
Even if a game executes on drive `Z:\`, its native subsystem bindings will normally look up the host OS user configuration profiles via `SHGetFolderPath` APIs, resulting in persistent write leaks directly to `C:\Users\HostUser\AppData`.

To contain these actions, the core engine intercepts and re-maps the process environment variables during execution initialization. By enforcing `UseShellExecute = false`, the C# core overrides the standard inherited Windows shell state context and injects a custom memory environment table into the child process space. 

This forces an authentic, simulated directory skeleton layout directly inside the virtual drive:

```
Z:\ (Virtual Disk Root)
└── Users\
    └── [Host_Username]\
        ├── AppData\
        │   ├── Local\
        │   │   └── Temp\     <-- Traps heavy game shaders, memory caches, and crash dumps
        │   └── Roaming\     <-- Traps operational game saves, registries, and modifications
        ├── Desktop\
        ├── Documents\       <-- Traps Unity, Unreal, and Frostbite engine user profiles
        ├── Downloads\
        ├── OneDrive\
        └── Saved Games\
```

---

## 3. Environment Variable State Matrix
The following exact variables must be actively injected into the running memory table of the child executable to ensure complete host-system isolation:

| Variable Identifier | Virtual Destination Path Mapping | Technical Isolation Purpose |
| :--- | :--- | :--- |
| `USERNAME` | `Environment.UserName` (Dynamic) | Maintains continuous account identification inside target engines. |
| `USERPROFILE` | `Z:\Users\[Username]` | Forces user directory routing completely inside the capsule drive space. |
| `HOMEDRIVE` | `Z:` | Prevents root drive asset validation leaks to the host `C:\` partition. |
| `HOMEPATH` | `\Users\[Username]` | Standard secondary validation target parameter for legacy game configurations. |
| `APPDATA` | `Z:\Users\[Username]\AppData\Roaming` | Traps configuration arrays, local profiles, and setting variations. |
| `LOCALAPPDATA` | `Z:\Users\[Username]\AppData\Local` | Captures heavy binary assets, local storage blocks, and tracking blocks. |
| `TEMP` / `TMP` | `Z:\Users\[Username]\AppData\Local\Temp` | Prevents multi-gigabyte transient writes from touching host drive paths. |
| `PUBLIC` | `Z:\Users\Public` | Redirects shared application configuration targets inside the containment loop. |
| `PROGRAMDATA` | `Z:\ProgramData` | Intercepts background local machine configuration adjustments natively. |
| `COMPUTERNAME` | `SANDBOX-PC` | Spoof identity fingerprint metrics queried by analytic components. |
| `LOGONSERVER` | `\\\\SANDBOX-PC` | Masks domain execution environment indicators to match spoofed profiles. |
| `__COMPAT_LAYER` | `RunAsInvoker` | Drops internal child application requests for administrative tokens. |

---

## 4. Operational API Components

### 1. `VirtualStorageCoreApi` (The Controller Core)
This component handles the lifecycle of the unprivileged filesystem capsule workspace.
* **Pre-Flight Sanitization (`EmergencyFlushDriveMap`)**: Explicitly breaks and flushes out any lingering or ghosted network connections from previous abnormal application terminations or power failures before attempting a mount cycle.
* **Virtual Drive Control (`MountVolume` / `UnmountVolume`)**: Toggles the WebDAV server loop, targets TCP routing contexts, maps the unprivileged user-space drive allocations, and cleanly detaches connections without leaving memory footprints behind.
* **Guarded Process Execution (`ExecuteFileGuarded`)**: Dynamically compiles the authentic Windows skeleton layout on the target drive, builds the environmental memory map block arrays, launches the application without creating external command shells, and acts as a **Synchronous Watchdog Loop** to process clean closure routines upon process termination.
* **Cascading Wipe Controller (`UninstallFolderFully`)**: Wipes multi-gigabyte application setups cleanly. It executes a recursive file structure traversal pass that forcibly re-maps all internal hidden, system, or read-only attributes to `FileAttributes.Normal`, ensuring standard accounts can delete locked directory nodes without receiving permission failures.

### 2. `StorageIngestionApi` (The Stream Network Engine)
Handles zero-footprint data populating over network streams.
* **Direct Memory Buffering (`StreamAndInstallZipAsync`)**: Leverages `HttpCompletionOption.ResponseHeadersRead` to stream a remote `.zip` distribution archive from an online endpoint into system memory. It processes zip file allocation maps on-the-fly and decompresses chunks *directly* into the virtual target path, eliminating the need to save a temporary copy of the compressed archive onto the host disk first.
* **Path Traversal Prevention (Zip Slip Guard)**: Inspects validation signatures via `Path.GetFullPath` across every internal archived asset item. If a payload tries to execute a directory path breakout escape attempt (e.g., `../../`), execution halts instantly to protect the system.

### 3. `ProgressTrackingStream` (Telemetry Layer)
An unprivileged stream interceptor wrapper that captures real-time data ingestion blocks and surfaces progress percentage metrics directly to calling scripts, facilitating the creation of responsive user interfaces.

---

## 5. Failure Mode Interception Protocols

* **Violent Application Crash (Alt+F4 / Process Crash)**: The core API synchronous watchdog detects process destruction instantly, steps into the teardown array, pauses for file cache writes to settle, terminates local listening sockets, and drops the virtual drive letter map cleanly.
* **Abrupt System Power Outage / Hard Reboot**: Since the workspace stores uncompressed directories directly inside a regular user folder on the host SSD beneath the network layer, there are **no rigid block allocation files or virtual partitions (like MBR or NTFS file matrices inside a VMDK) to corrupt**. At worst, only the individual asset being updated at that microsecond is affected. The remaining structure remains intact. The next startup loop fires `EmergencyFlushDriveMap` to automatically clear out lingering network references.
