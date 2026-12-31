using System;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    internal enum AutoStartMode
    {
        Off,
        Project,
        Global
    }

    /// <summary>
    /// Automatically starts the HTTP MCP bridge on editor load when the user has opted in
    /// (per-project or globally) via the toolbar status bar menu or Advanced Settings.
    /// This complements HttpBridgeReloadHandler (which only resumes after domain reloads).
    /// </summary>
    [InitializeOnLoad]
    internal static class HttpAutoStartHandler
    {
        internal const string SessionInitKey = "HttpAutoStartHandler.SessionInitialized";

        // Set while AutoStartAsync is in flight. A domain reload kills the in-flight task but
        // leaves this set, so the next domain load can finish the connect phase without
        // re-spawning a still-booting server.
        internal const string ConnectPendingKey = "HttpAutoStartHandler.ConnectPending";

        // Bounds the per-frame retry when editor services keep throwing on a fresh launch.
        // Plain static, so every domain reload grants a fresh budget.
        private const int MaxServiceNotReadyRetries = 300;
        private static int _serviceNotReadyRetries;
        private static bool _startupTickRegistered;
        private static bool _editorLoadSettled;

        internal enum TickDecision
        {
            DeferBusy,
            DeferToResume,
            Skip,
            ShouldStart,
            ShouldReconnect,
        }

        internal static string GetProjectAutoStartPrefKey(string projectHashOverride = null)
        {
            string hash = !string.IsNullOrWhiteSpace(projectHashOverride)
                ? projectHashOverride.Trim()
                : ProjectIdentityUtility.GetProjectHash();
            if (string.IsNullOrWhiteSpace(hash))
            {
                hash = "default";
            }

            return EditorPrefKeys.AutoStartOnLoadProjectPrefix + hash;
        }

        internal static AutoStartMode GetAutoStartMode(string projectHashOverride = null)
        {
            if (EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false))
            {
                return AutoStartMode.Global;
            }

            if (EditorPrefs.GetBool(GetProjectAutoStartPrefKey(projectHashOverride), false))
            {
                return AutoStartMode.Project;
            }

            return AutoStartMode.Off;
        }

        internal static bool IsAutoStartEnabled(string projectHashOverride = null)
            => GetAutoStartMode(projectHashOverride) != AutoStartMode.Off;

        internal static void SetAutoStartMode(
            AutoStartMode mode,
            string projectHashOverride = null,
            bool markCurrentSessionHandled = true)
        {
            string projectKey = GetProjectAutoStartPrefKey(projectHashOverride);

            switch (mode)
            {
                case AutoStartMode.Off:
                    EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, false);
                    EditorPrefs.DeleteKey(projectKey);
                    CancelPendingReconnect();
                    break;

                case AutoStartMode.Project:
                    EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, false);
                    EditorPrefs.SetBool(projectKey, true);
                    break;

                case AutoStartMode.Global:
                    EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);
                    EditorPrefs.DeleteKey(projectKey);
                    break;
            }

            // Enabling auto-start interactively during an already-open session should take
            // effect on the next Unity launch rather than unexpectedly firing on a mid-session
            // domain reload. Preserve an already-armed startup tick if the editor is still booting.
            if (markCurrentSessionHandled
                && mode != AutoStartMode.Off
                && !_startupTickRegistered
                && !SessionState.GetBool(ConnectPendingKey, false))
            {
                SessionState.SetBool(SessionInitKey, true);
            }

            McpServerStatusService.NotifyStateChanged();
        }

        static HttpAutoStartHandler()
        {
            if (Application.isBatchMode &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH")))
            {
                return;
            }

            bool latched = SessionState.GetBool(SessionInitKey, false);
            bool connectPending = SessionState.GetBool(ConnectPendingKey, false);

            // Cheap pre-check so the common case (auto-start off, nothing pending) costs a quick
            // EditorPrefs check per domain load instead of an update subscription. The pref is
            // re-read every domain load, so enabling it takes effect at the next launch/reload.
            if (!latched && !connectPending && !IsAutoStartEnabled())
            {
                return;
            }

            // Latched with nothing pending: this session already auto-started.
            if (latched && !connectPending)
            {
                return;
            }

            // Pending EditorApplication.delayCall/update delegates are wiped by domain reloads,
            // so the deferred work must NOT latch up front — latching eagerly killed auto-start
            // for the whole session whenever startup included a compile (#1229). Waiting for one
            // delayCall pass ensures initial [InitializeOnLoad] scripts and editor layouts have
            // finished settling before launching MCP, while staying reload-safe via this ctor.
            _startupTickRegistered = true;
            _editorLoadSettled = false;
            EditorApplication.delayCall += MarkEditorLoadSettled;
            EditorApplication.update += WaitForEditorReady;
        }

        private static void MarkEditorLoadSettled()
        {
            _editorLoadSettled = true;
        }

        /// <summary>
        /// Drops a reload-interrupted auto-start connect. Called when the user takes manual
        /// control of the bridge lifecycle, so no later domain load revives the connect.
        /// </summary>
        internal static void CancelPendingReconnect() => SessionState.EraseBool(ConnectPendingKey);

        private static void WaitForEditorReady()
        {
            bool editorBusy = !_editorLoadSettled || HttpBridgeReloadHandler.IsEditorBusy();
            switch (TickCore(editorBusy))
            {
                case TickDecision.DeferBusy:
                case TickDecision.DeferToResume:
                    return; // stay registered, try again next tick

                case TickDecision.Skip:
                    _startupTickRegistered = false;
                    EditorApplication.update -= WaitForEditorReady;
                    return;

                case TickDecision.ShouldStart:
                    if (!TryBeginAutoStart())
                    {
                        DeferOrGiveUp();
                        return;
                    }
                    SessionState.SetBool(SessionInitKey, true);
                    _startupTickRegistered = false;
                    EditorApplication.update -= WaitForEditorReady;
                    return;

                case TickDecision.ShouldReconnect:
                    if (!TryBeginReconnect())
                    {
                        DeferOrGiveUp();
                        return;
                    }
                    _startupTickRegistered = false;
                    EditorApplication.update -= WaitForEditorReady;
                    return;
            }
        }

        // Services may not be initialized on the first frames of a fresh launch; retry next
        // tick, but not forever — a persistently broken environment shouldn't churn exceptions
        // every frame for the whole session. A later domain reload retries with a fresh budget.
        private static void DeferOrGiveUp()
        {
            if (++_serviceNotReadyRetries < MaxServiceNotReadyRetries) return;
            _startupTickRegistered = false;
            EditorApplication.update -= WaitForEditorReady;
            McpLog.Warn("[HTTP Auto-Start] Editor services unavailable; giving up until the next domain reload");
        }

        /// <summary>
        /// Decision core for the editor-ready tick, separated so EditMode tests can drive it
        /// without spawning servers. Never writes the session latch — the caller latches only
        /// after the start work actually dispatches.
        /// </summary>
        internal static TickDecision TickCore(bool editorBusy, string projectHashOverride = null)
        {
            if (editorBusy) return TickDecision.DeferBusy;

            bool connectPending = SessionState.GetBool(ConnectPendingKey, false);
            if (!connectPending)
            {
                if (SessionState.GetBool(SessionInitKey, false)) return TickDecision.Skip;

                // Only check lightweight EditorPrefs here — heavier services are touched in
                // TryBeginAutoStart once the editor is idle. No latch when disabled: the pref
                // is re-read on the next domain load.
                if (!IsAutoStartEnabled(projectHashOverride)) return TickDecision.Skip;
            }

            // A pending reload-resume owns bridge revival — checked only when we would
            // otherwise act, so a plain Skip never waits out the resume window.
            if (HttpBridgeReloadHandler.IsResumePending) return TickDecision.DeferToResume;

            return connectPending ? TickDecision.ShouldReconnect : TickDecision.ShouldStart;
        }

        /// <summary>
        /// Returns true when the auto-start decision was actually made (including deliberate
        /// early-outs). Returns false when services were not ready yet, so the caller leaves
        /// the session latch unset and retries instead of consuming it.
        /// </summary>
        private static bool TryBeginAutoStart()
        {
            try
            {
                if (!EditorConfigurationCache.Instance.UseHttpTransport) return true;

                // Don't auto-start if bridge is already running.
                if (MCPServiceLocator.TransportManager.IsRunning(TransportMode.Http)) return true;

                _ = AutoStartAsync();
                return true;
            }
            catch (Exception ex)
            {
                McpLog.Debug($"[HTTP Auto-Start] Services not ready: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Returns false when services were not ready yet (caller retries). On true the
        /// pending reconnect was either dispatched or deliberately dropped (auto-start
        /// disabled, transport switched, bridge already running).
        /// </summary>
        internal static bool TryBeginReconnect()
        {
            bool proceed;
            try
            {
                proceed = IsAutoStartEnabled()
                    && EditorConfigurationCache.Instance.UseHttpTransport
                    && !MCPServiceLocator.TransportManager.IsRunning(TransportMode.Http);
            }
            catch (Exception ex)
            {
                McpLog.Debug($"[HTTP Auto-Start] Services not ready: {ex.Message}");
                return false;
            }

            if (!proceed)
            {
                SessionState.EraseBool(ConnectPendingKey);
                return true;
            }

            _ = ReconnectAsync();
            return true;
        }

        private static async Task AutoStartAsync()
        {
            SessionState.SetBool(ConnectPendingKey, true);
            try
            {
                bool isLocal = !HttpEndpointUtility.IsRemoteScope();

                if (isLocal)
                {
                    if (!HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(
                            HttpEndpointUtility.GetLocalBaseUrl(), out string policyError))
                    {
                        McpLog.Debug($"[HTTP Auto-Start] Local URL blocked by security policy: {policyError}");
                        return;
                    }

                    await WaitForServerAndConnectAsync(allowLaunch: true);
                }
                else
                {
                    // For HTTP Remote: server is external, just connect the bridge.
                    await ConnectBridgeAsync();
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[HTTP Auto-Start] Failed: {ex.Message}");
            }
            finally
            {
                // Reached on every terminal outcome. A domain reload that kills the task
                // mid-flight skips this, leaving the key set for the reconnect path.
                SessionState.EraseBool(ConnectPendingKey);
            }
        }

        /// <summary>
        /// Finishes an auto-start whose connect phase was killed by a domain reload.
        /// Connect-only: never spawns a server — the previous domain already did.
        /// </summary>
        private static async Task ReconnectAsync()
        {
            try
            {
                if (HttpEndpointUtility.IsRemoteScope())
                {
                    await ConnectBridgeAsync();
                    return;
                }

                await WaitForServerAndConnectAsync(allowLaunch: false);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[HTTP Auto-Start] Post-reload reconnect failed: {ex.Message}");
            }
            finally
            {
                SessionState.EraseBool(ConnectPendingKey);
            }
        }

        /// <summary>
        /// Waits for the local HTTP server to accept connections, then connects the bridge.
        /// Mirrors TryAutoStartSessionAsync in McpConnectionSection: while a managed launch
        /// process is alive, keep polling reachability and declare failure only when it exits
        /// without the port coming up. Without a launch handle (post-reload reconnect, or a
        /// server started externally) there is nothing to watch die, so poll to the hard cap.
        /// </summary>
        internal static async Task WaitForServerAndConnectAsync(bool allowLaunch, int pollDelayMs = 150)
        {
            var server = MCPServiceLocator.Server;
            bool useConcreteAsync = server != null && server.GetType() == typeof(ServerManagementService);
            var concreteServer = useConcreteAsync ? (ServerManagementService)server : null;
            if (useConcreteAsync && McpServerStatusService.IsOperationInProgress)
            {
                return;
            }

            string url = HttpEndpointUtility.GetLocalBaseUrl();
            // A quiet launch can refuse a busy port just as another editor's server exits.
            // Re-probe on the next tick before one retry. Never spawn twice or on reload.
            int launchAttemptsLeft = allowLaunch ? 2 : 0;
            var hardCap = TimeSpan.FromMinutes(5);
            double startTime = EditorApplication.timeSinceStartup;

            bool trackingInStatusService = false;
            bool finalReachable = false;
            bool bridgeConnected = false;
            ServerErrorKind finalErrorKind = ServerErrorKind.None;
            string finalErrorMessage = null;

            if (useConcreteAsync)
            {
                McpServerStatusService.BeginExternalOperation(
                    allowLaunch ? ServerOperationPhase.StartingServer : ServerOperationPhase.ConnectingSession,
                    deferTimingRecording: allowLaunch);
                trackingInStatusService = true;
            }

            try
            {
                while (true)
                {
                    // Manual stop, transport change or URL change cancels any pending launch.
                    if (!SessionState.GetBool(ConnectPendingKey, false)) return;
                    if (HttpEndpointUtility.IsRemoteScope() || HttpEndpointUtility.GetLocalBaseUrl() != url) return;
                    if (!IsAutoStartEnabled()) return;
                    if (!EditorConfigurationCache.Instance.UseHttpTransport) return;
                    if (MCPServiceLocator.TransportManager.IsRunning(TransportMode.Http))
                    {
                        finalReachable = true;
                        bridgeConnected = true;
                        return;
                    }

                    bool reachable = useConcreteAsync
                        ? await concreteServer.IsLocalHttpServerReachableAsync()
                        : server.IsLocalHttpServerReachable();

                    if (reachable)
                    {
                        finalReachable = true;
                        if (trackingInStatusService)
                        {
                            McpServerStatusService.UpdateExternalPhase(ServerOperationPhase.ConnectingSession);
                        }
                        McpLog.Info($"Server ready on {url}");
                        bool started = await MCPServiceLocator.Bridge.StartAsync();
                        if (started)
                        {
                            bridgeConnected = true;
                            McpLog.Info("Session connected");
                            MCPForUnityEditorWindow.RequestHealthVerification();
                            return;
                        }
                    }
                    else if (launchAttemptsLeft > 0)
                    {
                        // A successful TCP probe is not a reservation. A shared server can exit
                        // before the bridge connects, so launch only on a failed probe here.
                        bool launched = server.IsManagedServerLaunchProcessAlive()
                            || (useConcreteAsync
                                ? await concreteServer.StartLocalHttpServerAsync(
                                    quiet: true,
                                    onRuntimePrepStage: McpServerStatusService.ReportExternalRuntimePrepStage,
                                    onLaunchingProcess: () => McpServerStatusService.UpdateExternalPhase(ServerOperationPhase.StartingServer),
                                    skipInitialReachabilityCheck: true)
                                : server.StartLocalHttpServer(quiet: true));
                        if (launched)
                        {
                            launchAttemptsLeft = 0;
                            startTime = EditorApplication.timeSinceStartup;
                            if (trackingInStatusService)
                            {
                                McpServerStatusService.UpdateExternalPhase(ServerOperationPhase.WaitingForServer);
                            }
                        }
                        else if (--launchAttemptsLeft == 0)
                        {
                            finalErrorKind = ServerErrorKind.StartFailed;
                            finalErrorMessage = "Server failed to start";
                            McpLog.Warn("[HTTP Auto-Start] Failed to start local HTTP server");
                            return;
                        }
                    }

                    double elapsed = EditorApplication.timeSinceStartup - startTime;
                    bool launchProcessDied = server.HasManagedServerLaunchHandle
                        && !server.IsManagedServerLaunchProcessAlive()
                        && elapsed > 1.0;

                    if (launchProcessDied || elapsed > hardCap.TotalSeconds)
                    {
                        // Last-resort connect attempt in case reachability detection missed a live server.
                        if (trackingInStatusService)
                        {
                            McpServerStatusService.UpdateExternalPhase(ServerOperationPhase.ConnectingSession);
                        }
                        if (await MCPServiceLocator.Bridge.StartAsync())
                        {
                            finalReachable = true;
                            bridgeConnected = true;
                            McpLog.Info("Session connected");
                            MCPForUnityEditorWindow.RequestHealthVerification();
                            return;
                        }

                        finalErrorKind = ServerErrorKind.ServerNotReady;
                        finalErrorMessage = "Server did not become ready";
                        server.LogLocalHttpServerLaunchFailure();
                        return;
                    }

                    try { await Task.Delay(pollDelayMs); }
                    catch { return; }
                }
            }
            finally
            {
                if (trackingInStatusService)
                {
                    McpServerStatusService.EndExternalOperation(
                        finalReachable,
                        finalErrorKind,
                        finalErrorMessage,
                        startupSucceeded: bridgeConnected);
                }
            }
        }

        /// <summary>
        /// Connects the bridge directly (for remote HTTP where the server is already running).
        /// </summary>
        private static async Task ConnectBridgeAsync()
        {
            if (McpServerStatusService.IsOperationInProgress)
            {
                return;
            }

            if (string.IsNullOrEmpty(EditorPrefs.GetString(EditorPrefKeys.ApiKey, string.Empty)))
            {
                McpLog.Debug("[HTTP Auto-Start] Remote HTTP skipped: API key not configured");
                return;
            }

            if (!HttpEndpointUtility.IsCurrentRemoteUrlAllowed(out string policyError))
            {
                McpLog.Debug($"[HTTP Auto-Start] Remote URL blocked by security policy: {policyError}");
                return;
            }

            string url = HttpEndpointUtility.GetRemoteBaseUrl();
            McpLog.Info($"Connecting to {url}…");
            McpServerStatusService.BeginExternalOperation(ServerOperationPhase.ConnectingSession);

            bool started = false;
            try
            {
                started = await MCPServiceLocator.Bridge.StartAsync();
                if (started)
                {
                    McpLog.Info("Connected");
                    MCPForUnityEditorWindow.RequestHealthVerification();
                }
                else
                {
                    McpLog.Warn("Connection failed: could not connect to remote HTTP server");
                }
            }
            finally
            {
                McpServerStatusService.EndExternalOperation(
                    serverReachable: false,
                    errorKind: started ? ServerErrorKind.None : ServerErrorKind.ConnectFailed,
                    errorMessage: started ? null : "Could not connect to remote HTTP server",
                    startupSucceeded: started);
            }
        }
    }
}
