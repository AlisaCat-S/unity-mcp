using System;
using System.IO;
using MCPForUnity.Editor.Services.Server;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Services.Server
{
    public class LocalServerRuntimeTests
    {
        private string _tempRoot;

        [SetUp]
        public void SetUp()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "mcp_runtime_tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            LocalServerRuntime.RuntimeRootOverrideForTests = _tempRoot;
        }

        [TearDown]
        public void TearDown()
        {
            LocalServerRuntime.RuntimeRootOverrideForTests = null;
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch { }
        }

        [TestCase("mcpforunityserver==10.4.0", true)]
        [TestCase("mcpforunityserver==10.4.1", true)]
        [TestCase("https://github.com/AlisaCat-S/unity-mcp/releases/download/vpm-v10.4.1/mcpforunityserver-10.4.1-py3-none-any.whl", true)]
        [TestCase("https://example.com/pkg-1.0.0-py3-none-any.whl?sig=123", true)]
        [TestCase("mcpforunityserver>=0.0.0a0", false)]
        [TestCase("mcpforunityserver==10.4.*", false)]
        [TestCase("mcpforunityserver", false)]
        [TestCase("file:///D:/pi projects/unity-mcp/Server", false)]
        [TestCase("D:\\pi projects\\unity-mcp\\Server", false)]
        [TestCase("git+https://github.com/CoplayDev/unity-mcp.git", false)]
        [TestCase("https://github.com/CoplayDev/unity-mcp", false)]
        [TestCase("", false)]
        [TestCase(null, false)]
        public void IsCacheablePackageSource_MatchesPinnedSourcesOnly(string source, bool expected)
        {
            Assert.AreEqual(expected, LocalServerRuntime.IsCacheablePackageSource(source));
        }

        [Test]
        public void ComputeSourceKey_IsDeterministicAndDistinct()
        {
            string k1 = LocalServerRuntime.ComputeSourceKey("mcpforunityserver==10.4.0");
            string k1Again = LocalServerRuntime.ComputeSourceKey("  mcpforunityserver==10.4.0  ");
            string k2 = LocalServerRuntime.ComputeSourceKey("mcpforunityserver==10.4.1");

            Assert.AreEqual(k1, k1Again);
            Assert.AreNotEqual(k1, k2);
            StringAssert.StartsWith("rt_", k1);
        }

        [Test]
        public void TryGetReadyExecutable_ReturnsTrue_WhenManifestAndBinariesMatch()
        {
            const string source = "mcpforunityserver==10.4.0";
            string runtimeDir = LocalServerRuntime.GetRuntimeDirectory(source);
            string pythonPath = LocalServerRuntime.GetVenvPythonPath(runtimeDir);
            string entrypointPath = LocalServerRuntime.GetVenvEntrypointPath(runtimeDir);

            Directory.CreateDirectory(Path.GetDirectoryName(pythonPath));
            File.WriteAllText(pythonPath, string.Empty);
            File.WriteAllText(entrypointPath, string.Empty);

            var manifest = new JObject
            {
                ["schema"] = 1,
                ["source"] = source,
                ["createdUtc"] = DateTime.UtcNow.ToString("O")
            };
            File.WriteAllText(Path.Combine(runtimeDir, ".ready"), manifest.ToString());

            Assert.IsTrue(LocalServerRuntime.TryGetReadyExecutable(source, out string exe));
            Assert.AreEqual(entrypointPath, exe);
        }

        [Test]
        public void TryGetReadyExecutable_ReturnsFalse_WhenSourceMismatchesOrBinaryMissing()
        {
            const string source = "mcpforunityserver==10.4.0";
            string runtimeDir = LocalServerRuntime.GetRuntimeDirectory(source);
            string pythonPath = LocalServerRuntime.GetVenvPythonPath(runtimeDir);
            string entrypointPath = LocalServerRuntime.GetVenvEntrypointPath(runtimeDir);

            Directory.CreateDirectory(Path.GetDirectoryName(pythonPath));
            File.WriteAllText(pythonPath, string.Empty);

            // Entrypoint missing -> false
            var manifest = new JObject { ["schema"] = 1, ["source"] = source };
            File.WriteAllText(Path.Combine(runtimeDir, ".ready"), manifest.ToString());
            Assert.IsFalse(LocalServerRuntime.TryGetReadyExecutable(source, out _));

            // Source mismatch -> false
            File.WriteAllText(entrypointPath, string.Empty);
            var wrongManifest = new JObject { ["schema"] = 1, ["source"] = "mcpforunityserver==9.9.9" };
            File.WriteAllText(Path.Combine(runtimeDir, ".ready"), wrongManifest.ToString());
            Assert.IsFalse(LocalServerRuntime.TryGetReadyExecutable(source, out _));
        }

        [Test]
        public void ClearCachedRuntimes_RemovesRuntimeDirectories()
        {
            string dir = LocalServerRuntime.GetRuntimeDirectory("mcpforunityserver==10.4.0");
            Directory.CreateDirectory(dir);
            Assert.IsTrue(Directory.Exists(dir));

            LocalServerRuntime.ClearCachedRuntimes();
            Assert.IsFalse(Directory.Exists(dir));
        }

        [Test]
        public void PruneOldRuntimes_RetainsUpToMaxRetainedRuntimesInLruOrder()
        {
            int total = LocalServerRuntime.MaxRetainedRuntimes + 2;
            var dirs = new string[total];
            var baseUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            for (int i = 0; i < total; i++)
            {
                string source = $"mcpforunityserver==10.4.{i}";
                string dir = LocalServerRuntime.GetRuntimeDirectory(source);
                Directory.CreateDirectory(dir);
                string ready = Path.Combine(dir, ".ready");
                File.WriteAllText(ready, "{}");
                File.SetLastWriteTimeUtc(ready, baseUtc.AddMinutes(i));
                dirs[i] = dir;
            }

            LocalServerRuntime.PruneOldRuntimes(dirs[total - 1]);

            Assert.GreaterOrEqual(LocalServerRuntime.MaxRetainedRuntimes, 5);
            for (int i = 0; i < total; i++)
            {
                bool shouldExist = i >= total - LocalServerRuntime.MaxRetainedRuntimes;
                Assert.AreEqual(shouldExist, Directory.Exists(dirs[i]), $"Unexpected state for runtime index {i}");
            }
        }

        [Test]
        public void ResolveExecutablePath_FindsBareExecutableInExtraPathPrependWithSpaces()
        {
            string binDir = Path.Combine(_tempRoot, "my uv bin");
            Directory.CreateDirectory(binDir);
            string exeName = System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(
                System.Runtime.InteropServices.OSPlatform.Windows)
                ? "uv.exe"
                : "uv";
            string expectedPath = Path.Combine(binDir, exeName);
            File.WriteAllText(expectedPath, string.Empty);

            string resolved = LocalServerRuntime.ResolveExecutablePath("uv", binDir);
            Assert.AreEqual(expectedPath, resolved);
        }

        [Test]
        public void ReportInstallStage_OfflineMode_NeverReportsDownloading()
        {
            var stages = new System.Collections.Generic.List<LocalRuntimePrepStage>();
            LocalServerRuntime.ReportInstallStage("Resolved 70 packages in 15ms", offline: true, stages.Add);
            LocalServerRuntime.ReportInstallStage("Installed 70 packages in 1.2s", offline: true, stages.Add);
            LocalServerRuntime.ReportInstallStage("Bytecode compiled 3685 files in 5.8s", offline: true, stages.Add);

            CollectionAssert.DoesNotContain(stages, LocalRuntimePrepStage.DownloadingPackages);
            CollectionAssert.Contains(stages, LocalRuntimePrepStage.InstallingPackages);
        }

        [Test]
        public void ReportInstallStage_OnlineMode_ReportsDownloadingThenInstalling()
        {
            var stages = new System.Collections.Generic.List<LocalRuntimePrepStage>();
            LocalServerRuntime.ReportInstallStage("Resolved 70 packages in 2.4s", offline: false, stages.Add);
            LocalServerRuntime.ReportInstallStage("Downloading mcpforunityserver", offline: false, stages.Add);
            LocalServerRuntime.ReportInstallStage("Prepared 1 package in 1.1s", offline: false, stages.Add);
            LocalServerRuntime.ReportInstallStage("Bytecode compiled 3685 files in 5.0s", offline: false, stages.Add);

            Assert.AreEqual(LocalRuntimePrepStage.DownloadingPackages, stages[0]);
            Assert.AreEqual(LocalRuntimePrepStage.DownloadingPackages, stages[1]);
            Assert.AreEqual(LocalRuntimePrepStage.InstallingPackages, stages[2]);
            Assert.AreEqual(LocalRuntimePrepStage.InstallingPackages, stages[3]);
        }
    }
}
