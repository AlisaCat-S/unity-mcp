using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.Editor.Services.Transport;
using UnityEditor;

namespace MCPForUnityTests.Editor.Services
{
    /// <summary>
    /// Tests for the auto-start tick decisions (#1229): the session latch must only be
    /// written when the deferred work actually dispatches, so a domain reload that wipes
    /// the pending tick can no longer consume the once-per-session auto-start.
    /// TickCore is a pure decision — it never writes the latch and never spawns servers.
    /// The TryBeginReconnect tests only exercise its deliberate-drop paths, which never
    /// dispatch the async connect.
    /// </summary>
    public class HttpAutoStartHandlerTests : TransportPreferenceTestBase
    {
        private FakeTransportClient _fakeClient;
        private TransportManager _savedManager;
        private bool _savedLatch;
        private bool _savedConnectPending;
        private bool _savedResumeFlag;
        private bool _savedAutoStart;
        private bool _savedProjectAutoStartExisted;
        private bool _savedProjectAutoStart;
        private bool _savedUseHttpTransport;

        [SetUp]
        public void SetUp()
        {
            _savedLatch = SessionState.GetBool(HttpAutoStartHandler.SessionInitKey, false);
            _savedConnectPending = SessionState.GetBool(HttpAutoStartHandler.ConnectPendingKey, false);
            _savedResumeFlag = SessionState.GetBool(HttpBridgeReloadHandler.ResumeSessionKey, false);
            _savedAutoStart = EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false);
            string projectKey = HttpAutoStartHandler.GetProjectAutoStartPrefKey();
            _savedProjectAutoStartExisted = EditorPrefs.HasKey(projectKey);
            _savedProjectAutoStart = EditorPrefs.GetBool(projectKey, false);
            _savedUseHttpTransport = EditorPrefs.GetBool(EditorPrefKeys.UseHttpTransport, true);
            _savedManager = MCPServiceLocator.TransportManager;

