#if PIE_UNITY_SPLIT_SOURCES
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Pie
{
    public static class PieUnityInstanceRegistry
    {
        private static readonly object FileSyncRoot = new object();
        private static readonly ConcurrentDictionary<string, long> ActiveRegistrationEpochs =
            new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private static long _registrationEpoch;
        private static int _heartbeatWriteInFlight;
        private const int IoRetryCount = 5;
        private const int IoRetryDelayMs = 25;

        public static void Register(string instanceId, string projectPath, string projectName, string mode, int port, string token, string productName = "", string applicationIdentifier = "")
        {
            try
            {
                var epoch = Interlocked.Increment(ref _registrationEpoch);
                if (!string.IsNullOrWhiteSpace(instanceId))
                    ActiveRegistrationEpochs[instanceId] = epoch;
                var instance = BuildInstanceRecord(instanceId, projectPath, projectName, mode, port, token, productName, applicationIdentifier);
                var json = JsonUtility.ToJson(instance, true);
                lock (FileSyncRoot)
                {
                    WriteInstanceFile(instance, json);
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Warning($"[PieUnityInstanceRegistry] Register failed: {ex.Message}");
            }
        }

        public static void RegisterHeartbeatAsync(string instanceId, string projectPath, string projectName, string mode, int port, string token, string productName = "", string applicationIdentifier = "")
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                return;
            if (!ActiveRegistrationEpochs.TryGetValue(instanceId, out var epoch))
            {
                epoch = Interlocked.Increment(ref _registrationEpoch);
                ActiveRegistrationEpochs[instanceId] = epoch;
            }
            if (Interlocked.CompareExchange(ref _heartbeatWriteInFlight, 1, 0) != 0)
                return;

            PieUnityInstance instance;
            string json;
            try
            {
                instance = BuildInstanceRecord(instanceId, projectPath, projectName, mode, port, token, productName, applicationIdentifier);
                json = JsonUtility.ToJson(instance, true);
            }
            catch
            {
                Interlocked.Exchange(ref _heartbeatWriteInFlight, 0);
                return;
            }

            _ = Task.Run(() =>
            {
                try
                {
                    lock (FileSyncRoot)
                    {
                        if (!ActiveRegistrationEpochs.TryGetValue(instanceId, out var currentEpoch) || currentEpoch != epoch)
                            return;
                        WriteInstanceFile(instance, json);
                    }
                }
                catch (Exception ex)
                {
                    PieDiagnostics.Verbose($"[PieUnityInstanceRegistry] Heartbeat register failed: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _heartbeatWriteInFlight, 0);
                }
            });
        }

        private static PieUnityInstance BuildInstanceRecord(string instanceId, string projectPath, string projectName, string mode, int port, string token, string productName, string applicationIdentifier)
        {
            var pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new PieUnityInstance
            {
                instanceId = instanceId,
                projectPath = projectPath,
                projectName = projectName,
                displayName = string.IsNullOrWhiteSpace(productName) ? projectName : productName,
                productName = productName,
                applicationIdentifier = applicationIdentifier,
                mode = mode,
                port = port,
                token = token,
                pid = pid,
                lastSeenUnix = now,
                version = PieUnityCapabilitiesConstants.Version,
                packageVersion = PieUnityCapabilitiesConstants.Version,
            };
        }

        public static void Unregister(string instanceId)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(instanceId))
                    ActiveRegistrationEpochs.TryRemove(instanceId, out _);
                lock (FileSyncRoot)
                {
                    TryDeleteInstanceFile(instanceId);
                }
            }
            catch (Exception ex)
            {
                PieDiagnostics.Verbose($"[PieUnityInstanceRegistry] Unregister cleanup skipped: {ex.Message}");
            }
        }

        public static PieUnityInstance[] ReadAll()
        {
            try
            {
                lock (FileSyncRoot)
                {
                    return SelectDiscoverableOwners(ReadAllInternal()).ToArray();
                }
            }
            catch
            {
                return new PieUnityInstance[0];
            }
        }

        public static PieUnityInstance[] ReadAllActive()
        {
            try
            {
                lock (FileSyncRoot)
                {
                    return ReadAllInternal().ToArray();
                }
            }
            catch
            {
                return new PieUnityInstance[0];
            }
        }

        public static PieUnityDiscoverableSnapshot GetCurrentProcessSnapshot(string projectPath)
        {
            try
            {
                lock (FileSyncRoot)
                {
                    var pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                    var normalizedProjectPath = NormalizeProjectPath(projectPath);
                    var active = ReadAllInternal();
                    var local = active.FindAll(item =>
                        item != null
                        && item.pid == pid
                        && (string.IsNullOrWhiteSpace(normalizedProjectPath) || string.Equals(NormalizeProjectPath(item.projectPath), normalizedProjectPath, StringComparison.OrdinalIgnoreCase)));

                    var owner = SelectOwner(local);
                    var runtimeActive = local.Exists(item => string.Equals(item.mode, "runtime", StringComparison.OrdinalIgnoreCase));
                    var editorActive = local.Exists(item => string.Equals(item.mode, "editor", StringComparison.OrdinalIgnoreCase));
                    return new PieUnityDiscoverableSnapshot
                    {
                        discoverableOwner = owner,
                        runtimeActive = runtimeActive,
                        editorActive = editorActive,
                        editorSuppressedByRuntime = runtimeActive && editorActive && owner != null && string.Equals(owner.mode, "runtime", StringComparison.OrdinalIgnoreCase),
                    };
                }
            }
            catch
            {
                return new PieUnityDiscoverableSnapshot();
            }
        }

        private static List<PieUnityInstance> ReadAllInternal()
        {
            var directoryPath = PieUnityCapabilitiesConstants.InstancesDirectory;
            if (!Directory.Exists(directoryPath))
                return new List<PieUnityInstance>();

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var next = new List<PieUnityInstance>();
            var filePaths = Directory.GetFiles(directoryPath, "*.json");
            for (var i = 0; i < filePaths.Length; i++)
            {
                var item = TryReadInstanceFile(filePaths[i]);
                if (!IsValidIdentity(item))
                {
                    TryDeleteStaleFile(filePaths[i]);
                    continue;
                }

                if (IsExpired(item, now))
                {
                    TryDeleteStaleFile(filePaths[i]);
                    continue;
                }
                next.Add(item);
            }

            return next;
        }

        private static List<PieUnityInstance> SelectDiscoverableOwners(List<PieUnityInstance> active)
        {
            var next = new List<PieUnityInstance>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < active.Count; i++)
            {
                var item = active[i];
                var key = NormalizeProjectPath(item != null ? item.projectPath : "");
                if (string.IsNullOrWhiteSpace(key))
                    key = item != null ? (item.instanceId ?? "") : "";
                if (!seen.Add(key))
                    continue;

                var matches = active.FindAll(candidate =>
                    string.Equals(NormalizeProjectPath(candidate != null ? candidate.projectPath : ""), key, StringComparison.OrdinalIgnoreCase));
                var owner = SelectOwner(matches);
                if (owner != null)
                    next.Add(owner);
            }

            return next;
        }

        private static PieUnityInstance SelectOwner(List<PieUnityInstance> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return null;

            PieUnityInstance best = null;
            for (var i = 0; i < candidates.Count; i++)
            {
                var item = candidates[i];
                if (item == null)
                    continue;
                if (best == null)
                {
                    best = item;
                    continue;
                }

                var itemIsRuntime = string.Equals(item.mode, "runtime", StringComparison.OrdinalIgnoreCase);
                var bestIsRuntime = string.Equals(best.mode, "runtime", StringComparison.OrdinalIgnoreCase);
                if (itemIsRuntime != bestIsRuntime)
                {
                    if (itemIsRuntime)
                        best = item;
                    continue;
                }

                if (item.lastSeenUnix > best.lastSeenUnix)
                {
                    best = item;
                    continue;
                }

                if (item.lastSeenUnix == best.lastSeenUnix
                    && string.Compare(item.instanceId ?? "", best.instanceId ?? "", StringComparison.OrdinalIgnoreCase) < 0)
                    best = item;
            }

            return best;
        }

        private static string NormalizeProjectPath(string projectPath)
        {
            return (projectPath ?? "").Replace("\\", "/").Trim();
        }

        private const uint PosixDirMode0700 = 0x1C0; // 0700
        private const uint PosixFileMode0600 = 0x180; // 0600
        private const int PosixEexist = 17;

        private const uint WinTokenQuery = 0x0008;
        private const int WinTokenUserClass = 1;
        private const uint WinSddlRevision1 = 1;
        private const int WinSeFileObject = 1;
        private const uint WinDaclSecurityInformation = 0x00000004;
        private const uint WinProtectedDaclSecurityInformation = 0x80000000;

        [DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
        private static extern int PosixChmod(byte[] pathname, uint mode);

        [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
        private static extern int PosixMkdir(byte[] pathname, uint mode);

        [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
        private static extern int PosixRename(byte[] oldpath, byte[] newpath);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(
            IntPtr tokenHandle,
            int tokenInformationClass,
            IntPtr tokenInformation,
            uint tokenInformationLength,
            out uint returnLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr stringSid);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string stringSecurityDescriptor,
            uint stringSDRevision,
            out IntPtr securityDescriptor,
            IntPtr securityDescriptorSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetSecurityDescriptorDacl(
            IntPtr pSecurityDescriptor,
            out bool bDaclPresent,
            out IntPtr pDacl,
            out bool bDaclDefaulted);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint SetNamedSecurityInfoW(
            string pObjectName,
            int objectType,
            uint securityInfo,
            IntPtr psidOwner,
            IntPtr psidGroup,
            IntPtr pDacl,
            IntPtr pSacl);

        private static bool IsPosixPlatform()
        {
            return RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                || RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        }

        private static byte[] ToNullTerminatedUtf8(string value)
        {
            var byteCount = Encoding.UTF8.GetByteCount(value);
            var buffer = new byte[byteCount + 1];
            Encoding.UTF8.GetBytes(value, 0, value.Length, buffer, 0);
            buffer[byteCount] = 0;
            return buffer;
        }

        private static void AssertNotReparsePoint(string path, string kind)
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Refusing to use symlink/reparse point {kind} for Unity RPC credentials: {path}");
            }
        }

        private static string GetCurrentWindowsUserSid()
        {
            IntPtr tokenHandle = IntPtr.Zero;
            IntPtr tokenInfoBuffer = IntPtr.Zero;
            IntPtr stringSidPtr = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), WinTokenQuery, out tokenHandle))
                    throw new IOException($"OpenProcessToken failed with Win32 error {Marshal.GetLastWin32Error()}.");

                uint needed = 0;
                GetTokenInformation(tokenHandle, WinTokenUserClass, IntPtr.Zero, 0, out needed);
                if (needed == 0)
                    throw new IOException($"GetTokenInformation size query failed with Win32 error {Marshal.GetLastWin32Error()}.");

                tokenInfoBuffer = Marshal.AllocHGlobal((int)needed);
                if (!GetTokenInformation(tokenHandle, WinTokenUserClass, tokenInfoBuffer, needed, out _))
                    throw new IOException($"GetTokenInformation failed with Win32 error {Marshal.GetLastWin32Error()}.");

                // TOKEN_USER starts with SID_AND_ATTRIBUTES { IntPtr Sid; uint Attributes; }
                var userSidPtr = Marshal.ReadIntPtr(tokenInfoBuffer);
                if (userSidPtr == IntPtr.Zero)
                    throw new IOException("Resolved Windows user SID pointer was null.");

                if (!ConvertSidToStringSidW(userSidPtr, out stringSidPtr) || stringSidPtr == IntPtr.Zero)
                    throw new IOException($"ConvertSidToStringSidW failed with Win32 error {Marshal.GetLastWin32Error()}.");

                var sid = Marshal.PtrToStringUni(stringSidPtr);
                if (string.IsNullOrWhiteSpace(sid))
                    throw new IOException("Resolved Windows user SID string was empty.");
                return sid;
            }
            finally
            {
                if (stringSidPtr != IntPtr.Zero) LocalFree(stringSidPtr);
                if (tokenInfoBuffer != IntPtr.Zero) Marshal.FreeHGlobal(tokenInfoBuffer);
                if (tokenHandle != IntPtr.Zero) CloseHandle(tokenHandle);
            }
        }

        private static void ApplyWindowsPrivateAcl(string path, bool isDirectory)
        {
            var userSid = GetCurrentWindowsUserSid();
            var sddl = isDirectory
                ? $"D:P(A;OICI;FA;;;{userSid})"
                : $"D:P(A;;FA;;;{userSid})";

            IntPtr sdPtr = IntPtr.Zero;
            try
            {
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, WinSddlRevision1, out sdPtr, IntPtr.Zero) || sdPtr == IntPtr.Zero)
                    throw new IOException($"ConvertStringSecurityDescriptorToSecurityDescriptorW failed with Win32 error {Marshal.GetLastWin32Error()}.");

                if (!GetSecurityDescriptorDacl(sdPtr, out var daclPresent, out var daclPtr, out _) || !daclPresent || daclPtr == IntPtr.Zero)
                    throw new IOException($"GetSecurityDescriptorDacl failed with Win32 error {Marshal.GetLastWin32Error()}.");

                var status = SetNamedSecurityInfoW(
                    path,
                    WinSeFileObject,
                    WinDaclSecurityInformation | WinProtectedDaclSecurityInformation,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    daclPtr,
                    IntPtr.Zero);
                if (status != 0)
                    throw new IOException($"SetNamedSecurityInfoW failed with Win32 error {status} for {path}.");
            }
            finally
            {
                if (sdPtr != IntPtr.Zero) LocalFree(sdPtr);
            }
        }

        private static void EnsurePrivateDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
                throw new InvalidOperationException("Instances directory path is empty.");

            var parentDir = Path.GetDirectoryName(directoryPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && !Directory.Exists(parentDir))
                Directory.CreateDirectory(parentDir);

            AssertNotReparsePoint(directoryPath, "directory");

            if (IsPosixPlatform())
            {
                var utf8Path = ToNullTerminatedUtf8(directoryPath);
                if (!Directory.Exists(directoryPath))
                {
                    if (PosixMkdir(utf8Path, PosixDirMode0700) != 0)
                    {
                        var errno = Marshal.GetLastWin32Error();
                        if (errno != PosixEexist && !Directory.Exists(directoryPath))
                            throw new IOException($"Failed to create private instances directory ({directoryPath}), errno={errno}.");
                    }
                }
                AssertNotReparsePoint(directoryPath, "directory");
                if (PosixChmod(utf8Path, PosixDirMode0700) != 0)
                    throw new IOException($"Failed to enforce 0700 permissions on instances directory ({directoryPath}), errno={Marshal.GetLastWin32Error()}.");
                return;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Directory.CreateDirectory(directoryPath);
                AssertNotReparsePoint(directoryPath, "directory");
                ApplyWindowsPrivateAcl(directoryPath, isDirectory: true);
                return;
            }

            throw new PlatformNotSupportedException("Cannot enforce user-private permissions for Unity RPC instance directory on this platform.");
        }

        private static void EnforcePrivateFilePermissions(string filePath)
        {
            AssertNotReparsePoint(filePath, "file");

            if (IsPosixPlatform())
            {
                var utf8Path = ToNullTerminatedUtf8(filePath);
                if (PosixChmod(utf8Path, PosixFileMode0600) != 0)
                    throw new IOException($"Failed to enforce 0600 permissions on instance file ({filePath}), errno={Marshal.GetLastWin32Error()}.");
                return;
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                ApplyWindowsPrivateAcl(filePath, isDirectory: false);
                return;
            }

            throw new PlatformNotSupportedException("Cannot enforce user-private permissions for Unity RPC instance file on this platform.");
        }

        private static bool IsOnMainThread()
        {
            var mainId = PieDevRpcDispatcher.MainThreadId;
            return mainId > 0 && Thread.CurrentThread.ManagedThreadId == mainId;
        }

        private static bool WaitForRetryIfAllowed(int attempt)
        {
            if (attempt + 1 >= IoRetryCount)
                return false;
            if (IsOnMainThread())
                return false;
            Thread.Sleep(IoRetryDelayMs * (attempt + 1));
            return true;
        }

        private static void WriteInstanceFile(PieUnityInstance instance, string preSerializedJson = null)
        {
            if (!IsValidIdentity(instance))
                throw new InvalidOperationException("Cannot register a Unity instance without a valid identity.");

            EnsurePrivateDirectory(PieUnityCapabilitiesConstants.InstancesDirectory);
            var targetPath = BuildInstanceFilePath(instance);
            AssertNotReparsePoint(targetPath, "file");
            var json = preSerializedJson ?? JsonUtility.ToJson(instance, true);
            var tempPath = targetPath + "." + System.Diagnostics.Process.GetCurrentProcess().Id + "." + Guid.NewGuid().ToString("N") + ".tmp";

            Exception lastError = null;
            for (var attempt = 0; attempt < IoRetryCount; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        // Lock down permissions BEFORE writing the bearer token payload.
                        EnforcePrivateFilePermissions(tempPath);
                        using (var writer = new StreamWriter(stream, new UTF8Encoding(true)))
                        {
                            writer.Write(json);
                            writer.Flush();
                            stream.Flush(true);
                        }
                    }

                    AssertNotReparsePoint(targetPath, "file");
                    if (IsPosixPlatform())
                    {
                        if (PosixRename(ToNullTerminatedUtf8(tempPath), ToNullTerminatedUtf8(targetPath)) != 0)
                            throw new IOException($"POSIX atomic rename failed for {targetPath}, errno={Marshal.GetLastWin32Error()}.");
                    }
                    else if (File.Exists(targetPath))
                    {
                        File.Replace(tempPath, targetPath, null, true);
                    }
                    else
                    {
                        File.Move(tempPath, targetPath);
                    }

                    try
                    {
                        EnforcePrivateFilePermissions(targetPath);
                    }
                    catch
                    {
                        // Fail closed: never leave an instance bearer token file with unverified permissions.
                        try
                        {
                            if (File.Exists(targetPath))
                                File.Delete(targetPath);
                        }
                        catch
                        {
                            // Best-effort cleanup on fail-closed path.
                        }
                        throw;
                    }

                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                    return;
                }
                catch (PlatformNotSupportedException)
                {
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Ignore temp cleanup failures.
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try
                    {
                        if (File.Exists(tempPath))
                            File.Delete(tempPath);
                    }
                    catch
                    {
                        // Ignore temp cleanup failures.
                    }

                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
            }

            throw lastError ?? new IOException("Failed to write Unity instance registry.");
        }

        private static PieUnityInstance TryReadInstanceFile(string filePath)
        {
            for (var attempt = 0; attempt < IoRetryCount; attempt++)
            {
                try
                {
                    using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                    {
                        var json = reader.ReadToEnd();
                        if (string.IsNullOrWhiteSpace(json))
                            return null;
                        return JsonUtility.FromJson<PieUnityInstance>(json);
                    }
                }
                catch (IOException)
                {
                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
                catch
                {
                    return null;
                }
            }

            return null;
        }

        private static string BuildInstanceFilePath(PieUnityInstance instance)
        {
            var instanceId = instance != null ? (instance.instanceId ?? "") : "";
            var pid = instance != null ? instance.pid : 0;
            var port = instance != null ? instance.port : 0;
            return Path.Combine(PieUnityCapabilitiesConstants.InstancesDirectory, instanceId + "_" + pid + "_" + port + ".json");
        }

        private static bool IsExpired(PieUnityInstance item, long now)
        {
            if (item == null)
                return true;

            if (now - item.lastSeenUnix > PieUnityCapabilitiesConstants.RegistryTtlSeconds)
                return true;

            if (!IsProcessAlive(item.pid))
                return true;

            return false;
        }

        private static bool IsValidIdentity(PieUnityInstance item)
        {
            if (item == null)
                return false;
            if (string.IsNullOrWhiteSpace(item.instanceId))
                return false;
            if (string.IsNullOrWhiteSpace(item.projectPath))
                return false;
            if (string.IsNullOrWhiteSpace(item.mode))
                return false;
            if (item.port <= 0)
                return false;
            if (item.pid <= 0)
                return false;
            if (item.lastSeenUnix <= 0)
                return false;
            return true;
        }

        private static void TryDeleteInstanceFile(string instanceId)
        {
            if (string.IsNullOrWhiteSpace(instanceId))
                return;
            if (!Directory.Exists(PieUnityCapabilitiesConstants.InstancesDirectory))
                return;
            var pattern = instanceId + "_" + System.Diagnostics.Process.GetCurrentProcess().Id + "_*.json";
            var filePaths = Directory.GetFiles(PieUnityCapabilitiesConstants.InstancesDirectory, pattern);
            for (var i = 0; i < filePaths.Length; i++)
                TryDeleteStaleFile(filePaths[i]);
        }

        private static void TryDeleteStaleFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return;

            for (var attempt = 0; attempt < IoRetryCount; attempt++)
            {
                try
                {
                    if (File.Exists(filePath))
                        File.Delete(filePath);
                    return;
                }
                catch (IOException)
                {
                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
                catch (UnauthorizedAccessException)
                {
                    if (!WaitForRetryIfAllowed(attempt))
                        break;
                }
                catch
                {
                    return;
                }
            }
        }

        private static bool IsProcessAlive(int pid)
        {
#if ENABLE_IL2CPP && !UNITY_EDITOR
            // IL2CPP's GetExitCodeProcess can trap in native code (not a catchable
            // exception). IsExpired already checks the registry heartbeat lease.
            return pid > 0;
#else
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(pid))
                    return process != null && !process.HasExited;
            }
            catch
            {
                return false;
            }
#endif
        }
    }
}

#endif
