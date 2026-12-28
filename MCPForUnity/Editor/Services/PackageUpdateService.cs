using System;
using System.Net;
using System.Text.RegularExpressions;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Parsed release entry from a VPM index.json listing for a specific package version.
    /// </summary>
    internal sealed class VpmPackageReleaseInfo
    {
        public string PackageName { get; set; }
        public string Version { get; set; }
        public string ZipUrl { get; set; }
        public string ZipSha256 { get; set; }
        public string ServerPackageSource { get; set; }
        public string ChangelogUrl { get; set; }
        public JObject VpmDependencies { get; set; }
    }

    /// <summary>
    /// Service for checking package updates from GitHub or Asset Store metadata
    /// </summary>
    public class PackageUpdateService : IPackageUpdateService
    {
        private const int DefaultRequestTimeoutMs = 5000;
        private const string LastCheckDateKey = EditorPrefKeys.LastUpdateCheck;
        private const string CachedVersionKey = EditorPrefKeys.LatestKnownVersion;
        private const string LastBetaCheckDateKey = EditorPrefKeys.LastUpdateCheck + ".beta";
        private const string CachedBetaVersionKey = EditorPrefKeys.LatestKnownVersion + ".beta";
        private const string LastVpmCheckDateKey = EditorPrefKeys.LastUpdateCheck + ".vpm";
        private const string CachedVpmVersionKey = EditorPrefKeys.LatestKnownVersion + ".vpm";
        private const string LastAssetStoreCheckDateKey = EditorPrefKeys.LastAssetStoreUpdateCheck;
        private const string CachedAssetStoreVersionKey = EditorPrefKeys.LatestKnownAssetStoreVersion;
        private const string MainPackageJsonUrl = "https://raw.githubusercontent.com/CoplayDev/unity-mcp/main/MCPForUnity/package.json";
        private const string BetaPackageJsonUrl = "https://raw.githubusercontent.com/CoplayDev/unity-mcp/beta/MCPForUnity/package.json";
        private const string AssetStoreVersionUrl = "https://gqoqjkkptwfbkwyssmnj.supabase.co/storage/v1/object/public/coplay-images/assetstoreversion.json";
        internal const string DefaultVpmForkPackageName = "com.alisacat.unity-mcp-vrc";
        internal const string DefaultVpmListingUrl = "https://alisacat-s.github.io/unity-mcp/index.json";

        /// <summary>
        /// Checks whether the installed package is a VPM fork package with a VPM listing URL.
        /// Must be called on the main thread (reads package.json via AssetPathUtility).
        /// </summary>
        public virtual bool TryGetVpmUpdateInfo(out string listingUrl, out string packageName)
        {
            listingUrl = null;
            packageName = null;

            try
            {
                var packageJson = AssetPathUtility.GetPackageJson();
                if (packageJson == null)
                {
                    return false;
                }

                packageName = packageJson["name"]?.ToString()?.Trim();
                string explicitListingUrl = packageJson["vpmListingUrl"]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(explicitListingUrl) && !string.IsNullOrEmpty(packageName))
                {
                    listingUrl = explicitListingUrl;
                    return true;
                }

                if (string.Equals(packageName, DefaultVpmForkPackageName, StringComparison.OrdinalIgnoreCase))
                {
                    listingUrl = DefaultVpmListingUrl;
                    return true;
                }
            }
            catch
            {
                // Ignore metadata read errors and fall back to Git/Asset Store update channels.
            }

            return false;
        }

        /// <summary>
        /// Resolves the best user-facing URL for viewing or installing package updates.
        /// Must be called on the main thread.
        /// </summary>
        internal string GetUpdatePageUrl()
        {
            if (TryGetVpmUpdateInfo(out string listingUrl, out _))
            {
                if (!string.IsNullOrEmpty(listingUrl)
                    && listingUrl.EndsWith("/index.json", StringComparison.OrdinalIgnoreCase))
                {
                    return listingUrl.Substring(0, listingUrl.Length - "index.json".Length);
                }

                return listingUrl;
            }

            try
            {
                string docUrl = AssetPathUtility.GetPackageJson()?["documentationUrl"]?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(docUrl)
                    && (docUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        || docUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                {
                    return docUrl;
                }
            }
            catch { }

            return "https://github.com/CoplayDev/unity-mcp/releases";
        }

        /// <inheritdoc/>
        public UpdateCheckResult CheckForUpdate(string currentVersion)
        {
            if (TryGetVpmUpdateInfo(out string vpmListingUrl, out string vpmPackageName))
            {
                var cachedVpm = TryGetCachedVpmResult(currentVersion);
                if (cachedVpm != null)
                {
                    return cachedVpm;
                }

                var fetchedVpm = FetchAndCompareVpm(currentVersion, vpmListingUrl, vpmPackageName);
                if (fetchedVpm.CheckSucceeded && !string.IsNullOrEmpty(fetchedVpm.LatestVersion))
                {
                    EditorPrefs.SetString(LastVpmCheckDateKey, DateTime.Now.ToString("yyyy-MM-dd"));
                    EditorPrefs.SetString(CachedVpmVersionKey, fetchedVpm.LatestVersion);
                }
                return fetchedVpm;
            }

            bool isGitInstallation = IsGitInstallation();
            string gitBranch = isGitInstallation ? GetGitUpdateBranch(currentVersion) : "main";
            bool useBetaChannel = isGitInstallation && string.Equals(gitBranch, "beta", StringComparison.OrdinalIgnoreCase);

            string lastCheckKey = isGitInstallation
                ? (useBetaChannel ? LastBetaCheckDateKey : LastCheckDateKey)
                : LastAssetStoreCheckDateKey;
            string cachedVersionKey = isGitInstallation
                ? (useBetaChannel ? CachedBetaVersionKey : CachedVersionKey)
                : CachedAssetStoreVersionKey;

            string lastCheckDate = EditorPrefs.GetString(lastCheckKey, "");
            string cachedLatestVersion = EditorPrefs.GetString(cachedVersionKey, "");

            if (lastCheckDate == DateTime.Now.ToString("yyyy-MM-dd") && !string.IsNullOrEmpty(cachedLatestVersion))
            {
                return new UpdateCheckResult
                {
                    CheckSucceeded = true,
                    LatestVersion = cachedLatestVersion,
                    UpdateAvailable = IsNewerVersion(cachedLatestVersion, currentVersion),
                    Message = "Using cached version check"
                };
            }

            string latestVersion = isGitInstallation
                ? FetchLatestVersionFromGitHub(gitBranch)
                : FetchLatestVersionFromAssetStoreJson();

            if (!string.IsNullOrEmpty(latestVersion))
            {
                // Cache the result
                EditorPrefs.SetString(lastCheckKey, DateTime.Now.ToString("yyyy-MM-dd"));
                EditorPrefs.SetString(cachedVersionKey, latestVersion);

                return new UpdateCheckResult
                {
                    CheckSucceeded = true,
                    LatestVersion = latestVersion,
                    UpdateAvailable = IsNewerVersion(latestVersion, currentVersion),
                    Message = "Successfully checked for updates"
                };
            }

            return new UpdateCheckResult
            {
                CheckSucceeded = false,
                UpdateAvailable = false,
                Message = isGitInstallation
                    ? "Failed to check for updates (network issue or offline)"
                    : "Failed to check for Asset Store updates (network issue or offline)"
            };
        }

        private UpdateCheckResult TryGetCachedVpmResult(string currentVersion)
        {
            string lastCheckDate = EditorPrefs.GetString(LastVpmCheckDateKey, "");
            string cachedLatestVersion = EditorPrefs.GetString(CachedVpmVersionKey, "");

            if (lastCheckDate == DateTime.Now.ToString("yyyy-MM-dd") && !string.IsNullOrEmpty(cachedLatestVersion))
            {
                return new UpdateCheckResult
                {
                    CheckSucceeded = true,
                    LatestVersion = cachedLatestVersion,
                    UpdateAvailable = IsNewerVersion(cachedLatestVersion, currentVersion),
                    Message = "Using cached version check"
                };
            }

            return null;
        }

        /// <inheritdoc/>
        public UpdateCheckResult TryGetCachedResult(string currentVersion)
        {
            if (TryGetVpmUpdateInfo(out _, out _))
            {
                return TryGetCachedVpmResult(currentVersion);
            }

            bool isGitInstallation = IsGitInstallation();
            string gitBranch = isGitInstallation ? GetGitUpdateBranch(currentVersion) : "main";
            bool useBetaChannel = isGitInstallation && string.Equals(gitBranch, "beta", StringComparison.OrdinalIgnoreCase);

            string lastCheckKey = isGitInstallation
                ? (useBetaChannel ? LastBetaCheckDateKey : LastCheckDateKey)
                : LastAssetStoreCheckDateKey;
            string cachedVersionKey = isGitInstallation
                ? (useBetaChannel ? CachedBetaVersionKey : CachedVersionKey)
                : CachedAssetStoreVersionKey;

            string lastCheckDate = EditorPrefs.GetString(lastCheckKey, "");
            string cachedLatestVersion = EditorPrefs.GetString(cachedVersionKey, "");

            if (lastCheckDate == DateTime.Now.ToString("yyyy-MM-dd") && !string.IsNullOrEmpty(cachedLatestVersion))
            {
                return new UpdateCheckResult
                {
                    CheckSucceeded = true,
                    LatestVersion = cachedLatestVersion,
                    UpdateAvailable = IsNewerVersion(cachedLatestVersion, currentVersion),
                    Message = "Using cached version check"
                };
            }

            return null;
        }

        /// <inheritdoc/>
        public UpdateCheckResult FetchAndCompare(string currentVersion)
        {
            if (TryGetVpmUpdateInfo(out string vpmListingUrl, out string vpmPackageName))
            {
                return FetchAndCompareVpm(currentVersion, vpmListingUrl, vpmPackageName);
            }

            bool isGitInstallation = IsGitInstallation();
            string gitBranch = isGitInstallation ? GetGitUpdateBranch(currentVersion) : "main";
            return FetchAndCompare(currentVersion, isGitInstallation, gitBranch);
        }

        /// <summary>
        /// Thread-safe network fetch and version comparison against a VPM listing index.json.
        /// Safe to call from a background thread when listingUrl and packageName were captured on the main thread.
        /// </summary>
        internal UpdateCheckResult FetchAndCompareVpm(string currentVersion, string listingUrl, string packageName)
        {
            VpmPackageReleaseInfo releaseInfo = null;
            string latestVersion;
            if (GetType() == typeof(PackageUpdateService))
            {
                releaseInfo = DownloadLatestReleaseFromVpmListing(listingUrl, packageName, IsPreReleaseVersion(currentVersion));
                latestVersion = releaseInfo?.Version;
            }
            else
            {
                latestVersion = FetchLatestVersionFromVpmListing(listingUrl, packageName);
            }

            if (!string.IsNullOrEmpty(latestVersion))
            {
                return new UpdateCheckResult
                {
                    CheckSucceeded = true,
                    LatestVersion = latestVersion,
                    UpdateAvailable = IsNewerVersion(latestVersion, currentVersion),
                    Message = "Successfully checked for updates",
                    VpmRelease = releaseInfo
                };
            }

            return new UpdateCheckResult
            {
                CheckSucceeded = false,
                UpdateAvailable = false,
                Message = "Failed to check for updates (network issue or offline)"
            };
        }

        /// <summary>
        /// Thread-safe fetch of the latest VPM release metadata from a VPM listing index.json.
        /// </summary>
        internal VpmPackageReleaseInfo FetchVpmReleaseInfo(string currentVersion, string listingUrl, string packageName)
        {
            return DownloadLatestReleaseFromVpmListing(listingUrl, packageName, IsPreReleaseVersion(currentVersion));
        }

        /// <inheritdoc/>
        public UpdateCheckResult FetchAndCompare(string currentVersion, bool isGitInstallation, string gitBranch)
        {
            string latestVersion = isGitInstallation
                ? FetchLatestVersionFromGitHub(gitBranch)
                : FetchLatestVersionFromAssetStoreJson();

            if (!string.IsNullOrEmpty(latestVersion))
            {
                return new UpdateCheckResult
                {
                    CheckSucceeded = true,
                    LatestVersion = latestVersion,
                    UpdateAvailable = IsNewerVersion(latestVersion, currentVersion),
                    Message = "Successfully checked for updates"
                };
            }

            return new UpdateCheckResult
            {
                CheckSucceeded = false,
                UpdateAvailable = false,
                Message = isGitInstallation
                    ? "Failed to check for updates (network issue or offline)"
                    : "Failed to check for Asset Store updates (network issue or offline)"
            };
        }

        /// <inheritdoc/>
        public void CacheFetchResult(string currentVersion, string fetchedVersion)
        {
            if (string.IsNullOrEmpty(fetchedVersion)) return;

            if (TryGetVpmUpdateInfo(out _, out _))
            {
                EditorPrefs.SetString(LastVpmCheckDateKey, DateTime.Now.ToString("yyyy-MM-dd"));
                EditorPrefs.SetString(CachedVpmVersionKey, fetchedVersion);
                return;
            }

            bool isGitInstallation = IsGitInstallation();
            string gitBranch = isGitInstallation ? GetGitUpdateBranch(currentVersion) : "main";
            bool useBetaChannel = isGitInstallation && string.Equals(gitBranch, "beta", StringComparison.OrdinalIgnoreCase);

            string lastCheckKey = isGitInstallation
                ? (useBetaChannel ? LastBetaCheckDateKey : LastCheckDateKey)
                : LastAssetStoreCheckDateKey;
            string cachedVersionKey = isGitInstallation
                ? (useBetaChannel ? CachedBetaVersionKey : CachedVersionKey)
                : CachedAssetStoreVersionKey;

            EditorPrefs.SetString(lastCheckKey, DateTime.Now.ToString("yyyy-MM-dd"));
            EditorPrefs.SetString(cachedVersionKey, fetchedVersion);
        }

        /// <inheritdoc/>
        public bool IsNewerVersion(string version1, string version2)
        {
            return TryCompareVersions(version1, version2, out int cmp) && cmp > 0;
        }

        internal static bool TryCompareVersions(string version1, string version2, out int comparison)
        {
            comparison = 0;
            if (!TryParseVersion(version1, out var left) || !TryParseVersion(version2, out var right))
            {
                return false;
            }

            comparison = CompareVersions(left, right);
            return true;
        }

        private static int CompareVersions(ParsedVersion left, ParsedVersion right)
        {
            int cmp = left.Major.CompareTo(right.Major);
            if (cmp != 0) return cmp;

            cmp = left.Minor.CompareTo(right.Minor);
            if (cmp != 0) return cmp;

            cmp = left.Patch.CompareTo(right.Patch);
            if (cmp != 0) return cmp;

            // Stable is newer than prerelease when core version matches.
            if (!left.IsPrerelease && right.IsPrerelease) return 1;
            if (left.IsPrerelease && !right.IsPrerelease) return -1;
            if (!left.IsPrerelease && !right.IsPrerelease) return 0;

            cmp = GetPrereleaseRank(left.PrereleaseLabel).CompareTo(GetPrereleaseRank(right.PrereleaseLabel));
            if (cmp != 0) return cmp;

            cmp = left.PrereleaseNumber.CompareTo(right.PrereleaseNumber);
            if (cmp != 0) return cmp;

            return string.Compare(left.PrereleaseLabel, right.PrereleaseLabel, StringComparison.OrdinalIgnoreCase);
        }

        private static int GetPrereleaseRank(string label)
        {
            if (string.IsNullOrEmpty(label))
            {
                return 0;
            }

            switch (label.ToLowerInvariant())
            {
                case "a":
                case "alpha":
                    return 1;
                case "b":
                case "beta":
                    return 2;
                case "rc":
                    return 3;
                case "preview":
                case "pre":
                    return 4;
                default:
                    return 5;
            }
        }

        private static bool TryParseVersion(string version, out ParsedVersion parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(version))
            {
                return false;
            }

            string normalized = version.Trim().TrimStart('v', 'V');
            var match = Regex.Match(
                normalized,
                @"^(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?:-(?<label>[A-Za-z]+)(?:\.?(?<number>\d+))?)?(?:\+[0-9A-Za-z.-]+)?$");

            if (!match.Success)
            {
                return false;
            }

            if (!int.TryParse(match.Groups["major"].Value, out int major) ||
                !int.TryParse(match.Groups["minor"].Value, out int minor) ||
                !int.TryParse(match.Groups["patch"].Value, out int patch))
            {
                return false;
            }

            string prereleaseLabel = match.Groups["label"].Success ? match.Groups["label"].Value : string.Empty;
            int prereleaseNumber = 0;
            if (match.Groups["number"].Success)
            {
                int.TryParse(match.Groups["number"].Value, out prereleaseNumber);
            }

            parsed = new ParsedVersion
            {
                Major = major,
                Minor = minor,
                Patch = patch,
                PrereleaseLabel = prereleaseLabel,
                PrereleaseNumber = prereleaseNumber,
                IsPrerelease = !string.IsNullOrEmpty(prereleaseLabel)
            };
            return true;
        }

        private static bool IsPreReleaseVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
            {
                return AssetPathUtility.IsPreReleaseVersion();
            }

            return version.IndexOf('-', StringComparison.Ordinal) >= 0;
        }

        /// <inheritdoc/>
        public string GetGitUpdateBranch(string currentVersion)
        {
            try
            {
                var packageInfo = PackageInfo.FindForAssembly(typeof(PackageUpdateService).Assembly);
                string packageId = packageInfo?.packageId ?? string.Empty;

                if (packageId.IndexOf("#beta", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "beta";
                }

                if (packageId.IndexOf("#main", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return "main";
                }
            }
            catch
            {
                // Fall back to version-based inference below.
            }

            return IsPreReleaseVersion(currentVersion) ? "beta" : "main";
        }

        /// <inheritdoc/>
        public virtual bool IsGitInstallation()
        {
            // Git packages are installed via Package Manager and have a package.json in Packages/
            // Asset Store packages are in Assets/
            string packageRoot = AssetPathUtility.GetMcpPackageRootPath();

            if (string.IsNullOrEmpty(packageRoot))
            {
                return false;
            }

            // If the package is in Packages/ it's a PM install (likely Git)
            // If it's in Assets/ it's an Asset Store install
            return packageRoot.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
        }

        /// <inheritdoc/>
        public void ClearCache()
        {
            EditorPrefs.DeleteKey(LastCheckDateKey);
            EditorPrefs.DeleteKey(CachedVersionKey);
            EditorPrefs.DeleteKey(LastBetaCheckDateKey);
            EditorPrefs.DeleteKey(CachedBetaVersionKey);
            EditorPrefs.DeleteKey(LastVpmCheckDateKey);
            EditorPrefs.DeleteKey(CachedVpmVersionKey);
            EditorPrefs.DeleteKey(LastAssetStoreCheckDateKey);
            EditorPrefs.DeleteKey(CachedAssetStoreVersionKey);
        }

        /// <summary>
        /// Parses the highest SemVer version for <paramref name="packageName"/> from a VPM index.json payload.
        /// When <paramref name="includePrereleases"/> is false, stable versions are preferred and prereleases
        /// are ignored unless no stable versions exist in the listing.
        /// </summary>
        internal static bool TryParseLatestVersionFromVpmIndex(
            string indexJson,
            string packageName,
            out string latestVersion,
            bool includePrereleases = true)
        {
            if (TryParseLatestReleaseFromVpmIndex(indexJson, packageName, out var release, includePrereleases))
            {
                latestVersion = release.Version;
                return true;
            }

            latestVersion = null;
            return false;
        }

        /// <summary>
        /// Parses the highest SemVer release entry (version, zip URL, SHA-256, server wheel URL, dependencies)
        /// for <paramref name="packageName"/> from a VPM index.json payload.
        /// </summary>
        internal static bool TryParseLatestReleaseFromVpmIndex(
            string indexJson,
            string packageName,
            out VpmPackageReleaseInfo releaseInfo,
            bool includePrereleases = true)
        {
            releaseInfo = null;
            if (string.IsNullOrWhiteSpace(indexJson) || string.IsNullOrWhiteSpace(packageName))
            {
                return false;
            }

            try
            {
                var root = JObject.Parse(indexJson);
                var packages = root["packages"] as JObject;
                if (packages == null)
                {
                    return false;
                }

                string matchedPackageName = packageName;
                JToken packageToken = packages[packageName];
                if (packageToken == null)
                {
                    foreach (var prop in packages.Properties())
                    {
                        if (string.Equals(prop.Name, packageName, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedPackageName = prop.Name;
                            packageToken = prop.Value;
                            break;
                        }
                    }
                }

                var versions = packageToken?["versions"] as JObject;
                if (versions == null)
                {
                    return false;
                }

                ParsedVersion bestStableParsed = default;
                string bestStableRaw = null;
                JObject bestStableEntry = null;
                ParsedVersion bestAnyParsed = default;
                string bestAnyRaw = null;
                JObject bestAnyEntry = null;
                foreach (var prop in versions.Properties())
                {
                    if (!TryParseVersion(prop.Name, out var candidate))
                    {
                        continue;
                    }

                    string cleanRaw = prop.Name.Trim().TrimStart('v', 'V');
                    var entryObj = prop.Value as JObject;
                    if (bestAnyRaw == null || CompareVersions(candidate, bestAnyParsed) > 0)
                    {
                        bestAnyParsed = candidate;
                        bestAnyRaw = cleanRaw;
                        bestAnyEntry = entryObj;
                    }

                    if (!candidate.IsPrerelease
                        && (bestStableRaw == null || CompareVersions(candidate, bestStableParsed) > 0))
                    {
                        bestStableParsed = candidate;
                        bestStableRaw = cleanRaw;
                        bestStableEntry = entryObj;
                    }
                }

                bool pickStable = !includePrereleases && !string.IsNullOrEmpty(bestStableRaw);
                string selected = pickStable ? bestStableRaw : bestAnyRaw;
                JObject selectedEntry = pickStable ? bestStableEntry : bestAnyEntry;
                if (string.IsNullOrEmpty(selected))
                {
                    return false;
                }

                releaseInfo = new VpmPackageReleaseInfo
                {
                    PackageName = selectedEntry?["name"]?.ToString()?.Trim() ?? matchedPackageName,
                    Version = selected,
                    ZipUrl = selectedEntry?["url"]?.ToString()?.Trim(),
                    ZipSha256 = selectedEntry?["zipSHA256"]?.ToString()?.Trim(),
                    ServerPackageSource = selectedEntry?["mcpServerPackageSource"]?.ToString()?.Trim(),
                    ChangelogUrl = selectedEntry?["changelogUrl"]?.ToString()?.Trim(),
                    VpmDependencies = selectedEntry?["vpmDependencies"] is JObject deps
                        ? (JObject)deps.DeepClone()
                        : new JObject()
                };
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Fetches the latest version for a VPM package from its VPM listing index.json.
        /// </summary>
        protected virtual string FetchLatestVersionFromVpmListing(string listingUrl, string packageName)
        {
            return DownloadLatestReleaseFromVpmListing(listingUrl, packageName, includePrereleases: true)?.Version;
        }

        private VpmPackageReleaseInfo DownloadLatestReleaseFromVpmListing(string listingUrl, string packageName, bool includePrereleases)
        {
            if (string.IsNullOrWhiteSpace(listingUrl) || string.IsNullOrWhiteSpace(packageName))
            {
                return null;
            }

            try
            {
                using (var client = CreateWebClient())
                {
                    client.Headers.Add("User-Agent", "Unity-MCPForUnity-UpdateChecker");
                    string jsonContent = client.DownloadString(listingUrl);
                    return TryParseLatestReleaseFromVpmIndex(jsonContent, packageName, out var release, includePrereleases)
                        ? release
                        : null;
                }
            }
            catch (Exception ex)
            {
                McpLog.Info($"VPM update check failed (this is normal if offline): {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Fetches the latest version from GitHub package.json for the requested branch.
        /// </summary>
        protected virtual string FetchLatestVersionFromGitHub(string branch)
        {
            try
            {
                // GitHub API endpoint (Option 1 - has rate limits):
                // https://api.github.com/repos/CoplayDev/unity-mcp/releases/latest
                //
                // We use Option 2 (package.json directly) because:
                // - No API rate limits (GitHub serves raw files freely)
                // - Simpler - just parse JSON for version field
                // - More reliable - doesn't require releases to be published
                // - Direct source of truth from the main branch

                using (var client = CreateWebClient())
                {
                    client.Headers.Add("User-Agent", "Unity-MCPForUnity-UpdateChecker");
                    string packageJsonUrl = string.Equals(branch, "beta", StringComparison.OrdinalIgnoreCase)
                        ? BetaPackageJsonUrl
                        : MainPackageJsonUrl;
                    string jsonContent = client.DownloadString(packageJsonUrl);

                    var packageJson = JObject.Parse(jsonContent);
                    string version = packageJson["version"]?.ToString();

                    return string.IsNullOrEmpty(version) ? null : version;
                }
            }
            catch (Exception ex)
            {
                // Silent fail - don't interrupt the user if network is unavailable
                McpLog.Info($"Update check failed (this is normal if offline): {ex.Message}");
                return null;
            }
        }

        private struct ParsedVersion
        {
            public int Major;
            public int Minor;
            public int Patch;
            public string PrereleaseLabel;
            public int PrereleaseNumber;
            public bool IsPrerelease;
        }

        /// <summary>
        /// Fetches the latest Asset Store version from a hosted JSON file.
        /// </summary>
        protected virtual string FetchLatestVersionFromAssetStoreJson()
        {
            try
            {
                using (var client = CreateWebClient())
                {
                    client.Headers.Add("User-Agent", "Unity-MCPForUnity-AssetStoreUpdateChecker");
                    string jsonContent = client.DownloadString(AssetStoreVersionUrl);

                    var versionJson = JObject.Parse(jsonContent);
                    string version = versionJson["version"]?.ToString();

                    return string.IsNullOrEmpty(version) ? null : version;
                }
            }
            catch (Exception ex)
            {
                // Silent fail - don't interrupt the user if network is unavailable
                McpLog.Info($"Asset Store update check failed (this is normal if offline): {ex.Message}");
                return null;
            }
        }

        protected virtual WebClient CreateWebClient()
        {
            return new TimeoutWebClient(GetRequestTimeoutMs());
        }

        protected virtual int GetRequestTimeoutMs()
        {
            return DefaultRequestTimeoutMs;
        }

        private sealed class TimeoutWebClient : WebClient
        {
            private readonly int _timeoutMs;

            public TimeoutWebClient(int timeoutMs)
            {
                _timeoutMs = timeoutMs;
                Encoding = System.Text.Encoding.UTF8;
            }

            protected override WebRequest GetWebRequest(Uri address)
            {
                var request = base.GetWebRequest(address);
                if (request != null)
                {
                    request.Timeout = _timeoutMs;

                    if (request is HttpWebRequest httpRequest)
                    {
                        httpRequest.ReadWriteTimeout = _timeoutMs;
                    }
                }

                return request;
            }
        }
    }
}