            SessionState.EraseBool(HttpAutoStartHandler.SessionInitKey);
            SessionState.EraseBool(HttpAutoStartHandler.ConnectPendingKey);
            SessionState.EraseBool(HttpBridgeReloadHandler.ResumeSessionKey);
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, false);
            EditorPrefs.DeleteKey(projectKey);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, true);
            EditorConfigurationCache.Instance.Refresh();

            _fakeClient = new FakeTransportClient();
            var manager = new TransportManager();
            manager.Configure(() => _fakeClient, () => _fakeClient);
            MCPServiceLocator.Register(manager);
        }

        [TearDown]
        public void TearDown()
        {
            // Stored-false and absent are indistinguishable: every read uses GetBool(key, false).
            SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, _savedLatch);
            SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, _savedConnectPending);
            SessionState.SetBool(HttpBridgeReloadHandler.ResumeSessionKey, _savedResumeFlag);
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, _savedAutoStart);
            string projectKey = HttpAutoStartHandler.GetProjectAutoStartPrefKey();
            if (_savedProjectAutoStartExisted)
                EditorPrefs.SetBool(projectKey, _savedProjectAutoStart);
            else
                EditorPrefs.DeleteKey(projectKey);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, _savedUseHttpTransport);
            EditorConfigurationCache.Instance.Refresh();
            MCPServiceLocator.Register(_savedManager);
        }

        private static bool LatchSet =>
            SessionState.GetBool(HttpAutoStartHandler.SessionInitKey, false);

        private static bool ConnectPendingSet =>
            SessionState.GetBool(HttpAutoStartHandler.ConnectPendingKey, false);

        [Test]
        public void TickCore_EditorBusy_Defers()
        {
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);

            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.DeferBusy,
                HttpAutoStartHandler.TickCore(editorBusy: true));
            Assert.IsFalse(LatchSet);
        }

        [Test]
        public void TickCore_ResumePending_YieldsToReloadHandler()
        {
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);
            SessionState.SetBool(HttpBridgeReloadHandler.ResumeSessionKey, true);

            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.DeferToResume,
                HttpAutoStartHandler.TickCore(editorBusy: false));
            Assert.IsFalse(LatchSet);
        }

        [Test]
        public void TickCore_ResumePendingButNothingToDo_SkipsWithoutWaiting()
        {
            // Auto-start disabled and not latched: a pending resume must not keep the
            // tick alive when the only possible outcome is Skip.
            SessionState.SetBool(HttpBridgeReloadHandler.ResumeSessionKey, true);

            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.Skip,
                HttpAutoStartHandler.TickCore(editorBusy: false));
        }

        [Test]
        public void TickCore_AutoStartDisabled_SkipsWithoutLatch()
        {
            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.Skip,
                HttpAutoStartHandler.TickCore(editorBusy: false));
            Assert.IsFalse(LatchSet, "no latch when disabled — the pref is re-read on the next domain load");
        }

        [Test]
        public void TickCore_AutoStartEnabled_ShouldStartWithoutWritingLatch()
        {
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);

            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.ShouldStart,
                HttpAutoStartHandler.TickCore(editorBusy: false));
            Assert.IsFalse(LatchSet, "the caller latches only after the start work actually dispatches");
        }

        [Test]
        public void TickCore_Latched_Skips()
        {
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);
            SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, true);

            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.Skip,
                HttpAutoStartHandler.TickCore(editorBusy: false));
        }

        [Test]
        public void TickCore_LatchedWithConnectPending_Reconnects()
        {
            SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, true);
            SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);

            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.ShouldReconnect,
                HttpAutoStartHandler.TickCore(editorBusy: false),
                "a reload that killed the in-flight connect should finish connect-only, never re-spawn");
        }

        [Test]
        public void TickCore_ResumePendingBeatsReconnect()
        {
            SessionState.SetBool(HttpAutoStartHandler.SessionInitKey, true);
            SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);
            SessionState.SetBool(HttpBridgeReloadHandler.ResumeSessionKey, true);

            Assert.AreEqual(
                HttpAutoStartHandler.TickDecision.DeferToResume,
                HttpAutoStartHandler.TickCore(editorBusy: false),
                "the reload handler owns bridge revival while a resume is pending");
        }

        // Script probes through the real poll loop without creating a listener or launching a process.
        private sealed class TestServer : ServerManagementService, IServerManagementService
        {
            public Queue<bool> Reachable;
            public bool LaunchResult;
            public int Attempts;

            bool IServerManagementService.IsLocalHttpServerReachable() => Reachable.Dequeue();
            bool IServerManagementService.StartLocalHttpServer(bool quiet)
            {
                Assert.IsTrue(quiet);
                Attempts++;
                return LaunchResult;
            }
        }

        private sealed class TestBridge : BridgeControlService, IBridgeControlService
        {
            public Queue<bool> Connections;
            Task<bool> IBridgeControlService.StartAsync() => Task.FromResult(Connections.Dequeue());
        }

        [TestCase(true, false, new[] { false, true }, new[] { true }, 1, TestName = "AutoStart_OccupiedPortReusesRecoveredListener")]
        [TestCase(true, true, new[] { true, false, false, true }, new[] { false, true }, 1, TestName = "AutoStart_ListenerExitsDuringConnectLaunchesOnlyOnce")]
        [TestCase(true, false, new[] { false, false }, new bool[0], 2, TestName = "AutoStart_PersistentFailureStopsRetrying")]
        [TestCase(false, true, new[] { false, true }, new[] { true }, 0, TestName = "AutoStart_ReloadReconnectNeverLaunches")]
        public void LocalStartup(bool allowLaunch, bool launchResult, bool[] probes, bool[] connections, int attempts)
        {
            var originalServer = MCPServiceLocator.Server;
            var originalBridge = MCPServiceLocator.Bridge;
            var originalScope = EditorPrefs.HasKey(EditorPrefKeys.HttpTransportScope) ? EditorPrefs.GetString(EditorPrefKeys.HttpTransportScope) : null;
            var originalUrl = EditorPrefs.HasKey(EditorPrefKeys.HttpBaseUrl) ? EditorPrefs.GetString(EditorPrefKeys.HttpBaseUrl) : null;
            var server = new TestServer { Reachable = new Queue<bool>(probes), LaunchResult = launchResult };
            var bridge = new TestBridge { Connections = new Queue<bool>(connections) };
            try
            {
                EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);
                EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, "local");
                EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, "http://127.0.0.1:8080");
                EditorConfigurationCache.Instance.Refresh();
                SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);
                MCPServiceLocator.Register(server);
                MCPServiceLocator.Register(bridge);

                var work = HttpAutoStartHandler.WaitForServerAndConnectAsync(allowLaunch, pollDelayMs: 0);
                Assert.IsTrue(work.IsCompleted);
                work.GetAwaiter().GetResult();
                Assert.AreEqual(attempts, server.Attempts);
                Assert.IsEmpty(server.Reachable);
                Assert.IsEmpty(bridge.Connections);
            }
            finally
            {
                MCPServiceLocator.Register(originalServer);
                MCPServiceLocator.Register(originalBridge);
                if (originalScope == null) EditorPrefs.DeleteKey(EditorPrefKeys.HttpTransportScope);
                else EditorPrefs.SetString(EditorPrefKeys.HttpTransportScope, originalScope);
                if (originalUrl == null) EditorPrefs.DeleteKey(EditorPrefKeys.HttpBaseUrl);
                else EditorPrefs.SetString(EditorPrefKeys.HttpBaseUrl, originalUrl);
                EditorConfigurationCache.Instance.Refresh();
            }
        }

        [Test]
        public void TryBeginReconnect_AutoStartDisabled_DropsPendingReconnect()
        {
            SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);

            Assert.IsTrue(HttpAutoStartHandler.TryBeginReconnect());
            Assert.IsFalse(ConnectPendingSet, "a deliberate drop must consume the pending marker");
        }

        [Test]
        public void TryBeginReconnect_StdioSelected_DropsPendingReconnect()
        {
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);
            EditorPrefs.SetBool(EditorPrefKeys.UseHttpTransport, false);
            EditorConfigurationCache.Instance.Refresh();
            SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);

            Assert.IsTrue(HttpAutoStartHandler.TryBeginReconnect());
            Assert.IsFalse(ConnectPendingSet);
        }

        [Test]
        public void TryBeginReconnect_BridgeAlreadyRunning_DropsPendingReconnect()
        {
            EditorPrefs.SetBool(EditorPrefKeys.AutoStartOnLoad, true);
            var start = MCPServiceLocator.TransportManager.StartAsync(TransportMode.Http);
            Assert.IsTrue(start.IsCompleted && start.Result, "fake bridge should start synchronously");
            SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);

            Assert.IsTrue(HttpAutoStartHandler.TryBeginReconnect());
            Assert.IsFalse(ConnectPendingSet);
            Assert.AreEqual(1, _fakeClient.StartCalls, "an already-running bridge must not be restarted");
        }

        [Test]
        public void AutoStartMode_ProjectScope_AppliesOnlyToThatProject()
        {
            const string projectA = "test_proj_a_1111";
            const string projectB = "test_proj_b_2222";
            try
            {
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Project, projectA, markCurrentSessionHandled: false);

                Assert.AreEqual(AutoStartMode.Project, HttpAutoStartHandler.GetAutoStartMode(projectA));
                Assert.IsTrue(HttpAutoStartHandler.IsAutoStartEnabled(projectA));
                Assert.AreEqual(HttpAutoStartHandler.TickDecision.ShouldStart, HttpAutoStartHandler.TickCore(editorBusy: false, projectHashOverride: projectA));

                Assert.AreEqual(AutoStartMode.Off, HttpAutoStartHandler.GetAutoStartMode(projectB));
                Assert.IsFalse(HttpAutoStartHandler.IsAutoStartEnabled(projectB));
                Assert.AreEqual(HttpAutoStartHandler.TickDecision.Skip, HttpAutoStartHandler.TickCore(editorBusy: false, projectHashOverride: projectB));

                Assert.IsFalse(EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false));
            }
            finally
            {
                EditorPrefs.DeleteKey(HttpAutoStartHandler.GetProjectAutoStartPrefKey(projectA));
                EditorPrefs.DeleteKey(HttpAutoStartHandler.GetProjectAutoStartPrefKey(projectB));
            }
        }

        [Test]
        public void AutoStartMode_Transitions_SwitchCleanlyAcrossOffProjectAndGlobal()
        {
            const string projectA = "test_proj_a_3333";
            const string projectB = "test_proj_b_4444";
            const string projectC = "test_proj_c_5555";
            try
            {
                // Project C opts into per-project auto-start independently.
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Project, projectC, markCurrentSessionHandled: false);

                // Enable Global from Project A -> applies to A, B, and C.
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Global, projectA, markCurrentSessionHandled: false);
                Assert.AreEqual(AutoStartMode.Global, HttpAutoStartHandler.GetAutoStartMode(projectA));
                Assert.AreEqual(AutoStartMode.Global, HttpAutoStartHandler.GetAutoStartMode(projectB));
                Assert.AreEqual(AutoStartMode.Global, HttpAutoStartHandler.GetAutoStartMode(projectC));
                Assert.IsTrue(EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false));

                // Narrow from Global to This Project in Project A -> A stays Project, B turns Off, C keeps Project.
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Project, projectA, markCurrentSessionHandled: false);
                Assert.AreEqual(AutoStartMode.Project, HttpAutoStartHandler.GetAutoStartMode(projectA));
                Assert.AreEqual(AutoStartMode.Off, HttpAutoStartHandler.GetAutoStartMode(projectB));
                Assert.AreEqual(AutoStartMode.Project, HttpAutoStartHandler.GetAutoStartMode(projectC));
                Assert.IsFalse(EditorPrefs.GetBool(EditorPrefKeys.AutoStartOnLoad, false));

                // Turning Off in Project A clears A while keeping Project C intact.
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Off, projectA, markCurrentSessionHandled: false);
                Assert.AreEqual(AutoStartMode.Off, HttpAutoStartHandler.GetAutoStartMode(projectA));
                Assert.AreEqual(AutoStartMode.Project, HttpAutoStartHandler.GetAutoStartMode(projectC));

                // Enabling Global then turning Off from Project B clears Global cleanly.
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Global, projectA, markCurrentSessionHandled: false);
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Off, projectB, markCurrentSessionHandled: false);
                Assert.AreEqual(AutoStartMode.Off, HttpAutoStartHandler.GetAutoStartMode(projectA));
                Assert.AreEqual(AutoStartMode.Off, HttpAutoStartHandler.GetAutoStartMode(projectB));
                Assert.AreEqual(AutoStartMode.Project, HttpAutoStartHandler.GetAutoStartMode(projectC));
            }
            finally
            {
                EditorPrefs.DeleteKey(HttpAutoStartHandler.GetProjectAutoStartPrefKey(projectA));
                EditorPrefs.DeleteKey(HttpAutoStartHandler.GetProjectAutoStartPrefKey(projectB));
                EditorPrefs.DeleteKey(HttpAutoStartHandler.GetProjectAutoStartPrefKey(projectC));
            }
        }

        [Test]
        public void SetAutoStartMode_InteractiveEnable_DefersToNextLaunchAndOffCancelsPendingReconnect()
        {
            const string projectA = "test_proj_a_6666";
            try
            {
                // Enabling interactively in an already-open session latches the current session
                // so a mid-session domain reload won't unexpectedly launch MCP.
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Project, projectA, markCurrentSessionHandled: true);
                Assert.IsTrue(LatchSet);
                Assert.AreEqual(HttpAutoStartHandler.TickDecision.Skip, HttpAutoStartHandler.TickCore(editorBusy: false, projectHashOverride: projectA));

                // Simulate next Unity launch (SessionState cleared): auto-start triggers once ready.
                SessionState.EraseBool(HttpAutoStartHandler.SessionInitKey);
                Assert.AreEqual(HttpAutoStartHandler.TickDecision.DeferBusy, HttpAutoStartHandler.TickCore(editorBusy: true, projectHashOverride: projectA));
                Assert.AreEqual(HttpAutoStartHandler.TickDecision.ShouldStart, HttpAutoStartHandler.TickCore(editorBusy: false, projectHashOverride: projectA));

                // Disabling cancels any pending reconnect marker.
                SessionState.SetBool(HttpAutoStartHandler.ConnectPendingKey, true);
                HttpAutoStartHandler.SetAutoStartMode(AutoStartMode.Off, projectA, markCurrentSessionHandled: true);
                Assert.IsFalse(ConnectPendingSet);
                Assert.AreEqual(AutoStartMode.Off, HttpAutoStartHandler.GetAutoStartMode(projectA));
            }
            finally
            {
                EditorPrefs.DeleteKey(HttpAutoStartHandler.GetProjectAutoStartPrefKey(projectA));
            }
        }
    }
}
