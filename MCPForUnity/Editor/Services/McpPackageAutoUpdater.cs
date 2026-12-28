using System;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Server;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Services
{
    internal enum AutoUpdateState
    {
        Idle,
        Updating,
        PendingRestart,
        Failed
    }

    internal enum AutoUpdateStage
    {
        None,
        FetchingMetadata,
        DownloadingPackage,
        VerifyingPackage,
        ExtractingPackage,
        PreparingServerRuntime
    }

    internal sealed class PendingUpdateRecord
    {
        [JsonProperty("packageName")]
        public string PackageName { get; set; }

        [JsonProperty("fromVersion")]
        public string FromVersion { get; set; }

        [JsonProperty("targetVersion")]
        public string TargetVersion { get; set; }

        [JsonProperty("targetPackagePath")]
        public string TargetPackagePath { get; set; }

        [JsonProperty("stagedPackagePath")]
        public string StagedPackagePath { get; set; }

        [JsonProperty("serverPackageSource")]
        public string ServerPackageSource { get; set; }

        [JsonProperty("vpmDependencies")]
        public JObject VpmDependencies { get; set; }

        [JsonProperty("stagedUtc")]
        public string StagedUtc { get; set; }
    }

    internal sealed class AutoUpdateStageResult
    {
        public bool Success { get; set; }
        public bool SkippedUnsatisfiedDependencies { get; set; }
        public string TargetVersion { get; set; }
        public string Error { get; set; }
        public PendingUpdateRecord Record { get; set; }
    }

    /// <summary>
    /// Safely downloads, verifies, stages, and pre-warms VPM package updates in the background
    /// without disrupting an active Unity session. The staged package is atomically swapped into
    /// <c>Packages/&lt;packageName&gt;</c> when Unity quits or restarts, while the new Python
    /// server runtime is pre-installed into its own version-keyed directory ahead of time.
    /// </summary>
    internal static class McpPackageAutoUpdater
    {
        private const string PendingDirRelative = "Library/MCPForUnity/PendingUpdate";
        private const string PendingMarkerFileName = "pending.json";
        private static readonly Regex Hex64Regex = new Regex("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);
        private static readonly Regex PlainSemVerRegex = new Regex(
            @"^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$",
            RegexOptions.Compiled);

        internal static string GetProjectRoot()
        {
            return Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        }

        internal static string GetPendingUpdateRoot(string projectRoot = null)
        {
            string root = string.IsNullOrEmpty(projectRoot) ? GetProjectRoot() : Path.GetFullPath(projectRoot);
            return Path.Combine(root, PendingDirRelative.Replace('/', Path.DirectorySeparatorChar));
        }

        internal static string GetUpdateLogPath(string projectRoot = null)
        {
            string root = string.IsNullOrEmpty(projectRoot) ? GetProjectRoot() : Path.GetFullPath(projectRoot);
            return Path.Combine(root, "Library", "MCPForUnity", "Logs", "package-update.log");
        }

        /// <summary>
        /// Checks whether the currently loaded package is a writable embedded VPM installation
        /// (e.g. installed by ALCOM/VCC into <c>Packages/com.alisacat.unity-mcp-vrc</c>).
        /// Refuses local dev checkouts, symlinks/junctions, Git UPM packages, and Asset Store installs.
        /// Must be called on the Unity main thread.
        /// </summary>
        internal static bool CanAutoUpdateInstalledVpmPackage(
            out string targetPackagePath,
            out string packageName,
            out string listingUrl,
            out string reason)
        {
            targetPackagePath = null;
            packageName = null;
            listingUrl = null;
            reason = null;

            try
            {
                if (Application.isBatchMode)
                {
                    reason = "Batch mode";
                    return false;
                }

                var concreteUpdates = MCPServiceLocator.Updates as PackageUpdateService ?? new PackageUpdateService();
                if (!concreteUpdates.TryGetVpmUpdateInfo(out listingUrl, out packageName)
                    || string.IsNullOrWhiteSpace(listingUrl)
                    || string.IsNullOrWhiteSpace(packageName))
                {
                    reason = "Not a VPM package";
                    return false;
                }

                var packageInfo = PackageInfo.FindForAssembly(typeof(McpPackageAutoUpdater).Assembly);
                if (packageInfo == null)
                {
                    reason = "PackageInfo unavailable";
                    return false;
                }

                if (packageInfo.source != PackageSource.Embedded)
                {
                    reason = $"Unsupported package source: {packageInfo.source}";
                    return false;
                }

                string projectRoot = GetProjectRoot();
                string resolvedPath = packageInfo.resolvedPath;
                if (!IsSafeWritableVpmTargetPath(projectRoot, resolvedPath, packageName, out reason))
                {
                    return false;
                }

                targetPackagePath = Path.GetFullPath(resolvedPath);
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Pure filesystem validation ensuring <paramref name="targetPath"/> is a concrete,
        /// non-symlink, non-git directory directly at <c>&lt;projectRoot&gt;/Packages/&lt;packageName&gt;</c>.
        /// </summary>
        internal static bool IsSafeWritableVpmTargetPath(
            string projectRoot,
            string targetPath,
            string packageName,
            out string reason)
        {
            reason = null;

            if (string.IsNullOrWhiteSpace(projectRoot)
                || string.IsNullOrWhiteSpace(targetPath)
                || string.IsNullOrWhiteSpace(packageName))
            {
                reason = "Missing path parameters";
                return false;
            }

            if (packageName.IndexOf('/') >= 0 || packageName.IndexOf('\\') >= 0 || packageName.Contains(".."))
            {
                reason = "Invalid package name";
                return false;
            }

            try
            {
                string expectedDir = NormalizeDirectoryPath(Path.Combine(projectRoot, "Packages", packageName));
                string actualDir = NormalizeDirectoryPath(targetPath);

                if (!string.Equals(expectedDir, actualDir, StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Target package is outside Packages/<packageName>";
                    return false;
                }

                if (!Directory.Exists(actualDir))
                {
                    reason = "Target package directory does not exist";
                    return false;
                }

                var attrs = File.GetAttributes(actualDir);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    reason = "Target package directory is a symlink or junction";
                    return false;
                }

                if (Directory.Exists(Path.Combine(actualDir, ".git"))
                    || File.Exists(Path.Combine(actualDir, ".git")))
                {
                    reason = "Target package is a git checkout";
                    return false;
                }

                if (!File.Exists(Path.Combine(actualDir, "package.json")))
                {
                    reason = "Target package.json missing";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Checks whether any VPM dependencies declared by the incoming release are already
        /// present in the project's <c>Packages/vpm-manifest.json</c>. If a release introduces
        /// brand-new external VPM dependencies, auto-update defers to ALCOM/VCC.
        /// </summary>
        internal static bool AreVpmDependenciesSatisfied(string projectRoot, JObject vpmDependencies)
        {
            if (vpmDependencies == null || vpmDependencies.Count == 0)
            {
                return true;
            }

            try
            {
                string manifestPath = Path.Combine(projectRoot, "Packages", "vpm-manifest.json");
                if (!File.Exists(manifestPath))
                {
                    return false;
                }

                var manifest = JObject.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                var locked = manifest["locked"] as JObject;
                if (locked == null)
                {
                    return false;
                }

                foreach (var prop in vpmDependencies.Properties())
                {
                    var lockedEntry = locked[prop.Name] as JObject;
                    if (lockedEntry == null)
                    {
                        return false;
                    }

                    string lockedVersion = lockedEntry["version"]?.ToString()?.Trim();
                    string requiredRange = prop.Value?.ToString()?.Trim();
                    if (!IsSemVerRangeSatisfied(lockedVersion, requiredRange))
                    {
                        return false;
                    }
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        internal static bool IsSemVerRangeSatisfied(string installedVersion, string rangeExpression)
        {
            if (string.IsNullOrWhiteSpace(installedVersion))
            {
                return false;
            }

            if (string.IsNullOrWhiteSpace(rangeExpression)
                || string.Equals(rangeExpression.Trim(), "*", StringComparison.Ordinal))
            {
                return true;
            }

            // Conservative: defer union ("||") or complex expressions to ALCOM/VCC.
            if (rangeExpression.Contains("||"))
            {
                return false;
            }

            string[] tokens = rangeExpression.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                return false;
            }

            foreach (string rawToken in tokens)
            {
                if (!SatisfiesSingleConstraint(installedVersion, rawToken.Trim()))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool SatisfiesSingleConstraint(string installedVersion, string constraint)
        {
            if (string.IsNullOrEmpty(constraint) || constraint == "*")
            {
                return true;
            }

            if (constraint.StartsWith(">=", StringComparison.Ordinal))
            {
                return PackageUpdateService.TryCompareVersions(installedVersion, constraint.Substring(2), out int cmp) && cmp >= 0;
            }

            if (constraint.StartsWith("<=", StringComparison.Ordinal))
            {
                return PackageUpdateService.TryCompareVersions(installedVersion, constraint.Substring(2), out int cmp) && cmp <= 0;
            }

            if (constraint.StartsWith(">", StringComparison.Ordinal))
            {
                return PackageUpdateService.TryCompareVersions(installedVersion, constraint.Substring(1), out int cmp) && cmp > 0;
            }

            if (constraint.StartsWith("<", StringComparison.Ordinal))
            {
                return PackageUpdateService.TryCompareVersions(installedVersion, constraint.Substring(1), out int cmp) && cmp < 0;
            }

            if (constraint.StartsWith("^", StringComparison.Ordinal))
            {
                string baseVer = constraint.Substring(1);
                if (!TryParseCoreTriple(baseVer, out int maj, out int min, out int pat))
                {
                    return false;
                }

                string upper = maj > 0
                    ? $"{maj + 1}.0.0"
                    : (min > 0 ? $"0.{min + 1}.0" : $"0.0.{pat + 1}");

                return PackageUpdateService.TryCompareVersions(installedVersion, baseVer, out int lowCmp) && lowCmp >= 0
                    && PackageUpdateService.TryCompareVersions(installedVersion, upper, out int highCmp) && highCmp < 0;
            }

            if (constraint.StartsWith("~", StringComparison.Ordinal))
            {
                string baseVer = constraint.Substring(1);
                if (!TryParseCoreTriple(baseVer, out int maj, out int min, out _))
                {
                    return false;
                }

                string upper = $"{maj}.{min + 1}.0";
                return PackageUpdateService.TryCompareVersions(installedVersion, baseVer, out int lowCmp) && lowCmp >= 0
                    && PackageUpdateService.TryCompareVersions(installedVersion, upper, out int highCmp) && highCmp < 0;
            }

            string exact = constraint.StartsWith("=", StringComparison.Ordinal) ? constraint.Substring(1) : constraint;
            return PackageUpdateService.TryCompareVersions(installedVersion, exact, out int exactCmp) && exactCmp == 0;
        }

        private static bool TryParseCoreTriple(string version, out int major, out int minor, out int patch)
        {
            major = 0;
            minor = 0;
            patch = 0;
            if (string.IsNullOrWhiteSpace(version))
            {
                return false;
            }

            var match = Regex.Match(version.Trim().TrimStart('v', 'V'), @"^(\d+)\.(\d+)\.(\d+)");
            return match.Success
                && int.TryParse(match.Groups[1].Value, out major)
                && int.TryParse(match.Groups[2].Value, out minor)
                && int.TryParse(match.Groups[3].Value, out patch);
        }

        /// <summary>
        /// Downloads, verifies (SHA-256), extracts, validates, and stages a VPM package update
        /// into <c>Library/MCPForUnity/PendingUpdate</c>, and pre-installs its matching Python
        /// server wheel into a new <see cref="LocalServerRuntime"/> directory.
        /// Safe to run completely off the Unity main thread.
        /// </summary>
        internal static async Task<AutoUpdateStageResult> StageVpmUpdateAsync(
            string projectRoot,
            string targetPackagePath,
            string currentVersion,
            VpmPackageReleaseInfo release,
            string uvPath = null,
            string extraPathPrepend = null,
            string updateLogPath = null,
            Action<AutoUpdateStage> onStageChanged = null,
            Func<string, string, CancellationToken, Task> downloadFileAsync = null,
            bool allowNonHttpsForTests = false,
            CancellationToken cancellationToken = default)
        {
            if (release == null || string.IsNullOrWhiteSpace(release.Version) || string.IsNullOrWhiteSpace(release.PackageName))
            {
                return new AutoUpdateStageResult { Success = false, Error = "Missing release metadata." };
            }

            if (!IsSafeWritableVpmTargetPath(projectRoot, targetPackagePath, release.PackageName, out string targetReason))
            {
                return new AutoUpdateStageResult { Success = false, TargetVersion = release.Version, Error = targetReason };
            }

            if (!AreVpmDependenciesSatisfied(projectRoot, release.VpmDependencies))
            {
                return new AutoUpdateStageResult
                {
                    Success = false,
                    SkippedUnsatisfiedDependencies = true,
                    TargetVersion = release.Version,
                    Error = "Release requires additional VPM dependencies."
                };
            }

            if (!ValidateDownloadUrl(release.ZipUrl, allowNonHttpsForTests, out string urlError))
            {
                return new AutoUpdateStageResult { Success = false, TargetVersion = release.Version, Error = urlError };
            }

            if (string.IsNullOrWhiteSpace(release.ZipSha256) || !Hex64Regex.IsMatch(release.ZipSha256.Trim()))
            {
                return new AutoUpdateStageResult { Success = false, TargetVersion = release.Version, Error = "Missing or invalid package checksum." };
            }

            string pendingRoot = GetPendingUpdateRoot(projectRoot);
            string versionFolderName = SanitizePathSegment(release.Version);
            string versionDir = Path.Combine(pendingRoot, versionFolderName);
            string zipTmpPath = Path.Combine(versionDir, "package.zip.tmp");
            string zipPath = Path.Combine(versionDir, "package.zip");
            string stagedDir = Path.Combine(versionDir, "staged");

            try
            {
                Directory.CreateDirectory(versionDir);

                if (Directory.Exists(stagedDir))
                {
                    Directory.Delete(stagedDir, recursive: true);
                }

                // 1. Download VPM zip
                onStageChanged?.Invoke(AutoUpdateStage.DownloadingPackage);
                var downloader = downloadFileAsync ?? DefaultDownloadFileAsync;
                await downloader(release.ZipUrl, zipTmpPath, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }
                File.Move(zipTmpPath, zipPath);

                // 2. Verify SHA-256
                onStageChanged?.Invoke(AutoUpdateStage.VerifyingPackage);
                if (!VerifyFileSha256(zipPath, release.ZipSha256, out string actualHash))
                {
                    TryDeleteFile(zipPath);
                    return new AutoUpdateStageResult
                    {
                        Success = false,
                        TargetVersion = release.Version,
                        Error = $"Checksum mismatch (expected {release.ZipSha256}, got {actualHash})."
                    };
                }

                // 3. Extract zip safely with Zip Slip protection
                onStageChanged?.Invoke(AutoUpdateStage.ExtractingPackage);
                ExtractZipSafely(zipPath, stagedDir);
                TryDeleteFile(zipPath);

                // 4. Validate staged package.json
                if (!ValidateStagedPackage(stagedDir, release.PackageName, release.Version, out string validationError))
                {
                    TryDeleteDirectory(versionDir);
                    return new AutoUpdateStageResult
                    {
                        Success = false,
                        TargetVersion = release.Version,
                        Error = validationError
                    };
                }

                // 5. Pre-warm matching Python server runtime in its own version-keyed directory (best-effort)
                if (!string.IsNullOrWhiteSpace(release.ServerPackageSource)
                    && LocalServerRuntime.IsCacheablePackageSource(release.ServerPackageSource)
                    && !string.IsNullOrWhiteSpace(uvPath))
                {
                    onStageChanged?.Invoke(AutoUpdateStage.PreparingServerRuntime);
                    try
                    {
                        string logPath = string.IsNullOrEmpty(updateLogPath) ? GetUpdateLogPath(projectRoot) : updateLogPath;
                        await LocalServerRuntime.EnsureReadyAsync(
                            uvPath,
                            release.ServerPackageSource,
                            extraPathPrepend,
                            logPath,
                            onStageChanged: null,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        McpLog.Info($"Server runtime pre-warm skipped: {ex.Message}");
                    }
                }

                // 6. Atomically write pending.json marker
                var record = new PendingUpdateRecord
                {
                    PackageName = release.PackageName,
                    FromVersion = currentVersion,
                    TargetVersion = release.Version,
                    TargetPackagePath = Path.GetFullPath(targetPackagePath),
                    StagedPackagePath = Path.GetFullPath(stagedDir),
                    ServerPackageSource = release.ServerPackageSource,
                    VpmDependencies = release.VpmDependencies != null
                        ? (JObject)release.VpmDependencies.DeepClone()
                        : new JObject(),
                    StagedUtc = DateTime.UtcNow.ToString("O")
                };

                string markerPath = Path.Combine(pendingRoot, PendingMarkerFileName);
                WriteJsonAtomic(markerPath, JObject.FromObject(record));

                // Clean up any older staged version directories while preserving the active one.
                CleanupOtherPendingVersions(pendingRoot, versionDir);

                return new AutoUpdateStageResult
                {
                    Success = true,
                    TargetVersion = release.Version,
                    Record = record
                };
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(zipTmpPath);
                return new AutoUpdateStageResult { Success = false, TargetVersion = release.Version, Error = "Update cancelled." };
            }
            catch (Exception ex)
            {
                TryDeleteFile(zipTmpPath);
                return new AutoUpdateStageResult { Success = false, TargetVersion = release.Version, Error = ex.Message };
            }
        }

        /// <summary>
        /// Loads a previously staged update record if it is still valid and newer than
        /// <paramref name="currentVersion"/>. Automatically cleans up obsolete or broken staging data.
        /// </summary>
        internal static PendingUpdateRecord LoadPendingUpdate(string currentVersion, string projectRoot = null)
        {
            string pendingRoot = GetPendingUpdateRoot(projectRoot);
            string markerPath = Path.Combine(pendingRoot, PendingMarkerFileName);
            if (!File.Exists(markerPath))
            {
                return null;
            }

            try
            {
                string raw = File.ReadAllText(markerPath, Encoding.UTF8);
                var record = JsonConvert.DeserializeObject<PendingUpdateRecord>(raw);
                if (record == null
                    || string.IsNullOrWhiteSpace(record.PackageName)
                    || string.IsNullOrWhiteSpace(record.TargetVersion)
                    || string.IsNullOrWhiteSpace(record.StagedPackagePath))
                {
                    CleanupPendingRoot(pendingRoot);
                    return null;
                }

                var versionComparer = new PackageUpdateService();
                if (!string.IsNullOrWhiteSpace(currentVersion)
                    && currentVersion != "unknown"
                    && !versionComparer.IsNewerVersion(record.TargetVersion, currentVersion))
                {
                    // Already running the updated (or newer) version; clean up staging folder.
                    CleanupPendingRoot(pendingRoot);
                    return null;
                }

                if (!ValidateStagedPackage(record.StagedPackagePath, record.PackageName, record.TargetVersion, out _))
                {
                    CleanupPendingRoot(pendingRoot);
                    return null;
                }

                return record;
            }
            catch
            {
                CleanupPendingRoot(pendingRoot);
                return null;
            }
        }

        /// <summary>
        /// Applies a staged VPM update on Unity Editor exit. Safe no-op in batch mode or
        /// when no pending update exists.
        /// </summary>
        internal static bool TryApplyPendingUpdateOnQuit()
        {
            if (Application.isBatchMode)
            {
                return false;
            }

            return TryApplyPendingUpdate(GetProjectRoot());
        }

        /// <summary>
        /// Atomically replaces the installed embedded VPM package with the staged update,
        /// updates <c>Packages/vpm-manifest.json</c>, and cleans up staging files.
        /// Rolls back from backup if replacement fails partway through.
        /// </summary>
        internal static bool TryApplyPendingUpdate(string projectRoot)
        {
            if (string.IsNullOrWhiteSpace(projectRoot))
            {
                return false;
            }

            string pendingRoot = GetPendingUpdateRoot(projectRoot);
            string markerPath = Path.Combine(pendingRoot, PendingMarkerFileName);
            if (!File.Exists(markerPath))
            {
                return false;
            }

            PendingUpdateRecord record;
            try
            {
                record = JsonConvert.DeserializeObject<PendingUpdateRecord>(File.ReadAllText(markerPath, Encoding.UTF8));
            }
            catch
            {
                CleanupPendingRoot(pendingRoot);
                return false;
            }

            if (record == null
                || string.IsNullOrWhiteSpace(record.PackageName)
                || string.IsNullOrWhiteSpace(record.TargetVersion)
                || string.IsNullOrWhiteSpace(record.StagedPackagePath)
                || string.IsNullOrWhiteSpace(record.TargetPackagePath))
            {
                CleanupPendingRoot(pendingRoot);
                return false;
            }

            if (!ValidateStagedPackage(record.StagedPackagePath, record.PackageName, record.TargetVersion, out _))
            {
                CleanupPendingRoot(pendingRoot);
                return false;
            }

            if (!IsSafeWritableVpmTargetPath(projectRoot, record.TargetPackagePath, record.PackageName, out _))
            {
                CleanupPendingRoot(pendingRoot);
                return false;
            }

            // Re-check installed package version on disk in case the user already upgraded via ALCOM/VCC.
            try
            {
                string installedManifestPath = Path.Combine(record.TargetPackagePath, "package.json");
                var installedManifest = JObject.Parse(File.ReadAllText(installedManifestPath, Encoding.UTF8));
                string installedVersion = installedManifest["version"]?.ToString()?.Trim();
                var comparer = new PackageUpdateService();
                if (!string.IsNullOrEmpty(installedVersion) && !comparer.IsNewerVersion(record.TargetVersion, installedVersion))
                {
                    CleanupPendingRoot(pendingRoot);
                    return true;
                }
            }
            catch
            {
                return false;
            }

            string backupDir = Path.Combine(pendingRoot, "backup_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmssfff"));
            bool movedOriginalToBackup = false;

            try
            {
                try
                {
                    // Fast atomic path on the same volume (Library/ and Packages/ live under projectRoot).
                    Directory.Move(record.TargetPackagePath, backupDir);
                    movedOriginalToBackup = true;
                    Directory.Move(record.StagedPackagePath, record.TargetPackagePath);
                }
                catch (Exception moveEx) when (!movedOriginalToBackup && (moveEx is IOException || moveEx is UnauthorizedAccessException))
                {
                    // Fallback when a directory handle (e.g. antivirus or IDE watcher) temporarily blocks Directory.Move:
                    // back up original, mirror staged files into target, and roll back on error.
                    CopyDirectoryRecursive(record.TargetPackagePath, backupDir);
                    MirrorDirectoryContents(record.StagedPackagePath, record.TargetPackagePath);
                }

                // Keep Packages/vpm-manifest.json synchronized so ALCOM / VCC sees the new version.
                UpdateVpmManifest(projectRoot, record.PackageName, record.TargetVersion, record.VpmDependencies);

                // Delete pending.json first so even if a transient lock prevents removing backup files,
                // the applied update will never be reported as pending again.
                TryDeleteFile(markerPath);
                CleanupPendingRoot(pendingRoot);
                return true;
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Failed to apply staged package update: {ex.Message}");

                // Attempt rollback from backup.
                try
                {
                    if (Directory.Exists(backupDir))
                    {
                        if (movedOriginalToBackup)
                        {
                            TryDeleteDirectory(record.TargetPackagePath);
                            Directory.Move(backupDir, record.TargetPackagePath);
                        }
                        else
                        {
                            MirrorDirectoryContents(backupDir, record.TargetPackagePath);
                            TryDeleteDirectory(backupDir);
                        }
                    }
                }
                catch (Exception rollbackEx)
                {
                    McpLog.Error($"Failed to roll back package update: {rollbackEx.Message}");
                }

                return false;
            }
        }

        /// <summary>
        /// Triggers a clean Unity Editor project reopen so the staged update applies during
        /// <see cref="EditorApplication.quitting"/> and loads immediately on restart.
        /// Unity prompts to save modified scenes first; if the user cancels, no files are changed.
        /// </summary>
        internal static void RestartEditorToApplyUpdate()
        {
            if (Application.isBatchMode)
            {
                return;
            }

            string projectRoot = GetProjectRoot();
            EditorApplication.OpenProject(projectRoot);
        }

        internal static void UpdateVpmManifest(
            string projectRoot,
            string packageName,
            string newVersion,
            JObject vpmDependencies)
        {
            string manifestPath = Path.Combine(projectRoot, "Packages", "vpm-manifest.json");
            if (!File.Exists(manifestPath))
            {
                return;
            }

            try
            {
                var manifest = JObject.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));

                var locked = manifest["locked"] as JObject;
                if (locked == null)
                {
                    locked = new JObject();
                    manifest["locked"] = locked;
                }

                var lockedEntry = locked[packageName] as JObject;
                if (lockedEntry == null)
                {
                    lockedEntry = new JObject();
                    locked[packageName] = lockedEntry;
                }
                lockedEntry["version"] = newVersion;
                lockedEntry["dependencies"] = vpmDependencies != null
                    ? (JObject)vpmDependencies.DeepClone()
                    : new JObject();

                var dependencies = manifest["dependencies"] as JObject;
                var depEntry = dependencies?[packageName] as JObject;
                if (depEntry != null)
                {
                    string existingDepVersion = depEntry["version"]?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(existingDepVersion) && PlainSemVerRegex.IsMatch(existingDepVersion))
                    {
                        var comparer = new PackageUpdateService();
                        if (comparer.IsNewerVersion(newVersion, existingDepVersion))
                        {
                            depEntry["version"] = newVersion;
                        }
                    }
                }

                WriteJsonAtomic(manifestPath, manifest);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"Could not update Packages/vpm-manifest.json: {ex.Message}");
            }
        }

        internal static bool ValidateDownloadUrl(string url, bool allowNonHttpsForTests, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(url))
            {
                error = "Missing download URL.";
                return false;
            }

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            {
                error = "Invalid download URL.";
                return false;
            }

            if (!allowNonHttpsForTests && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                error = "Update download URL must use HTTPS.";
                return false;
            }

            return true;
        }

        internal static bool VerifyFileSha256(string filePath, string expectedSha256, out string actualSha256)
        {
            actualSha256 = null;
            if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedSha256))
            {
                return false;
            }

            using var sha = SHA256.Create();
            using var stream = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(stream);
            var sb = new StringBuilder(64);
            for (int i = 0; i < hash.Length; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }

            actualSha256 = sb.ToString();
            return string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        internal static void ExtractZipSafely(string zipPath, string destinationDir)
        {
            Directory.CreateDirectory(destinationDir);
            string fullDestRoot = NormalizeDirectoryPath(destinationDir) + Path.DirectorySeparatorChar;

            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.FullName))
                {
                    continue;
                }

                string normalizedEntry = entry.FullName
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(normalizedEntry))
                {
                    throw new InvalidDataException($"Archive entry has rooted path: {entry.FullName}");
                }

                bool isDir = entry.FullName.EndsWith("/", StringComparison.Ordinal)
                    || entry.FullName.EndsWith("\\", StringComparison.Ordinal);

                string destinationPath = Path.GetFullPath(Path.Combine(destinationDir, normalizedEntry));
                if (isDir && string.Equals(NormalizeDirectoryPath(destinationPath), NormalizeDirectoryPath(destinationDir), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!destinationPath.StartsWith(fullDestRoot, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Archive entry escapes target directory: {entry.FullName}");
                }

                if (isDir)
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                string parentDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                using var entryStream = entry.Open();
                using var outStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
                entryStream.CopyTo(outStream);
            }
        }

        internal static bool ValidateStagedPackage(
            string stagedDir,
            string expectedPackageName,
            string expectedVersion,
            out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(stagedDir) || !Directory.Exists(stagedDir))
            {
                error = "Staged directory missing.";
                return false;
            }

            string manifestPath = Path.Combine(stagedDir, "package.json");
            if (!File.Exists(manifestPath))
            {
                error = "Staged package.json missing.";
                return false;
            }

            if (!Directory.Exists(Path.Combine(stagedDir, "Editor")))
            {
                error = "Staged package is missing Editor folder.";
                return false;
            }

            try
            {
                var manifest = JObject.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                string name = manifest["name"]?.ToString()?.Trim();
                string version = manifest["version"]?.ToString()?.Trim();

                if (!string.Equals(name, expectedPackageName, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Staged package name mismatch (expected {expectedPackageName}, got {name}).";
                    return false;
                }

                if (!string.Equals(version, expectedVersion, StringComparison.Ordinal))
                {
                    error = $"Staged package version mismatch (expected {expectedVersion}, got {version}).";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = $"Invalid staged package.json: {ex.Message}";
                return false;
            }
        }

        internal static async Task DefaultDownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken)
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = true };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Unity-MCPForUnity-AutoUpdater/1.0");

            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            string dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await input.CopyToAsync(output, 81920, cancellationToken).ConfigureAwait(false);
        }

        private static void WriteJsonAtomic(string targetPath, JObject json)
        {
            string dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = targetPath + ".tmp";
            File.WriteAllText(tmpPath, json.ToString(Formatting.Indented) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (File.Exists(targetPath))
            {
                File.Replace(tmpPath, targetPath, null);
            }
            else
            {
                File.Move(tmpPath, targetPath);
            }
        }

        private static void CopyDirectoryRecursive(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(destDir, Path.GetFileName(file));
                File.Copy(file, destFile, overwrite: true);
            }

            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string destSub = Path.Combine(destDir, Path.GetFileName(subDir));
                CopyDirectoryRecursive(subDir, destSub);
            }
        }

        internal static void MirrorDirectoryContents(string sourceDir, string targetDir)
        {
            Directory.CreateDirectory(targetDir);

            // Remove files/directories in target that no longer exist in source.
            foreach (string existingFile in Directory.GetFiles(targetDir))
            {
                string name = Path.GetFileName(existingFile);
                if (!File.Exists(Path.Combine(sourceDir, name)))
                {
                    ClearReadOnlyAttribute(existingFile);
                    File.Delete(existingFile);
                }
            }

            foreach (string existingDir in Directory.GetDirectories(targetDir))
            {
                string name = Path.GetFileName(existingDir);
                if (!Directory.Exists(Path.Combine(sourceDir, name)))
                {
                    ClearReadOnlyAttributesRecursive(existingDir);
                    Directory.Delete(existingDir, recursive: true);
                }
            }

            // Copy/overwrite all files and subdirectories from source.
            foreach (string srcFile in Directory.GetFiles(sourceDir))
            {
                string destFile = Path.Combine(targetDir, Path.GetFileName(srcFile));
                if (File.Exists(destFile))
                {
                    ClearReadOnlyAttribute(destFile);
                }
                File.Copy(srcFile, destFile, overwrite: true);
            }

            foreach (string srcSubDir in Directory.GetDirectories(sourceDir))
            {
                string destSubDir = Path.Combine(targetDir, Path.GetFileName(srcSubDir));
                MirrorDirectoryContents(srcSubDir, destSubDir);
            }
        }

        private static void CleanupOtherPendingVersions(string pendingRoot, string keepDir)
        {
            try
            {
                string normKeep = NormalizeDirectoryPath(keepDir);
                foreach (string dir in Directory.GetDirectories(pendingRoot))
                {
                    if (!string.Equals(NormalizeDirectoryPath(dir), normKeep, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteDirectory(dir);
                    }
                }
            }
            catch { }
        }

        private static void CleanupPendingRoot(string pendingRoot)
        {
            TryDeleteDirectory(pendingRoot);
        }

        private static string NormalizeDirectoryPath(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string SanitizePathSegment(string value)
        {
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                if (char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_')
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append('_');
                }
            }
            return sb.Length > 0 ? sb.ToString() : "update";
        }

        private static void ClearReadOnlyAttribute(string filePath)
        {
            try
            {
                var attrs = File.GetAttributes(filePath);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
                }
            }
            catch { }
        }

        private static void ClearReadOnlyAttributesRecursive(string dirPath)
        {
            try
            {
                foreach (string file in Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories))
                {
                    ClearReadOnlyAttribute(file);
                }
            }
            catch { }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                {
                    ClearReadOnlyAttribute(path);
                    File.Delete(path);
                }
            }
            catch { }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
                {
                    ClearReadOnlyAttributesRecursive(path);
                    Directory.Delete(path, recursive: true);
                }
            }
            catch { }
        }
    }
}
