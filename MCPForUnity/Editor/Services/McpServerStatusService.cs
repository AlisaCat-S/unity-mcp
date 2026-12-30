using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Server;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Editor.Windows;
using MCPForUnity.Editor.Windows.Components.Connection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    internal enum ServerOperationPhase
    {
        Idle,
        PreparingEnvironment,
        CheckingCache,
        DownloadingPackages,
        InstallingPackages,
        StartingServer,
        WaitingForServer,
        ConnectingSession,
        StoppingServer,
        DisconnectingSession
    }

    internal enum ServerErrorKind
    {
        None,
        StartFailed,
        ServerNotReady,
        StopFailed,
        ConnectFailed,
        ApiKeyRequired,
        PolicyBlocked,
        Custom
    }

    internal enum ManualUpdateCheckFeedback
    {
        None,
        Checking,
        UpToDate,
        Failed
    }

    internal readonly struct StartupStageTiming
    {
        public readonly ServerOperationPhase Phase;
        public readonly double DurationSeconds;

        public StartupStageTiming(ServerOperationPhase phase, double durationSeconds)
        {
            Phase = phase;
            DurationSeconds = Math.Max(0.0, durationSeconds);
        }
    }

    internal sealed class StartupTimingReport
    {
        public double TotalSeconds { get; }
        public IReadOnlyList<StartupStageTiming> Stages { get; }
        public bool Succeeded { get; }

        public StartupTimingReport(double totalSeconds, IReadOnlyList<StartupStageTiming> stages, bool succeeded)
        {
            TotalSeconds = Math.Max(0.0, totalSeconds);
            Stages = stages ?? Array.Empty<StartupStageTiming>();
            Succeeded = succeeded;
        }

        internal string ToJson()
        {
            var arr = new JArray();
            foreach (var stage in Stages)
            {
                arr.Add(new JObject
                {
                    ["phase"] = (int)stage.Phase,
                    ["seconds"] = stage.DurationSeconds
                });
            }

            var obj = new JObject
            {
                ["totalSeconds"] = TotalSeconds,
                ["succeeded"] = Succeeded,
                ["stages"] = arr
            };
            return obj.ToString(Newtonsoft.Json.Formatting.None);
        }

        internal static StartupTimingReport FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            try
            {
                var obj = JObject.Parse(json);
                double total = obj.Value<double?>("totalSeconds") ?? 0.0;
                bool succeeded = obj.Value<bool?>("succeeded") ?? false;
                var list = new List<StartupStageTiming>();
                if (obj["stages"] is JArray arr)
                {
                    foreach (var token in arr)
                    {
                        if (token is not JObject item)
                        {
                            continue;
                        }

                        int phaseInt = item.Value<int?>("phase") ?? 0;
                        if (!Enum.IsDefined(typeof(ServerOperationPhase), phaseInt))
                        {
                            continue;
                        }

                        double sec = item.Value<double?>("seconds") ?? 0.0;
                        list.Add(new StartupStageTiming((ServerOperationPhase)phaseInt, sec));
                    }
                }

                return list.Count > 0 ? new StartupTimingReport(total, list, succeeded) : null;
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Thread-safe, high-resolution stage duration recorder for server startup operations.
    /// Aggregates durations by canonical startup pipeline order so the hover tooltip shows
    /// an exact, duplicate-free breakdown that sums cleanly to the total duration.
    /// </summary>
    internal sealed class StartupTimingRecorder
    {
        private static readonly ServerOperationPhase[] CanonicalOrder =
        {
            ServerOperationPhase.PreparingEnvironment,
            ServerOperationPhase.CheckingCache,
            ServerOperationPhase.DownloadingPackages,
            ServerOperationPhase.InstallingPackages,
            ServerOperationPhase.StartingServer,
            ServerOperationPhase.WaitingForServer,
            ServerOperationPhase.ConnectingSession
        };

        private readonly object _lock = new object();
        private readonly Dictionary<ServerOperationPhase, double> _durations = new Dictionary<ServerOperationPhase, double>();
        private Stopwatch _stopwatch;
        private double _stageStartSeconds;
        private ServerOperationPhase _activePhase = ServerOperationPhase.Idle;
        private bool _active;

        public void Begin(ServerOperationPhase initialPhase)
        {
            lock (_lock)
            {
                _durations.Clear();
                _stopwatch = Stopwatch.StartNew();
                _stageStartSeconds = 0.0;
                _activePhase = initialPhase;
                _active = IsTrackableStartupPhase(initialPhase);
                if (_active)
                {
                    _durations[initialPhase] = 0.0;
                }
            }
        }

        /// <summary>
        /// Activates the recorder without assigning pre-flight probe time to any startup stage yet.
        /// Timing begins cleanly on the first <see cref="TransitionTo"/> into a real startup stage.
        /// </summary>
        public void BeginDeferred()
        {
            lock (_lock)
            {
                _durations.Clear();
                _stopwatch = Stopwatch.StartNew();
                _stageStartSeconds = 0.0;
                _activePhase = ServerOperationPhase.Idle;
                _active = true;
            }
        }

        public void TransitionTo(ServerOperationPhase nextPhase)
        {
            lock (_lock)
            {
                if (!_active || _stopwatch == null || !IsTrackableStartupPhase(nextPhase))
                {
                    return;
                }

                double now = _stopwatch.Elapsed.TotalSeconds;
                AccumulateCurrentLocked(now);
                _activePhase = nextPhase;
                _stageStartSeconds = now;
                if (!_durations.ContainsKey(nextPhase))
                {
                    _durations[nextPhase] = 0.0;
                }
            }
        }

        public void DiscardStage(ServerOperationPhase phase)
        {
            lock (_lock)
            {
                if (!_active || _stopwatch == null)
                {
                    return;
                }

                if (_activePhase == phase)
                {
                    _activePhase = ServerOperationPhase.Idle;
                    _stageStartSeconds = _stopwatch.Elapsed.TotalSeconds;
                }

                _durations.Remove(phase);
            }
        }

        public StartupTimingReport Complete(bool succeeded)
        {
            lock (_lock)
            {
                if (!_active || _stopwatch == null)
                {
                    return null;
                }

                double now = _stopwatch.Elapsed.TotalSeconds;
                AccumulateCurrentLocked(now);
                _stopwatch.Stop();
                _active = false;
                _activePhase = ServerOperationPhase.Idle;

                var stages = new List<StartupStageTiming>();
                double total = 0.0;
                foreach (var phase in CanonicalOrder)
                {
                    if (_durations.TryGetValue(phase, out double sec))
                    {
                        double clamped = Math.Max(0.0, sec);
                        stages.Add(new StartupStageTiming(phase, clamped));
                        total += clamped;
                    }
                }

                return stages.Count > 0 ? new StartupTimingReport(total, stages, succeeded) : null;
            }
        }

        public void Cancel()
        {
            lock (_lock)
            {
                _active = false;
                _activePhase = ServerOperationPhase.Idle;
                _durations.Clear();
                _stopwatch?.Stop();
            }
        }

        private void AccumulateCurrentLocked(double nowSeconds)
        {
            if (!IsTrackableStartupPhase(_activePhase))
            {
                return;
            }

            double delta = Math.Max(0.0, nowSeconds - _stageStartSeconds);
            if (_durations.TryGetValue(_activePhase, out double existing))
            {
                _durations[_activePhase] = existing + delta;
            }
            else
            {
                _durations[_activePhase] = delta;
            }
        }

        internal static bool IsTrackableStartupPhase(ServerOperationPhase phase)
        {
            return phase == ServerOperationPhase.PreparingEnvironment
                || phase == ServerOperationPhase.CheckingCache
                || phase == ServerOperationPhase.DownloadingPackages
                || phase == ServerOperationPhase.InstallingPackages
                || phase == ServerOperationPhase.StartingServer
                || phase == ServerOperationPhase.WaitingForServer
                || phase == ServerOperationPhase.ConnectingSession;
        }
    }

    /// <summary>
    /// Centralized, non-blocking monitor and lifecycle coordinator for the local MCP server,
    /// bridge connection state, startup progress, and package update checks.
    /// Shared by both the Unity main toolbar status bar and the MCP editor window so both
    /// stay synchronized without blocking the Unity main thread.
    /// </summary>
    internal static class McpServerStatusService
    {
        private const double IdleReachabilityPollSeconds = 2.0;
        private const double InitialUpdateCheckDelaySeconds = 3.0;
        private const double ManualUpdateFeedbackDurationSeconds = 3.5;
        private const string LastStartupTimingSessionKey = "MCPForUnity.LastStartupTiming";

        private static bool _isLocalServerReachable;
        private static bool _hasReachabilitySample;
        private static double _lastReachabilityPollTime = -999.0;
        private static bool _reachabilityProbeInFlight;
        private static int _consecutiveServerDownPolls;
        private static bool _sessionWasRunning;

        private static ServerOperationPhase _currentPhase = ServerOperationPhase.Idle;
        private static double _operationStartTime;
        private static int _phaseSequence;
        private static string _lastError;
        private static ServerErrorKind _lastErrorKind = ServerErrorKind.None;

        private static readonly StartupTimingRecorder _startupTimingRecorder = new StartupTimingRecorder();
        private static StartupTimingReport _lastStartupTiming;
        private static bool _startupTimingRestored;

        private static readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
        private static SynchronizationContext _mainThreadSyncContext;
        private static int _mainThreadDrainRegistered;

        internal static void EnsureMainThreadDispatchInitialized()
        {
            var currentCtx = SynchronizationContext.Current;
            if (currentCtx != null)
            {
                Volatile.Write(ref _mainThreadSyncContext, currentCtx);
            }

            if (Interlocked.CompareExchange(ref _mainThreadDrainRegistered, 1, 0) == 0)
            {
                EditorApplication.update += DrainMainThreadQueue;
            }
        }

        /// <summary>
        /// Safely marshals an action from any background thread onto the Unity main thread without
        /// mutating <see cref="EditorApplication.delayCall"/> off the main thread.
        /// </summary>
        internal static void PostToMainThread(Action action)
        {
            if (action == null)
            {
                return;
            }

            _mainThreadQueue.Enqueue(action);
            var ctx = Volatile.Read(ref _mainThreadSyncContext);
            if (ctx != null)
            {
                try
                {
                    ctx.Post(_ => DrainMainThreadQueue(), null);
                }
                catch
                {
                    // EditorApplication.update will still drain _mainThreadQueue on the next tick.
                }
            }
        }

        internal static void DrainMainThreadQueue()
        {
            while (_mainThreadQueue.TryDequeue(out var action))
            {
                try
                {
                    action?.Invoke();
                }
                catch (Exception ex)
                {
                    McpLog.Debug($"Main thread dispatch callback error: {ex.Message}");
                }
            }
        }

        private static UpdateCheckResult _latestUpdateResult;
        private static bool _isCheckingUpdates;
        private static bool _initialUpdateCheckScheduled;
        private static double _initialUpdateScheduledAt;
        private static bool _initialUpdateTimerSubscribed;
        private static bool _lastCheckWasManual;
        private static ManualUpdateCheckFeedback _manualUpdateFeedback = ManualUpdateCheckFeedback.None;
        private static double _manualUpdateFeedbackUntil;

        private static AutoUpdateState _autoUpdateState = AutoUpdateState.Idle;
        private static AutoUpdateStage _autoUpdateStage = AutoUpdateStage.None;
        private static string _autoUpdateTargetVersion;
        private static string _autoUpdateError;
        private static bool _pendingUpdateRestored;

        public static event Action OnStateChanged;
        public static event Action OnUpdateStateChanged;

        public static bool IsLocalServerReachable => _isLocalServerReachable;
        public static bool HasReachabilitySample => _hasReachabilitySample;
        public static int ConsecutiveServerDownPolls => _consecutiveServerDownPolls;
        public static ServerOperationPhase CurrentPhase => _currentPhase;
        public static bool IsOperationInProgress => _currentPhase != ServerOperationPhase.Idle;
        public static string LastError => _lastError;
        public static ServerErrorKind LastErrorKind => _lastErrorKind;

        public static ManualUpdateCheckFeedback ActiveManualUpdateFeedback
        {
            get
            {
                if (_isCheckingUpdates && _lastCheckWasManual)
                {
                    return ManualUpdateCheckFeedback.Checking;
                }

                if (_manualUpdateFeedback == ManualUpdateCheckFeedback.UpToDate
                    || _manualUpdateFeedback == ManualUpdateCheckFeedback.Failed)
                {
                    if (EditorApplication.timeSinceStartup < _manualUpdateFeedbackUntil)
                    {
                        return _manualUpdateFeedback;
                    }

                    _manualUpdateFeedback = ManualUpdateCheckFeedback.None;
                }

                return ManualUpdateCheckFeedback.None;
            }
        }

        public static bool IsStartingOperation =>
            _currentPhase == ServerOperationPhase.PreparingEnvironment
            || _currentPhase == ServerOperationPhase.CheckingCache
            || _currentPhase == ServerOperationPhase.DownloadingPackages
            || _currentPhase == ServerOperationPhase.InstallingPackages
            || _currentPhase == ServerOperationPhase.StartingServer
            || _currentPhase == ServerOperationPhase.WaitingForServer
            || _currentPhase == ServerOperationPhase.ConnectingSession;

        public static bool IsStoppingOperation =>
            _currentPhase == ServerOperationPhase.StoppingServer
            || _currentPhase == ServerOperationPhase.DisconnectingSession;

        public static double OperationElapsedSeconds =>
            IsOperationInProgress ? Math.Max(0.0, EditorApplication.timeSinceStartup - _operationStartTime) : 0.0;

        public static UpdateCheckResult LatestUpdateResult => _latestUpdateResult;
        public static bool IsCheckingUpdates => _isCheckingUpdates;
        public static bool HasCompletedUpdateCheck => _latestUpdateResult != null;
        public static bool LastUpdateCheckFailed => _latestUpdateResult != null && !_latestUpdateResult.CheckSucceeded;

        public static StartupTimingReport LastStartupTiming
        {
            get
            {
                if (!_startupTimingRestored)
                {
                    _startupTimingRestored = true;
                    try
                    {
                        string saved = SessionState.GetString(LastStartupTimingSessionKey, string.Empty);
                        if (!string.IsNullOrEmpty(saved))
                        {
                            _lastStartupTiming = StartupTimingReport.FromJson(saved);
                        }
                    }
                    catch { }
                }

                return _lastStartupTiming;
            }
        }

        public static AutoUpdateState CurrentAutoUpdateState
        {
            get
            {
                EnsurePendingUpdateStateRestored();
                return _autoUpdateState;
            }
        }

        public static AutoUpdateStage CurrentAutoUpdateStage
        {
            get
            {
                EnsurePendingUpdateStateRestored();
                return _autoUpdateStage;
            }
        }

        public static string AutoUpdateTargetVersion
        {
            get
            {
                EnsurePendingUpdateStateRestored();
                return _autoUpdateTargetVersion;
            }
        }

        public static string AutoUpdateError => _autoUpdateError;

        public static bool HasUpdateAvailable =>
            _latestUpdateResult != null
            && _latestUpdateResult.CheckSucceeded
            && _latestUpdateResult.UpdateAvailable
            && !string.IsNullOrEmpty(_latestUpdateResult.LatestVersion);

        private static void EnsurePendingUpdateStateRestored()
        {
            if (_pendingUpdateRestored || Application.isBatchMode)
            {
                return;
            }

            _pendingUpdateRestored = true;
            try
            {
                string currentVersion = AssetPathUtility.GetPackageVersion();
                var pending = McpPackageAutoUpdater.LoadPendingUpdate(currentVersion);
                if (pending != null)
                {
                    _autoUpdateState = AutoUpdateState.PendingRestart;
                    _autoUpdateStage = AutoUpdateStage.None;
                    _autoUpdateTargetVersion = pending.TargetVersion;
                    _autoUpdateError = null;
                }
            }
            catch
            {
                // Non-fatal: fall back to fresh state.
            }
        }

        private static void SaveStartupTiming(StartupTimingReport report)
        {
            _lastStartupTiming = report;
            _startupTimingRestored = true;
            try
            {
                if (report != null)
                {
                    SessionState.SetString(LastStartupTimingSessionKey, report.ToJson());
                }
                else
                {
                    SessionState.EraseString(LastStartupTimingSessionKey);
                }
            }
            catch { }
        }

        public static bool IsHttpLocalMode()
        {
            return EditorConfigurationCache.Instance.UseHttpTransport && !HttpEndpointUtility.IsRemoteScope();
        }

        public static bool IsHttpRemoteMode()
        {
            return EditorConfigurationCache.Instance.UseHttpTransport && HttpEndpointUtility.IsRemoteScope();
        }

        public static bool IsStdioMode()
        {
            return !EditorConfigurationCache.Instance.UseHttpTransport;
        }

        public static bool IsBridgeRunning()
        {
            try
            {
                return MCPServiceLocator.Bridge.IsRunning;
            }
            catch
            {
                return false;
            }
        }

        public static void ResetDownPollStreak()
        {
            _consecutiveServerDownPolls = 0;
        }

        public static void SyncSessionTransition(bool isBridgeRunning)
        {
            if (isBridgeRunning && !_sessionWasRunning)
            {
                _consecutiveServerDownPolls = 0;
                ClearError();
            }
            _sessionWasRunning = isBridgeRunning;
        }

        internal static void BeginExternalOperation(ServerOperationPhase phase, bool deferTimingRecording = false)
        {
            EnsureMainThreadDispatchInitialized();
            if (!IsOperationInProgress)
            {
                if (deferTimingRecording)
                {
                    _startupTimingRecorder.BeginDeferred();
                }
                else if (StartupTimingRecorder.IsTrackableStartupPhase(phase))
                {
                    _startupTimingRecorder.Begin(phase);
                }
                SetPhase(phase, resetStartTime: true, clearError: true, recordTiming: false);
            }
        }

        internal static void UpdateExternalPhase(ServerOperationPhase phase)
        {
            if (IsOperationInProgress)
            {
                // Even if UI display was already showing this phase (e.g. deferred timing start
                // displayed StartingServer while probing), ensure timing transitions into it.
                SetPhase(phase, recordTiming: true);
            }
        }

        internal static void DiscardExternalStage(ServerOperationPhase phase)
        {
            _startupTimingRecorder.DiscardStage(phase);
        }

        internal static void ReportExternalRuntimePrepStage(LocalRuntimePrepStage stage)
        {
            HandleRuntimePrepStage(stage);
        }

        internal static void EndExternalOperation(
            bool serverReachable,
            ServerErrorKind errorKind = ServerErrorKind.None,
            string errorMessage = null,
            bool? startupSucceeded = null)
        {
            _hasReachabilitySample = true;
            _isLocalServerReachable = serverReachable;
            if (serverReachable)
            {
                _consecutiveServerDownPolls = 0;
            }
            bool recordSuccess = startupSucceeded ?? serverReachable;
            if (errorKind != ServerErrorKind.None)
            {
                SetError(errorKind, errorMessage);
                _startupTimingRecorder.Cancel();
            }
            else if (recordSuccess)
            {
                var report = _startupTimingRecorder.Complete(succeeded: true);
                if (report != null)
                {
                    SaveStartupTiming(report);
                }
            }
            else
            {
                _startupTimingRecorder.Cancel();
            }
            SetPhase(ServerOperationPhase.Idle, recordTiming: false);
            RequestReachabilityRefresh(force: true);
        }

        /// <summary>
        /// Records a freshly observed local HTTP server reachability sample produced by another
        /// main-thread component (such as McpConnectionSection's async refresh) so the toolbar
        /// stays in sync without issuing a redundant socket probe.
        /// </summary>
        internal static void NotifyObservedLocalReachability(bool reachable)
        {
            if (!IsHttpLocalMode())
            {
                return;
            }

            _lastReachabilityPollTime = EditorApplication.timeSinceStartup;
            bool changed = !_hasReachabilitySample || _isLocalServerReachable != reachable;
            _hasReachabilitySample = true;
            _isLocalServerReachable = reachable;

            if (EditorApplication.isCompiling || EditorApplication.isUpdating || IsOperationInProgress)
            {
                _consecutiveServerDownPolls = 0;
            }
            else
            {
                _consecutiveServerDownPolls = reachable ? 0 : _consecutiveServerDownPolls + 1;
            }

            if (reachable && (_lastErrorKind == ServerErrorKind.StartFailed || _lastErrorKind == ServerErrorKind.ServerNotReady))
            {
                ClearError();
                changed = true;
            }
            else if (!reachable && _lastErrorKind == ServerErrorKind.StopFailed)
            {
                ClearError();
                changed = true;
            }

            if (changed)
            {
                NotifyStateChanged();
            }
        }

        /// <summary>
        /// Triggers a non-blocking background TCP reachability probe if the cached sample is stale.
        /// Never blocks the Unity main thread.
        /// </summary>
        public static void RequestReachabilityRefresh(bool force = false)
        {
            EnsureMainThreadDispatchInitialized();

            if (!IsHttpLocalMode())
            {
                if (_isLocalServerReachable || _consecutiveServerDownPolls != 0)
                {
                    _isLocalServerReachable = false;
                    _consecutiveServerDownPolls = 0;
                }
                return;
            }

            if (_reachabilityProbeInFlight)
            {
                return;
            }

            double now = EditorApplication.timeSinceStartup;
            if (!force && _hasReachabilitySample && (now - _lastReachabilityPollTime) < IdleReachabilityPollSeconds)
            {
                return;
            }

            _reachabilityProbeInFlight = true;
            _lastReachabilityPollTime = now;

            var server = MCPServiceLocator.Server;
            bool useConcreteAsync = server != null && server.GetType() == typeof(ServerManagementService);
            if (!useConcreteAsync)
            {
                // Only the built-in probe is known to be safe on a worker thread.
                bool syncReachable;
                try { syncReachable = server != null && server.IsLocalHttpServerReachable(); }
                catch { syncReachable = false; }
                _reachabilityProbeInFlight = false;
                ApplyReachabilitySample(syncReachable);
                return;
            }

            Task<bool> probeTask = ((ServerManagementService)server).IsLocalHttpServerReachableAsync(timeoutMs: 250);

            probeTask.ContinueWith(t =>
            {
                bool reachable = t.Status == TaskStatus.RanToCompletion && t.Result;
                PostToMainThread(() =>
                {
                    _reachabilityProbeInFlight = false;
                    ApplyReachabilitySample(reachable);
                });
            }, TaskScheduler.Default);
        }

        private static void ApplyReachabilitySample(bool reachable)
        {
            bool changed = !_hasReachabilitySample || _isLocalServerReachable != reachable;
            _hasReachabilitySample = true;
            _isLocalServerReachable = reachable;

            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                _consecutiveServerDownPolls = 0;
            }
            else
            {
                _consecutiveServerDownPolls = reachable ? 0 : _consecutiveServerDownPolls + 1;
            }

            // Clear stale errors that no longer match observed server state.
            if (reachable && (_lastErrorKind == ServerErrorKind.StartFailed || _lastErrorKind == ServerErrorKind.ServerNotReady))
            {
                ClearError();
                changed = true;
            }
            else if (!reachable && _lastErrorKind == ServerErrorKind.StopFailed)
            {
                ClearError();
                changed = true;
            }

            if (changed)
            {
                NotifyStateChanged();
            }
        }

        /// <summary>
        /// Starts the local HTTP server (using the persistent runtime when available) and
        /// automatically connects the WebSocket bridge once the port is accepting connections.
        /// Reports clean stage transitions without blocking the Unity main thread.
        /// </summary>
        public static async Task<bool> StartLocalServerAndConnectAsync(bool quiet = false, bool showDialogs = true)
        {
            EnsureMainThreadDispatchInitialized();

            if (IsOperationInProgress)
            {
                return false;
            }

            if (!IsHttpLocalMode())
            {
                return false;
            }

            string localBaseUrl = HttpEndpointUtility.GetLocalBaseUrl();
            if (!HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(localBaseUrl, out string policyError))
            {
                string errorMsg = policyError ?? "Local HTTP server URL is blocked by current security settings.";
                SetError(ServerErrorKind.PolicyBlocked, errorMsg);
                McpLog.Warn($"Start server blocked by local URL security policy: {errorMsg}");
                if (showDialogs)
                {
                    EditorUtility.DisplayDialog("Cannot Start HTTP Server", errorMsg, "OK");
                }
                NotifyStateChanged();
                return false;
            }

            // Manual start takes ownership over any pending reload-resume or auto-start reconnect.
            HttpAutoStartHandler.CancelPendingReconnect();
            HttpBridgeReloadHandler.CancelPendingResume();

            // Show "Starting…" immediately in the UI, but defer stage timing until the first real
            // pipeline stage starts so pre-flight reachability probing does not inflate StartingServer.
            _startupTimingRecorder.BeginDeferred();
            SetPhase(ServerOperationPhase.StartingServer, resetStartTime: true, clearError: true, recordTiming: false);

            bool succeeded = false;
            try
            {
                var server = MCPServiceLocator.Server;
                var bridge = MCPServiceLocator.Bridge;
                bool useConcreteAsync = server != null && server.GetType() == typeof(ServerManagementService);
                var concreteServer = useConcreteAsync ? (ServerManagementService)server : null;

                // If server is already up, skip launch and just connect the bridge session.
                bool alreadyReachable = useConcreteAsync
                    ? await concreteServer.IsLocalHttpServerReachableAsync(timeoutMs: 150)
                    : server.IsLocalHttpServerReachable();

                if (alreadyReachable)
                {
                    _isLocalServerReachable = true;
                    _hasReachabilitySample = true;
                    _consecutiveServerDownPolls = 0;
                    SetPhase(ServerOperationPhase.ConnectingSession);
                    bool connectedExisting = await ConnectBridgeAndVerifyAsync(bridge);
                    if (!connectedExisting)
                    {
                        SetError(ServerErrorKind.ConnectFailed, GetLastBridgeError());
                    }
                    succeeded = connectedExisting;
                    return connectedExisting;
                }

                bool launched;
                if (useConcreteAsync)
                {
                    launched = await concreteServer.StartLocalHttpServerAsync(
                        quiet: quiet,
                        onRuntimePrepStage: HandleRuntimePrepStage,
                        onLaunchingProcess: () => SetPhase(ServerOperationPhase.StartingServer),
                        skipInitialReachabilityCheck: true);
                }
                else
                {
                    SetPhase(ServerOperationPhase.StartingServer);
                    launched = server.StartLocalHttpServer(quiet: quiet);
                }

                if (!launched)
                {
                    SetError(ServerErrorKind.StartFailed, "Server failed to start");
                    McpLog.Warn("Failed to start local HTTP server");
                    return false;
                }

                bool usedPersistentRuntime = concreteServer != null && concreteServer.LastLaunchUsedPersistentRuntime;
                long logStartOffset = concreteServer != null ? concreteServer.LastLaunchLogStartOffset : 0;

                SetPhase(ServerOperationPhase.WaitingForServer);
                succeeded = await WaitForServerAndConnectAsync(
                    server,
                    concreteServer,
                    bridge,
                    usedPersistentRuntime,
                    logStartOffset);
                return succeeded;
            }
            catch (Exception ex)
            {
                SetError(ServerErrorKind.Custom, ex.Message);
                McpLog.Error($"HTTP server start failed: {ex.Message}");
                if (showDialogs)
                {
                    EditorUtility.DisplayDialog("Error", $"Failed to start local HTTP server:\n\n{ex.Message}", "OK");
                }
                return false;
            }
            finally
            {
                if (succeeded)
                {
                    var report = _startupTimingRecorder.Complete(succeeded: true);
                    if (report != null)
                    {
                        SaveStartupTiming(report);
                    }
                }
                else
                {
                    _startupTimingRecorder.Cancel();
                }

                SetPhase(ServerOperationPhase.Idle, recordTiming: false);
                RequestReachabilityRefresh(force: true);
            }
        }

        private static void HandleRuntimePrepStage(LocalRuntimePrepStage stage)
        {
            var mapped = stage switch
            {
                LocalRuntimePrepStage.PreparingEnvironment => ServerOperationPhase.PreparingEnvironment,
                LocalRuntimePrepStage.CheckingLocalCache => ServerOperationPhase.CheckingCache,
                LocalRuntimePrepStage.DownloadingPackages => ServerOperationPhase.DownloadingPackages,
                LocalRuntimePrepStage.InstallingPackages => ServerOperationPhase.InstallingPackages,
                _ => ServerOperationPhase.StartingServer
            };

            // Record exact stage timing immediately on the callback thread; dispatch UI update
            // to the main thread guarded by sequence number so stale callbacks cannot regress phases.
            _startupTimingRecorder.TransitionTo(mapped);
            int seq = Interlocked.Increment(ref _phaseSequence);

            PostToMainThread(() =>
            {
                if (IsOperationInProgress && Volatile.Read(ref _phaseSequence) == seq && _currentPhase != mapped)
                {
                    SetPhase(mapped, recordTiming: false);
                }
            });
        }

        private static async Task<bool> WaitForServerAndConnectAsync(
            IServerManagementService server,
            ServerManagementService concreteServer,
            IBridgeControlService bridge,
            bool usedPersistentRuntime,
            long logStartOffset)
        {
            string url = HttpEndpointUtility.GetLocalBaseUrl();
            string launchLogPath = server.GetLocalHttpServerLaunchLogPath();
            var hardCap = TimeSpan.FromMinutes(5);
            double waitStart = EditorApplication.timeSinceStartup;
            double lastLogCheckTime = waitStart;

            while (true)
            {
                bool reachable = concreteServer != null
                    ? await concreteServer.IsLocalHttpServerReachableAsync(timeoutMs: 120)
                    : server.IsLocalHttpServerReachable();

                if (reachable)
                {
                    _isLocalServerReachable = true;
                    _hasReachabilitySample = true;
                    _consecutiveServerDownPolls = 0;

                    McpLog.Info($"Server ready on {url}");
                    SetPhase(ServerOperationPhase.ConnectingSession);

                    if (await ConnectBridgeAndVerifyAsync(bridge))
                    {
                        return true;
                    }
                }

                bool processAlive = server.IsManagedServerLaunchProcessAlive();
                double elapsed = EditorApplication.timeSinceStartup - waitStart;

                if ((!processAlive && elapsed > 1.0) || elapsed > hardCap.TotalSeconds)
                {
                    // Last-resort connect attempt in case reachability detection missed a live server.
                    SetPhase(ServerOperationPhase.ConnectingSession);
                    if (await ConnectBridgeAndVerifyAsync(bridge))
                    {
                        _isLocalServerReachable = true;
                        _hasReachabilitySample = true;
                        _consecutiveServerDownPolls = 0;
                        return true;
                    }

                    SetError(ServerErrorKind.ServerNotReady, "Server did not become ready");
                    server.LogLocalHttpServerLaunchFailure();
                    return false;
                }

                // Best-effort: only inspect launch log during uvx fallback (direct persistent runtime
                // launches never download or install packages after Process.Start).
                double now = EditorApplication.timeSinceStartup;
                if (!usedPersistentRuntime && now - lastLogCheckTime >= 0.6 && !string.IsNullOrEmpty(launchLogPath))
                {
                    lastLogCheckTime = now;
                    UpdatePhaseFromLaunchLog(launchLogPath, logStartOffset);
                }

                await Task.Delay(100);
            }
        }

        private static void UpdatePhaseFromLaunchLog(string launchLogPath, long startOffset)
        {
            try
            {
                if (!File.Exists(launchLogPath))
                {
                    return;
                }

                using var fs = new FileStream(launchLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long effectiveOffset = Math.Max(0L, startOffset);
                if (fs.Length <= effectiveOffset)
                {
                    return;
                }

                long readStart = Math.Max(effectiveOffset, fs.Length - 4096);
                fs.Seek(readStart, SeekOrigin.Begin);
                using var reader = new StreamReader(fs);
                string tail = reader.ReadToEnd();

                var nextPhase = ParseUvxLaunchLogPhase(tail, _currentPhase);
                if (nextPhase.HasValue && nextPhase.Value != _currentPhase)
                {
                    SetPhase(nextPhase.Value);
                }
            }
            catch
            {
                // Ignore transient log read errors while child process writes.
            }
        }

        /// <summary>
        /// Parses uvx fallback output appended after process launch without ever regressing
        /// WaitingForServer back to StartingServer once the Python server itself begins booting.
        /// </summary>
        internal static ServerOperationPhase? ParseUvxLaunchLogPhase(string tail, ServerOperationPhase currentPhase)
        {
            if (string.IsNullOrEmpty(tail))
            {
                return null;
            }

            if (tail.IndexOf("Starting FastMCP", StringComparison.OrdinalIgnoreCase) >= 0
                || tail.IndexOf("Uvicorn", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                // Server process is now booting Python/Uvicorn; if uvx was previously downloading
                // or installing, advance cleanly to WaitingForServer (never regress to StartingServer).
                if (currentPhase == ServerOperationPhase.DownloadingPackages
                    || currentPhase == ServerOperationPhase.InstallingPackages)
                {
                    return ServerOperationPhase.WaitingForServer;
                }

                return null;
            }

            if (tail.IndexOf("Installing", StringComparison.OrdinalIgnoreCase) >= 0
                || tail.IndexOf("Prepared", StringComparison.OrdinalIgnoreCase) >= 0
                || tail.IndexOf("Building", StringComparison.OrdinalIgnoreCase) >= 0
                || tail.IndexOf("Installed", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (currentPhase == ServerOperationPhase.WaitingForServer
                    || currentPhase == ServerOperationPhase.DownloadingPackages)
                {
                    return ServerOperationPhase.InstallingPackages;
                }

                return null;
            }

            if (tail.IndexOf("Downloading", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (currentPhase == ServerOperationPhase.WaitingForServer)
                {
                    return ServerOperationPhase.DownloadingPackages;
                }
            }

            return null;
        }

        private static async Task<bool> ConnectBridgeAndVerifyAsync(IBridgeControlService bridge)
        {
            bool started = await bridge.StartAsync();
            if (!started)
            {
                return false;
            }

            ClearError();
            McpLog.Info("Session connected");
            MCPForUnityEditorWindow.RequestHealthVerification();
            NotifyStateChanged();
            return true;
        }

        /// <summary>
        /// Stops the local HTTP server and disconnects the active HTTP bridge session.
        /// </summary>
        public static async Task<bool> StopLocalServerAsync(bool showDialogs = true)
        {
            if (IsOperationInProgress)
            {
                return false;
            }

            SetPhase(ServerOperationPhase.StoppingServer, resetStartTime: true, clearError: true);

            try
            {
                HttpAutoStartHandler.CancelPendingReconnect();
                HttpBridgeReloadHandler.CancelPendingResume();

                var server = MCPServiceLocator.Server;
                var bridge = MCPServiceLocator.Bridge;
                bool stopped = await McpConnectionSection.StopHttpServerAsync(server, bridge);

                if (!stopped)
                {
                    // If the server had already exited externally before our background poll
                    // refreshed, clean up the orphaned bridge session instead of reporting an error.
                    bool stillReachable = server != null && server.GetType() == typeof(ServerManagementService)
                        ? await ((ServerManagementService)server).IsLocalHttpServerReachableAsync(timeoutMs: 150)
                        : server != null && server.IsLocalHttpServerReachable();

                    if (!stillReachable)
                    {
                        if (bridge.ActiveMode == TransportMode.Http && bridge.IsRunning)
                        {
                            await bridge.StopAsync();
                        }
                        stopped = true;
                    }
                }

                if (stopped)
                {
                    _isLocalServerReachable = false;
                    _hasReachabilitySample = true;
                    _consecutiveServerDownPolls = 0;
                    SaveStartupTiming(null);
                    McpLog.Info("Server stopped");
                }
                else
                {
                    SetError(ServerErrorKind.StopFailed, "Could not stop server");
                    McpLog.Warn("Could not confirm HTTP server shutdown. If you started it manually, stop it in its terminal.");
                }

                return stopped;
            }
            catch (Exception ex)
            {
                SetError(ServerErrorKind.Custom, ex.Message);
                McpLog.Error($"Failed to stop local HTTP server: {ex.Message}");
                if (showDialogs)
                {
                    EditorUtility.DisplayDialog("Error", $"Failed to stop local HTTP server:\n\n{ex.Message}", "OK");
                }
                return false;
            }
            finally
            {
                SetPhase(ServerOperationPhase.Idle);
                RequestReachabilityRefresh(force: true);
            }
        }

        public static async Task<bool> RestartLocalServerAsync(bool quiet = true, bool showDialogs = false)
        {
            if (IsOperationInProgress)
            {
                return false;
            }

            if (_isLocalServerReachable)
            {
                bool stopped = await StopLocalServerAsync(showDialogs: showDialogs);
                if (!stopped)
                {
                    return false;
                }
            }

            return await StartLocalServerAndConnectAsync(quiet: quiet, showDialogs: showDialogs);
        }

        /// <summary>
        /// Connects or disconnects the MCP bridge session (for HTTP Remote, Stdio, or
        /// connecting to an already-running HTTP Local server).
        /// </summary>
        public static async Task<bool> ToggleBridgeSessionAsync(bool showDialogs = true)
        {
            if (IsOperationInProgress)
            {
                return false;
            }

            var bridge = MCPServiceLocator.Bridge;
            bool wasRunning = bridge.IsRunning;

            if (!wasRunning)
            {
                _startupTimingRecorder.Begin(ServerOperationPhase.ConnectingSession);
            }

            SetPhase(
                wasRunning ? ServerOperationPhase.DisconnectingSession : ServerOperationPhase.ConnectingSession,
                resetStartTime: true,
                clearError: true,
                recordTiming: false);

            bool connected = false;
            try
            {
                if (wasRunning)
                {
                    try { EditorPrefs.DeleteKey(EditorPrefKeys.ResumeStdioAfterReload); } catch { }
                    HttpBridgeReloadHandler.CancelPendingResume();
                    HttpAutoStartHandler.CancelPendingReconnect();

                    await bridge.StopAsync();
                    return true;
                }

                if (IsHttpRemoteMode())
                {
                    if (string.IsNullOrEmpty(EditorPrefs.GetString(EditorPrefKeys.ApiKey, string.Empty)))
                    {
                        SetError(ServerErrorKind.ApiKeyRequired, "API key required");
                        if (showDialogs)
                        {
                            EditorUtility.DisplayDialog("Connection Blocked", "An API key is required for HTTP Remote.", "OK");
                        }
                        return false;
                    }

                    if (!HttpEndpointUtility.IsCurrentRemoteUrlAllowed(out string remotePolicyError))
                    {
                        string msg = remotePolicyError ?? "HTTP Remote URL is blocked by current security settings.";
                        SetError(ServerErrorKind.PolicyBlocked, msg);
                        if (showDialogs)
                        {
                            EditorUtility.DisplayDialog("Connection Blocked", msg, "OK");
                        }
                        return false;
                    }
                }
                else if (IsHttpLocalMode())
                {
                    if (!HttpEndpointUtility.IsHttpLocalUrlAllowedForLaunch(HttpEndpointUtility.GetLocalBaseUrl(), out string localPolicyError))
                    {
                        string msg = localPolicyError ?? "HTTP Local URL is blocked by current security settings.";
                        SetError(ServerErrorKind.PolicyBlocked, msg);
                        if (showDialogs)
                        {
                            EditorUtility.DisplayDialog("Connection Blocked", msg, "OK");
                        }
                        return false;
                    }
                }

                HttpBridgeReloadHandler.CancelPendingResume();
                HttpAutoStartHandler.CancelPendingReconnect();

                bool started = await bridge.StartAsync();
                if (started)
                {
                    connected = true;
                    MCPForUnityEditorWindow.RequestHealthVerification();
                    return true;
                }

                string errorMsg = GetLastBridgeError();
                SetError(ServerErrorKind.ConnectFailed, errorMsg);
                if (showDialogs)
                {
                    EditorUtility.DisplayDialog("Connection Failed", errorMsg, "OK");
                }
                else
                {
                    McpLog.Warn($"Failed to start MCP bridge: {errorMsg}");
                }
                return false;
            }
            catch (Exception ex)
            {
                SetError(ServerErrorKind.Custom, ex.Message);
                McpLog.Error($"Connection toggle failed: {ex.Message}");
                if (showDialogs)
                {
                    EditorUtility.DisplayDialog("Connection Error", $"Failed to toggle the MCP connection:\n\n{ex.Message}", "OK");
                }
                return false;
            }
            finally
            {
                if (!wasRunning)
                {
                    if (connected)
                    {
                        var report = _startupTimingRecorder.Complete(succeeded: true);
                        if (report != null)
                        {
                            SaveStartupTiming(report);
                        }
                    }
                    else
                    {
                        _startupTimingRecorder.Cancel();
                    }
                }

                SetPhase(ServerOperationPhase.Idle, recordTiming: false);
                NotifyStateChanged();
            }
        }

        private static string GetLastBridgeError()
        {
            var mode = EditorConfigurationCache.Instance.UseHttpTransport
                ? TransportMode.Http
                : TransportMode.Stdio;
            var state = MCPServiceLocator.TransportManager.GetState(mode);
            return state?.Error
                ?? "Failed to connect to the MCP server.";
        }

        /// <summary>
        /// Schedules a single lightweight background update check after editor idle so
        /// startup and window opening are never slowed down.
        /// </summary>
        public static void EnsureInitialUpdateCheckScheduled()
        {
            if (Application.isBatchMode || _initialUpdateCheckScheduled)
            {
                return;
            }

            _initialUpdateCheckScheduled = true;
            EnsurePendingUpdateStateRestored();

            // Instant cache hit check on main thread (0ms, no network).
            string currentVersion = AssetPathUtility.GetPackageVersion();
            if (!string.IsNullOrEmpty(currentVersion) && currentVersion != "unknown")
            {
                var cached = MCPServiceLocator.Updates.TryGetCachedResult(currentVersion);
                if (cached != null)
                {
                    _latestUpdateResult = cached;
                    if (cached.CheckSucceeded && cached.UpdateAvailable)
                    {
                        TryStartAutoUpdate(cached, forceRetry: false);
                    }
                    NotifyUpdateStateChanged();
                    return;
                }
            }

            // Defer network fetch briefly so it never competes with editor startup.
            _initialUpdateScheduledAt = EditorApplication.timeSinceStartup + InitialUpdateCheckDelaySeconds;
            if (!_initialUpdateTimerSubscribed)
            {
                _initialUpdateTimerSubscribed = true;
                EditorApplication.update += PollDeferredInitialUpdateCheck;
            }
        }

        private static void PollDeferredInitialUpdateCheck()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                return;
            }

            if (EditorApplication.timeSinceStartup < _initialUpdateScheduledAt)
            {
                return;
            }

            _initialUpdateTimerSubscribed = false;
            EditorApplication.update -= PollDeferredInitialUpdateCheck;
            CheckForUpdatesAsync(forceRefresh: false);
        }

        /// <summary>
        /// Runs a non-blocking background update check and notifies both the toolbar and window.
        /// Must be called on the Unity main thread.
        /// </summary>
        public static void CheckForUpdatesAsync(bool forceRefresh = false)
        {
            if (_isCheckingUpdates)
            {
                return;
            }

            string currentVersion = AssetPathUtility.GetPackageVersion();
            if (string.IsNullOrEmpty(currentVersion) || currentVersion == "unknown")
            {
                _latestUpdateResult = null;
                NotifyUpdateStateChanged();
                return;
            }

            var updateService = MCPServiceLocator.Updates;
            if (forceRefresh)
            {
                updateService.ClearCache();
            }
            else
            {
                var cached = updateService.TryGetCachedResult(currentVersion);
                if (cached != null)
                {
                    _latestUpdateResult = cached;
                    if (cached.CheckSucceeded && cached.UpdateAvailable)
                    {
                        TryStartAutoUpdate(cached, forceRetry: false);
                    }
                    NotifyUpdateStateChanged();
                    return;
                }
            }

            // Capture all main-thread-only metadata before switching to a worker thread.
            var concreteUpdateService = updateService as PackageUpdateService;
            string vpmListingUrl = null;
            string vpmPackageName = null;
            bool isVpm = concreteUpdateService != null
                && concreteUpdateService.TryGetVpmUpdateInfo(out vpmListingUrl, out vpmPackageName);
            string capturedVpmUrl = isVpm ? vpmListingUrl : null;
            string capturedVpmPackage = isVpm ? vpmPackageName : null;

            bool isGit = !isVpm && updateService.IsGitInstallation();
            string gitBranch = isGit ? updateService.GetGitUpdateBranch(currentVersion) : "main";

            EnsureMainThreadDispatchInitialized();

            _isCheckingUpdates = true;
            _lastCheckWasManual = forceRefresh;
            if (forceRefresh)
            {
                _manualUpdateFeedback = ManualUpdateCheckFeedback.Checking;
                _manualUpdateFeedbackUntil = 0;
            }
            NotifyUpdateStateChanged();

            Task.Run(() =>
            {
                try
                {
                    if (isVpm && concreteUpdateService != null)
                    {
                        return concreteUpdateService.FetchAndCompareVpm(currentVersion, capturedVpmUrl, capturedVpmPackage);
                    }

                    return updateService.FetchAndCompare(currentVersion, isGit, gitBranch);
                }
                catch (Exception ex)
                {
                    McpLog.Info($"Package update check skipped: {ex.Message}");
                    return new UpdateCheckResult
                    {
                        CheckSucceeded = false,
                        UpdateAvailable = false,
                        Message = ex.Message
                    };
                }
            }).ContinueWith(t =>
            {
                var result = t.Status == TaskStatus.RanToCompletion
                    ? t.Result
                    : new UpdateCheckResult
                    {
                        CheckSucceeded = false,
                        UpdateAvailable = false,
                        Message = t.Exception?.GetBaseException()?.Message ?? "Update check failed."
                    };

                PostToMainThread(() =>
                {
                    _isCheckingUpdates = false;

                    if (result != null && result.CheckSucceeded && !string.IsNullOrEmpty(result.LatestVersion))
                    {
                        updateService.CacheFetchResult(currentVersion, result.LatestVersion);
                        _latestUpdateResult = result;
                    }
                    else if (_lastCheckWasManual || _latestUpdateResult == null)
                    {
                        _latestUpdateResult = result;
                    }

                    bool triggeredManual = _lastCheckWasManual;
                    if (triggeredManual)
                    {
                        if (result != null && result.CheckSucceeded)
                        {
                            if (result.UpdateAvailable)
                            {
                                _manualUpdateFeedback = ManualUpdateCheckFeedback.None;
                                _manualUpdateFeedbackUntil = 0;
                                McpLog.Info($"Update available: v{result.LatestVersion} (current: v{currentVersion})");
                            }
                            else
                            {
                                _manualUpdateFeedback = ManualUpdateCheckFeedback.UpToDate;
                                _manualUpdateFeedbackUntil = EditorApplication.timeSinceStartup + ManualUpdateFeedbackDurationSeconds;
                                McpLog.Info($"MCP for Unity is up to date (v{currentVersion}).");
                            }
                        }
                        else
                        {
                            _manualUpdateFeedback = ManualUpdateCheckFeedback.Failed;
                            _manualUpdateFeedbackUntil = EditorApplication.timeSinceStartup + ManualUpdateFeedbackDurationSeconds;
                            McpLog.Warn("Could not check for updates right now. Please try again later.");
                        }
                    }

                    _lastCheckWasManual = false;

                    if (result != null && result.CheckSucceeded && result.UpdateAvailable && !string.IsNullOrEmpty(result.LatestVersion))
                    {
                        TryStartAutoUpdate(result, forceRetry: triggeredManual);
                    }

                    NotifyUpdateStateChanged();
                });
            }, TaskScheduler.Default);
        }

        /// <summary>
        /// Automatically downloads, verifies, and stages an embedded VPM update in the background
        /// without interrupting the active Unity session. No-op for local dev checkouts, UPM Git,
        /// or Asset Store installs. Must be called on the Unity main thread.
        /// </summary>
        private static void TryStartAutoUpdate(UpdateCheckResult result, bool forceRetry)
        {
            if (Application.isBatchMode || result == null || !result.CheckSucceeded || !result.UpdateAvailable || string.IsNullOrEmpty(result.LatestVersion))
            {
                return;
            }

            EnsurePendingUpdateStateRestored();

            if (_autoUpdateState == AutoUpdateState.Updating)
            {
                return;
            }

            var updateService = MCPServiceLocator.Updates;
            if (_autoUpdateState == AutoUpdateState.PendingRestart
                && !string.IsNullOrEmpty(_autoUpdateTargetVersion)
                && !updateService.IsNewerVersion(result.LatestVersion, _autoUpdateTargetVersion))
            {
                // Already staged this version (or newer); wait for editor restart.
                return;
            }

            if (!forceRetry
                && _autoUpdateState == AutoUpdateState.Failed
                && string.Equals(_autoUpdateTargetVersion, result.LatestVersion, StringComparison.Ordinal))
            {
                // Avoid infinite automatic retry loops for the same failed version.
                return;
            }

            if (!McpPackageAutoUpdater.CanAutoUpdateInstalledVpmPackage(
                    out string targetPackagePath,
                    out string packageName,
                    out string listingUrl,
                    out _))
            {
                return;
            }

            string currentVersion = AssetPathUtility.GetPackageVersion();
            string projectRoot = McpPackageAutoUpdater.GetProjectRoot();
            string updateLogPath = McpPackageAutoUpdater.GetUpdateLogPath(projectRoot);
            var concreteUpdates = updateService as PackageUpdateService ?? new PackageUpdateService();

            // Capture uv path & PATH prepend on the main thread for optional runtime pre-warming.
            string uvPath = null;
            string extraPathPrepend = null;
            try
            {
                var cmdBuilder = new ServerCommandBuilder();
                string uvxPath = MCPServiceLocator.Paths.GetUvxPath();
                if (!string.IsNullOrWhiteSpace(uvxPath))
                {
                    uvPath = cmdBuilder.BuildUvPathFromUvx(uvxPath);
                }
                extraPathPrepend = cmdBuilder.GetPlatformSpecificPathPrepend();
            }
            catch { }

            EnsureMainThreadDispatchInitialized();

            VpmPackageReleaseInfo initialRelease = result.VpmRelease;
            string targetVersion = result.LatestVersion;

            _autoUpdateState = AutoUpdateState.Updating;
            _autoUpdateStage = initialRelease != null ? AutoUpdateStage.DownloadingPackage : AutoUpdateStage.FetchingMetadata;
            _autoUpdateTargetVersion = targetVersion;
            _autoUpdateError = null;
            NotifyUpdateStateChanged();

            Task.Run(async () =>
            {
                try
                {
                    VpmPackageReleaseInfo release = initialRelease;
                    if (release == null || !string.Equals(release.Version, targetVersion, StringComparison.Ordinal))
                    {
                        ReportAutoUpdateStage(AutoUpdateStage.FetchingMetadata);
                        release = concreteUpdates.FetchVpmReleaseInfo(currentVersion, listingUrl, packageName);
                        if (release == null)
                        {
                            return new AutoUpdateStageResult
                            {
                                Success = false,
                                TargetVersion = targetVersion,
                                Error = "Could not load update package metadata."
                            };
                        }
                    }

                    return await McpPackageAutoUpdater.StageVpmUpdateAsync(
                        projectRoot: projectRoot,
                        targetPackagePath: targetPackagePath,
                        currentVersion: currentVersion,
                        release: release,
                        uvPath: uvPath,
                        extraPathPrepend: extraPathPrepend,
                        updateLogPath: updateLogPath,
                        onStageChanged: ReportAutoUpdateStage).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return new AutoUpdateStageResult
                    {
                        Success = false,
                        TargetVersion = targetVersion,
                        Error = ex.Message
                    };
                }
            }).ContinueWith(t =>
            {
                var stageResult = t.Status == TaskStatus.RanToCompletion
                    ? t.Result
                    : new AutoUpdateStageResult
                    {
                        Success = false,
                        TargetVersion = targetVersion,
                        Error = t.Exception?.GetBaseException()?.Message ?? "Update failed."
                    };

                PostToMainThread(() =>
                {
                    if (stageResult != null && stageResult.Success)
                    {
                        string stagedVersion = stageResult.TargetVersion ?? targetVersion;
                        _autoUpdateState = AutoUpdateState.PendingRestart;
                        _autoUpdateStage = AutoUpdateStage.None;
                        _autoUpdateTargetVersion = stagedVersion;
                        _autoUpdateError = null;

                        if (!string.IsNullOrEmpty(stagedVersion)
                            && !string.Equals(stagedVersion, targetVersion, StringComparison.Ordinal))
                        {
                            updateService.CacheFetchResult(currentVersion, stagedVersion);
                            if (_latestUpdateResult != null)
                            {
                                _latestUpdateResult.LatestVersion = stagedVersion;
                            }
                        }

                        McpLog.Info($"MCP for Unity v{_autoUpdateTargetVersion} is ready. Restart Unity to apply the update.");
                    }
                    else
                    {
                        // If an earlier update was already staged on disk, keep PendingRestart intact
                        // so the user still sees "Restart needed" instead of hiding a ready update.
                        var existingPending = McpPackageAutoUpdater.LoadPendingUpdate(currentVersion, projectRoot);
                        if (existingPending != null)
                        {
                            _autoUpdateState = AutoUpdateState.PendingRestart;
                            _autoUpdateStage = AutoUpdateStage.None;
                            _autoUpdateTargetVersion = existingPending.TargetVersion;
                            _autoUpdateError = null;
                            McpLog.Info($"Keeping staged update v{existingPending.TargetVersion} ready for restart (newer version v{targetVersion} could not be staged: {stageResult?.Error}).");
                        }
                        else if (stageResult != null && stageResult.SkippedUnsatisfiedDependencies)
                        {
                            _autoUpdateState = AutoUpdateState.Idle;
                            _autoUpdateStage = AutoUpdateStage.None;
                            _autoUpdateError = null;
                            McpLog.Info($"Update v{targetVersion} requires additional dependencies; please update via package manager.");
                        }
                        else
                        {
                            _autoUpdateState = AutoUpdateState.Failed;
                            _autoUpdateStage = AutoUpdateStage.None;
                            _autoUpdateError = stageResult?.Error ?? "Update failed.";
                            McpLog.Warn($"Automatic update to v{targetVersion} failed: {_autoUpdateError}");
                        }
                    }

                    NotifyUpdateStateChanged();
                });
            }, TaskScheduler.Default);
        }

        private static void ReportAutoUpdateStage(AutoUpdateStage stage)
        {
            PostToMainThread(() =>
            {
                if (_autoUpdateState == AutoUpdateState.Updating && _autoUpdateStage != stage)
                {
                    _autoUpdateStage = stage;
                    NotifyUpdateStateChanged();
                }
            });
        }

        public static void RetryAutoUpdate()
        {
            if (_latestUpdateResult != null && _latestUpdateResult.CheckSucceeded && _latestUpdateResult.UpdateAvailable)
            {
                TryStartAutoUpdate(_latestUpdateResult, forceRetry: true);
            }
            else
            {
                CheckForUpdatesAsync(forceRefresh: true);
            }
        }

        public static void RestartEditorToApplyUpdate()
        {
            McpPackageAutoUpdater.RestartEditorToApplyUpdate();
        }

        public static string GetUpdatePageUrl()
        {
            if (MCPServiceLocator.Updates is PackageUpdateService concrete)
            {
                return concrete.GetUpdatePageUrl();
            }
            return "https://github.com/CoplayDev/unity-mcp/releases";
        }

        private static void SetError(ServerErrorKind kind, string detail)
        {
            _lastErrorKind = kind;
            _lastError = detail;
        }

        private static void ClearError()
        {
            _lastErrorKind = ServerErrorKind.None;
            _lastError = null;
        }

        private static void SetPhase(
            ServerOperationPhase phase,
            bool resetStartTime = false,
            bool clearError = false,
            bool recordTiming = true)
        {
            Interlocked.Increment(ref _phaseSequence);

            if (recordTiming && StartupTimingRecorder.IsTrackableStartupPhase(phase))
            {
                _startupTimingRecorder.TransitionTo(phase);
            }

            if (resetStartTime)
            {
                _operationStartTime = EditorApplication.timeSinceStartup;
            }

            if (clearError)
            {
                ClearError();
            }

            bool changed = _currentPhase != phase || resetStartTime || clearError;
            _currentPhase = phase;
            if (changed)
            {
                NotifyStateChanged();
            }
        }

        internal static void NotifyStateChanged()
        {
            try { OnStateChanged?.Invoke(); } catch { }
        }

        private static void NotifyUpdateStateChanged()
        {
            try { OnUpdateStateChanged?.Invoke(); } catch { }
        }
    }
}
