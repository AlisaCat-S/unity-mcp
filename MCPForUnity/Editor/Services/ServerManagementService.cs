using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Server;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Service for managing MCP server lifecycle
    /// </summary>
    public class ServerManagementService : IServerManagementService
    {
        private readonly IProcessDetector _processDetector;
        private readonly IPidFileManager _pidFileManager;
        private readonly IProcessTerminator _processTerminator;
        private readonly IServerCommandBuilder _commandBuilder;
        private readonly ITerminalLauncher _terminalLauncher;

        private System.Diagnostics.Process _lastLaunchedProcess;

        /// <summary>
        /// True when the most recent headless launch executed a persistent local runtime binary
        /// directly (no uvx resolution/download after Process.Start).
        /// </summary>
        internal bool LastLaunchUsedPersistentRuntime { get; private set; }

        /// <summary>
        /// Byte offset in the launch log file immediately before the server process started,
        /// allowing launch-log monitors to ignore earlier runtime preparation output.
        /// </summary>
        internal long LastLaunchLogStartOffset { get; private set; }

        /// <summary>
        /// Creates a new ServerManagementService with default dependencies.
        /// </summary>
        public ServerManagementService() : this(null, null, null, null, null) { }

        /// <summary>
        /// Creates a new ServerManagementService with injected dependencies (for testing).
        /// </summary>
        /// <param name="processDetector">Process detector implementation (null for default)</param>
        /// <param name="pidFileManager">PID file manager implementation (null for default)</param>
        /// <param name="processTerminator">Process terminator implementation (null for default)</param>
        /// <param name="commandBuilder">Server command builder implementation (null for default)</param>
        /// <param name="terminalLauncher">Terminal launcher implementation (null for default)</param>
        public ServerManagementService(
            IProcessDetector processDetector,
            IPidFileManager pidFileManager = null,
            IProcessTerminator processTerminator = null,
            IServerCommandBuilder commandBuilder = null,
            ITerminalLauncher terminalLauncher = null)
        {
            _processDetector = processDetector ?? new ProcessDetector();
            _pidFileManager = pidFileManager ?? new PidFileManager();
            _processTerminator = processTerminator ?? new ProcessTerminator(_processDetector);
            _commandBuilder = commandBuilder ?? new ServerCommandBuilder();
            _terminalLauncher = terminalLauncher ?? new TerminalLauncher();
        }

        /// <summary>False when a derived service or an injected builder makes its own command.</summary>
        internal bool UsesDefaultCommand => GetType() == typeof(ServerManagementService)
            && _commandBuilder.GetType() == typeof(ServerCommandBuilder);

        private string QuoteIfNeeded(string s)
        {
            return _commandBuilder.QuoteIfNeeded(s);
        }

        private void ClearLocalServerPidTracking()
        {
            _pidFileManager.ClearTracking();
        }

        private void StoreLocalHttpServerHandshake(string pidFilePath, string instanceToken, Uri launchUri)
        {
            _pidFileManager.StoreHandshake(pidFilePath, instanceToken);
            // The next editor to quit may have a different local URL configured.
            try
            {
                EditorPrefs.SetString(EditorPrefKeys.LastLocalHttpServerOrigin,
                    launchUri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
            }
            catch (Exception ex)
            {
                McpLog.Debug($"Could not remember the managed server origin: {ex.Message}");
            }
        }

        private bool TryGetLocalHttpServerHandshake(out string pidFilePath, out string instanceToken)
        {
            return _pidFileManager.TryGetHandshake(out pidFilePath, out instanceToken);
        }

        private string GetLocalHttpServerPidFilePath(int port)
        {
            return _pidFileManager.GetPidFilePath(port);
        }

        private bool TryReadPidFromPidFile(string pidFilePath, out int pid)
        {
            return _pidFileManager.TryReadPid(pidFilePath, out pid);
        }

        private bool TryGetStoredLocalServerPid(int expectedPort, out int pid)
        {
            return _pidFileManager.TryGetStoredPid(expectedPort, out pid);
        }

        /// <summary>
        /// Clear the local uvx cache for the MCP server package
        /// </summary>
        /// <returns>True if successful, false otherwise</returns>
        public bool ClearUvxCache()
        {
            try
            {
                string uvxPath = MCPServiceLocator.Paths.GetUvxPath();
                string uvCommand = BuildUvPathFromUvx(uvxPath);

                // Get the package name
                string packageName = "mcp-for-unity";

                // Run uvx cache clean command
                string args = $"cache clean {packageName}";

                bool success;
                string stdout;
                string stderr;

                success = ExecuteUvCommand(uvCommand, args, out stdout, out stderr);

                if (success)
                {
                    AssetPathUtility.InvalidateOfflineProbeCache();
                    LocalServerRuntime.ClearCachedRuntimes();
                    McpLog.Info($"uv cache cleared successfully: {stdout}");
                    return true;
                }
                string combinedOutput = string.Join(
                    Environment.NewLine,
                    new[] { stderr, stdout }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()));

                string lockHint = (!string.IsNullOrEmpty(combinedOutput) &&
                                   combinedOutput.IndexOf("currently in-use", StringComparison.OrdinalIgnoreCase) >= 0)
                    ? "Another uv process may be holding the cache lock; wait a moment and try again or clear with '--force' from a terminal."
                    : string.Empty;

                if (string.IsNullOrEmpty(combinedOutput))
                {
                    combinedOutput = "Command failed with no output. Ensure uv is installed, on PATH, or set an override in Advanced Settings.";
                }

                McpLog.Error(
                    $"Failed to clear uv cache using '{uvCommand} {args}'. " +
                    $"Details: {combinedOutput}{(string.IsNullOrEmpty(lockHint) ? string.Empty : " Hint: " + lockHint)}");
                return false;
            }
            catch (Exception ex)
            {
                McpLog.Error($"Error clearing uv cache: {ex.Message}");
                return false;
            }
        }

        private bool ExecuteUvCommand(string uvCommand, string args, out string stdout, out string stderr)
        {
            stdout = null;
            stderr = null;

            string uvxPath = MCPServiceLocator.Paths.GetUvxPath();
            string uvPath = BuildUvPathFromUvx(uvxPath);

            if (!string.Equals(uvCommand, uvPath, StringComparison.OrdinalIgnoreCase))
            {
                return ExecPath.TryRun(uvCommand, args, Application.dataPath, out stdout, out stderr, 30000);
            }

            string command = $"{uvPath} {args}";
            string extraPathPrepend = GetPlatformSpecificPathPrepend();

            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                return ExecPath.TryRun("cmd.exe", $"/c {command}", Application.dataPath, out stdout, out stderr, 30000, extraPathPrepend);
            }

            string shell = File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";

            if (!string.IsNullOrEmpty(shell) && File.Exists(shell))
            {
                string escaped = command.Replace("\"", "\\\"");
                return ExecPath.TryRun(shell, $"-lc \"{escaped}\"", Application.dataPath, out stdout, out stderr, 30000, extraPathPrepend);
            }

            return ExecPath.TryRun(uvPath, args, Application.dataPath, out stdout, out stderr, 30000, extraPathPrepend);
        }

        private string BuildUvPathFromUvx(string uvxPath)
        {
            return _commandBuilder.BuildUvPathFromUvx(uvxPath);
        }

        private string GetPlatformSpecificPathPrepend()
        {
            return _commandBuilder.GetPlatformSpecificPathPrepend();
        }

        /// <summary>
        /// Start the local HTTP server headless (no terminal window), redirecting its
        /// stdout/stderr to Library/MCPForUnity/Logs/server-launch-{port}.log.
        /// Refuses to launch over an existing listener.
        /// </summary>
        public bool StartLocalHttpServer(bool quiet = false)
        {
            /// Clean stale Python build artifacts when using a local dev server path
            AssetPathUtility.CleanLocalServerBuildArtifacts();

            if (!TryGetLocalHttpServerCommandParts(out _, out _, out var displayCommand, out var error))
            {
                if (!quiet)
                {
                    EditorUtility.DisplayDialog(
                        "Cannot Start HTTP Server",
                        error ?? "The server command could not be constructed with the current settings.",
                        "OK");
                }
                return false;
            }

            // A transient probe failure does not authorize stopping another editor's listener.
            try
            {
                string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
                if (Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) && uri.Port > 0)
                {
                    var remaining = GetListeningProcessIdsForPort(uri.Port);
                    if (remaining.Count > 0)
                    {
                        if (!quiet)
                        {
                            EditorUtility.DisplayDialog(
                                "Port In Use",
                                $"Cannot start the local HTTP server because port {uri.Port} is already in use by PID(s): " +
                                $"{string.Join(", ", remaining)}\n\n" +
                                $"{ProductInfo.ProductName} will not terminate unrelated processes. Stop the owning process manually or change the HTTP URL.",
                                "OK");
                        }
                        return false;
                    }
                }
            }
            catch { }

            // Note: Dev mode cache-busting is handled by `uvx --no-cache --refresh` in the generated command.

            // Create a per-launch token + pidfile path so Stop can be deterministic without relying on port/PID heuristics.
            string baseUrlForPid = HttpEndpointUtility.GetLocalBaseUrl();
            Uri.TryCreate(baseUrlForPid, UriKind.Absolute, out var uriForPid);
            int portForPid = uriForPid?.Port ?? 0;
            string instanceToken = Guid.NewGuid().ToString("N");
            string pidFilePath = portForPid > 0 ? GetLocalHttpServerPidFilePath(portForPid) : null;

            // If using the default command builder and a persistent runtime is already cached
            // for this exact pinned version, launch it directly to avoid uvx overhead.
            bool usedPersistentRuntime = TryBuildCachedRuntimeCommand(baseUrlForPid, out string fastCmd);
            string baseLaunchCommand = usedPersistentRuntime ? fastCmd : displayCommand;

            string launchCommand = baseLaunchCommand;
            if (!string.IsNullOrEmpty(pidFilePath))
            {
                launchCommand = $"{baseLaunchCommand} --pidfile {QuoteIfNeeded(pidFilePath)} --unity-instance-token {instanceToken}";
            }

            // First-time-only confirmation. Subsequent launches (and the quiet auto-start path) skip the dialog.
            if (!quiet && !EditorPrefs.GetBool(EditorPrefKeys.HttpServerLaunchConfirmed, false))
            {
                if (!EditorUtility.DisplayDialog(
                    "Start Local HTTP Server",
                    "Start the local MCP server in the background?\n\n" +
                    "It launches headless (no terminal window) and logs progress to the Unity Console. " +
                    "This confirmation is shown only once.",
                    "Start",
                    "Cancel"))
                {
                    return false;
                }
                try { EditorPrefs.SetBool(EditorPrefKeys.HttpServerLaunchConfirmed, true); } catch { }
            }

            LastLaunchUsedPersistentRuntime = usedPersistentRuntime;
            LastLaunchLogStartOffset = 0;
            string launchLog = portForPid > 0 ? GetLocalHttpServerLaunchLogPath(portForPid) : null;
            return LaunchHeadlessServerProcess(launchCommand, uriForPid, pidFilePath, instanceToken, launchLog, quiet, truncateLog: true);
        }

        /// <summary>
        /// Asynchronously prepares (if needed) and starts the local HTTP server without blocking
        /// the Unity main thread. Uses a persistent per-version runtime when eligible so repeat
        /// launches bypass uvx resolution and network checks entirely.
        /// </summary>
        internal async Task<bool> StartLocalHttpServerAsync(
            bool quiet = false,
            Action<LocalRuntimePrepStage> onRuntimePrepStage = null,
            Action onLaunchingProcess = null,
            bool skipInitialReachabilityCheck = false,
            CancellationToken cancellationToken = default)
        {
            // Main thread: capture settings, clean local build artifacts, and check confirmation dialog.
            AssetPathUtility.CleanLocalServerBuildArtifacts();

            if (!TryGetLocalHttpServerCommandParts(out string uvxFileName, out _, out string displayCommand, out string error))
            {
                if (!quiet)
                {
                    EditorUtility.DisplayDialog(
                        "Cannot Start HTTP Server",
                        error ?? "The server command could not be constructed with the current settings.",
                        "OK");
                }
                return false;
            }

            string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
            Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri);
            int port = uri?.Port ?? 0;

            // First-time-only confirmation before starting any background work.
            if (!quiet && !EditorPrefs.GetBool(EditorPrefKeys.HttpServerLaunchConfirmed, false))
            {
                if (!EditorUtility.DisplayDialog(
                    "Start Local HTTP Server",
                    "Start the local MCP server in the background?\n\n" +
                    "It launches headless (no terminal window) and logs progress to the Unity Console. " +
                    "This confirmation is shown only once.",
                    "Start",
                    "Cancel"))
                {
                    return false;
                }
                try { EditorPrefs.SetBool(EditorPrefKeys.HttpServerLaunchConfirmed, true); } catch { }
            }

            // Fast non-blocking port check off the main thread; only inspect PIDs if the port responds.
            // Callers that just verified reachability can skip the duplicate TCP probe.
            if (!skipInitialReachabilityCheck && port > 0 && await IsLocalHttpServerReachableAsync(timeoutMs: 150))
            {
                try
                {
                    var remaining = GetListeningProcessIdsForPort(port);
                    if (remaining.Count > 0)
                    {
                        if (!quiet)
                        {
                            EditorUtility.DisplayDialog(
                                "Port In Use",
                                $"Cannot start the local HTTP server because port {port} is already in use by PID(s): " +
                                $"{string.Join(", ", remaining)}\n\n" +
                                $"{ProductInfo.ProductName} will not terminate unrelated processes. Stop the owning process manually or change the HTTP URL.",
                                "OK");
                        }
                        return false;
                    }
                }
                catch { }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            string launchLog = port > 0 ? GetLocalHttpServerLaunchLogPath(port) : null;
            string effectiveLog = launchLog ?? Path.Combine(Path.GetTempPath(), "mcp-for-unity-server-launch.log");
            TruncateLaunchLog(launchLog);

            bool forceRefresh = AssetPathUtility.ShouldForceUvxRefresh();
            string packageSource = AssetPathUtility.GetMcpServerPackageSource();
            string extraPathPrepend = GetPlatformSpecificPathPrepend();
            string baseLaunchCommand = null;
            bool usedPersistentRuntime = false;

            bool allowPersistentRuntime = _commandBuilder.GetType() == typeof(ServerCommandBuilder)
                && !forceRefresh
                && LocalServerRuntime.IsCacheablePackageSource(packageSource);

            if (allowPersistentRuntime)
            {
                onRuntimePrepStage?.Invoke(LocalRuntimePrepStage.CheckingLocalCache);
                if (!LocalServerRuntime.TryGetReadyExecutable(packageSource, out string runtimeExe))
                {
                    string uvPath = BuildUvPathFromUvx(uvxFileName);
                    runtimeExe = await LocalServerRuntime.EnsureReadyAsync(
                        uvPath,
                        packageSource,
                        extraPathPrepend,
                        effectiveLog,
                        onRuntimePrepStage,
                        cancellationToken);
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }

                if (!string.IsNullOrEmpty(runtimeExe))
                {
                    baseLaunchCommand = BuildDirectRuntimeCommand(runtimeExe, httpUrl);
                    usedPersistentRuntime = true;
                }
            }

            if (string.IsNullOrEmpty(baseLaunchCommand))
            {
                // Fallback to uvx: resolve offline cache off the main thread so --offline is accurate.
                if (!forceRefresh)
                {
                    onRuntimePrepStage?.Invoke(LocalRuntimePrepStage.CheckingLocalCache);
                    await AssetPathUtility.EnsureOfflineProbeAsync();
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return false;
                    }
                    if (TryGetLocalHttpServerCommandParts(out _, out _, out string refreshedCommand, out _))
                    {
                        displayCommand = refreshedCommand;
                    }
                }
                baseLaunchCommand = displayCommand;
            }

            string instanceToken = Guid.NewGuid().ToString("N");
            string pidFilePath = port > 0 ? GetLocalHttpServerPidFilePath(port) : null;
            string launchCommand = string.IsNullOrEmpty(pidFilePath)
                ? baseLaunchCommand
                : $"{baseLaunchCommand} --pidfile {QuoteIfNeeded(pidFilePath)} --unity-instance-token {instanceToken}";

            LastLaunchUsedPersistentRuntime = usedPersistentRuntime;
            LastLaunchLogStartOffset = GetFileLengthSafe(launchLog);

            onLaunchingProcess?.Invoke();

            return LaunchHeadlessServerProcess(
                launchCommand,
                uri,
                pidFilePath,
                instanceToken,
                launchLog,
                quiet,
                truncateLog: false);
        }

        private static long GetFileLengthSafe(string path)
        {
            try
            {
                return !string.IsNullOrEmpty(path) && File.Exists(path) ? new FileInfo(path).Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        private bool TryBuildCachedRuntimeCommand(string httpUrl, out string command)
        {
            command = null;
            if (_commandBuilder.GetType() != typeof(ServerCommandBuilder))
            {
                return false;
            }

            if (AssetPathUtility.ShouldForceUvxRefresh())
            {
                return false;
            }

            string packageSource = AssetPathUtility.GetMcpServerPackageSource();
            if (!LocalServerRuntime.TryGetReadyExecutable(packageSource, out string runtimeExe))
            {
                return false;
            }

            command = BuildDirectRuntimeCommand(runtimeExe, httpUrl);
            return true;
        }

        private string BuildDirectRuntimeCommand(string runtimeExe, string httpUrl)
        {
            bool projectScopedTools = EditorPrefs.GetBool(EditorPrefKeys.ProjectScopedToolsLocalHttp, true);
            string scopedFlag = projectScopedTools ? " --project-scoped-tools" : string.Empty;
            return $"{QuoteIfNeeded(runtimeExe)} --transport http --http-url {httpUrl}{scopedFlag}";
        }

        private static void TruncateLaunchLog(string launchLog)
        {
            if (string.IsNullOrEmpty(launchLog))
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(launchLog));
                File.WriteAllText(launchLog, string.Empty);
            }
            catch { }
        }

        private bool LaunchHeadlessServerProcess(
            string launchCommand,
            Uri uriForPid,
            string pidFilePath,
            string instanceToken,
            string launchLog,
            bool quiet,
            bool truncateLog)
        {
            try
            {
                // Clear any stale handshake state from prior launches.
                ClearLocalServerPidTracking();
                _lastLaunchedProcess = null;

                // Best-effort: delete stale pidfile if it exists.
                try
                {
                    if (!string.IsNullOrEmpty(pidFilePath) && File.Exists(pidFilePath))
                    {
                        DeletePidFile(pidFilePath);
                    }
                }
                catch { }

                // Truncate the launch log so the tail always reflects the current launch.
                if (truncateLog)
                {
                    TruncateLaunchLog(launchLog);
                }

                McpLog.Info("Starting local HTTP server…");

                // Launch the server headless (no terminal window); stdout+stderr go to the launch log.
                string effectiveLog = launchLog ?? Path.Combine(Path.GetTempPath(), "mcp-for-unity-server-launch.log");
                var startInfo = CreateHeadlessProcessStartInfo(launchCommand, effectiveLog);

                // The headless shell is not a login shell, so it does not inherit the user's
                // profile PATH (on macOS, GUI-launched Unity has a minimal PATH). Prepend the
                // platform uv/uvx locations using case-aware lookup (Mono on Windows uses "Path").
                string extraPathPrepend = GetPlatformSpecificPathPrepend();
                if (!string.IsNullOrEmpty(extraPathPrepend))
                {
                    LocalServerRuntime.SetPathVariable(startInfo, extraPathPrepend);
                }

                // Speed up Python server startup: skip FastMCP PyPI update check, ASCII banner,
                // Rich logging overhead, and legacy stdio TCP scanning in HTTP mode.
                startInfo.EnvironmentVariables["FASTMCP_SHOW_SERVER_BANNER"] = "false";
                startInfo.EnvironmentVariables["FASTMCP_CHECK_FOR_UPDATES"] = "off";
                startInfo.EnvironmentVariables["FASTMCP_ENABLE_RICH_LOGGING"] = "false";
                startInfo.EnvironmentVariables["UNITY_MCP_SKIP_STARTUP_CONNECT"] = "1";
                startInfo.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

                _lastLaunchedProcess = System.Diagnostics.Process.Start(startInfo);
                if (!string.IsNullOrEmpty(pidFilePath))
                {
                    StoreLocalHttpServerHandshake(pidFilePath, instanceToken, uriForPid);
                }
                return true;
            }
            catch (Exception ex)
            {
                McpLog.Error($"Failed to start server: {ex.Message}");
                if (!quiet)
                {
                    EditorUtility.DisplayDialog(
                        "Error",
                        $"Failed to start server: {ex.Message}",
                        "OK");
                }
                return false;
            }
        }

        // The synchronous API is retained for callers that explicitly stop a local server.
        public bool StopLocalHttpServer()
        {
            var origin = HttpEndpointUtility.GetLocalOrigin(HttpEndpointUtility.GetLocalBaseUrl());
            if (origin == null) return false;
            if (CanStopManualServer(out var stale))
                return StopUntrackedServerAsync(origin, stale, synchronous: true).GetAwaiter().GetResult();
            if (!TryVerifyLaunch(origin, out var launch) || !TerminateProcess(launch.pid)
                || _processDetector.ProcessExists(launch.pid))
                return false;

            ClearStoppedLaunch(launch);
            return true;
        }

        public async Task<bool> StopLocalHttpServerAsync()
        {
            var origin = HttpEndpointUtility.GetLocalOrigin(HttpEndpointUtility.GetLocalBaseUrl());
            if (origin == null) return false;
            if (CanStopManualServer(out var stale))
                return await StopUntrackedServerAsync(origin, stale);
            if (!TryVerifyLaunch(origin, out var launch)) return false;

            var result = await RequestShutdownAsync(origin, launch.pid, launch.token);
            if (result == ShutdownResult.Legacy)
            {
                // The original server might have been replaced while awaiting its response.
                if (HttpEndpointUtility.GetLocalOrigin(HttpEndpointUtility.GetLocalBaseUrl()) != origin
                    || !TryVerifyLaunch(origin, out var current) || current != launch
                    || !TerminateProcess(launch.pid))
                    return false;
            }
            else if (result != ShutdownResult.Accepted) return false;

            var wait = System.Diagnostics.Stopwatch.StartNew();
            while (_processDetector.ProcessExists(launch.pid))
            {
                if (wait.Elapsed >= TimeSpan.FromSeconds(8)) return false;
                await Task.Delay(100);
            }

            ClearStoppedLaunch(launch);
            return true;
        }

        private void ClearStoppedLaunch((string path, string token, int pid) launch)
        {
            if (TryGetLocalHttpServerHandshake(out var path, out var token)
                && path == launch.path && token == launch.token
                && TryReadPidFromPidFile(path, out int pid) && pid == launch.pid)
            {
                DeletePidFile(path);
                ClearLocalServerPidTracking();
            }
        }

        private bool TryVerifyLaunch(Uri origin, out (string path, string token, int pid) launch)
        {
            launch = default;
            var saved = EditorPrefs.GetString(EditorPrefKeys.LastLocalHttpServerOrigin, "");
            if (origin == null || (saved.Length > 0 && HttpEndpointUtility.GetLocalOrigin(saved) != origin)
                || !TryGetLocalHttpServerHandshake(out var path, out var token) || string.IsNullOrEmpty(token)
                || !TryGetPortFromPidFilePath(path, out int port) || origin.Port != port
                || !TryReadPidFromPidFile(path, out int pid) || pid <= 1 || pid == GetCurrentProcessIdSafe())
                return false;

            var listeners = GetListeningProcessIdsForPort(port);
            if (listeners.Count != 1 || listeners[0] != pid
                || !_processDetector.TryGetProcessCommandLine(pid, out var args)
                || !args.EndsWith("--unity-instance-token" + token.ToLowerInvariant(), StringComparison.Ordinal))
                return false;

            launch = (path, token, pid);
            return true;
        }

        // Disconnects also happen during a domain reload. Only the actual quit callback
        // sends the server-assigned registration ID, never a process termination request.
        public bool StopManagedLocalHttpServer()
        {
            var origin = HttpEndpointUtility.GetLocalOrigin(
                EditorPrefs.GetString(EditorPrefKeys.LastLocalHttpServerOrigin, ""));
            if (origin == null) return false;
            string session = ProjectIdentityUtility.GetLocalSessionId(origin);
            string project = ProjectIdentityUtility.GetProjectHash();
            return !string.IsNullOrEmpty(session) && !string.IsNullOrEmpty(project) && project != "default"
                && TryVerifyLaunch(origin, out var launch) && NotifyQuit(origin, launch.token, project, session);
        }

        private static HttpClient LocalClient() =>
            new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(2),
                MaxResponseContentBufferSize = 16384
            };

        internal static bool NotifyQuit(Uri origin, string token, string project, string session)
        {
            try
            {
                using var client = LocalClient();
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/_unity/editor-quit"));
                request.Headers.Add("X-Unity-Instance-Token", token);
                request.Headers.Add("X-Unity-Project-Hash", project);
                request.Headers.Add("X-Unity-Session-Id", session);
                var send = client.SendAsync(request);
                // Bound the editor wait even on Mono versions that ignore the connect timeout.
                if (!send.Wait(500)) return false;
                using var response = send.Result;
                return response.StatusCode == System.Net.HttpStatusCode.Accepted;
            }
            catch (Exception ex)
            {
                McpLog.Debug($"Could not report editor quit: {ex.Message}");
                return false;
            }
        }

        internal enum ShutdownResult { Refused, Accepted, Legacy }

        internal virtual async Task<ShutdownResult> RequestShutdownAsync(Uri origin, int pid, string token)
        {
            try
            {
                using var client = LocalClient();
                using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/_unity/shutdown"));
                request.Headers.Add("X-Unity-Instance-Token", token);
                using var response = await client.SendAsync(request);
                if (response.StatusCode == System.Net.HttpStatusCode.Accepted)
                {
                    var reply = JObject.Parse(await response.Content.ReadAsStringAsync());
                    if (reply["pid"]?.Type == JTokenType.Integer && (int)reply["pid"] == pid)
                        return ShutdownResult.Accepted;
                }
                else if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    // Older Unity servers have /health but no cooperative shutdown route.
                    if (await IsUnityServerAsync(client, origin))
                        return ShutdownResult.Legacy;
                }
            }
            catch (Exception ex)
            {
                McpLog.Debug($"Local server shutdown request failed: {ex.Message}");
            }
            return ShutdownResult.Refused;
        }

        public bool IsLocalHttpServerRunning()
        {
            try
            {
                string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
                if (!IsLocalUrl(httpUrl))
                {
                    return false;
                }

                if (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) || uri.Port <= 0)
                {
                    return false;
                }

                int port = uri.Port;

                // Handshake path: if we have a pidfile+token and the PID is still the listener, treat as running.
                if (TryGetLocalHttpServerHandshake(out var pidFilePath, out var instanceToken)
                    && TryReadPidFromPidFile(pidFilePath, out var pidFromFile)
                    && pidFromFile > 0)
                {
                    var pidsNow = GetListeningProcessIdsForPort(port);
                    if (pidsNow.Contains(pidFromFile))
                    {
                        return true;
                    }
                }

                var pids = GetListeningProcessIdsForPort(port);
                if (pids.Count == 0)
                {
                    return false;
                }

                // Strong signal: stored PID is still the listener.
                if (TryGetStoredLocalServerPid(port, out int storedPid) && storedPid > 0)
                {
                    if (pids.Contains(storedPid))
                    {
                        return true;
                    }
                }

                // Best-effort: if anything listening looks like our server, treat as running.
                foreach (var pid in pids)
                {
                    if (pid <= 0) continue;
                    if (LooksLikeMcpServerProcess(pid))
                    {
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        public bool IsLocalHttpServerReachable()
            => IsLocalHttpServerReachable(HttpEndpointUtility.GetLocalBaseUrl());

        internal static bool IsLocalHttpServerReachable(string httpUrl)
        {
            if (!TryGetLocalProbeTarget(httpUrl, out string host, out int port))
            {
                return false;
            }

            // 250ms, not 50ms: on a machine busy with test runs or domain reloads a 50ms
            // connect wait produces false "server gone" readings that tore down healthy
            // sessions via the orphaned-session detector (#1207).
            return TryConnectToLocalPortAsync(host, port, timeoutMs: 250).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Non-blocking reachability probe safe to call from Editor UI ticks without stalling
        /// the Unity main thread. Must be invoked on the main thread (reads EditorPrefs),
        /// while the socket connect runs on a background thread pool worker.
        /// </summary>
        internal Task<bool> IsLocalHttpServerReachableAsync(int timeoutMs = 250)
        {
            if (!TryGetLocalProbeTarget(HttpEndpointUtility.GetLocalBaseUrl(), out string host, out int port))
            {
                return Task.FromResult(false);
            }

            return Task.Run(() => TryConnectToLocalPortAsync(host, port, timeoutMs));
        }

        private static bool TryGetLocalProbeTarget(string httpUrl, out string host, out int port)
        {
            host = null;
            port = 0;
            try
            {
                if (!IsLocalUrl(httpUrl))
                {
                    return false;
                }

                if (!Uri.TryCreate(httpUrl, UriKind.Absolute, out var uri) || uri.Port <= 0)
                {
                    return false;
                }

                host = uri.Host;
                port = uri.Port;
                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static async Task<bool> TryConnectToLocalPortAsync(string host, int port, int timeoutMs)
        {
            var targets = BuildLocalProbeHosts(host);
            if (targets.Count == 0)
            {
                return false;
            }

            var clients = new List<TcpClient>(targets.Count);
            var probeTasks = new List<Task<bool>>(targets.Count);

            try
            {
                foreach (string target in targets)
                {
                    var client = new TcpClient();
                    clients.Add(client);
                    probeTasks.Add(ProbeSingleHostAsync(client, target, port));
                }

                using var timeoutCts = new CancellationTokenSource();
                var timeoutTask = Task.Delay(timeoutMs, timeoutCts.Token);
                var pending = new List<Task>(probeTasks.Count + 1);
                pending.AddRange(probeTasks);
                pending.Add(timeoutTask);

                while (pending.Count > 1)
                {
                    var completed = await Task.WhenAny(pending).ConfigureAwait(false);
                    if (ReferenceEquals(completed, timeoutTask))
                    {
                        return false;
                    }

                    pending.Remove(completed);
                    if (completed is Task<bool> probe && probe.Status == TaskStatus.RanToCompletion && probe.Result)
                    {
                        timeoutCts.Cancel();
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
            finally
            {
                foreach (var client in clients)
                {
                    try { client.Close(); } catch { }
                    try { client.Dispose(); } catch { }
                }
            }
        }

        private static async Task<bool> ProbeSingleHostAsync(TcpClient client, string target, int port)
        {
            try
            {
                await client.ConnectAsync(target, port).ConfigureAwait(false);
                return client.Connected;
            }
            catch
            {
                return false;
            }
        }

        private static IReadOnlyList<string> BuildLocalProbeHosts(string host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                host = "127.0.0.1";
            }
            else
            {
                host = host.Trim();
            }

            var hosts = new List<string>();

            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                // Probe loopback IP literals and localhost in parallel: IP literals connect
                // immediately without waiting on DNS while preserving localhost compatibility.
                AddHostCandidate(hosts, "127.0.0.1");
                AddHostCandidate(hosts, "::1");
                AddHostCandidate(hosts, "localhost");
            }
            else if (string.Equals(host, "0.0.0.0", StringComparison.OrdinalIgnoreCase))
            {
                AddHostCandidate(hosts, "127.0.0.1");
            }
            else if (string.Equals(host, "::", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(host, "0:0:0:0:0:0:0:0", StringComparison.OrdinalIgnoreCase))
            {
                AddHostCandidate(hosts, "::1");
            }
            else
            {
                AddHostCandidate(hosts, host);
            }

            return hosts;
        }

        private static void AddHostCandidate(List<string> hosts, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            if (hosts.Any(existing => string.Equals(existing, candidate, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            hosts.Add(candidate);
        }

        internal virtual async Task<bool> IsUnityServerAsync(HttpClient client, Uri origin)
        {
            var json = await client.GetStringAsync(new Uri(origin, "/health")).ConfigureAwait(false);
            var health = JObject.Parse(json);
            return (string)health["status"] == "healthy" && (string)health["message"] == "MCP for Unity server is running";
        }

        // Explicit Stop also supports a command copied from the Manual Server Launch panel.
        // Never select a new listener after a failed managed request, or on editor quit.
        private bool TryGetManualListener(int port, out int pid)
        {
            var listeners = GetListeningProcessIdsForPort(port);
            pid = listeners.Count == 1 ? listeners[0] : 0;
            return pid > 1 && pid != GetCurrentProcessIdSafe()
                && _processDetector.TryGetProcessCommandLine(pid, out var args)
                && args.Contains("--transporthttp") && !args.Contains("--unity-instance-token")
                && (args.Contains("mcp-for-unity") || args.Contains("mcp_for_unity") || args.Contains("mcpforunity"));
        }

        // A normal final quit can leave the old launch record behind. Ignore it only
        // while its exact PID is known to be gone, and never clear a different launch.
        private bool CanStopManualServer(out (string path, string token, int pid) stale)
        {
            stale = default;
            if (!TryGetLocalHttpServerHandshake(out var path, out var token)) return true;
            if (!TryReadPidFromPidFile(path, out int pid) || pid <= 1 || _processDetector.ProcessExists(pid))
                return false;

            stale = (path, token, pid);
            return true;
        }

        private async Task<bool> StopUntrackedServerAsync(Uri origin,
            (string path, string token, int pid) stale, bool synchronous = false)
        {
            if (!TryGetManualListener(origin.Port, out int pid)) return false;
            try
            {
                using var client = LocalClient();
                var health = IsUnityServerAsync(client, origin);
                if (!(synchronous ? health.GetAwaiter().GetResult() : await health)) return false;
            }
            catch (Exception) { return false; }
            return HttpEndpointUtility.GetLocalOrigin(HttpEndpointUtility.GetLocalBaseUrl()) == origin
                && CanStopManualServer(out var record) && record == stale
                && TryGetManualListener(origin.Port, out int current) && current == pid
                && TerminateProcess(pid) && !_processDetector.ProcessExists(pid);
        }

        private bool TryGetPortFromPidFilePath(string pidFilePath, out int port)
        {
            return _pidFileManager.TryGetPortFromPidFilePath(pidFilePath, out port);
        }

        private void DeletePidFile(string pidFilePath)
        {
            _pidFileManager.DeletePidFile(pidFilePath);
        }

        private List<int> GetListeningProcessIdsForPort(int port)
        {
            return _processDetector.GetListeningProcessIdsForPort(port);
        }

        private int GetCurrentProcessIdSafe()
        {
            return _processDetector.GetCurrentProcessId();
        }

        private bool LooksLikeMcpServerProcess(int pid)
        {
            return _processDetector.LooksLikeMcpServerProcess(pid);
        }

        private bool TerminateProcess(int pid)
        {
            return _processTerminator.Terminate(pid);
        }

        /// <summary>
        /// Attempts to build the command used for starting the local HTTP server
        /// </summary>
        public bool TryGetLocalHttpServerCommand(out string command, out string error)
        {
            command = null;
            error = null;
            if (!TryGetLocalHttpServerCommandParts(out var fileName, out var args, out var displayCommand, out error))
            {
                return false;
            }

            // Maintain existing behavior: return a single command string suitable for display/copy.
            command = displayCommand;
            return true;
        }

        private bool TryGetLocalHttpServerCommandParts(out string fileName, out string arguments, out string displayCommand, out string error)
        {
            return _commandBuilder.TryBuildCommand(out fileName, out arguments, out displayCommand, out error);
        }

        /// <summary>
        /// Check if the configured HTTP URL is a local address
        /// </summary>
        public bool IsLocalUrl()
        {
            string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
            return IsLocalUrl(httpUrl);
        }

        /// <summary>
        /// Check if a URL is local or bind-all (localhost/loopback and 0.0.0.0/::).
        /// This helper is intentionally broader than local-launch policy checks.
        /// </summary>
        private static bool IsLocalUrl(string url)
        {
            if (string.IsNullOrEmpty(url)) return false;

            try
            {
                var uri = new Uri(url);
                string host = uri.Host;
                return HttpEndpointUtility.IsLoopbackHost(host) || HttpEndpointUtility.IsBindAllInterfacesHost(host);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Check if the local HTTP server can be started
        /// </summary>
        public bool CanStartLocalServer()
        {
            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;
            if (!useHttpTransport)
            {
                return false;
            }

            string httpUrl = HttpEndpointUtility.GetLocalBaseUrl();
            return HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(httpUrl, out _);
        }

        private System.Diagnostics.ProcessStartInfo CreateTerminalProcessStartInfo(string command)
        {
            return _terminalLauncher.CreateTerminalProcessStartInfo(command);
        }

        private System.Diagnostics.ProcessStartInfo CreateHeadlessProcessStartInfo(string command, string logFilePath)
        {
            return _terminalLauncher.CreateHeadlessProcessStartInfo(command, logFilePath);
        }

        public string GetLocalHttpServerLaunchLogPath()
        {
            string baseUrl = HttpEndpointUtility.GetLocalBaseUrl();
            if (Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && uri.Port > 0)
            {
                return GetLocalHttpServerLaunchLogPath(uri.Port);
            }
            return null;
        }

        private string GetLocalHttpServerLaunchLogPath(int port)
        {
            string dir = Path.Combine(_terminalLauncher.GetProjectRootPath(), "Library", "MCPForUnity", "Logs");
            return Path.Combine(dir, $"server-launch-{port}.log");
        }

        public bool HasManagedServerLaunchHandle => _lastLaunchedProcess != null;

        public bool IsManagedServerLaunchProcessAlive()
        {
            try
            {
                var proc = _lastLaunchedProcess;
                return proc != null && !proc.HasExited;
            }
            catch
            {
                // If we cannot query the process (e.g. it was disposed), assume it is no longer alive
                // so callers stop waiting on a dead handle.
                return false;
            }
        }

        public void LogLocalHttpServerLaunchFailure()
        {
            string logPath = GetLocalHttpServerLaunchLogPath();
            string tail = TailFile(logPath, 40);

            string copyHint;
            if (TryGetLocalHttpServerCommand(out var command, out _) && !string.IsNullOrEmpty(command))
            {
                copyHint = $"To run it yourself, copy this command into a terminal:\n{command}";
            }
            else
            {
                copyHint = "Use the \"Manual Server Launch\" foldout to copy the command and run it yourself.";
            }

            string logRef = string.IsNullOrEmpty(logPath) ? "(launch log unavailable)" : logPath;
            string body = string.IsNullOrEmpty(tail) ? "(no output captured)" : tail;

            McpLog.Error(
                "Local HTTP server did not become reachable. " +
                $"Launch log: {logRef}\n{body}\n{copyHint}");
        }

        private static string TailFile(string path, int maxLines)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                {
                    return string.Empty;
                }

                var lines = File.ReadAllLines(path);
                if (lines.Length <= maxLines)
                {
                    return string.Join(Environment.NewLine, lines).Trim();
                }

                return string.Join(Environment.NewLine, lines.Skip(lines.Length - maxLines)).Trim();
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
