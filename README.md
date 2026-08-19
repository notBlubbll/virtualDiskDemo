# No-Admin High-Performance Virtual Storage System

An elegant, driverless, user-space virtual disk projection engine and dynamic file ingestion API written in C#. 

## Key Features
* **100% Admin Free**: Runs purely under a standard Windows user account without ever triggering a UAC prompt.
* **Near-Native 3D Gaming Performance**: Leverages a high-bandwidth system memory local WebDAV loopback network port (`localhost`), letting your physical CPU, graphics card, and DirectX pipelines communicate with assets directly.
* **Authentic Windows User Isolation**: Emulates a genuine structural user space skeleton inside the capsule (`%USERNAME%`, `AppData/Roaming`, `AppData/Local/Temp`, etc.) and isolates processes entirely via memory-level environment token injection.
* **On-the-Fly Direct Extraction**: Downloads and extracts remote zip archives over HTTP straight into the virtual drive space without saving an intermediate copy of the compressed archive onto your host machine's physical storage disk.
* **Crash & Power Loss Guard**: Built-in watchdog loop protects against ghosted drive allocations from sudden program crashes. Uses regular directory tracking underneath rather than a rigid `.vmdk` block container matrix, eliminating file allocation structure corruption on system power loss.

## NuGet Dependencies
To compile this project, make sure to add the following package references to your project solution:
* `NWebDav.Server` (Or an equivalent stable unprivileged WebDAV filesystem provider pipeline)

## Getting Started
1. Open the project inside Visual Studio or via the dotnet CLI.
2. Ensure dependencies are linked in your `.csproj`.
3. Build and execute `MainExecutionFlow`.
