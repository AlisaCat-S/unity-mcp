using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnity.Editor.Windows
{
    internal enum ToolbarVisualStateKind
    {
        Stopped,
        RunningIdle,
        Connected,
        Busy,
        Error
    }

    internal readonly struct ToolbarDisplayModel
    {
        public readonly ToolbarVisualStateKind Kind;
        public readonly string StatusText;
        public readonly string StatusTooltip;
        public readonly string ActionText;
        public readonly string ActionTooltip;
        public readonly bool ActionEnabled;
        public readonly bool ShowUpdateHighlight;
        public readonly bool ShowUpdateBadge;
        public readonly string UpdateVersion;

        public ToolbarDisplayModel(
            ToolbarVisualStateKind kind,
            string statusText,
            string statusTooltip,
            string actionText,
            string actionTooltip,
            bool actionEnabled,
            bool showUpdateHighlight,
            string updateVersion,
            bool? showUpdateBadge = null)
        {
            Kind = kind;
            StatusText = statusText;
            StatusTooltip = statusTooltip;
            ActionText = actionText;
            ActionTooltip = actionTooltip;
            ActionEnabled = actionEnabled;
            ShowUpdateHighlight = showUpdateHighlight;
            ShowUpdateBadge = showUpdateBadge ?? showUpdateHighlight;
            UpdateVersion = updateVersion;
        }
    }

    /// <summary>
    /// Pure presentation model builder for the Unity main toolbar MCP status bar.
    /// Kept separate from [InitializeOnLoad] so unit tests can exercise all state transitions
    /// without invoking Editor UI initialization hooks.
    /// </summary>
    internal static class McpToolbarStatusBarModel
    {
        internal static string FormatErrorMessage(bool zh, ServerErrorKind errorKind, string fallbackDetail)
        {
            return errorKind switch
            {
                ServerErrorKind.StartFailed => zh ? "启动服务器失败" : "Failed to start server",
                ServerErrorKind.ServerNotReady => zh ? "服务器未能就绪" : "Server did not become ready",
                ServerErrorKind.StopFailed => zh ? "无法停止服务器" : "Could not stop server",
                ServerErrorKind.ConnectFailed => zh ? "连接服务器失败" : "Failed to connect",
                ServerErrorKind.ApiKeyRequired => zh ? "需要先配置 API 密钥" : "API key required",
                ServerErrorKind.PolicyBlocked => zh ? "当前安全设置不允许此地址" : "Blocked by current security settings",
                ServerErrorKind.Custom => !string.IsNullOrWhiteSpace(fallbackDetail)
                    ? fallbackDetail
                    : (zh ? "操作失败" : "Operation failed"),
                _ => !string.IsNullOrWhiteSpace(fallbackDetail) ? fallbackDetail : string.Empty
            };
        }

        internal static string FormatDuration(double seconds)
        {
            double clamped = Math.Max(0.0, seconds);
            if (clamped < 0.001)
            {
                return "<1ms";
            }

            if (clamped < 1.0)
            {
                int ms = (int)Math.Round(clamped * 1000.0);
                if (ms >= 1000)
                {
                    return "1.00s";
                }
                return ms.ToString(CultureInfo.InvariantCulture) + "ms";
            }

            if (clamped < 10.0)
            {
                return clamped.ToString("0.00", CultureInfo.InvariantCulture) + "s";
            }

            if (clamped < 60.0)
            {
                return clamped.ToString("0.0", CultureInfo.InvariantCulture) + "s";
            }

            int totalSeconds = (int)Math.Round(clamped);
            int mins = totalSeconds / 60;
            int remSecs = totalSeconds % 60;
            return $"{mins}m {remSecs}s";
        }

        internal static string FormatStageName(bool zh, ServerOperationPhase phase)
        {
            return phase switch
            {
                ServerOperationPhase.PreparingEnvironment => zh ? "准备环境" : "Prepare environment",
                ServerOperationPhase.CheckingCache => zh ? "检查缓存" : "Check cache",
                ServerOperationPhase.DownloadingPackages => zh ? "下载组件" : "Download components",
                ServerOperationPhase.InstallingPackages => zh ? "安装组件" : "Install components",
                ServerOperationPhase.StartingServer => zh ? "启动服务" : "Launch server",
                ServerOperationPhase.WaitingForServer => zh ? "等待就绪" : "Wait for ready",
                ServerOperationPhase.ConnectingSession => zh ? "建立连接" : "Connect session",
                _ => zh ? "其他" : "Other"
            };
        }

        internal static string FormatAutoUpdateStage(bool zh, AutoUpdateStage stage)
        {
            return stage switch
            {
                AutoUpdateStage.FetchingMetadata => zh ? "获取更新信息" : "Fetching update info",
                AutoUpdateStage.DownloadingPackage => zh ? "下载更新包" : "Downloading update",
                AutoUpdateStage.VerifyingPackage => zh ? "校验更新包" : "Verifying update",
                AutoUpdateStage.ExtractingPackage => zh ? "解压更新包" : "Extracting update",
                AutoUpdateStage.PreparingServerRuntime => zh ? "准备新版服务" : "Preparing updated server",
                _ => zh ? "准备更新" : "Preparing update"
            };
        }

        internal static ToolbarDisplayModel BuildDisplayModel(
            bool zh,
            bool httpLocal,
            bool serverReachable,
            bool bridgeRunning,
            ServerOperationPhase phase,
            double elapsedSeconds,
            string lastError,
            string currentVersion,
            bool hasUpdate,
            string latestVersion,
            bool checkingUpdates,
            ServerErrorKind errorKind = ServerErrorKind.None,
            ManualUpdateCheckFeedback manualUpdateFeedback = ManualUpdateCheckFeedback.None,
            StartupTimingReport lastStartupTiming = null,
            bool hasCheckedUpdates = false,
            bool lastUpdateCheckFailed = false,
            AutoUpdateState autoUpdateState = AutoUpdateState.Idle,
            AutoUpdateStage autoUpdateStage = AutoUpdateStage.None,
            string autoUpdateTargetVersion = null)
        {
            ToolbarVisualStateKind kind;
            string statusText;
            string serverSummary;
            string sessionSummary;
            string actionText;
            string actionTooltip;
            bool actionEnabled;

            bool hasError = errorKind != ServerErrorKind.None || !string.IsNullOrEmpty(lastError);
            string localizedError = hasError
                ? FormatErrorMessage(zh, errorKind, lastError)
                : string.Empty;

            if (phase != ServerOperationPhase.Idle)
            {
                kind = ToolbarVisualStateKind.Busy;
                int seconds = (int)Math.Floor(Math.Max(0.0, elapsedSeconds));
                string elapsedSuffix = seconds >= 1 ? $" ({seconds}s)" : string.Empty;

                (statusText, serverSummary) = phase switch
                {
                    ServerOperationPhase.PreparingEnvironment =>
                        (zh ? "MCP · 准备中…" : "MCP · Preparing…",
                         zh ? $"正在准备运行环境{elapsedSuffix}" : $"Preparing environment{elapsedSuffix}"),
                    ServerOperationPhase.CheckingCache =>
                        (zh ? "MCP · 检查中…" : "MCP · Checking…",
                         zh ? $"正在检查本地缓存{elapsedSuffix}" : $"Checking local cache{elapsedSuffix}"),
                    ServerOperationPhase.DownloadingPackages =>
                        (zh ? "MCP · 下载中…" : "MCP · Downloading…",
                         zh ? $"正在下载服务组件{elapsedSuffix}" : $"Downloading server components{elapsedSuffix}"),
                    ServerOperationPhase.InstallingPackages =>
                        (zh ? "MCP · 安装中…" : "MCP · Installing…",
                         zh ? $"正在安装服务组件{elapsedSuffix}" : $"Installing server components{elapsedSuffix}"),
                    ServerOperationPhase.StartingServer or ServerOperationPhase.WaitingForServer =>
                        (zh ? "MCP · 启动中…" : "MCP · Starting…",
                         zh ? $"正在启动服务{elapsedSuffix}" : $"Starting server{elapsedSuffix}"),
                    ServerOperationPhase.ConnectingSession =>
                        (zh ? "MCP · 连接中…" : "MCP · Connecting…",
                         zh ? $"正在建立连接{elapsedSuffix}" : $"Connecting session{elapsedSuffix}"),
                    ServerOperationPhase.StoppingServer =>
                        (zh ? "MCP · 停止中…" : "MCP · Stopping…",
                         zh ? $"正在停止服务{elapsedSuffix}" : $"Stopping server{elapsedSuffix}"),
                    ServerOperationPhase.DisconnectingSession =>
                        (zh ? "MCP · 断开中…" : "MCP · Disconnecting…",
                         zh ? $"正在断开连接{elapsedSuffix}" : $"Disconnecting{elapsedSuffix}"),
                    _ =>
                        (zh ? "MCP · 处理中…" : "MCP · Working…",
                         zh ? $"正在处理{elapsedSuffix}" : $"Working{elapsedSuffix}")
                };

                sessionSummary = string.Empty;
                actionText = "…";
                actionTooltip = serverSummary;
                actionEnabled = false;
            }
            else if (bridgeRunning)
            {
                kind = ToolbarVisualStateKind.Connected;
                statusText = zh ? "MCP · 已连接" : "MCP · Connected";
                serverSummary = httpLocal
                    ? (zh ? "服务状态：运行中" : "Server: Running")
                    : string.Empty;
                sessionSummary = zh ? "连接状态：已连接" : "Session: Connected";
                actionText = httpLocal
                    ? (zh ? "停止" : "Stop")
                    : (zh ? "断开" : "Disconnect");
                actionTooltip = httpLocal
                    ? (zh ? "停止服务器" : "Stop Server")
                    : (zh ? "断开连接" : "Disconnect");
                actionEnabled = true;
            }
            else if (httpLocal && serverReachable)
            {
                kind = ToolbarVisualStateKind.RunningIdle;
                statusText = zh ? "MCP · 未连接" : "MCP · Idle";
                serverSummary = zh ? "服务状态：运行中" : "Server: Running";
                sessionSummary = zh ? "连接状态：未连接" : "Session: Disconnected";
                actionText = zh ? "连接" : "Connect";
                actionTooltip = zh ? "连接会话" : "Connect Session";
                actionEnabled = true;
            }
            else
            {
                kind = hasError ? ToolbarVisualStateKind.Error : ToolbarVisualStateKind.Stopped;
                if (hasError)
                {
                    statusText = httpLocal
                        ? (zh ? "MCP · 启动失败" : "MCP · Failed")
                        : (zh ? "MCP · 连接失败" : "MCP · Failed");
                }
                else
                {
                    statusText = httpLocal
                        ? (zh ? "MCP · 未启动" : "MCP · Off")
                        : (zh ? "MCP · 未连接" : "MCP · Off");
                }

                serverSummary = httpLocal
                    ? (zh ? "服务状态：未启动" : "Server: Stopped")
                    : string.Empty;
                sessionSummary = zh ? "连接状态：未连接" : "Session: Disconnected";
                actionText = httpLocal
                    ? (zh ? "启动" : "Start")
                    : (zh ? "连接" : "Connect");
                actionTooltip = httpLocal
                    ? (zh ? "启动服务器并连接" : "Start Server and Connect")
                    : (zh ? "连接" : "Connect");
                actionEnabled = true;
            }

            string effectiveUpdateVersion = !string.IsNullOrEmpty(autoUpdateTargetVersion)
                ? autoUpdateTargetVersion
                : latestVersion;

            bool showUpdateHighlight = false;
            bool showUpdateBadge = false;

            // Surface update progress / pending restart / manual check feedback on the front segment
            // (never overrides active server startup/shutdown phases).
            if (phase == ServerOperationPhase.Idle)
            {
                if (autoUpdateState == AutoUpdateState.Updating)
                {
                    statusText = zh ? "MCP · 正在更新…" : "MCP · Updating…";
                    showUpdateHighlight = true;
                    showUpdateBadge = false;
                }
                else if (autoUpdateState == AutoUpdateState.PendingRestart)
                {
                    statusText = zh ? "MCP · 等待重启" : "MCP · Restart needed";
                    showUpdateHighlight = true;
                    showUpdateBadge = false;
                }
                else if (manualUpdateFeedback != ManualUpdateCheckFeedback.None)
                {
                    statusText = manualUpdateFeedback switch
                    {
                        ManualUpdateCheckFeedback.Checking => zh ? "MCP · 检查更新…" : "MCP · Checking…",
                        ManualUpdateCheckFeedback.UpToDate => zh ? "MCP · 已是最新" : "MCP · Up to date",
                        ManualUpdateCheckFeedback.Failed => zh ? "MCP · 检查失败" : "MCP · Check failed",
                        _ => statusText
                    };
                    showUpdateHighlight = hasUpdate && !string.IsNullOrEmpty(latestVersion);
                    showUpdateBadge = showUpdateHighlight;
                }
                else if (hasUpdate && !string.IsNullOrEmpty(latestVersion))
                {
                    showUpdateHighlight = true;
                    showUpdateBadge = true;
                }
            }
            else if (autoUpdateState == AutoUpdateState.Updating
                     || autoUpdateState == AutoUpdateState.PendingRestart
                     || (hasUpdate && !string.IsNullOrEmpty(latestVersion)))
            {
                showUpdateHighlight = true;
                showUpdateBadge = autoUpdateState != AutoUpdateState.Updating
                    && autoUpdateState != AutoUpdateState.PendingRestart;
            }

            var tooltipLines = new System.Text.StringBuilder();
            if (!string.IsNullOrEmpty(serverSummary))
            {
                tooltipLines.AppendLine(serverSummary);
            }
            if (!string.IsNullOrEmpty(sessionSummary))
            {
                tooltipLines.AppendLine(sessionSummary);
            }
            if (!string.IsNullOrEmpty(localizedError) && phase == ServerOperationPhase.Idle && !bridgeRunning)
            {
                tooltipLines.AppendLine(zh ? $"错误：{localizedError}" : $"Error: {localizedError}");
            }

            // Show per-stage startup timing breakdown after startup completes.
            if (phase == ServerOperationPhase.Idle
                && (bridgeRunning || serverReachable)
                && lastStartupTiming != null
                && lastStartupTiming.Succeeded
                && lastStartupTiming.Stages != null
                && lastStartupTiming.Stages.Count > 0)
            {
                tooltipLines.AppendLine(zh
                    ? $"本次启动耗时：{FormatDuration(lastStartupTiming.TotalSeconds)}"
                    : $"Startup time: {FormatDuration(lastStartupTiming.TotalSeconds)}");
                foreach (var stage in lastStartupTiming.Stages)
                {
                    string stageName = FormatStageName(zh, stage.Phase);
                    string duration = FormatDuration(stage.DurationSeconds);
                    tooltipLines.AppendLine(zh
                        ? $"  {stageName}：{duration}"
                        : $"  {stageName}: {duration}");
                }
            }

            bool knownVersion = !string.IsNullOrEmpty(currentVersion) && currentVersion != "unknown";

            if (autoUpdateState == AutoUpdateState.Updating)
            {
                string stageDetail = FormatAutoUpdateStage(zh, autoUpdateStage);
                tooltipLines.AppendLine(!string.IsNullOrEmpty(effectiveUpdateVersion)
                    ? (zh
                        ? $"更新状态：正在更新至 v{effectiveUpdateVersion}（{stageDetail}）"
                        : $"Updates: Updating to v{effectiveUpdateVersion} ({stageDetail})")
                    : (zh
                        ? $"更新状态：正在更新（{stageDetail}）"
                        : $"Updates: Updating ({stageDetail})"));
            }
            else if (autoUpdateState == AutoUpdateState.PendingRestart)
            {
                tooltipLines.AppendLine(!string.IsNullOrEmpty(effectiveUpdateVersion)
                    ? (zh
                        ? $"更新状态：已更新至 v{effectiveUpdateVersion}，等待重启生效"
                        : $"Updates: Updated to v{effectiveUpdateVersion}, waiting for restart")
                    : (zh
                        ? "更新状态：更新已完成，等待重启生效"
                        : "Updates: Update ready, waiting for restart"));
            }
            else if (checkingUpdates || manualUpdateFeedback == ManualUpdateCheckFeedback.Checking)
            {
                tooltipLines.AppendLine(zh ? "更新状态：正在检查更新…" : "Updates: Checking for updates…");
            }
            else if (hasUpdate && !string.IsNullOrEmpty(latestVersion))
            {
                if (autoUpdateState == AutoUpdateState.Failed)
                {
                    tooltipLines.AppendLine(zh
                        ? $"更新状态：发现新版本 v{latestVersion}（自动更新失败，可在菜单中重试）"
                        : $"Updates: Update available v{latestVersion} (auto-update failed, retry from menu)");
                }
                else
                {
                    tooltipLines.AppendLine(knownVersion
                        ? (zh
                            ? $"更新状态：发现新版本 v{latestVersion}（当前 v{currentVersion}）"
                            : $"Updates: Update available v{latestVersion} (current v{currentVersion})")
                        : (zh
                            ? $"更新状态：发现新版本 v{latestVersion}"
                            : $"Updates: Update available v{latestVersion}"));
                }
            }
            else if (manualUpdateFeedback == ManualUpdateCheckFeedback.Failed || lastUpdateCheckFailed)
            {
                tooltipLines.AppendLine(zh ? "更新状态：检查更新失败，请稍后重试" : "Updates: Update check failed, try again later");
            }
            else if (manualUpdateFeedback == ManualUpdateCheckFeedback.UpToDate || hasCheckedUpdates)
            {
                tooltipLines.AppendLine(knownVersion
                    ? (zh ? $"更新状态：已是最新版本（v{currentVersion}）" : $"Updates: Up to date (v{currentVersion})")
                    : (zh ? "更新状态：已是最新版本" : "Updates: Up to date"));
            }
            else
            {
                tooltipLines.AppendLine(knownVersion
                    ? (zh ? $"更新状态：待检查（当前 v{currentVersion}）" : $"Updates: Not checked yet (v{currentVersion})")
                    : (zh ? "更新状态：待检查" : "Updates: Not checked yet"));
            }

            if (autoUpdateState == AutoUpdateState.PendingRestart)
            {
                tooltipLines.Append(zh
                    ? "点击打开主窗口，或在右侧菜单点击“重启编辑器以生效”"
                    : "Click to open window, or choose \"Restart Editor to Apply\" from the menu");
            }
            else
            {
                tooltipLines.Append(zh ? "点击打开主窗口" : "Click to open MCP window");
            }

            return new ToolbarDisplayModel(
                kind,
                statusText,
                tooltipLines.ToString(),
                actionText,
                actionTooltip,
                actionEnabled,
                showUpdateHighlight: showUpdateHighlight,
                updateVersion: effectiveUpdateVersion,
                showUpdateBadge: showUpdateBadge);
        }
    }

    /// <summary>
    /// Adds a Unity-native status bar control to the right side of the Unity Editor main toolbar
    /// (directly left of Undo History / Search / Layers / Layout).
    /// Displays MCP server and connection state, live startup progress, update notifications,
    /// one-click Start/Stop actions, and quick access to the MCP main window.
    /// </summary>
    [InitializeOnLoad]
    internal static class McpToolbarStatusBar
    {
        private const string ToolbarRootName = "mcp-for-unity-toolbar-root";
        private const double MountRetryIntervalSeconds = 0.5;
        private const double IdleRefreshIntervalSeconds = 1.5;
        private const double BusyRefreshIntervalSeconds = 0.25;

        private static readonly Type ToolbarType = typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.Toolbar");
        private static readonly FieldInfo ToolbarRootField = ToolbarType?.GetField("m_Root", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly PropertyInfo CurrentEditorLanguageProp =
            typeof(UnityEditor.Editor).Assembly.GetType("UnityEditor.LocalizationDatabase")
                ?.GetProperty("currentEditorLanguage", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

        private static VisualElement _rootContainer;
        private static VisualElement _statusSegment;
        private static VisualElement _statusDot;
        private static Label _statusLabel;
        private static Label _updateBadge;
        private static VisualElement _actionSegment;
        private static Label _actionLabel;
        private static VisualElement _menuSegment;
        private static Image _menuArrowImage;
        private static Label _menuArrow;

        private static bool _statusHovered;
        private static bool _statusPressed;
        private static bool _actionHovered;
        private static bool _actionPressed;
        private static bool _menuHovered;
        private static bool _menuPressed;

        private static ToolbarDisplayModel _currentModel;
        private static bool _hasAppliedVisuals;
        private static bool _lastAppliedDark;
        private static string _lastRenderedKey;
        private static double _lastTickTime;
        private static bool _initialized;

        static McpToolbarStatusBar()
        {
            if (Application.isBatchMode)
            {
                return;
            }

            if (_initialized)
            {
                return;
            }
            _initialized = true;

            EditorApplication.update += OnEditorUpdate;
            McpServerStatusService.OnStateChanged += RefreshVisualsSafe;
            McpServerStatusService.OnUpdateStateChanged += RefreshVisualsSafe;
            EditorApplication.delayCall += () =>
            {
                McpServerStatusService.EnsureMainThreadDispatchInitialized();
                TryAttachToToolbar();
                McpServerStatusService.RequestReachabilityRefresh();
                McpServerStatusService.EnsureInitialUpdateCheckScheduled();
                RefreshVisualsSafe();
            };
        }

        private static bool IsChineseEditor()
        {
            try
            {
                if (CurrentEditorLanguageProp != null)
                {
                    object value = CurrentEditorLanguageProp.GetValue(null, null);
                    if (value is SystemLanguage lang)
                    {
                        return lang == SystemLanguage.Chinese
                            || lang == SystemLanguage.ChineseSimplified
                            || lang == SystemLanguage.ChineseTraditional;
                    }
                }
            }
            catch
            {
                // Fall back to English if reflection fails on a future Unity version.
            }

            return false;
        }

        private static void OnEditorUpdate()
        {
            double now = EditorApplication.timeSinceStartup;
            bool attached = _rootContainer != null && _rootContainer.panel != null;
            bool busy = McpServerStatusService.IsOperationInProgress
                || McpServerStatusService.CurrentAutoUpdateState == AutoUpdateState.Updating
                || McpServerStatusService.ActiveManualUpdateFeedback != ManualUpdateCheckFeedback.None;

            double interval = !attached
                ? MountRetryIntervalSeconds
                : (busy ? BusyRefreshIntervalSeconds : IdleRefreshIntervalSeconds);

            if (now - _lastTickTime < interval)
            {
                return;
            }
            _lastTickTime = now;

            if (!attached)
            {
                TryAttachToToolbar();
                if (_rootContainer == null || _rootContainer.panel == null)
                {
                    return;
                }
            }

            if (!McpServerStatusService.IsOperationInProgress)
            {
                McpServerStatusService.RequestReachabilityRefresh();
            }

            RefreshVisualsSafe();
        }

        private static void TryAttachToToolbar()
        {
            if (ToolbarType == null || ToolbarRootField == null)
            {
                return;
            }

            try
            {
                var toolbars = UnityEngine.Resources.FindObjectsOfTypeAll(ToolbarType);
                if (toolbars == null || toolbars.Length == 0)
                {
                    return;
                }

                var toolbarRoot = ToolbarRootField.GetValue(toolbars[0]) as VisualElement;
                if (toolbarRoot == null)
                {
                    return;
                }

                var rightZone = toolbarRoot.Q("ToolbarZoneRightAlign");
                if (rightZone == null)
                {
                    return;
                }

                // Remove any stale instance left behind in the visual tree before attaching ours.
                var existing = rightZone.Q(ToolbarRootName);
                if (existing != null)
                {
                    if (ReferenceEquals(existing, _rootContainer))
                    {
                        EnsureLeftOfNativeRightButtons(rightZone, _rootContainer);
                        return;
                    }
                    existing.RemoveFromHierarchy();
                }

                BuildToolbarWidget();
                MountIntoRightZone(rightZone, _rootContainer);
                RefreshVisualsSafe();
            }
            catch
            {
                // Fail silently if Unity's internal toolbar structure differs.
            }
        }

        internal static void MountIntoRightZone(VisualElement rightZone, VisualElement widget)
        {
            if (rightZone.resolvedStyle.flexDirection == FlexDirection.RowReverse)
            {
                rightZone.Add(widget);
            }
            else
            {
                rightZone.Insert(0, widget);
            }

            // Re-verify placement once layout styles resolve so the widget always sits
            // immediately to the left of Unity's native right-aligned buttons across versions.
            rightZone.schedule.Execute(() =>
            {
                if (widget.parent == rightZone)
                {
                    EnsureLeftOfNativeRightButtons(rightZone, widget);
                }
            });
        }

        internal static void EnsureLeftOfNativeRightButtons(VisualElement rightZone, VisualElement widget)
        {
            if (rightZone == null || widget == null || widget.parent != rightZone)
            {
                return;
            }

            if (rightZone.resolvedStyle.flexDirection == FlexDirection.RowReverse)
            {
                if (rightZone.IndexOf(widget) != rightZone.childCount - 1)
                {
                    widget.BringToFront();
                }
            }
            else
            {
                if (rightZone.IndexOf(widget) != 0)
                {
                    widget.SendToBack();
                }
            }
        }

        internal static VisualElement BuildToolbarWidgetForTests()
        {
            BuildToolbarWidget();
            return _rootContainer;
        }

        private static void BuildToolbarWidget()
        {
            _statusHovered = false;
            _statusPressed = false;
            _actionHovered = false;
            _actionPressed = false;
            _menuHovered = false;
            _menuPressed = false;
            _hasAppliedVisuals = false;
            _lastRenderedKey = null;

            // IMPORTANT: Never set Overflow.Hidden with border-radius inside UnityEditor.Toolbar.
            // Unity's main Toolbar GUIView is created with depthBufferBits == 0 (no stencil buffer),
            // so UIElements rounded stencil clipping draws a solid white mask quad over the widget.
            // Mirror Unity's native Play/Pause/Step button strip instead: keep Overflow.Visible
            // throughout and place borders and outer corner radii directly on the three segments.
            _rootContainer = new VisualElement { name = ToolbarRootName };
            _rootContainer.style.flexDirection = FlexDirection.Row;
            _rootContainer.style.alignItems = Align.Stretch;
            _rootContainer.style.alignSelf = Align.Center;
            _rootContainer.style.height = 20;
            _rootContainer.style.marginLeft = 4;
            _rootContainer.style.marginRight = 6;
            _rootContainer.style.flexShrink = 0;
            _rootContainer.style.overflow = Overflow.Visible;

            // Segment 1: Status indicator + label (+ subtle update arrow) -> opens MCP main window
            _statusSegment = new VisualElement { name = "mcp-toolbar-status-segment" };
            _statusSegment.style.flexDirection = FlexDirection.Row;
            _statusSegment.style.alignItems = Align.Center;
            _statusSegment.style.paddingLeft = 7;
            _statusSegment.style.paddingRight = 7;
            _statusSegment.style.flexShrink = 0;
            _statusSegment.style.overflow = Overflow.Visible;
            SetBorderRadius(_statusSegment, 2, 0, 0, 2);
            SetBorderWidths(_statusSegment, top: 1, right: 0, bottom: 1, left: 1);

            _statusDot = new VisualElement { name = "mcp-toolbar-status-dot" };
            _statusDot.style.width = 7;
            _statusDot.style.height = 7;
            SetBorderRadius(_statusDot, 4, 4, 4, 4);
            _statusDot.style.marginRight = 5;
            _statusDot.style.flexShrink = 0;
            _statusDot.style.overflow = Overflow.Visible;
            _statusSegment.Add(_statusDot);

            _statusLabel = new Label("MCP");
            _statusLabel.style.fontSize = 12;
            _statusLabel.style.unityTextAlign = TextAnchor.MiddleLeft;
            _statusLabel.style.whiteSpace = WhiteSpace.NoWrap;
            _statusLabel.style.marginTop = 0;
            _statusLabel.style.marginBottom = 0;
            _statusLabel.style.marginLeft = 0;
            _statusLabel.style.marginRight = 0;
            _statusLabel.style.paddingTop = 0;
            _statusLabel.style.paddingBottom = 0;
            _statusLabel.style.paddingLeft = 0;
            _statusLabel.style.paddingRight = 0;
            _statusSegment.Add(_statusLabel);

            _updateBadge = new Label("↑");
            _updateBadge.style.fontSize = 11;
            _updateBadge.style.unityFontStyleAndWeight = FontStyle.Bold;
            _updateBadge.style.unityTextAlign = TextAnchor.MiddleCenter;
            _updateBadge.style.marginTop = 0;
            _updateBadge.style.marginBottom = 0;
            _updateBadge.style.marginLeft = 4;
            _updateBadge.style.marginRight = 0;
            _updateBadge.style.paddingTop = 0;
            _updateBadge.style.paddingBottom = 0;
            _updateBadge.style.paddingLeft = 0;
            _updateBadge.style.paddingRight = 0;
            _updateBadge.style.display = DisplayStyle.None;
            _statusSegment.Add(_updateBadge);

            BindSegmentPointerEvents(
                _statusSegment,
                () => true,
                () => _statusPressed,
                hovered => _statusHovered = hovered,
                pressed => _statusPressed = pressed,
                OnStatusSegmentClicked,
                OnMenuSegmentClicked);

            // Segment 2: Quick one-click Start / Stop / Connect button
            _actionSegment = new VisualElement { name = "mcp-toolbar-action-segment" };
            _actionSegment.style.flexDirection = FlexDirection.Row;
            _actionSegment.style.alignItems = Align.Center;
            _actionSegment.style.justifyContent = Justify.Center;
            _actionSegment.style.paddingLeft = 7;
            _actionSegment.style.paddingRight = 7;
            _actionSegment.style.minWidth = 38;
            _actionSegment.style.flexShrink = 0;
            _actionSegment.style.overflow = Overflow.Visible;
            SetBorderRadius(_actionSegment, 0, 0, 0, 0);
            SetBorderWidths(_actionSegment, top: 1, right: 0, bottom: 1, left: 1);

            _actionLabel = new Label("Start");
            _actionLabel.style.fontSize = 12;
            _actionLabel.style.unityTextAlign = TextAnchor.MiddleCenter;
            _actionLabel.style.whiteSpace = WhiteSpace.NoWrap;
            _actionLabel.style.marginTop = 0;
            _actionLabel.style.marginBottom = 0;
            _actionLabel.style.marginLeft = 0;
            _actionLabel.style.marginRight = 0;
            _actionLabel.style.paddingTop = 0;
            _actionLabel.style.paddingBottom = 0;
            _actionLabel.style.paddingLeft = 0;
            _actionLabel.style.paddingRight = 0;
            _actionSegment.Add(_actionLabel);

            BindSegmentPointerEvents(
                _actionSegment,
                () => _currentModel.ActionEnabled,
                () => _actionPressed,
                hovered => _actionHovered = hovered,
                pressed => _actionPressed = pressed,
                OnActionSegmentClicked,
                OnMenuSegmentClicked);

            // Segment 3: Compact dropdown arrow button (matches Layers / Layout dropdowns)
            _menuSegment = new VisualElement { name = "mcp-toolbar-menu-segment" };
            _menuSegment.style.flexDirection = FlexDirection.Row;
            _menuSegment.style.alignItems = Align.Center;
            _menuSegment.style.justifyContent = Justify.Center;
            _menuSegment.style.width = 18;
            _menuSegment.style.flexShrink = 0;
            _menuSegment.style.overflow = Overflow.Visible;
            SetBorderRadius(_menuSegment, 0, 2, 2, 0);
            SetBorderWidths(_menuSegment, top: 1, right: 1, bottom: 1, left: 1);

            _menuArrowImage = new Image { name = "mcp-toolbar-menu-arrow-icon", scaleMode = ScaleMode.ScaleToFit };
            _menuArrowImage.style.width = 12;
            _menuArrowImage.style.height = 12;
            _menuArrowImage.style.flexShrink = 0;
            _menuSegment.Add(_menuArrowImage);

            _menuArrow = new Label("▾");
            _menuArrow.style.fontSize = 10;
            _menuArrow.style.unityTextAlign = TextAnchor.MiddleCenter;
            _menuArrow.style.marginTop = 0;
            _menuArrow.style.marginBottom = 0;
            _menuArrow.style.marginLeft = 0;
            _menuArrow.style.marginRight = 0;
            _menuArrow.style.paddingTop = 0;
            _menuArrow.style.paddingBottom = 0;
            _menuArrow.style.paddingLeft = 0;
            _menuArrow.style.paddingRight = 0;
            _menuArrow.style.display = DisplayStyle.None;
            _menuSegment.Add(_menuArrow);

            BindSegmentPointerEvents(
                _menuSegment,
                () => true,
                () => _menuPressed,
                hovered => _menuHovered = hovered,
                pressed => _menuPressed = pressed,
                OnMenuSegmentClicked,
                OnMenuSegmentClicked);

            _rootContainer.Add(_statusSegment);
            _rootContainer.Add(_actionSegment);
            _rootContainer.Add(_menuSegment);
        }

        private static void BindSegmentPointerEvents(
            VisualElement segment,
            Func<bool> isEnabled,
            Func<bool> isPressed,
            Action<bool> setHovered,
            Action<bool> setPressed,
            Action onClick,
            Action onRightClick = null)
        {
            segment.RegisterCallback<MouseEnterEvent>(_ =>
            {
                setHovered(true);
                ApplyPalette();
            });
            segment.RegisterCallback<MouseLeaveEvent>(_ =>
            {
                setHovered(false);
                setPressed(false);
                ApplyPalette();
            });
            segment.RegisterCallback<MouseDownEvent>(evt =>
            {
                if (evt.button == 1 && onRightClick != null)
                {
                    evt.StopPropagation();
                    onRightClick();
                    return;
                }
                if (evt.button != 0 || !isEnabled())
                {
                    return;
                }
                setPressed(true);
                ApplyPalette();
                evt.StopPropagation();
            });
            segment.RegisterCallback<MouseUpEvent>(evt =>
            {
                if (evt.button != 0)
                {
                    return;
                }
                bool shouldFire = isPressed() && isEnabled();
                setPressed(false);
                ApplyPalette();
                if (shouldFire && segment.ContainsPoint(evt.localMousePosition))
                {
                    onClick?.Invoke();
                }
                evt.StopPropagation();
            });
        }

        private static void OnStatusSegmentClicked()
        {
            MCPForUnityEditorWindow.ShowWindow();
        }

        private static async void OnActionSegmentClicked()
        {
            if (McpServerStatusService.IsOperationInProgress)
            {
                return;
            }

            if (McpServerStatusService.IsHttpLocalMode())
            {
                bool serverUp = McpServerStatusService.IsLocalServerReachable;
                bool bridgeUp = McpServerStatusService.IsBridgeRunning();

                if (!serverUp)
                {
                    await McpServerStatusService.StartLocalServerAndConnectAsync(quiet: true, showDialogs: false);
                }
                else if (bridgeUp)
                {
                    await McpServerStatusService.StopLocalServerAsync(showDialogs: false);
                }
                else
                {
                    await McpServerStatusService.ToggleBridgeSessionAsync(showDialogs: false);
                }
            }
            else
            {
                await McpServerStatusService.ToggleBridgeSessionAsync(showDialogs: false);
            }
        }

        private static void OnMenuSegmentClicked()
        {
            // Clear hover/pressed highlights before opening the OS popup menu because Unity
            // does not always deliver MouseLeaveEvent when the pointer moves onto a native menu.
            _statusHovered = false;
            _statusPressed = false;
            _actionHovered = false;
            _actionPressed = false;
            _menuHovered = false;
            _menuPressed = false;
            ApplyPalette();

            bool zh = IsChineseEditor();
            bool busy = McpServerStatusService.IsOperationInProgress;
            bool httpLocal = McpServerStatusService.IsHttpLocalMode();
            bool serverUp = McpServerStatusService.IsLocalServerReachable;
            bool bridgeUp = McpServerStatusService.IsBridgeRunning();
            bool hasUpdate = McpServerStatusService.HasUpdateAvailable;
            var autoUpdateState = McpServerStatusService.CurrentAutoUpdateState;
            string currentVersion = AssetPathUtility.GetPackageVersion();
            bool hasKnownVersion = !string.IsNullOrEmpty(currentVersion) && currentVersion != "unknown";
            string latestVersion = McpServerStatusService.LatestUpdateResult?.LatestVersion;
            string targetVersion = !string.IsNullOrEmpty(McpServerStatusService.AutoUpdateTargetVersion)
                ? McpServerStatusService.AutoUpdateTargetVersion
                : latestVersion;

            var menu = new GenericMenu();

            string headerText;
            if (autoUpdateState == AutoUpdateState.PendingRestart)
            {
                headerText = !string.IsNullOrEmpty(targetVersion)
                    ? (zh
                        ? $"已更新至 v{targetVersion}（等待重启）"
                        : $"Updated to v{targetVersion} (restart needed)")
                    : (zh ? "更新已完成（等待重启）" : "Update ready (restart needed)");
            }
            else if (autoUpdateState == AutoUpdateState.Updating)
            {
                headerText = !string.IsNullOrEmpty(targetVersion)
                    ? (zh ? $"正在更新至 v{targetVersion}…" : $"Updating to v{targetVersion}…")
                    : (zh ? "正在更新…" : "Updating…");
            }
            else if (hasUpdate)
            {
                headerText = hasKnownVersion
                    ? (zh
                        ? $"有新版本 v{latestVersion}（当前 v{currentVersion}）"
                        : $"Update available: v{latestVersion} (v{currentVersion})")
                    : (zh
                        ? $"有新版本 v{latestVersion}"
                        : $"Update available: v{latestVersion}");
            }
            else
            {
                headerText = hasKnownVersion
                    ? $"MCP for Unity v{currentVersion}"
                    : "MCP for Unity";
            }
            menu.AddDisabledItem(new GUIContent(headerText));
            menu.AddSeparator(string.Empty);

            menu.AddItem(
                new GUIContent(zh ? "打开主窗口" : "Open MCP Window"),
                false,
                MCPForUnityEditorWindow.ShowWindow);

            if (httpLocal)
            {
                if (busy)
                {
                    menu.AddDisabledItem(new GUIContent(zh ? "正在处理中…" : "Working…"));
                }
                else if (serverUp)
                {
                    menu.AddItem(
                        new GUIContent(zh ? "停止服务器" : "Stop Server"),
                        false,
                        () => { _ = McpServerStatusService.StopLocalServerAsync(showDialogs: false); });
                    menu.AddItem(
                        new GUIContent(zh ? "重启服务器" : "Restart Server"),
                        false,
                        () => { _ = McpServerStatusService.RestartLocalServerAsync(quiet: true, showDialogs: false); });
                    menu.AddItem(
                        new GUIContent(bridgeUp
                            ? (zh ? "断开会话" : "Disconnect Session")
                            : (zh ? "连接会话" : "Connect Session")),
                        false,
                        () => { _ = McpServerStatusService.ToggleBridgeSessionAsync(showDialogs: false); });
                }
                else
                {
                    menu.AddItem(
                        new GUIContent(zh ? "启动服务器" : "Start Server"),
                        false,
                        () => { _ = McpServerStatusService.StartLocalServerAndConnectAsync(quiet: true, showDialogs: false); });
                }
            }
            else
            {
                if (busy)
                {
                    menu.AddDisabledItem(new GUIContent(zh ? "正在处理中…" : "Working…"));
                }
                else
                {
                    menu.AddItem(
                        new GUIContent(bridgeUp
                            ? (zh ? "断开连接" : "Disconnect")
                            : (zh ? "连接" : "Connect")),
                        false,
                        () => { _ = McpServerStatusService.ToggleBridgeSessionAsync(showDialogs: false); });
                }
            }

            menu.AddSeparator(string.Empty);

            if (autoUpdateState == AutoUpdateState.PendingRestart)
            {
                menu.AddItem(
                    new GUIContent(zh ? "重启编辑器以生效" : "Restart Editor to Apply"),
                    false,
                    McpServerStatusService.RestartEditorToApplyUpdate);
            }
            else if (autoUpdateState == AutoUpdateState.Updating)
            {
                menu.AddDisabledItem(new GUIContent(!string.IsNullOrEmpty(targetVersion)
                    ? (zh ? $"正在更新至 v{targetVersion}…" : $"Updating to v{targetVersion}…")
                    : (zh ? "正在更新…" : "Updating…")));
            }
            else if (McpServerStatusService.IsCheckingUpdates)
            {
                menu.AddDisabledItem(new GUIContent(zh ? "正在检查更新…" : "Checking for Updates…"));
            }
            else
            {
                menu.AddItem(
                    new GUIContent(zh ? "检查更新" : "Check for Updates"),
                    false,
                    () => McpServerStatusService.CheckForUpdatesAsync(forceRefresh: true));
            }

            if (autoUpdateState == AutoUpdateState.Failed && hasUpdate)
            {
                menu.AddItem(
                    new GUIContent(zh ? $"重试更新 (v{latestVersion})" : $"Retry Update (v{latestVersion})"),
                    false,
                    McpServerStatusService.RetryAutoUpdate);
            }

            if (hasUpdate && autoUpdateState != AutoUpdateState.PendingRestart)
            {
                menu.AddItem(
                    new GUIContent(zh ? $"查看更新 (v{latestVersion})" : $"View Update (v{latestVersion})"),
                    false,
                    () =>
                    {
                        string url = McpServerStatusService.GetUpdatePageUrl();
                        if (!string.IsNullOrEmpty(url))
                        {
                            Application.OpenURL(url);
                        }
                    });
            }

            string logPath = MCPServiceLocator.Server.GetLocalHttpServerLaunchLogPath();
            if (!string.IsNullOrEmpty(logPath) && File.Exists(logPath))
            {
                menu.AddItem(
                    new GUIContent(zh ? "打开服务日志" : "Open Server Log"),
                    false,
                    () => OpenLogFile(logPath));
            }

            if (_rootContainer != null)
            {
                // Match Unity's own AccountDropdown / ModesDropdown toolbar menus by passing worldBound directly.
                menu.DropDown(_rootContainer.worldBound);
            }
            else
            {
                menu.ShowAsContext();
            }
        }

        private static void OpenLogFile(string logPath)
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = logPath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Could not open server log: {ex.Message}");
            }
        }

        private static void RefreshVisualsSafe()
        {
            if (_rootContainer == null || _rootContainer.panel == null)
            {
                return;
            }

            bool zh = IsChineseEditor();
            var model = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: zh,
                httpLocal: McpServerStatusService.IsHttpLocalMode(),
                serverReachable: McpServerStatusService.IsLocalServerReachable,
                bridgeRunning: McpServerStatusService.IsBridgeRunning(),
                phase: McpServerStatusService.CurrentPhase,
                elapsedSeconds: McpServerStatusService.OperationElapsedSeconds,
                lastError: McpServerStatusService.LastError,
                currentVersion: AssetPathUtility.GetPackageVersion(),
                hasUpdate: McpServerStatusService.HasUpdateAvailable,
                latestVersion: McpServerStatusService.LatestUpdateResult?.LatestVersion,
                checkingUpdates: McpServerStatusService.IsCheckingUpdates,
                errorKind: McpServerStatusService.LastErrorKind,
                manualUpdateFeedback: McpServerStatusService.ActiveManualUpdateFeedback,
                lastStartupTiming: McpServerStatusService.LastStartupTiming,
                hasCheckedUpdates: McpServerStatusService.HasCompletedUpdateCheck,
                lastUpdateCheckFailed: McpServerStatusService.LastUpdateCheckFailed,
                autoUpdateState: McpServerStatusService.CurrentAutoUpdateState,
                autoUpdateStage: McpServerStatusService.CurrentAutoUpdateStage,
                autoUpdateTargetVersion: McpServerStatusService.AutoUpdateTargetVersion);

            ApplyDisplayModel(model, zh);
        }

        internal static void ApplyDisplayModelForTests(ToolbarDisplayModel model, bool zh = false)
        {
            ApplyDisplayModel(model, zh);
        }

        private static void ApplyDisplayModel(ToolbarDisplayModel model, bool zh)
        {
            if (_rootContainer == null)
            {
                return;
            }

            bool dark = EditorGUIUtility.isProSkin;
            string renderKey = string.Concat(
                ((int)model.Kind).ToString(), "|",
                model.StatusText, "|",
                model.StatusTooltip, "|",
                model.ActionText, "|",
                model.ActionTooltip, "|",
                model.ActionEnabled ? "1" : "0", "|",
                model.ShowUpdateHighlight ? "1" : "0", "|",
                model.ShowUpdateBadge ? "1" : "0", "|",
                zh ? "1" : "0");

            bool needsPulse = model.Kind == ToolbarVisualStateKind.Busy;
            if (_hasAppliedVisuals && !needsPulse && _lastAppliedDark == dark && string.Equals(_lastRenderedKey, renderKey, StringComparison.Ordinal))
            {
                return;
            }

            _currentModel = model;
            _lastRenderedKey = renderKey;
            _lastAppliedDark = dark;
            _hasAppliedVisuals = true;

            _statusLabel.text = _currentModel.StatusText;
            _statusSegment.tooltip = _currentModel.StatusTooltip;
            _updateBadge.style.display = _currentModel.ShowUpdateBadge ? DisplayStyle.Flex : DisplayStyle.None;

            _actionLabel.text = _currentModel.ActionText;
            _actionSegment.tooltip = _currentModel.ActionTooltip;

            _menuSegment.tooltip = zh ? "更多操作" : "More Actions";

            ApplyPalette();
        }

        private static void ApplyPalette()
        {
            if (_rootContainer == null)
            {
                return;
            }

            bool dark = EditorGUIUtility.isProSkin;
            bool showUpdate = _currentModel.ShowUpdateHighlight;

            // Match Unity 2022.3 native MainToolbar (--unity-colors-app_toolbar_button-*) palette
            Color baseBg = dark ? new Color(0.220f, 0.220f, 0.220f, 1f) : new Color(0.875f, 0.875f, 0.875f, 1f);
            Color hoverBg = dark ? new Color(0.259f, 0.259f, 0.259f, 1f) : new Color(0.925f, 0.925f, 0.925f, 1f);
            Color activeBg = dark ? new Color(0.314f, 0.314f, 0.314f, 1f) : new Color(0.780f, 0.780f, 0.780f, 1f);
            Color borderColor = dark ? new Color(0.098f, 0.098f, 0.098f, 1f) : new Color(0.541f, 0.541f, 0.541f, 1f);
            Color textColor = dark ? new Color(0.769f, 0.769f, 0.769f, 1f) : new Color(0.035f, 0.035f, 0.035f, 1f);
            Color disabledText = dark ? new Color(0.471f, 0.471f, 0.471f, 1f) : new Color(0.450f, 0.450f, 0.450f, 1f);

            // Soft pastel light-yellow upgrade prompt applied ONLY to the front status segment
            // so it reads clearly as an upgrade hint without changing the back action buttons.
            Color updateBg = dark ? new Color(0.92f, 0.84f, 0.53f, 1f) : new Color(0.99f, 0.91f, 0.61f, 1f);
            Color updateHoverBg = dark ? new Color(0.95f, 0.89f, 0.61f, 1f) : new Color(1.00f, 0.94f, 0.70f, 1f);
            Color updateActiveBg = dark ? new Color(0.86f, 0.78f, 0.45f, 1f) : new Color(0.94f, 0.85f, 0.49f, 1f);
            Color updateText = new Color(0.14f, 0.11f, 0.02f, 1f);
            Color updateBadgeColor = new Color(0.42f, 0.29f, 0.0f, 1f);

            // Keep all segment borders native so the strip blends seamlessly with Unity's toolbar.
            SetBorderColor(_statusSegment, borderColor);
            SetBorderColor(_actionSegment, borderColor);
            SetBorderColor(_menuSegment, borderColor);

            // Segment 1 (Front half: Status + Window / Update highlight)
            if (showUpdate)
            {
                _statusSegment.style.backgroundColor = _statusPressed ? updateActiveBg : (_statusHovered ? updateHoverBg : updateBg);
                _statusLabel.style.color = updateText;
                _updateBadge.style.color = updateBadgeColor;
            }
            else
            {
                _statusSegment.style.backgroundColor = _statusPressed ? activeBg : (_statusHovered ? hoverBg : baseBg);
                _statusLabel.style.color = textColor;
            }

            // Status dot color (tuned with higher saturation when over the light-yellow update tint)
            Color dotColor = showUpdate
                ? (_currentModel.Kind switch
                {
                    ToolbarVisualStateKind.Connected => new Color(0.14f, 0.62f, 0.30f, 1f),
                    ToolbarVisualStateKind.RunningIdle => new Color(0.15f, 0.46f, 0.86f, 1f),
                    ToolbarVisualStateKind.Busy => new Color(0.80f, 0.48f, 0.05f, 1f),
                    ToolbarVisualStateKind.Error => new Color(0.80f, 0.20f, 0.20f, 1f),
                    _ => new Color(0.42f, 0.40f, 0.34f, 1f)
                })
                : (_currentModel.Kind switch
                {
                    ToolbarVisualStateKind.Connected => new Color(0.29f, 0.79f, 0.47f, 1f),
                    ToolbarVisualStateKind.RunningIdle => new Color(0.35f, 0.65f, 1.0f, 1f),
                    ToolbarVisualStateKind.Busy => new Color(0.92f, 0.71f, 0.22f, 1f),
                    ToolbarVisualStateKind.Error => new Color(0.88f, 0.35f, 0.35f, 1f),
                    _ => dark ? new Color(0.56f, 0.56f, 0.56f, 1f) : new Color(0.50f, 0.50f, 0.50f, 1f)
                });

            if (_currentModel.Kind == ToolbarVisualStateKind.Busy)
            {
                float pulse = 0.6f + 0.4f * (0.5f + 0.5f * Mathf.Sin((float)(EditorApplication.timeSinceStartup * 6.0)));
                dotColor.a = pulse;
            }

            _statusDot.style.backgroundColor = dotColor;
            if (showUpdate)
            {
                SetBorderWidth(_statusDot, 1);
                SetBorderColor(_statusDot, new Color(0.18f, 0.14f, 0.03f, 0.45f));
            }
            else
            {
                SetBorderWidth(_statusDot, 0);
            }

            // Segment 2 (Quick Start/Stop Action)
            if (!_currentModel.ActionEnabled)
            {
                _actionSegment.style.backgroundColor = baseBg;
                _actionLabel.style.color = disabledText;
            }
            else
            {
                _actionSegment.style.backgroundColor = _actionPressed ? activeBg : (_actionHovered ? hoverBg : baseBg);
                _actionLabel.style.color = textColor;
            }

            // Segment 3 (Dropdown Arrow)
            _menuSegment.style.backgroundColor = _menuPressed ? activeBg : (_menuHovered ? hoverBg : baseBg);
            Texture dropdownTex = TryGetDropdownIconTexture(dark);
            if (_menuArrowImage != null && dropdownTex != null)
            {
                _menuArrowImage.image = dropdownTex;
                _menuArrowImage.style.display = DisplayStyle.Flex;
                _menuArrow.style.display = DisplayStyle.None;
            }
            else
            {
                if (_menuArrowImage != null)
                {
                    _menuArrowImage.style.display = DisplayStyle.None;
                }
                _menuArrow.style.display = DisplayStyle.Flex;
                _menuArrow.style.color = textColor;
            }
        }

        private static Texture TryGetDropdownIconTexture(bool dark)
        {
            try
            {
                var content = EditorGUIUtility.IconContent(dark ? "d_dropdown" : "dropdown");
                return content?.image;
            }
            catch
            {
                return null;
            }
        }

        private static void SetBorderRadius(VisualElement element, float tl, float tr, float br, float bl)
        {
            element.style.borderTopLeftRadius = tl;
            element.style.borderTopRightRadius = tr;
            element.style.borderBottomRightRadius = br;
            element.style.borderBottomLeftRadius = bl;
        }

        private static void SetBorderWidth(VisualElement element, float width)
        {
            SetBorderWidths(element, width, width, width, width);
        }

        private static void SetBorderWidths(VisualElement element, float top, float right, float bottom, float left)
        {
            element.style.borderTopWidth = top;
            element.style.borderRightWidth = right;
            element.style.borderBottomWidth = bottom;
            element.style.borderLeftWidth = left;
        }

        private static void SetBorderColor(VisualElement element, Color color)
        {
            element.style.borderTopColor = color;
            element.style.borderRightColor = color;
            element.style.borderBottomColor = color;
            element.style.borderLeftColor = color;
        }
    }
}
