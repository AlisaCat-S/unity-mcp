using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.Server
{
    internal enum LocalRuntimePrepStage
    {
        PreparingEnvironment,
        CheckingLocalCache,
        DownloadingPackages,
        InstallingPackages
    }

    /// <summary>
    /// Maintains a persistent per-version Python virtual environment for the local MCP HTTP server.
    /// Once prepared for a pinned server source (PyPI pin or release wheel URL), subsequent server
    /// launches execute the installed entrypoint directly with zero uvx resolution or network checks.
    /// </summary>
    internal static class LocalServerRuntime
    {
        private const int ManifestSchemaVersion = 1;
        private const string ReadyFileName = ".ready";
        internal const int MaxRetainedRuntimes = 6;

        private static readonly ConcurrentDictionary<string, Task<string>> InFlightPrep =
            new ConcurrentDictionary<string, Task<string>>(StringComparer.Ordinal);

        internal static string RuntimeRootOverrideForTests;

        internal static string GetRuntimeRootDirectory()
        {
            if (!string.IsNullOrEmpty(RuntimeRootOverrideForTests))
            {
                return RuntimeRootOverrideForTests;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                return Path.Combine(localAppData, "UnityMCP", "ServerRuntime");
            }

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                return Path.Combine(home, ".unity-mcp", "server-runtime");
            }

            return Path.Combine(Path.GetTempPath(), "UnityMCP", "ServerRuntime");
        }

        /// <summary>
        /// Returns true only for immutable, version-pinned package sources (exact PyPI pin
        /// or versioned wheel URL). Local dev paths, floating prerelease ranges, and unpinned
        /// git URLs stay on uvx so fresh updates are never masked by a cached venv.
        /// </summary>
        internal static bool IsCacheablePackageSource(string packageSource)
        {
            if (string.IsNullOrWhiteSpace(packageSource))
            {
                return false;
            }

            string trimmed = packageSource.Trim();

            // Local filesystem paths or file:// URLs should not be frozen in a persistent venv.
            if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                {
                    return false;
                }

                return uri.AbsolutePath.EndsWith(".whl", StringComparison.OrdinalIgnoreCase);
            }

            if (trimmed.StartsWith("git+", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Exact PyPI version pin: e.g. "mcpforunityserver==10.4.0"
            int eqIndex = trimmed.IndexOf("==", StringComparison.Ordinal);
            if (eqIndex > 0 && eqIndex + 2 < trimmed.Length)
            {
                string versionPart = trimmed.Substring(eqIndex + 2).Trim();
                return !string.IsNullOrEmpty(versionPart) && versionPart.IndexOf('*') < 0;
            }

            return false;
        }

        internal static string ComputeSourceKey(string packageSource)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes((packageSource ?? string.Empty).Trim()));
            var sb = new StringBuilder(16);
            for (int i = 0; i < 8; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }
            return "rt_" + sb.ToString();
        }

        internal static string GetRuntimeDirectory(string packageSource)
        {
            return Path.Combine(GetRuntimeRootDirectory(), ComputeSourceKey(packageSource));
        }

        internal static string GetVenvDirectory(string runtimeDir)
        {
            return Path.Combine(runtimeDir, "venv");
        }

        internal static string GetVenvPythonPath(string runtimeDir)
        {
            string venvDir = GetVenvDirectory(runtimeDir);
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Path.Combine(venvDir, "Scripts", "python.exe")
                : Path.Combine(venvDir, "bin", "python");
        }

        internal static string GetVenvEntrypointPath(string runtimeDir)
        {
            string venvDir = GetVenvDirectory(runtimeDir);
            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Path.Combine(venvDir, "Scripts", "mcp-for-unity.exe")
                : Path.Combine(venvDir, "bin", "mcp-for-unity");
        }

        /// <summary>
        /// Fast, synchronous filesystem check (&lt;1 ms). Returns true if a verified persistent
        /// runtime for <paramref name="packageSource"/> is already installed and ready to run.
        /// </summary>
        internal static bool TryGetReadyExecutable(string packageSource, out string executablePath)
        {
            executablePath = null;
            if (!IsCacheablePackageSource(packageSource))
            {
                return false;
            }

            try
            {
                string runtimeDir = GetRuntimeDirectory(packageSource);
                string readyFile = Path.Combine(runtimeDir, ReadyFileName);
                if (!File.Exists(readyFile))
                {
                    return false;
                }

                string entrypoint = GetVenvEntrypointPath(runtimeDir);
                string python = GetVenvPythonPath(runtimeDir);
                if (!File.Exists(entrypoint) || !File.Exists(python))
                {
                    return false;
                }

                var manifest = JObject.Parse(File.ReadAllText(readyFile));
                int schema = manifest.Value<int?>("schema") ?? 0;
                string recordedSource = manifest.Value<string>("source");
                if (schema != ManifestSchemaVersion
                    || !string.Equals(recordedSource, packageSource.Trim(), StringComparison.Ordinal))
                {
                    return false;
                }

                // Touch ready file timestamp best-effort for LRU cleanup ordering.
                try { File.SetLastWriteTimeUtc(readyFile, DateTime.UtcNow); } catch { }

                executablePath = entrypoint;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Ensures a persistent runtime exists for <paramref name="packageSource"/>, installing
        /// it off the main thread via uv if needed. Returns the installed mcp-for-unity executable
        /// path on success, or null if preparation failed (callers should fall back to uvx).
        /// </summary>
        internal static Task<string> EnsureReadyAsync(
            string uvPath,
            string packageSource,
            string extraPathPrepend,
            string logFilePath,
            Action<LocalRuntimePrepStage> onStageChanged = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(uvPath) || !IsCacheablePackageSource(packageSource))
            {
                return Task.FromResult<string>(null);
            }

            if (TryGetReadyExecutable(packageSource, out string existingExe))
            {
                return Task.FromResult(existingExe);
            }

            string normalizedSource = packageSource.Trim();
            string key = ComputeSourceKey(normalizedSource);

            var task = InFlightPrep.GetOrAdd(
                key,
                k => Task.Run(() =>
                {
                    try
                    {
                        return PrepareRuntimeCore(
                            uvPath,
                            normalizedSource,
                            extraPathPrepend,
                            logFilePath,
                            onStageChanged,
                            cancellationToken);
                    }
                    finally
                    {
                        InFlightPrep.TryRemove(k, out _);
                    }
                }));

            return task;
        }

        private static string PrepareRuntimeCore(
            string uvPath,
            string packageSource,
            string extraPathPrepend,
            string logFilePath,
            Action<LocalRuntimePrepStage> onStageChanged,
            CancellationToken cancellationToken)
        {
            string runtimeDir = GetRuntimeDirectory(packageSource);
            string venvDir = GetVenvDirectory(runtimeDir);
            string readyFile = Path.Combine(runtimeDir, ReadyFileName);

            try
            {
                Directory.CreateDirectory(runtimeDir);

                // Remove stale ready marker before rebuilding.
                if (File.Exists(readyFile))
                {
                    try { File.Delete(readyFile); } catch { }
                }

                // Step 1: Create/refresh virtual environment with uv.
                onStageChanged?.Invoke(LocalRuntimePrepStage.PreparingEnvironment);
                AppendLog(logFilePath, $"[MCP Runtime] Preparing environment for {packageSource}");

                string venvArgs = $"venv --clear --no-project --python \">=3.10\" \"{venvDir}\"";
                if (!RunUvStep(uvPath, venvArgs, extraPathPrepend, logFilePath, null, 180000, cancellationToken))
                {
                    AppendLog(logFilePath, "[MCP Runtime] Failed to create virtual environment; falling back to uvx.");
                    return null;
                }

                string venvPython = GetVenvPythonPath(runtimeDir);
                if (!File.Exists(venvPython))
                {
                    AppendLog(logFilePath, "[MCP Runtime] Virtual environment python not found; falling back to uvx.");
                    return null;
                }

                // Step 2a: Try offline install first (instant when wheels are already in uv cache).
                // --compile-bytecode precompiles .pyc files once so every subsequent server launch is fast.
                onStageChanged?.Invoke(LocalRuntimePrepStage.CheckingLocalCache);
                string offlineInstallArgs = $"pip install --offline --compile-bytecode --python \"{venvPython}\" \"{packageSource}\"";
                bool installed = RunUvStep(
                    uvPath,
                    offlineInstallArgs,
                    extraPathPrepend,
                    logFilePath,
                    line => ReportInstallStage(line, offline: true, onStageChanged),
                    120000,
                    cancellationToken);

                // Step 2b: Fall back to online install (downloads once into uv cache + installs into venv).
                if (!installed && !cancellationToken.IsCancellationRequested)
                {
                    onStageChanged?.Invoke(LocalRuntimePrepStage.DownloadingPackages);
                    AppendLog(logFilePath, "[MCP Runtime] Local cache miss; installing server packages...");
                    string onlineInstallArgs = $"pip install --compile-bytecode --python \"{venvPython}\" \"{packageSource}\"";
                    installed = RunUvStep(
                        uvPath,
                        onlineInstallArgs,
                        extraPathPrepend,
                        logFilePath,
                        line => ReportInstallStage(line, offline: false, onStageChanged),
                        300000,
                        cancellationToken);
                }

                if (!installed || cancellationToken.IsCancellationRequested)
                {
                    AppendLog(logFilePath, "[MCP Runtime] Package installation did not succeed; falling back to uvx.");
                    return null;
                }

                string entrypoint = GetVenvEntrypointPath(runtimeDir);
                if (!File.Exists(entrypoint))
                {
                    AppendLog(logFilePath, $"[MCP Runtime] Entrypoint not found at {entrypoint}; falling back to uvx.");
                    return null;
                }

                // Step 3: Atomically mark runtime as ready.
                var manifest = new JObject
                {
                    ["schema"] = ManifestSchemaVersion,
                    ["source"] = packageSource,
                    ["createdUtc"] = DateTime.UtcNow.ToString("O")
                };
                string tmpReady = readyFile + ".tmp";
                File.WriteAllText(tmpReady, manifest.ToString(Newtonsoft.Json.Formatting.Indented), Encoding.UTF8);
                if (File.Exists(readyFile))
                {
                    File.Replace(tmpReady, readyFile, null);
                }
                else
                {
                    File.Move(tmpReady, readyFile);
                }

                AppendLog(logFilePath, "[MCP Runtime] Persistent runtime ready.");
                PruneOldRuntimes(runtimeDir);
                return entrypoint;
            }
            catch (Exception ex)
            {
                AppendLog(logFilePath, $"[MCP Runtime] Setup error: {ex.Message}");
                return null;
            }
        }

        internal static void ReportInstallStage(string line, bool offline, Action<LocalRuntimePrepStage> onStageChanged)
        {
            if (onStageChanged == null || string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            if (offline)
            {
                // Offline installs never hit the network: once uv resolves packages from the
                // local cache, it proceeds directly to installing and compiling bytecode.
                if (line.IndexOf("Resolved", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Installing", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Prepared", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Building", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Installed", StringComparison.OrdinalIgnoreCase) >= 0
                    || line.IndexOf("Bytecode", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    onStageChanged(LocalRuntimePrepStage.InstallingPackages);
                }
                return;
            }

            if (line.IndexOf("Downloading", StringComparison.OrdinalIgnoreCase) >= 0
                || line.IndexOf("Resolved", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                onStageChanged(LocalRuntimePrepStage.DownloadingPackages);
            }
            else if (line.IndexOf("Installing", StringComparison.OrdinalIgnoreCase) >= 0
                     || line.IndexOf("Prepared", StringComparison.OrdinalIgnoreCase) >= 0
                     || line.IndexOf("Building", StringComparison.OrdinalIgnoreCase) >= 0
                     || line.IndexOf("Installed", StringComparison.OrdinalIgnoreCase) >= 0
                     || line.IndexOf("Bytecode", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                onStageChanged(LocalRuntimePrepStage.InstallingPackages);
            }
        }

        internal static string ResolveExecutablePath(string executable, string extraPathPrepend)
        {
            if (string.IsNullOrWhiteSpace(executable))
            {
                return executable;
            }

            string trimmed = executable.Trim();
            if (trimmed.IndexOf('/') >= 0 || trimmed.IndexOf('\\') >= 0)
            {
                return trimmed;
            }

            bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            string[] names = isWindows && !trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && !trimmed.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                && !trimmed.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                && !trimmed.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                ? new[] { trimmed + ".exe", trimmed + ".cmd", trimmed + ".bat", trimmed }
                : new[] { trimmed };

            var searchDirs = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(extraPathPrepend))
            {
                searchDirs.AddRange(extraPathPrepend.Split(Path.PathSeparator));
            }

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                searchDirs.Add(Path.Combine(home, ".local", "bin"));
                searchDirs.Add(Path.Combine(home, ".cargo", "bin"));
            }

            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrEmpty(pathEnv))
            {
                searchDirs.AddRange(pathEnv.Split(Path.PathSeparator));
            }

            foreach (string rawDir in searchDirs)
            {
                if (string.IsNullOrWhiteSpace(rawDir))
                {
                    continue;
                }

                string dir = rawDir.Trim();
                foreach (string name in names)
                {
                    try
                    {
                        string candidate = Path.Combine(dir, name);
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch { }
                }
            }

            return trimmed;
        }

        private static bool RunUvStep(
            string uvPath,
            string arguments,
            string extraPathPrepend,
            string logFilePath,
            Action<string> onOutputLine,
            int timeoutMs,
            CancellationToken cancellationToken)
        {
            try
            {
                string resolvedUv = ResolveExecutablePath(uvPath, extraPathPrepend);
                bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                bool isPs1 = isWindows && resolvedUv.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);
                bool isBatch = isWindows
                    && (resolvedUv.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                        || resolvedUv.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase));

                string fileName;
                string effectiveArgs;
                if (isPs1)
                {
                    fileName = "powershell.exe";
                    effectiveArgs = $"-NoProfile -ExecutionPolicy Bypass -File \"{resolvedUv}\" {arguments}".Trim();
                }
                else if (isBatch)
                {
                    fileName = "cmd.exe";
                    effectiveArgs = $"/s /c \"\"{resolvedUv}\" {arguments}\"";
                }
                else
                {
                    fileName = resolvedUv;
                    effectiveArgs = arguments;
                }

                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = effectiveArgs,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                if (!string.IsNullOrEmpty(extraPathPrepend))
                {
                    SetPathVariable(psi, extraPathPrepend);
                }

                using var process = new Process { StartInfo = psi, EnableRaisingEvents = false };

                void HandleLine(string data)
                {
                    if (string.IsNullOrEmpty(data))
                    {
                        return;
                    }

                    AppendLog(logFilePath, data);
                    try { onOutputLine?.Invoke(data); } catch { }
                }

                process.OutputDataReceived += (_, e) => HandleLine(e.Data);
                process.ErrorDataReceived += (_, e) => HandleLine(e.Data);

                if (!process.Start())
                {
                    return false;
                }

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var sw = Stopwatch.StartNew();
                while (!process.WaitForExit(100))
                {
                    if (cancellationToken.IsCancellationRequested || sw.ElapsedMilliseconds > timeoutMs)
                    {
                        try { process.Kill(); } catch { }
                        return false;
                    }
                }

                process.WaitForExit();
                return process.ExitCode == 0;
            }
            catch (Exception ex)
            {
                AppendLog(logFilePath, $"[MCP Runtime] Process error: {ex.Message}");
                return false;
            }
        }

        internal static void SetPathVariable(ProcessStartInfo psi, string extraPathPrepend)
        {
            if (psi == null || string.IsNullOrEmpty(extraPathPrepend))
            {
                return;
            }

            string key = "PATH";
            foreach (string existing in psi.EnvironmentVariables.Keys)
            {
                if (string.Equals(existing, "PATH", StringComparison.OrdinalIgnoreCase))
                {
                    key = existing;
                    break;
                }
            }

            string currentPath = psi.EnvironmentVariables[key] ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            psi.EnvironmentVariables[key] = string.IsNullOrEmpty(currentPath)
                ? extraPathPrepend
                : (extraPathPrepend + Path.PathSeparator + currentPath);
        }

        internal static void PruneOldRuntimes(string keepRuntimeDir)
        {
            try
            {
                string root = GetRuntimeRootDirectory();
                if (!Directory.Exists(root))
                {
                    return;
                }

                string normalizedKeep = Path.GetFullPath(keepRuntimeDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                var dirs = Directory.GetDirectories(root, "rt_*")
                    .Select(d => new DirectoryInfo(d))
                    .OrderByDescending(d =>
                    {
                        string ready = Path.Combine(d.FullName, ReadyFileName);
                        return File.Exists(ready) ? File.GetLastWriteTimeUtc(ready) : d.LastWriteTimeUtc;
                    })
                    .ToList();

                int kept = 0;
                foreach (var dir in dirs)
                {
                    string normalized = Path.GetFullPath(dir.FullName)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (string.Equals(normalized, normalizedKeep, StringComparison.OrdinalIgnoreCase))
                    {
                        kept++;
                        continue;
                    }

                    if (kept < MaxRetainedRuntimes)
                    {
                        kept++;
                        continue;
                    }

                    try { dir.Delete(recursive: true); } catch { }
                }
            }
            catch
            {
                // Pruning is strictly best-effort.
            }
        }

        internal static void ClearCachedRuntimes()
        {
            try
            {
                string root = GetRuntimeRootDirectory();
                if (!Directory.Exists(root))
                {
                    return;
                }

                foreach (string dir in Directory.GetDirectories(root, "rt_*"))
                {
                    try { Directory.Delete(dir, recursive: true); } catch { }
                }
            }
            catch
            {
                // Ignore locked files if a server process is currently running.
            }
        }

        private static readonly object LogLock = new object();

        private static void AppendLog(string logFilePath, string line)
        {
            if (string.IsNullOrEmpty(logFilePath) || string.IsNullOrEmpty(line))
            {
                return;
            }

            try
            {
                lock (LogLock)
                {
                    string dir = Path.GetDirectoryName(logFilePath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    File.AppendAllText(logFilePath, line + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // Logging must never break runtime setup.
            }
        }
    }
}
