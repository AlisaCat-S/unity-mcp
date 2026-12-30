using System.Reflection;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Windows;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace MCPForUnityTests.Editor.Windows
{
    public class McpToolbarStatusBarTests
    {
        [Test]
        public void BuildDisplayModel_StoppedHttpLocal_ShowsStartAction()
        {
            var en = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false);

            Assert.AreEqual(ToolbarVisualStateKind.Stopped, en.Kind);
            Assert.AreEqual("MCP · Off", en.StatusText);
            Assert.AreEqual("Start", en.ActionText);
            Assert.IsTrue(en.ActionEnabled);
            Assert.IsFalse(en.ShowUpdateHighlight);

            var zh = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false);

            Assert.AreEqual("MCP · 未启动", zh.StatusText);
            Assert.AreEqual("启动", zh.ActionText);
        }

        [Test]
        public void BuildDisplayModel_RunningIdleHttpLocal_ShowsConnectAction()
        {
            var model = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false);

            Assert.AreEqual(ToolbarVisualStateKind.RunningIdle, model.Kind);
            Assert.AreEqual("Connect", model.ActionText);
            Assert.IsTrue(model.ActionEnabled);
        }

        [Test]
        public void BuildDisplayModel_ConnectedWithUpdateAvailable_HighlightsUpdateWithoutHidingConnectionState()
        {
            var model = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: true,
                latestVersion: "10.4.2",
                checkingUpdates: false);

            Assert.AreEqual(ToolbarVisualStateKind.Connected, model.Kind);
            Assert.AreEqual("MCP · 已连接", model.StatusText);
            Assert.AreEqual("停止", model.ActionText);
            Assert.IsTrue(model.ShowUpdateHighlight);
            Assert.AreEqual("10.4.2", model.UpdateVersion);
            StringAssert.Contains("10.4.2", model.StatusTooltip);
        }

        [Test]
        public void BuildDisplayModel_BusyStartupPhase_DisablesActionAndShowsProgress()
        {
            var model = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.InstallingPackages,
                elapsedSeconds: 4.7,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false);

            Assert.AreEqual(ToolbarVisualStateKind.Busy, model.Kind);
            Assert.AreEqual("MCP · Installing…", model.StatusText);
            Assert.AreEqual("…", model.ActionText);
            Assert.IsFalse(model.ActionEnabled);
            StringAssert.Contains("(4s)", model.StatusTooltip);
        }

        [Test]
        public void BuildDisplayModel_ErrorState_AllowsRetryAndAvoidsInternalJargon()
        {
            var model = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: "Server did not become ready",
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false);

            Assert.AreEqual(ToolbarVisualStateKind.Error, model.Kind);
            Assert.IsTrue(model.ActionEnabled);
            Assert.AreEqual("Start", model.ActionText);
            StringAssert.DoesNotContain("uvx", model.StatusText);
            StringAssert.DoesNotContain("EditorPrefs", model.StatusTooltip);
            StringAssert.DoesNotContain("HTTPLocal", model.StatusTooltip);
        }

        [Test]
        public void BuildDisplayModel_ChineseErrorKind_LocalizesTooltipWithoutEnglishLeak()
        {
            var model = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: "Server did not become ready",
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                errorKind: ServerErrorKind.ServerNotReady);

            Assert.AreEqual(ToolbarVisualStateKind.Error, model.Kind);
            Assert.AreEqual("MCP · 启动失败", model.StatusText);
            StringAssert.Contains("服务器未能就绪", model.StatusTooltip);
            StringAssert.DoesNotContain("Server did not become ready", model.StatusTooltip);
        }

        [Test]
        public void BuildDisplayModel_RemoteOrStdioMode_UsesConnectionCopy()
        {
            var disconnectedZh = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: false,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false);

            Assert.AreEqual("MCP · 未连接", disconnectedZh.StatusText);
            Assert.AreEqual("连接", disconnectedZh.ActionText);

            var connectedEn = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: false,
                serverReachable: false,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false);

            Assert.AreEqual("Disconnect", connectedEn.ActionText);

            var failedZh = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: false,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                errorKind: ServerErrorKind.ConnectFailed);

            Assert.AreEqual("MCP · 连接失败", failedZh.StatusText);
        }

        [Test]
        public void BuildDisplayModel_ManualUpdateFeedback_ShowsTransientStateWhenIdleOnly()
        {
            var checking = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: true,
                manualUpdateFeedback: ManualUpdateCheckFeedback.Checking);
            Assert.AreEqual("MCP · 检查更新…", checking.StatusText);

            var upToDate = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                manualUpdateFeedback: ManualUpdateCheckFeedback.UpToDate);
            Assert.AreEqual("MCP · 已是最新", upToDate.StatusText);

            var failed = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                manualUpdateFeedback: ManualUpdateCheckFeedback.Failed);
            Assert.AreEqual("MCP · Check failed", failed.StatusText);

            // Server startup phase always takes priority over update-check feedback.
            var busyPriority = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.StartingServer,
                elapsedSeconds: 2.0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                manualUpdateFeedback: ManualUpdateCheckFeedback.UpToDate);
            Assert.AreEqual("MCP · 启动中…", busyPriority.StatusText);
        }

        [Test]
        public void ToolbarWidget_UpdateHighlight_ColorsFrontSegmentLightYellowOnly()
        {
            var root = McpToolbarStatusBar.BuildToolbarWidgetForTests();
            Assert.IsNotNull(root);

            var statusSeg = root.Q("mcp-toolbar-status-segment");
            var actionSeg = root.Q("mcp-toolbar-action-segment");
            var menuSeg = root.Q("mcp-toolbar-menu-segment");
            Assert.IsNotNull(statusSeg);
            Assert.IsNotNull(actionSeg);
            Assert.IsNotNull(menuSeg);

            var normalModel = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true, httpLocal: true, serverReachable: true, bridgeRunning: true,
                phase: ServerOperationPhase.Idle, elapsedSeconds: 0, lastError: null,
                currentVersion: "10.4.0", hasUpdate: false, latestVersion: null, checkingUpdates: false);
            McpToolbarStatusBar.ApplyDisplayModelForTests(normalModel, zh: true);
            Color normalStatusBg = statusSeg.style.backgroundColor.value;
            Color normalActionBg = actionSeg.style.backgroundColor.value;

            var updateModel = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true, httpLocal: true, serverReachable: true, bridgeRunning: true,
                phase: ServerOperationPhase.Idle, elapsedSeconds: 0, lastError: null,
                currentVersion: "10.4.0", hasUpdate: true, latestVersion: "10.4.2", checkingUpdates: false);
            McpToolbarStatusBar.ApplyDisplayModelForTests(updateModel, zh: true);
            Color updateStatusBg = statusSeg.style.backgroundColor.value;
            Color updateActionBg = actionSeg.style.backgroundColor.value;

            // Front segment turns soft light-yellow (high R & G, lower B); back segment stays unchanged.
            Assert.AreNotEqual(normalStatusBg, updateStatusBg);
            Assert.Greater(updateStatusBg.r, 0.85f);
            Assert.Greater(updateStatusBg.g, 0.78f);
            Assert.Less(updateStatusBg.b, updateStatusBg.r - 0.25f);
            Assert.AreEqual(normalActionBg, updateActionBg);
        }

        [Test]
        public void ToolbarWidget_AvoidsOverflowHiddenOnToolbarElements_ToPreventStencilWhiteOut()
        {
            // UnityEditor.Toolbar GUIView has depthBufferBits == 0 (no stencil buffer).
            // Setting Overflow.Hidden together with border-radius triggers stencil masking,
            // rendering the entire widget as a solid white rectangle in Unity 2022.3.
            var root = McpToolbarStatusBar.BuildToolbarWidgetForTests();
            Assert.IsNotNull(root);

            void AssertNoOverflowHidden(VisualElement element)
            {
                if (element.style.overflow.keyword == StyleKeyword.Undefined)
                {
                    Assert.AreNotEqual(
                        Overflow.Hidden,
                        element.style.overflow.value,
                        $"Toolbar element '{element.name}' ({element.GetType().Name}) must not use Overflow.Hidden inside UnityEditor.Toolbar");
                }
                foreach (var child in element.Children())
                {
                    AssertNoOverflowHidden(child);
                }
            }

            AssertNoOverflowHidden(root);
        }

        [Test]
        public void EditorWindow_CreateGUI_LazilyInstantiatesNonActiveTabs()
        {
            string savedPanel = EditorPrefs.GetString(EditorPrefKeys.EditorWindowActivePanel, string.Empty);
            bool hadSaved = EditorPrefs.HasKey(EditorPrefKeys.EditorWindowActivePanel);
            MCPForUnityEditorWindow window = null;
            try
            {
                EditorPrefs.SetString(EditorPrefKeys.EditorWindowActivePanel, "Clients");
                window = ScriptableObject.CreateInstance<MCPForUnityEditorWindow>();
                window.CreateGUI();

                var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var type = typeof(MCPForUnityEditorWindow);
                Assert.IsTrue((bool)type.GetField("clientsTabCreated", flags).GetValue(window));
                Assert.IsFalse((bool)type.GetField("depsTabCreated", flags).GetValue(window));
                Assert.IsFalse((bool)type.GetField("advancedTabCreated", flags).GetValue(window));
                Assert.IsFalse((bool)type.GetField("toolsTabCreated", flags).GetValue(window));
                Assert.IsFalse((bool)type.GetField("resourcesTabCreated", flags).GetValue(window));
                Assert.IsFalse((bool)type.GetField("assetGenTabCreated", flags).GetValue(window));

                // Switching lazily instantiates each requested tab without throwing.
                var switchPanel = type.GetMethod("SwitchPanel", flags);
                var panelEnum = type.GetNestedType("ActivePanel", flags);
                foreach (string name in new[] { "Deps", "Advanced", "Tools", "Resources", "AssetGen" })
                {
                    object val = System.Enum.Parse(panelEnum, name);
                    Assert.DoesNotThrow(() => switchPanel.Invoke(window, new[] { val }), $"Switching to {name} should succeed");
                }

                Assert.IsTrue((bool)type.GetField("depsTabCreated", flags).GetValue(window));
                Assert.IsTrue((bool)type.GetField("advancedTabCreated", flags).GetValue(window));
                Assert.IsTrue((bool)type.GetField("toolsTabCreated", flags).GetValue(window));
                Assert.IsTrue((bool)type.GetField("resourcesTabCreated", flags).GetValue(window));
                Assert.IsTrue((bool)type.GetField("assetGenTabCreated", flags).GetValue(window));
            }
            finally
            {
                if (window != null)
                {
                    Object.DestroyImmediate(window);
                }
                if (hadSaved) EditorPrefs.SetString(EditorPrefKeys.EditorWindowActivePanel, savedPanel);
                else EditorPrefs.DeleteKey(EditorPrefKeys.EditorWindowActivePanel);
            }
        }

        [Test]
        public void BuildDisplayModel_CompletedStartup_ShowsPerStageTimingAndUpdateStatusInTooltip()
        {
            var timing = new StartupTimingReport(
                totalSeconds: 1.47,
                stages: new[]
                {
                    new StartupStageTiming(ServerOperationPhase.StartingServer, 0.048),
                    new StartupStageTiming(ServerOperationPhase.WaitingForServer, 1.242),
                    new StartupStageTiming(ServerOperationPhase.ConnectingSession, 0.180)
                },
                succeeded: true);

            var zhUpToDate = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: "10.4.0",
                checkingUpdates: false,
                lastStartupTiming: timing,
                hasCheckedUpdates: true);

            StringAssert.Contains("本次启动耗时：1.47s", zhUpToDate.StatusTooltip);
            StringAssert.Contains("启动服务：48ms", zhUpToDate.StatusTooltip);
            StringAssert.Contains("等待就绪：1.24s", zhUpToDate.StatusTooltip);
            StringAssert.Contains("建立连接：180ms", zhUpToDate.StatusTooltip);
            StringAssert.Contains("更新状态：已是最新版本（v10.4.0）", zhUpToDate.StatusTooltip);
            StringAssert.DoesNotContain("uvx", zhUpToDate.StatusTooltip);

            var enChecking = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: true,
                lastStartupTiming: timing,
                hasCheckedUpdates: false);

            StringAssert.Contains("Startup time: 1.47s", enChecking.StatusTooltip);
            StringAssert.Contains("Launch server: 48ms", enChecking.StatusTooltip);
            StringAssert.Contains("Wait for ready: 1.24s", enChecking.StatusTooltip);
            StringAssert.Contains("Connect session: 180ms", enChecking.StatusTooltip);
            StringAssert.Contains("Updates: Checking for updates…", enChecking.StatusTooltip);

            var zhNotChecked = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                lastStartupTiming: timing,
                hasCheckedUpdates: false);
            StringAssert.Contains("更新状态：待检查", zhNotChecked.StatusTooltip);

            var zhFailedCheck = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                lastStartupTiming: timing,
                hasCheckedUpdates: true,
                lastUpdateCheckFailed: true);
            StringAssert.Contains("更新状态：检查更新失败", zhFailedCheck.StatusTooltip);
        }

        [Test]
        public void BuildDisplayModel_StoppedServer_HidesLastStartupTiming()
        {
            var timing = new StartupTimingReport(
                totalSeconds: 1.5,
                stages: new[] { new StartupStageTiming(ServerOperationPhase.StartingServer, 1.5) },
                succeeded: true);

            var stopped = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: false,
                latestVersion: null,
                checkingUpdates: false,
                lastStartupTiming: timing);

            StringAssert.DoesNotContain("本次启动耗时", stopped.StatusTooltip);
        }

        [Test]
        public void BuildDisplayModel_AutoUpdating_ShowsUpdatingOnStatusBarAndStageInTooltip()
        {
            var zhModel = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: true,
                latestVersion: "10.4.1",
                checkingUpdates: false,
                autoUpdateState: AutoUpdateState.Updating,
                autoUpdateStage: AutoUpdateStage.DownloadingPackage,
                autoUpdateTargetVersion: "10.4.1");

            Assert.AreEqual(ToolbarVisualStateKind.Connected, zhModel.Kind);
            Assert.AreEqual("MCP · 正在更新…", zhModel.StatusText);
            Assert.IsTrue(zhModel.ShowUpdateHighlight);
            Assert.IsFalse(zhModel.ShowUpdateBadge);
            StringAssert.Contains("10.4.1", zhModel.StatusTooltip);
            StringAssert.Contains("（下载更新包）", zhModel.StatusTooltip);
            StringAssert.DoesNotContain("…）", zhModel.StatusTooltip);

            var enModel = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: true,
                latestVersion: "10.4.1",
                checkingUpdates: false,
                autoUpdateState: AutoUpdateState.Updating,
                autoUpdateStage: AutoUpdateStage.PreparingServerRuntime,
                autoUpdateTargetVersion: "10.4.1");

            Assert.AreEqual("MCP · Updating…", enModel.StatusText);
            StringAssert.Contains("(Preparing updated server)", enModel.StatusTooltip);
            StringAssert.DoesNotContain("…)", enModel.StatusTooltip);

            // Active server startup still takes visual priority over background auto-update.
            var busyPriority = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: false,
                bridgeRunning: false,
                phase: ServerOperationPhase.StartingServer,
                elapsedSeconds: 2.0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: true,
                latestVersion: "10.4.1",
                checkingUpdates: false,
                autoUpdateState: AutoUpdateState.Updating,
                autoUpdateStage: AutoUpdateStage.DownloadingPackage,
                autoUpdateTargetVersion: "10.4.1");

            Assert.AreEqual("MCP · 启动中…", busyPriority.StatusText);
        }

        [Test]
        public void BuildDisplayModel_AutoUpdatePendingRestart_ShowsWaitingForRestartOnStatusBarAndTooltip()
        {
            var timing = new StartupTimingReport(
                totalSeconds: 0.95,
                stages: new[]
                {
                    new StartupStageTiming(ServerOperationPhase.StartingServer, 0.05),
                    new StartupStageTiming(ServerOperationPhase.WaitingForServer, 0.80),
                    new StartupStageTiming(ServerOperationPhase.ConnectingSession, 0.10)
                },
                succeeded: true);

            var zhModel = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: true,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: true,
                latestVersion: "10.4.1",
                checkingUpdates: false,
                lastStartupTiming: timing,
                autoUpdateState: AutoUpdateState.PendingRestart,
                autoUpdateTargetVersion: "10.4.1");

            Assert.AreEqual("MCP · 等待重启", zhModel.StatusText);
            Assert.IsTrue(zhModel.ShowUpdateHighlight);
            Assert.IsFalse(zhModel.ShowUpdateBadge);
            StringAssert.Contains("本次启动耗时：950ms", zhModel.StatusTooltip);
            StringAssert.Contains("已更新至 v10.4.1，等待重启生效", zhModel.StatusTooltip);
            StringAssert.Contains("重启编辑器以生效", zhModel.StatusTooltip);

            var enModel = McpToolbarStatusBarModel.BuildDisplayModel(
                zh: false,
                httpLocal: true,
                serverReachable: true,
                bridgeRunning: true,
                phase: ServerOperationPhase.Idle,
                elapsedSeconds: 0,
                lastError: null,
                currentVersion: "10.4.0",
                hasUpdate: true,
                latestVersion: "10.4.1",
                checkingUpdates: false,
                autoUpdateState: AutoUpdateState.PendingRestart,
                autoUpdateTargetVersion: "10.4.1");

            Assert.AreEqual("MCP · Restart needed", enModel.StatusText);
            StringAssert.Contains("waiting for restart", enModel.StatusTooltip);
            StringAssert.Contains("Restart Editor to Apply", enModel.StatusTooltip);
        }

        [Test]
        public void FormatDuration_FormatsBoundaryValuesCleanly()
        {
            Assert.AreEqual("<1ms", McpToolbarStatusBarModel.FormatDuration(0.0));
            Assert.AreEqual("<1ms", McpToolbarStatusBarModel.FormatDuration(0.0004));
            Assert.AreEqual("48ms", McpToolbarStatusBarModel.FormatDuration(0.048));
            Assert.AreEqual("1.00s", McpToolbarStatusBarModel.FormatDuration(0.9999));
            Assert.AreEqual("1.24s", McpToolbarStatusBarModel.FormatDuration(1.243));
            Assert.AreEqual("12.5s", McpToolbarStatusBarModel.FormatDuration(12.54));
            Assert.AreEqual("1m 15s", McpToolbarStatusBarModel.FormatDuration(75.2));
        }

        [Test]
        public void StartupTimingRecorder_RecordsCanonicalOrderAndRoundTripsJson()
        {
            var recorder = new StartupTimingRecorder();
            recorder.Begin(ServerOperationPhase.StartingServer);
            System.Threading.Thread.Sleep(15);
            recorder.TransitionTo(ServerOperationPhase.PreparingEnvironment);
            System.Threading.Thread.Sleep(15);
            recorder.TransitionTo(ServerOperationPhase.StartingServer);
            System.Threading.Thread.Sleep(15);
            recorder.TransitionTo(ServerOperationPhase.WaitingForServer);
            System.Threading.Thread.Sleep(15);
            recorder.TransitionTo(ServerOperationPhase.ConnectingSession);
            System.Threading.Thread.Sleep(15);

            var report = recorder.Complete(succeeded: true);
            Assert.IsNotNull(report);
            Assert.IsTrue(report.Succeeded);
            Assert.AreEqual(4, report.Stages.Count);
            Assert.AreEqual(ServerOperationPhase.PreparingEnvironment, report.Stages[0].Phase);
            Assert.AreEqual(ServerOperationPhase.StartingServer, report.Stages[1].Phase);
            Assert.AreEqual(ServerOperationPhase.WaitingForServer, report.Stages[2].Phase);
            Assert.AreEqual(ServerOperationPhase.ConnectingSession, report.Stages[3].Phase);

            double sum = 0;
            foreach (var stage in report.Stages)
            {
                Assert.GreaterOrEqual(stage.DurationSeconds, 0.0);
                sum += stage.DurationSeconds;
            }
            Assert.AreEqual(sum, report.TotalSeconds, 0.0001);

            // Round-trip through JSON (used for SessionState persistence across domain reloads).
            string json = report.ToJson();
            var restored = StartupTimingReport.FromJson(json);
            Assert.IsNotNull(restored);
            Assert.AreEqual(report.Stages.Count, restored.Stages.Count);
            Assert.AreEqual(report.TotalSeconds, restored.TotalSeconds, 0.0001);
            Assert.AreEqual(report.Stages[0].Phase, restored.Stages[0].Phase);

            // DiscardStage removes pre-check bucket cleanly.
            recorder.Begin(ServerOperationPhase.StartingServer);
            System.Threading.Thread.Sleep(10);
            recorder.DiscardStage(ServerOperationPhase.StartingServer);
            recorder.TransitionTo(ServerOperationPhase.ConnectingSession);
            System.Threading.Thread.Sleep(10);
            var connectOnly = recorder.Complete(succeeded: true);
            Assert.AreEqual(1, connectOnly.Stages.Count);
            Assert.AreEqual(ServerOperationPhase.ConnectingSession, connectOnly.Stages[0].Phase);

            // BeginDeferred skips pre-flight probing time and records exact fast-path stages only.
            recorder.BeginDeferred();
            System.Threading.Thread.Sleep(25); // Simulated pre-flight reachability check (must not enter StartingServer)
            recorder.TransitionTo(ServerOperationPhase.CheckingCache);
            System.Threading.Thread.Sleep(5);
            recorder.TransitionTo(ServerOperationPhase.StartingServer);
            System.Threading.Thread.Sleep(10);
            recorder.TransitionTo(ServerOperationPhase.WaitingForServer);
            System.Threading.Thread.Sleep(15);
            recorder.TransitionTo(ServerOperationPhase.ConnectingSession);
            System.Threading.Thread.Sleep(10);
            var deferredReport = recorder.Complete(succeeded: true);
            Assert.IsNotNull(deferredReport);
            Assert.AreEqual(4, deferredReport.Stages.Count);
            Assert.AreEqual(ServerOperationPhase.CheckingCache, deferredReport.Stages[0].Phase);
            Assert.AreEqual(ServerOperationPhase.StartingServer, deferredReport.Stages[1].Phase);
            Assert.AreEqual(ServerOperationPhase.WaitingForServer, deferredReport.Stages[2].Phase);
            Assert.AreEqual(ServerOperationPhase.ConnectingSession, deferredReport.Stages[3].Phase);
        }

        [Test]
        public void ParseUvxLaunchLogPhase_NeverRegressesWaitingForServerBackToStartingServer()
        {
            // During normal WaitingForServer, "Starting FastMCP" / "Uvicorn" must NOT regress to StartingServer.
            Assert.IsNull(McpServerStatusService.ParseUvxLaunchLogPhase(
                "Starting FastMCP with HTTP transport on 127.0.0.1:8080\nUvicorn running on http://127.0.0.1:8080",
                ServerOperationPhase.WaitingForServer));

            // During uvx fallback, Downloading -> Installing -> WaitingForServer progresses monotonically.
            Assert.AreEqual(
                ServerOperationPhase.DownloadingPackages,
                McpServerStatusService.ParseUvxLaunchLogPhase("Downloading mcpforunityserver", ServerOperationPhase.WaitingForServer));

            Assert.AreEqual(
                ServerOperationPhase.InstallingPackages,
                McpServerStatusService.ParseUvxLaunchLogPhase("Installing 12 packages", ServerOperationPhase.DownloadingPackages));

            Assert.AreEqual(
                ServerOperationPhase.WaitingForServer,
                McpServerStatusService.ParseUvxLaunchLogPhase("Starting FastMCP with HTTP transport", ServerOperationPhase.InstallingPackages));

            // Stale Downloading line must not regress InstallingPackages back to DownloadingPackages.
            Assert.IsNull(McpServerStatusService.ParseUvxLaunchLogPhase(
                "Downloading foo",
                ServerOperationPhase.InstallingPackages));
        }

        [Test]
        public void PostToMainThread_QueuesAndDrainsThreadSafely()
        {
            int counter = 0;
            var threads = new System.Threading.Thread[4];
            for (int i = 0; i < threads.Length; i++)
            {
                threads[i] = new System.Threading.Thread(() =>
                {
                    for (int j = 0; j < 25; j++)
                    {
                        McpServerStatusService.PostToMainThread(() => System.Threading.Interlocked.Increment(ref counter));
                    }
                });
                threads[i].Start();
            }

            foreach (var t in threads)
            {
                t.Join();
            }

            McpServerStatusService.DrainMainThreadQueue();
            Assert.AreEqual(100, counter);
        }
    }
}
