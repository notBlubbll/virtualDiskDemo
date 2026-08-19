using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NWebDav.Server;
using NWebDav.Server.HttpListener;
using NWebDav.Server.Locking;

public class VirtualStorageCoreApi
{
    private HttpListenerAdapter _httpListener;
    private WebDavServer _webDavServer;
    private CancellationTokenSource _cts;
    private ChunkedContainer _container;

    public string ActiveDriveLetter { get; private set; }
    public string ActiveRoot { get; private set; }
    public int ActivePort { get; private set; }
    public string CapsuleRootPath { get; private set; }
    public const string VirtualDiskName = "ZNW.VDisk";
    public bool IsMounted => !string.IsNullOrEmpty(ActiveDriveLetter);

    public long VirtualCapacityBytes => ChunkedContainer.CapacityBytes;
    public long VirtualUsedBytes => _container?.GetUsedBytes() ?? 0;
    public long VirtualAvailableBytes => _container?.GetAvailableBytes() ?? ChunkedContainer.CapacityBytes;
    public double VirtualUsagePercent => VirtualCapacityBytes == 0 ? 0 : Math.Round((double)VirtualUsedBytes / VirtualCapacityBytes * 100, 2);

    public static int FindFreeHttpPort(int preferred)
    {
        for (int p = preferred; p < preferred + 400; p++)
        {
            try
            {
                using (System.Net.HttpListener t = new System.Net.HttpListener())
                {
                    t.Prefixes.Add($"http://localhost:{p}/");
                    t.Start();
                    t.Stop();
                }
                return p;
            }
            catch { }
        }
        return preferred;
    }

