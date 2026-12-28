using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace MCPForUnityTests.Editor.Services
{
    public class McpPackageAutoUpdaterTests
    {
        private const string TestPackageName = "com.alisacat.unity-mcp-vrc";
        private string _tempProjectRoot;
        private string _installedPackageDir;

        [SetUp]
        public void SetUp()
        {
            _tempProjectRoot = Path.Combine(Path.GetTempPath(), "mcp_autoupdate_tests_" + Guid.NewGuid().ToString("N"));
            _installedPackageDir = Path.Combine(_tempProjectRoot, "Packages", TestPackageName);
            Directory.CreateDirectory(Path.Combine(_installedPackageDir, "Editor"));

            File.WriteAllText(
                Path.Combine(_installedPackageDir, "package.json"),
                new JObject
                {
                    ["name"] = TestPackageName,
                    ["version"] = "10.4.0",
                    ["vpmListingUrl"] = "https://alisacat-s.github.io/unity-mcp/index.json"
                }.ToString(),
                Encoding.UTF8);
            File.WriteAllText(Path.Combine(_installedPackageDir, "Editor", "OldScript.cs"), "// old", Encoding.UTF8);

            var vpmManifest = new JObject
            {
                ["dependencies"] = new JObject
                {
                    [TestPackageName] = new JObject { ["version"] = "10.4.0" },
                    ["com.vrchat.avatars"] = new JObject { ["version"] = "3.8.2" }
                },
                ["locked"] = new JObject
                {
                    [TestPackageName] = new JObject
                    {
                        ["version"] = "10.4.0",
                        ["dependencies"] = new JObject()
                    },
                    ["com.vrchat.avatars"] = new JObject
                    {
                        ["version"] = "3.10.7",
                        ["dependencies"] = new JObject()
                    }
                }
            };
            File.WriteAllText(
                Path.Combine(_tempProjectRoot, "Packages", "vpm-manifest.json"),
                vpmManifest.ToString(),
                Encoding.UTF8);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempProjectRoot))
                {
                    Directory.Delete(_tempProjectRoot, recursive: true);
                }
            }
            catch { }
        }

        [Test]
        public void IsSafeWritableVpmTargetPath_AllowsEmbeddedVpmAndRejectsOutsideOrGitCheckout()
        {
            Assert.IsTrue(McpPackageAutoUpdater.IsSafeWritableVpmTargetPath(
                _tempProjectRoot, _installedPackageDir, TestPackageName, out _));

            // Outside Packages/<name> -> rejected
            string outsideDir = Path.Combine(_tempProjectRoot, "Library", "PackageCache", TestPackageName + "@10.4.0");
            Directory.CreateDirectory(outsideDir);
            File.WriteAllText(Path.Combine(outsideDir, "package.json"), "{}");
            Assert.IsFalse(McpPackageAutoUpdater.IsSafeWritableVpmTargetPath(
                _tempProjectRoot, outsideDir, TestPackageName, out _));

            // Git checkout inside target -> rejected
            Directory.CreateDirectory(Path.Combine(_installedPackageDir, ".git"));
            Assert.IsFalse(McpPackageAutoUpdater.IsSafeWritableVpmTargetPath(
                _tempProjectRoot, _installedPackageDir, TestPackageName, out _));
        }

        [Test]
        public void AreVpmDependenciesSatisfied_HandlesEmptyAndMissingDependencies()
        {
            Assert.IsTrue(McpPackageAutoUpdater.AreVpmDependenciesSatisfied(_tempProjectRoot, null));
            Assert.IsTrue(McpPackageAutoUpdater.AreVpmDependenciesSatisfied(_tempProjectRoot, new JObject()));
            Assert.IsTrue(McpPackageAutoUpdater.AreVpmDependenciesSatisfied(
                _tempProjectRoot, new JObject { ["com.vrchat.avatars"] = ">=3.7.0" }));
            Assert.IsFalse(McpPackageAutoUpdater.AreVpmDependenciesSatisfied(
                _tempProjectRoot, new JObject { ["com.example.missing"] = "^1.0.0" }));
        }

        [Test]
        public void StageAndApplyVpmUpdate_EndToEnd_VerifiesHashExtractsAppliesAndUpdatesVpmManifest()
        {
            string sourceZip = CreateTestPackageZip(
                TestPackageName,
                "10.4.1",
                new Dictionary<string, string>
                {
                    ["Editor/NewScript.cs"] = "// new v10.4.1",
                    ["Editor/NewScript.cs.meta"] = "fileFormatVersion: 2\nguid: 11111111111111111111111111111111\n"
                });
            string sha256 = ComputeSha256(sourceZip);

            var release = new VpmPackageReleaseInfo
            {
                PackageName = TestPackageName,
                Version = "10.4.1",
                ZipUrl = "https://github.com/AlisaCat-S/unity-mcp/releases/download/vpm-v10.4.1/pkg.zip",
                ZipSha256 = sha256,
                ServerPackageSource = null,
                VpmDependencies = new JObject()
            };

            var observedStages = new List<AutoUpdateStage>();
            var stageResult = McpPackageAutoUpdater.StageVpmUpdateAsync(
                projectRoot: _tempProjectRoot,
                targetPackagePath: _installedPackageDir,
                currentVersion: "10.4.0",
                release: release,
                uvPath: null,
                onStageChanged: stage => observedStages.Add(stage),
                downloadFileAsync: (url, dest, ct) =>
                {
                    File.Copy(sourceZip, dest, overwrite: true);
                    return Task.CompletedTask;
                }).GetAwaiter().GetResult();

            Assert.IsTrue(stageResult.Success, stageResult.Error);
            Assert.AreEqual("10.4.1", stageResult.TargetVersion);
            CollectionAssert.Contains(observedStages, AutoUpdateStage.DownloadingPackage);
            CollectionAssert.Contains(observedStages, AutoUpdateStage.VerifyingPackage);
            CollectionAssert.Contains(observedStages, AutoUpdateStage.ExtractingPackage);

            // Live package must remain untouched until Unity restarts.
            var liveBefore = JObject.Parse(File.ReadAllText(Path.Combine(_installedPackageDir, "package.json")));
            Assert.AreEqual("10.4.0", liveBefore["version"]?.ToString());
            Assert.IsTrue(File.Exists(Path.Combine(_installedPackageDir, "Editor", "OldScript.cs")));

            // Pending state survives domain reloads.
            var pending = McpPackageAutoUpdater.LoadPendingUpdate("10.4.0", _tempProjectRoot);
            Assert.IsNotNull(pending);
            Assert.AreEqual("10.4.1", pending.TargetVersion);

            // Applying on Unity quit swaps package cleanly and updates vpm-manifest.json.
            bool applied = McpPackageAutoUpdater.TryApplyPendingUpdate(_tempProjectRoot);
            Assert.IsTrue(applied);

            var liveAfter = JObject.Parse(File.ReadAllText(Path.Combine(_installedPackageDir, "package.json")));
            Assert.AreEqual("10.4.1", liveAfter["version"]?.ToString());
            Assert.IsTrue(File.Exists(Path.Combine(_installedPackageDir, "Editor", "NewScript.cs")));
            Assert.IsFalse(File.Exists(Path.Combine(_installedPackageDir, "Editor", "OldScript.cs")));

            // vpm-manifest.json updated for our package while preserving unrelated VPM packages.
            var manifestAfter = JObject.Parse(File.ReadAllText(Path.Combine(_tempProjectRoot, "Packages", "vpm-manifest.json")));
            Assert.AreEqual("10.4.1", manifestAfter["dependencies"]?[TestPackageName]?["version"]?.ToString());
            Assert.AreEqual("10.4.1", manifestAfter["locked"]?[TestPackageName]?["version"]?.ToString());
            Assert.AreEqual("3.10.7", manifestAfter["locked"]?["com.vrchat.avatars"]?["version"]?.ToString());

            // Staging folder cleaned up after apply.
            Assert.IsFalse(Directory.Exists(McpPackageAutoUpdater.GetPendingUpdateRoot(_tempProjectRoot)));
        }

        [Test]
        public void StageVpmUpdate_RejectsSha256Mismatch_AndLeavesInstalledPackageUntouched()
        {
            string sourceZip = CreateTestPackageZip(TestPackageName, "10.4.1", new Dictionary<string, string>
            {
                ["Editor/NewScript.cs"] = "// new"
            });

            var release = new VpmPackageReleaseInfo
            {
                PackageName = TestPackageName,
                Version = "10.4.1",
                ZipUrl = "https://github.com/AlisaCat-S/unity-mcp/releases/download/vpm-v10.4.1/pkg.zip",
                ZipSha256 = new string('0', 64),
                VpmDependencies = new JObject()
            };

            var result = McpPackageAutoUpdater.StageVpmUpdateAsync(
                projectRoot: _tempProjectRoot,
                targetPackagePath: _installedPackageDir,
                currentVersion: "10.4.0",
                release: release,
                downloadFileAsync: (_, dest, _) =>
                {
                    File.Copy(sourceZip, dest, overwrite: true);
                    return Task.CompletedTask;
                }).GetAwaiter().GetResult();

            Assert.IsFalse(result.Success);
            StringAssert.Contains("Checksum mismatch", result.Error);
            Assert.IsNull(McpPackageAutoUpdater.LoadPendingUpdate("10.4.0", _tempProjectRoot));
        }

        [Test]
        public void StageVpmUpdate_RejectsZipSlipPathTraversal()
        {
            string maliciousZip = Path.Combine(_tempProjectRoot, "malicious.zip");
            using (var fs = new FileStream(maliciousZip, FileMode.Create))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var evil = archive.CreateEntry("../../evil.txt");
                using var writer = new StreamWriter(evil.Open());
                writer.Write("pwned");
            }

            var release = new VpmPackageReleaseInfo
            {
                PackageName = TestPackageName,
                Version = "10.4.1",
                ZipUrl = "https://example.com/malicious.zip",
                ZipSha256 = ComputeSha256(maliciousZip),
                VpmDependencies = new JObject()
            };

            var result = McpPackageAutoUpdater.StageVpmUpdateAsync(
                projectRoot: _tempProjectRoot,
                targetPackagePath: _installedPackageDir,
                currentVersion: "10.4.0",
                release: release,
                downloadFileAsync: (_, dest, _) =>
                {
                    File.Copy(maliciousZip, dest, overwrite: true);
                    return Task.CompletedTask;
                }).GetAwaiter().GetResult();

            Assert.IsFalse(result.Success);
            Assert.IsFalse(File.Exists(Path.Combine(_tempProjectRoot, "evil.txt")));
            Assert.IsNull(McpPackageAutoUpdater.LoadPendingUpdate("10.4.0", _tempProjectRoot));
        }

        [Test]
        public void StageVpmUpdate_RejectsNonHttpsUrl_AndSkipsUnsatisfiedDependencies()
        {
            var httpRelease = new VpmPackageReleaseInfo
            {
                PackageName = TestPackageName,
                Version = "10.4.1",
                ZipUrl = "http://insecure.example.com/pkg.zip",
                ZipSha256 = new string('a', 64),
                VpmDependencies = new JObject()
            };

            var httpResult = McpPackageAutoUpdater.StageVpmUpdateAsync(
                projectRoot: _tempProjectRoot,
                targetPackagePath: _installedPackageDir,
                currentVersion: "10.4.0",
                release: httpRelease).GetAwaiter().GetResult();

            Assert.IsFalse(httpResult.Success);
            StringAssert.Contains("HTTPS", httpResult.Error);

            var depRelease = new VpmPackageReleaseInfo
            {
                PackageName = TestPackageName,
                Version = "10.4.1",
                ZipUrl = "https://example.com/pkg.zip",
                ZipSha256 = new string('a', 64),
                VpmDependencies = new JObject { ["com.missing.dep"] = "^1.0.0" }
            };

            var depResult = McpPackageAutoUpdater.StageVpmUpdateAsync(
                projectRoot: _tempProjectRoot,
                targetPackagePath: _installedPackageDir,
                currentVersion: "10.4.0",
                release: depRelease).GetAwaiter().GetResult();

            Assert.IsFalse(depResult.Success);
            Assert.IsTrue(depResult.SkippedUnsatisfiedDependencies);
        }

        [Test]
        public void LoadPendingUpdate_CleansUpStagingWhenAlreadyOnTargetOrNewerVersion()
        {
            string sourceZip = CreateTestPackageZip(TestPackageName, "10.4.1", new Dictionary<string, string>
            {
                ["Editor/NewScript.cs"] = "// new"
            });

            var release = new VpmPackageReleaseInfo
            {
                PackageName = TestPackageName,
                Version = "10.4.1",
                ZipUrl = "https://example.com/pkg.zip",
                ZipSha256 = ComputeSha256(sourceZip),
                VpmDependencies = new JObject()
            };

            var stageResult = McpPackageAutoUpdater.StageVpmUpdateAsync(
                projectRoot: _tempProjectRoot,
                targetPackagePath: _installedPackageDir,
                currentVersion: "10.4.0",
                release: release,
                downloadFileAsync: (_, dest, _) =>
                {
                    File.Copy(sourceZip, dest, overwrite: true);
                    return Task.CompletedTask;
                }).GetAwaiter().GetResult();

            Assert.IsTrue(stageResult.Success);
            Assert.IsTrue(Directory.Exists(McpPackageAutoUpdater.GetPendingUpdateRoot(_tempProjectRoot)));

            // Once Unity is already running 10.4.1, loading pending update returns null and cleans up.
            Assert.IsNull(McpPackageAutoUpdater.LoadPendingUpdate("10.4.1", _tempProjectRoot));
            Assert.IsFalse(Directory.Exists(McpPackageAutoUpdater.GetPendingUpdateRoot(_tempProjectRoot)));
        }

        private string CreateTestPackageZip(string packageName, string version, Dictionary<string, string> files)
        {
            string zipPath = Path.Combine(_tempProjectRoot, $"test_{version}.zip");
            using var fs = new FileStream(zipPath, FileMode.Create);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Create);

            var manifest = new JObject
            {
                ["name"] = packageName,
                ["version"] = version
            };
            var pkgEntry = archive.CreateEntry("package.json");
            using (var writer = new StreamWriter(pkgEntry.Open(), new UTF8Encoding(false)))
            {
                writer.Write(manifest.ToString());
            }

            foreach (var kv in files)
            {
                var entry = archive.CreateEntry(kv.Key);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(kv.Value);
            }

            return zipPath;
        }

        private static string ComputeSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(64);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }
}
