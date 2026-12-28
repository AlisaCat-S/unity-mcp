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
    }
}