    public VirtualStorageCoreApi(string physicalCapsulePath)
    {
        CapsuleRootPath = physicalCapsulePath;
        string dir = Path.GetDirectoryName(CapsuleRootPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
        ChunkedContainer.Create(CapsuleRootPath, VirtualDiskName);
    }

    public bool MountVolume(string targetDriveLetter, int userSpacePort)
    {
        if (IsMounted) UnmountVolume();
        EmergencyFlushDriveMap(targetDriveLetter);

        ActiveDriveLetter = targetDriveLetter.Replace(":", "").Trim().ToUpper();
        ActivePort = FindFreeHttpPort(userSpacePort);
        ActiveRoot = $"{ActiveDriveLetter}:\\";

        try
        {
            _container = ChunkedContainer.Open(CapsuleRootPath);
            var diskStore = new ChunkedDiskStore(_container, new InMemoryLockingManager());

            _httpListener = new HttpListenerAdapter(new HttpListener());
            _httpListener.Prefixes.Add($"http://localhost:{ActivePort}/");
            _webDavServer = new WebDavServer(diskStore);
            _cts = new CancellationTokenSource();

            Task.Run(async () => { await _webDavServer.RunAsync(_httpListener, _cts.Token); }, _cts.Token);

            for (int i = 0; i < 30; i++)
            {
                try
                {
                    System.Net.HttpWebRequest req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create($"http://localhost:{ActivePort}/");
                    req.Method = "OPTIONS";
                    req.Timeout = 500;
                    using (req.GetResponse()) { }
                    break;
                }
                catch { Thread.Sleep(200); }
            }

            bool mounted = false;
            for (int attempt = 0; attempt < 4 && !mounted; attempt++)
            {
                ProcessStartInfo mountInfo = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c net use {ActiveDriveLetter}: \\\\localhost@{ActivePort}\\{VirtualDiskName} /user:Guest pass",
                    CreateNoWindow = true,
                    UseShellExecute = false
                };
                using (Process p = Process.Start(mountInfo))
                {
                    p?.WaitForExit();
                    if (p?.ExitCode == 0) mounted = true;
                    else Thread.Sleep(800);
                }
            }

                        if (mounted)
            {
                Thread.Sleep(1200);
                try
                {
                    using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($"Network\\{ActiveDriveLetter}"))
                    {
                        key.SetValue("_LabelFromReg", VirtualDiskName, Microsoft.Win32.RegistryValueKind.String);
                    }
                }
                catch { }
                try
                {
                    using (Microsoft.Win32.RegistryKey mp2 = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\MountPoints2", true))
                    {
                        if (mp2 != null)
                        {
                            foreach (string sub in mp2.GetSubKeyNames())
                            {
                                if (sub.IndexOf(VirtualDiskName, StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    try { mp2.DeleteSubKeyTree(sub, false); } catch { }
                                }
                            }
                        }
                    }
                    using (Microsoft.Win32.RegistryKey mp2cur = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\MountPoints2\\##localhost@{ActivePort}#{VirtualDiskName}"))
                    {
                        mp2cur.SetValue("_LabelFromReg", VirtualDiskName, Microsoft.Win32.RegistryValueKind.String);
                    }
                }
                catch { }
                Console.WriteLine($"API: Virtual volume mapped to {ActiveDriveLetter}:");
                return true;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[API ERROR] Mount Failure: {ex.Message}");
        }

        ActiveDriveLetter = null;
        ActiveRoot = null;
        return false;
    }

    public void UnmountVolume()
    {
        if (!IsMounted) return;
        Thread.Sleep(1000);

        ProcessStartInfo unmountInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c net use {ActiveDriveLetter}: /delete /y",
            CreateNoWindow = true,
            UseShellExecute = false
        };

        using (Process p = Process.Start(unmountInfo)) { p?.WaitForExit(); }

        _cts?.Cancel();
        _cts?.Dispose();
        _httpListener?.Dispose();

        try { _container?.SaveMetadata(); } catch { }
        try { _container?.Dispose(); } catch { }
        _container = null;

        ActiveDriveLetter = null;
        ActiveRoot = null;
    }

    public async Task ServeOnlyAsync(int port)
    {
        _container = ChunkedContainer.Open(CapsuleRootPath);
        var store = new ChunkedDiskStore(_container, new InMemoryLockingManager());
        _httpListener = new HttpListenerAdapter(new HttpListener());
        _httpListener.Prefixes.Add($"http://localhost:{port}/");
        _webDavServer = new WebDavServer(store);
        _cts = new CancellationTokenSource();
        Task.Run(async () => { await _webDavServer.RunAsync(_httpListener, _cts.Token); }, _cts.Token);
        Console.WriteLine($"SERVE: WebDAV up on http://localhost:{port}/");
        string sentinel = Path.Combine(Path.GetTempPath(), "VirtualStorageServe.stop");
        while (!File.Exists(sentinel)) { await Task.Delay(500); }
        try { File.Delete(sentinel); } catch { }
        _cts.Cancel();
        _httpListener?.Dispose();
        _container?.SaveMetadata();
        _container?.Dispose();
        Console.WriteLine("SERVE: stopped.");
    }

    public void ExportToZip(string zipPath, bool compress = false)
    {
        ChunkedContainer container = _container ?? ChunkedContainer.Open(CapsuleRootPath);
        bool openedHere = _container == null;
        try
        {
            string dir = Path.GetDirectoryName(zipPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            int fileCount = 0;
            long totalBytes = 0;
            using (FileStream fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (ZipArchive zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                void Visit(ContainerNode node, string relPath)
                {
                    if (node.IsDir)
                    {
                        if (relPath.Length > 0) zip.CreateEntry(relPath + "/");
                        if (node.Children != null)
                        {
                            foreach (ContainerNode c in node.Children)
                            {
                                string childPath = relPath.Length == 0 ? c.Name : relPath + "/" + c.Name;
                                Visit(c, childPath);
                            }
                        }
                    }
                    else
                    {
                        ZipArchiveEntry entry = zip.CreateEntry(relPath, compress ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
                        using (Stream es = entry.Open())
                        {
                            byte[] buf = new byte[65536];
                            long pos = 0;
                            int n;
                            while (true)
                            {
                                lock (container.SyncRoot) { n = container.ReadData(node, pos, buf, 0, buf.Length); }
                                if (n <= 0) break;
                                es.Write(buf, 0, n);
                                pos += n;
                                totalBytes += n;
                            }
                        }
                        fileCount++;
                    }
                }
                ContainerNode root = container.Find("/" + VirtualDiskName) ?? container.Root;
                if (root.Children != null)
                {
                    foreach (ContainerNode c in root.Children) Visit(c, c.Name);
                }
            }
            Console.WriteLine($"EXPORT: wrote {fileCount} file(s), {totalBytes} bytes -> {zipPath}");
        }
        finally
        {
            if (openedHere) container.Dispose();
        }
    }

    public int ExecuteFileGuarded(string relativePathToExe)
    {
        if (!IsMounted) throw new InvalidOperationException("Volume is currently offline.");

        string virtualDriveRoot = ActiveRoot;
        string absolutePath = Path.Combine(virtualDriveRoot, relativePathToExe);
        if (!File.Exists(absolutePath)) throw new FileNotFoundException($"Target binary missing: {absolutePath}");

        string currentUserName = Environment.UserName;
        string virtualUsersFolder = Path.Combine(virtualDriveRoot, "Users", currentUserName);

        string virtualAppData = Path.Combine(virtualUsersFolder, "AppData", "Roaming");
        string virtualLocalAppData = Path.Combine(virtualUsersFolder, "AppData", "Local");
        string virtualTemp = Path.Combine(virtualLocalAppData, "Temp");

        string virtualDocuments = Path.Combine(virtualUsersFolder, "Documents");
        string virtualSavedGames = Path.Combine(virtualUsersFolder, "Saved Games");
        string virtualDesktop = Path.Combine(virtualUsersFolder, "Desktop");
        string virtualDownloads = Path.Combine(virtualUsersFolder, "Downloads");
        string virtualOneDrive = Path.Combine(virtualUsersFolder, "OneDrive");
        string virtualPublic = Path.Combine(virtualDriveRoot, "Users", "Public");
        string virtualProgramData = Path.Combine(virtualDriveRoot, "ProgramData");

        Directory.CreateDirectory(virtualAppData);
        Directory.CreateDirectory(virtualLocalAppData);
        Directory.CreateDirectory(virtualTemp);
        Directory.CreateDirectory(virtualDocuments);
        Directory.CreateDirectory(virtualSavedGames);
        Directory.CreateDirectory(virtualDesktop);
        Directory.CreateDirectory(virtualDownloads);
        Directory.CreateDirectory(virtualOneDrive);
        Directory.CreateDirectory(virtualPublic);
        Directory.CreateDirectory(virtualProgramData);

        ProcessStartInfo executionContext = new ProcessStartInfo
        {
            FileName = absolutePath,
            WorkingDirectory = Path.GetDirectoryName(absolutePath),
            UseShellExecute = false,
            CreateNoWindow = false
        };

        executionContext.EnvironmentVariables["USERNAME"] = currentUserName;
        executionContext.EnvironmentVariables["USERPROFILE"] = virtualUsersFolder;
        executionContext.EnvironmentVariables["HOMEDRIVE"] = $"{ActiveDriveLetter}:";
        executionContext.EnvironmentVariables["HOMEPATH"] = $"\\Users\\{currentUserName}";

        executionContext.EnvironmentVariables["APPDATA"] = virtualAppData;
        executionContext.EnvironmentVariables["LOCALAPPDATA"] = virtualLocalAppData;
        executionContext.EnvironmentVariables["TEMP"] = virtualTemp;
        executionContext.EnvironmentVariables["TMP"] = virtualTemp;

        executionContext.EnvironmentVariables["PUBLIC"] = virtualPublic;
        executionContext.EnvironmentVariables["ONEDRIVE"] = virtualOneDrive;
        executionContext.EnvironmentVariables["ALLUSERSPROFILE"] = virtualProgramData;
        executionContext.EnvironmentVariables["PROGRAMDATA"] = virtualProgramData;

        executionContext.EnvironmentVariables["COMPUTERNAME"] = "SANDBOX-PC";
        executionContext.EnvironmentVariables["LOGONSERVER"] = "\\SANDBOX-PC";
        executionContext.EnvironmentVariables["USERDOMAIN"] = "SANDBOX-PC";
        executionContext.EnvironmentVariables["USERDOMAIN_ROAMINGPROFILE"] = "SANDBOX-PC";

        executionContext.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        executionContext.EnvironmentVariables["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
        executionContext.EnvironmentVariables["__COMPAT_LAYER"] = "RunAsInvoker";

        try
        {
            using (Process monitoredProcess = Process.Start(executionContext))
            {
                if (monitoredProcess == null) return -1;

                while (!monitoredProcess.HasExited)
                {
                    Thread.Sleep(500);
                }
                return monitoredProcess.ExitCode;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[API WATCHDOG FATAL] Application crashed: {ex.Message}");
            return -2;
        }
    }

    public bool UninstallFolderFully(string targetDirectoryPath)
    {
        if (!Directory.Exists(targetDirectoryPath)) return false;
        try
        {
            try { StripFileSystemAttributesRecursive(new DirectoryInfo(targetDirectoryPath)); } catch { }
            Directory.Delete(targetDirectoryPath, true);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[API ERROR] Clean wipe operation failed: {ex.Message}");
            return false;
        }
    }

    public bool WipeVirtualFolder(string relativePath)
    {
        if (_container == null) return false;
        string path = "/" + VirtualDiskName + "/" + relativePath.Replace('\\', '/').Trim('/');
        path = path.TrimEnd('/');
        try
        {
            ContainerNode node = _container.Find(path);
            if (node == null || !node.IsDir) return false;
            _container.RecursiveFree(node);
            node.Children.Clear();
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[API ERROR] Virtual wipe failed: {ex.Message}");
            return false;
        }
    }

    private void StripFileSystemAttributesRecursive(DirectoryInfo directory)
    {
        foreach (var file in directory.GetFiles())
        {
            try { file.Attributes = FileAttributes.Normal; } catch { }
        }
        foreach (var subDir in directory.GetDirectories())
        {
            StripFileSystemAttributesRecursive(subDir);
            try { subDir.Attributes = FileAttributes.Normal; } catch { }
        }
    }

    private void EmergencyFlushDriveMap(string drive)
    {
        string letter = drive.Replace(":", "").Trim().ToUpper();
        try
        {
            ProcessStartInfo flush = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c net use {letter}: /delete /y",
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using (Process p = Process.Start(flush)) { p?.WaitForExit(); }
        }
        catch { }
    }
}

public class StorageIngestionApi
{
    private readonly HttpClient _httpClient;

    public StorageIngestionApi()
    {
        var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
        _httpClient = new HttpClient(handler);
        _httpClient.Timeout = Timeout.InfiniteTimeSpan; 
    }

    public async Task<bool> StreamAndInstallZipAsync(string downloadUrl, string targetRoot, Action<double> progressCallback = null)
    {
        if (!targetRoot.Contains(":") && !targetRoot.StartsWith("\\")) targetRoot = $"{targetRoot.ToUpper()}:\\";
        if (!Directory.Exists(targetRoot)) return false;

        try
        {
            using (HttpResponseMessage response = await _httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                response.EnsureSuccessStatusCode();
                long? totalBytes = response.Content.Headers.ContentLength;

                using (Stream networkStream = await response.Content.ReadAsStreamAsync())
                {
                    Stream trackingStream = totalBytes.HasValue && progressCallback != null
                        ? new ProgressTrackingStream(networkStream, totalBytes.Value, progressCallback)
                        : networkStream;

                    using (ZipArchive archive = new ZipArchive(trackingStream, ZipArchiveMode.Read))
                    {
                        foreach (ZipArchiveEntry entry in archive.Entries)
                        {
                            string completePath = Path.GetFullPath(Path.Combine(targetRoot, entry.FullName));
                            if (!completePath.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidDataException("Malicious directory path expansion blocked.");
                            }

                            if (string.IsNullOrEmpty(entry.Name))
                            {
                                Directory.CreateDirectory(completePath);
                            }
                            else
                            {
                                Directory.CreateDirectory(Path.GetDirectoryName(completePath));
                                entry.ExtractToFile(completePath, overwrite: true);
                            }
                        }
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[API INGESTION] Error handling data packet stream: {ex.Message}");
            return false;
        }
    }
}

public class ProgressTrackingStream : Stream
{
    private readonly Stream _baseStream;
    private readonly long _totalBytes;
    private readonly Action<double> _progressCallback;
    private long _totalBytesRead = 0;

    public ProgressTrackingStream(Stream baseStream, long totalBytes, Action<double> progressCallback)
    {
        _baseStream = baseStream;
        _totalBytes = totalBytes;
        _progressCallback = progressCallback;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int bytesRead = _baseStream.Read(buffer, offset, count);
        if (bytesRead > 0)
        {
            _totalBytesRead += bytesRead;
            _progressCallback?.Invoke((double)_totalBytesRead / _totalBytes * 100);
        }
        return bytesRead;
    }

    public override bool CanRead => _baseStream.CanRead;
    public override bool CanSeek => _baseStream.CanSeek;
    public override bool CanWrite => _baseStream.CanWrite;
    public override long Length => _baseStream.Length;
    public override long Position { get => _baseStream.Position; set => _baseStream.Position = value; }
    public override void Flush() => _baseStream.Flush();
    public override long Seek(long offset, SeekOrigin origin) => _baseStream.Seek(offset, origin);
    public override void SetLength(long value) => _baseStream.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => _baseStream.Write(buffer, offset, count);
}

public class MainExecutionFlow
{
    public static async Task Main(string[] args)
    {
        string storageRoot = @"C:\Users\User\Desktop\EXPERIMENTS\DISK\SandboxContainer.vdisk";
        
        VirtualStorageCoreApi diskApi = new VirtualStorageCoreApi(storageRoot);
        StorageIngestionApi ingestionApi = new StorageIngestionApi();

        if (args.Length > 0 && args[0] == "--probe")
        {
            if (diskApi.MountVolume("Z", 54321))
            {
                Console.WriteLine("PROBE: volume mounted.");
                string sentinel = Path.Combine(Path.GetTempPath(), "VirtualStorageProbe.unmount");
                DateTime deadline = DateTime.UtcNow.AddMinutes(10);
                while (!File.Exists(sentinel) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(500);
                }
                try { File.Delete(sentinel); } catch { }
                diskApi.UnmountVolume();
                Console.WriteLine("PROBE: unmounted.");
            }
            else
            {
                Console.WriteLine("PROBE: mount failed.");
            }
            return;
        }

        if (args.Length > 0 && args[0] == "--serve")
        {
            await diskApi.ServeOnlyAsync(54321);
            return;
        }

        if (args.Length > 1 && args[0] == "--export")
        {
            diskApi.ExportToZip(args[1]);
            return;
        }

        string serveDir = Path.Combine(Path.GetTempPath(), "opencode", "diskdemo", "serve");
        string zipPath = Path.Combine(serveDir, "CounterStrike.zip");
        BuildDemoZip(zipPath);

        string gameRelativePath = @"CounterStrike\hl2.exe";

        using (LocalFileServer fileServer = new LocalFileServer(serveDir, VirtualStorageCoreApi.FindFreeHttpPort(54322)))
        {
            fileServer.Start();
            string gameUrl = $"{fileServer.Url}CounterStrike.zip";

            if (diskApi.MountVolume("Z", 54321))
            {
                Console.WriteLine($"API: Virtual volume served at {diskApi.ActiveRoot}");

                if (!File.Exists(Path.Combine(diskApi.ActiveRoot, gameRelativePath)))
                {
                    Console.WriteLine($"API: Streaming distribution archive from {gameUrl}");
                    bool ok = await ingestionApi.StreamAndInstallZipAsync(gameUrl, diskApi.ActiveRoot, (progress) => {
                        Console.Write($"\rDownloading Game Assets directly into capsule: {progress:F2}%");
                    });
                    Console.WriteLine();
                    Console.WriteLine(ok ? "API: Ingestion complete." : "API: Ingestion failed.");
                }

                try
                {
                    int gameExitCode = diskApi.ExecuteFileGuarded(gameRelativePath);
                    Console.WriteLine($"\nGame process exited with token code: {gameExitCode}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"\n[WATCHDOG] Guarded execution aborted: {ex.Message}");
                }

                string unmountSentinel = Path.Combine(Path.GetTempPath(), "VirtualStorage.unmount");
                Console.WriteLine($"API: Volume remains served at {diskApi.ActiveRoot}. To unmount, create sentinel:");
                Console.WriteLine($"     {unmountSentinel}");

                DateTime deadline = DateTime.UtcNow.AddHours(1);
                while (!File.Exists(unmountSentinel) && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(1000);
                }
                try { File.Delete(unmountSentinel); } catch { }

                diskApi.UnmountVolume();
                Console.WriteLine("API: Storage mapping disconnected safely.");
            }
        }
    }

    private static void BuildDemoZip(string zipPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(zipPath));
        if (File.Exists(zipPath)) File.Delete(zipPath);
        string sourceExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "where.exe");

        using (System.IO.Compression.ZipArchive archive = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
        {
            AddFileToArchive(archive, sourceExe, "CounterStrike/hl2.exe");
            AddTextToArchive(archive, "CounterStrike/README.txt", "Demo payload hosted via local WebDAV ingestion pipeline.");
            AddTextToArchive(archive, "CounterStrike/bin/version.txt", "Demo payload v1.0");
            AddTextToArchive(archive, "CounterStrike/config/settings.ini", "[game]\nsandbox=true\n");
        }
    }

    private static void AddFileToArchive(System.IO.Compression.ZipArchive archive, string sourcePath, string entryName)
    {
        System.IO.Compression.ZipArchiveEntry entry = archive.CreateEntry(entryName);
        using (Stream src = File.OpenRead(sourcePath))
        using (Stream dst = entry.Open())
        {
            src.CopyTo(dst);
        }
    }

    private static void AddTextToArchive(System.IO.Compression.ZipArchive archive, string entryName, string content)
    {
        System.IO.Compression.ZipArchiveEntry entry = archive.CreateEntry(entryName);
        using (Stream dst = entry.Open())
        using (StreamWriter writer = new StreamWriter(dst))
        {
            writer.Write(content);
        }
    }
}
