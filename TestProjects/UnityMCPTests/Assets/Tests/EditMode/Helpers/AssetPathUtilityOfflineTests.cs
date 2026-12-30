using NUnit.Framework;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Constants;
using UnityEditor;

namespace MCPForUnityTests.Editor.Helpers
{
    public class AssetPathUtilityOfflineTests
    {
        private bool _originalForceRefresh;

        [SetUp]
        public void SetUp()
        {
            _originalForceRefresh = EditorPrefs.GetBool(EditorPrefKeys.DevModeForceServerRefresh, false);
        }

        [TearDown]
        public void TearDown()
        {
            EditorPrefs.SetBool(EditorPrefKeys.DevModeForceServerRefresh, _originalForceRefresh);
        }

        [Test]
        public void ShouldUseUvxOffline_WhenForceRefreshEnabled_ReturnsFalse()
        {
            EditorPrefs.SetBool(EditorPrefKeys.DevModeForceServerRefresh, true);
            Assert.IsFalse(AssetPathUtility.ShouldUseUvxOffline());
        }

        [Test]
        public void ShouldUseUvxOffline_DoesNotThrow()
        {
            EditorPrefs.SetBool(EditorPrefKeys.DevModeForceServerRefresh, false);
            Assert.DoesNotThrow(() => AssetPathUtility.ShouldUseUvxOffline());
        }

        [Test]
        public void ShouldUseUvxOffline_DoesNotBlockMainThread()
        {
            EditorPrefs.SetBool(EditorPrefKeys.DevModeForceServerRefresh, false);
            AssetPathUtility.InvalidateOfflineProbeCache();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            AssetPathUtility.ShouldUseUvxOffline();
            sw.Stop();

            Assert.Less(sw.ElapsedMilliseconds, 500, "Offline probe must not block the Unity main thread");
        }

        [Test]
        public void ResolveMcpServerPackageSource_PrefersCustomVpmSourceOverVersionPin_AndAllowsOverride()
        {
            const string vpmWheel = "https://github.com/AlisaCat-S/unity-mcp/releases/download/vpm-v10.4.4/mcpforunityserver-10.4.4-py3-none-any.whl";

            Assert.AreEqual(
                vpmWheel,
                AssetPathUtility.ResolveMcpServerPackageSource(null, "10.4.4", vpmWheel),
                "VPM mcpServerPackageSource should be used when no manual override is set");

            Assert.AreEqual(
                "https://example.invalid/custom.whl",
                AssetPathUtility.ResolveMcpServerPackageSource("https://example.invalid/custom.whl", "10.4.4", vpmWheel),
                "Explicit source override must take precedence over VPM custom server source");

            Assert.AreEqual(
                "mcpforunityserver==10.4.1",
                AssetPathUtility.ResolveMcpServerPackageSource(null, "10.4.1", null),
                "Standard installs should fall back to version-pinned PyPI package");
        }
    }
}
