using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;
using Debug = UnityEngine.Debug;

namespace Pie.Voice.Local.Editor
{
    public sealed class VoiceSetupOptions
    {
        public string ManifestUrl = VoiceCoreManifest.ResolveDefaultManifestUrl();
        public bool InstallHostRuntime = true;
        public bool InstallIosRuntime = false;
        public List<string> SelectedModelIds = new List<string>();
        public bool InstallModelsIntoStreamingAssets = false;
        public bool ForceRedownload = false;
    }

    public sealed class VoiceSetupResult
    {
        public bool Ok;
        public string Summary = "";
        public string ErrorMessage = "";
        public readonly List<string> InstalledFiles = new List<string>();
        public readonly List<string> SkippedItems = new List<string>();
    }

    /// <summary>
    /// Zero-CLI, SHA-256-verified installer for <c>com.pie.voice.local</c>.
    /// Downloads prebuilt <c>pie_voice_core</c>, <c>sherpa-onnx</c> native plugins,
    /// and default ASR/VAD/TTS models via <c>UnityWebRequest</c> using the shared
    /// <c>voice-core-manifest.json</c> Release manifest. Installs native plugins
    /// into <c>Assets/Plugins/PieVoiceLocal/&lt;Platform&gt;/</c> so immutable Git UPM
    /// packages in <c>Library/PackageCache/</c> work out of the box.
    /// </summary>
    public static class PieVoiceLocalInstaller
    {
        public const string PluginsAssetRoot = "Assets/Plugins/PieVoiceLocal";

        public static string ResolveModelsRoot(bool intoStreamingAssets)
        {
            if (intoStreamingAssets)
                return Path.Combine(Application.streamingAssetsPath, "Pie", "models");

            var envDir = Environment.GetEnvironmentVariable("PIE_CODING_AGENT_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                var trimmed = envDir.Trim();
                if (trimmed == "~")
                    trimmed = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                else if (trimmed.StartsWith("~/", StringComparison.Ordinal) || trimmed.StartsWith("~\\", StringComparison.Ordinal))
                    trimmed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), trimmed.Substring(2));
                return Path.Combine(Path.GetFullPath(trimmed), "models");
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pie", "models");
        }

        public static string ResolveProjectRoot()
        {
            return Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        }

        public static bool IsModelInstalled(VoiceModelEntry model, bool inStreamingAssets)
        {
            if (model == null)
                return false;
            var root = ResolveModelsRoot(inStreamingAssets);
            if (string.Equals(model.archiveFormat, "raw", StringComparison.OrdinalIgnoreCase))
            {
                var file = Path.Combine(root, model.subdir, string.IsNullOrEmpty(model.fileName) ? model.checkFile : model.fileName);
                return File.Exists(file) && new FileInfo(file).Length > 1024;
            }

            var targetDir = Path.Combine(root, model.subdir, model.dirName);
            var checkPath = Path.Combine(targetDir, string.IsNullOrEmpty(model.checkFile) ? "tokens.txt" : model.checkFile);
            return File.Exists(checkPath);
        }

        public static async Task<VoiceCoreManifest> FetchManifestAsync(string manifestUrl, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(manifestUrl))
                throw new ArgumentException("Manifest URL is required.", nameof(manifestUrl));

            var normalizedUrl = NormalizeUrlOrLocalPath(manifestUrl.Trim());
            var json = await DownloadTextAsync(normalizedUrl, cancellationToken);
            var manifest = JsonUtility.FromJson<VoiceCoreManifest>(json);
            if (manifest == null)
                throw new InvalidOperationException("Failed to deserialize voice-core-manifest.json.");
            manifest.Validate();
            return manifest;
        }

        public static async Task<VoiceSetupResult> InstallAsync(
            VoiceSetupOptions options,
            Action<string, float> onProgress = null,
            Action<string> onLog = null,
            CancellationToken cancellationToken = default)
        {
            var result = new VoiceSetupResult();
            if (options == null)
            {
                result.ErrorMessage = "Setup options cannot be null.";
                return result;
            }

            var stagingRoot = Path.Combine(Path.GetTempPath(), "pie-voice-setup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingRoot);
            var touchedProjectAssets = false;
            var pendingDesktopPlugins = new List<KeyValuePair<string, string>>();
            var reloadLocked = false;

            try
            {
                // Prevent background Editor scripts or partial asset writes from triggering
                // a Unity Domain Reload while async downloads are still in flight.
                EditorApplication.LockReloadAssemblies();
                reloadLocked = true;

                Log(onLog, $"Fetching manifest: {options.ManifestUrl}");
                onProgress?.Invoke("Fetching voice-core-manifest.json...", 0.05f);
                var manifest = await FetchManifestAsync(options.ManifestUrl, cancellationToken);
                Log(onLog, $"Manifest v{manifest.version} (ABI v{manifest.abiVersion}, sherpa-onnx {manifest.sherpaOnnxVersion})");

                var stepIndex = 0;
                var totalSteps = (options.InstallHostRuntime ? 2 : 0)
                    + (options.InstallIosRuntime ? 3 : 0)
                    + (options.SelectedModelIds != null ? options.SelectedModelIds.Count : 0);
                if (totalSteps <= 0)
                    totalSteps = 1;

                if (options.InstallHostRuntime)
                {
                    var hostCore = manifest.FindCoreForHost();
                    if (hostCore == null)
                    {
                        throw new InvalidOperationException(
                            $"No prebuilt pie_voice_core artifact found in manifest for host {VoiceCoreManifest.CurrentHostOs()}-{VoiceCoreManifest.CurrentHostArch()}.");
                    }

                    stepIndex++;
                    if (await InstallDesktopCoreAsync(hostCore, stagingRoot, options.ForceRedownload, p =>
                        onProgress?.Invoke($"Downloading {hostCore.fileName}...", CalcProgress(stepIndex - 1, totalSteps, p)), onLog, result, pendingDesktopPlugins, cancellationToken))
                    {
                        touchedProjectAssets = true;
                    }

                    stepIndex++;
                    var runtimes = manifest.FindSherpaRuntimesForOs(hostCore.os);
                    for (var i = 0; i < runtimes.Count; i++)
                    {
                        if (await InstallDesktopSherpaRuntimeAsync(runtimes[i], stagingRoot, options.ForceRedownload, p =>
                            onProgress?.Invoke($"Downloading {runtimes[i].id}...", CalcProgress(stepIndex - 1, totalSteps, p)), onLog, result, pendingDesktopPlugins, cancellationToken))
                        {
                            touchedProjectAssets = true;
                        }
                    }
                }

                if (options.InstallIosRuntime)
                {
                    var iosCore = manifest.FindCoreForOs("ios");
                    if (iosCore != null)
                    {
                        stepIndex++;
                        if (await InstallIosXcframeworkZipAsync(iosCore.id, iosCore.url, iosCore.sha256, iosCore.fileName, stagingRoot, options.ForceRedownload, p =>
                            onProgress?.Invoke($"Downloading {iosCore.assetName}...", CalcProgress(stepIndex - 1, totalSteps, p)), onLog, result, cancellationToken))
                        {
                            touchedProjectAssets = true;
                        }
                    }

                    var iosRuntimes = manifest.FindSherpaRuntimesForOs("ios");
                    for (var i = 0; i < iosRuntimes.Count; i++)
                    {
                        var rt = iosRuntimes[i];
                        var expectedDir = (rt.libraryPatterns != null && rt.libraryPatterns.Length > 0) ? rt.libraryPatterns[0] : rt.id;
                        stepIndex++;
                        if (await InstallIosXcframeworkZipAsync(rt.id, rt.url, rt.sha256, expectedDir, stagingRoot, options.ForceRedownload, p =>
                            onProgress?.Invoke($"Downloading {rt.id}...", CalcProgress(stepIndex - 1, totalSteps, p)), onLog, result, cancellationToken))
                        {
                            touchedProjectAssets = true;
                        }
                    }
                }

                if (options.SelectedModelIds != null)
                {
                    var modelsRoot = ResolveModelsRoot(options.InstallModelsIntoStreamingAssets);
                    for (var i = 0; i < options.SelectedModelIds.Count; i++)
                    {
                        var modelId = options.SelectedModelIds[i];
                        var model = manifest.FindModelById(modelId);
                        if (model == null)
                            throw new InvalidOperationException($"Unknown model id '{modelId}' in manifest.");

                        stepIndex++;
                        var installed = await InstallModelAsync(model, modelsRoot, stagingRoot, options.ForceRedownload, p =>
                            onProgress?.Invoke($"Downloading model {model.id}...", CalcProgress(stepIndex - 1, totalSteps, p)), onLog, result, cancellationToken);
                        if (installed && options.InstallModelsIntoStreamingAssets)
                            touchedProjectAssets = true;
                    }
                }

                if (touchedProjectAssets || pendingDesktopPlugins.Count > 0)
                {
                    onProgress?.Invoke("Importing native plugins into Unity...", 0.95f);
                    Log(onLog, "Refreshing Unity AssetDatabase and configuring PluginImporters...");
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    for (var i = 0; i < pendingDesktopPlugins.Count; i++)
                    {
                        var pair = pendingDesktopPlugins[i];
                        AssetDatabase.ImportAsset(pair.Key, ImportAssetOptions.ForceSynchronousImport);
                        ConfigureDesktopPluginImporter(pair.Key, pair.Value);
                    }
                }

                onProgress?.Invoke("Reloading local voice providers...", 0.98f);
                PieVoiceLocalBootstrap.Reload(eagerWarmup: false);

                onProgress?.Invoke("Complete.", 1.0f);
                result.Ok = true;
                result.Summary = $"Installed {result.InstalledFiles.Count} item(s), skipped {result.SkippedItems.Count} up-to-date item(s).";
                Log(onLog, result.Summary);
                return result;
            }
            catch (Exception ex)
            {
                result.Ok = false;
                result.ErrorMessage = ex.Message;
                Log(onLog, "ERROR: " + ex.Message);
                return result;
            }
            finally
            {
                if (reloadLocked)
                    EditorApplication.UnlockReloadAssemblies();
                TryDeleteDirectory(stagingRoot);
            }
        }

        /// <summary>
        /// Batchmode entrypoint for CI and clean-room verification:
        /// <c>Unity -batchmode -nographics -projectPath &lt;proj&gt; -executeMethod Pie.Voice.Local.Editor.PieVoiceLocalInstaller.InstallDefaultsBatch</c>
        /// </summary>
        public static void InstallDefaultsBatch()
        {
            _ = RunBatchInstallAsync();
        }

        private static async Task RunBatchInstallAsync()
        {
            var batchReloadLocked = false;
            try
            {
                EditorApplication.LockReloadAssemblies();
                batchReloadLocked = true;

                var manifestUrl = VoiceCoreManifest.ResolveDefaultManifestUrl();
                var modelsEnv = Environment.GetEnvironmentVariable("PIE_VOICE_INSTALL_MODELS");
                var targetEnv = Environment.GetEnvironmentVariable("PIE_VOICE_MODEL_TARGET") ?? "";
                var intoStreaming = string.Equals(targetEnv.Trim(), "streaming-assets", StringComparison.OrdinalIgnoreCase);

                var opts = new VoiceSetupOptions
                {
                    ManifestUrl = manifestUrl,
                    InstallHostRuntime = true,
                    InstallIosRuntime = false,
                    InstallModelsIntoStreamingAssets = intoStreaming,
                    ForceRedownload = string.Equals(Environment.GetEnvironmentVariable("PIE_VOICE_FORCE_INSTALL"), "1", StringComparison.Ordinal),
                };

                if (string.IsNullOrWhiteSpace(modelsEnv) || string.Equals(modelsEnv.Trim(), "default", StringComparison.OrdinalIgnoreCase))
                {
                    var manifest = await FetchManifestAsync(manifestUrl, CancellationToken.None);
                    if (manifest.models != null)
                    {
                        for (var i = 0; i < manifest.models.Length; i++)
                        {
                            if (manifest.models[i] != null && manifest.models[i].defaultInstall)
                                opts.SelectedModelIds.Add(manifest.models[i].id);
                        }
                    }
                }
                else if (!string.Equals(modelsEnv.Trim(), "none", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = modelsEnv.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    for (var i = 0; i < parts.Length; i++)
                    {
                        var id = parts[i].Trim();
                        if (!string.IsNullOrEmpty(id))
                            opts.SelectedModelIds.Add(id);
                    }
                }

                var res = await InstallAsync(opts, null, msg => Debug.Log("[PieVoiceSetup] " + msg), CancellationToken.None);
                if (batchReloadLocked)
                {
                    EditorApplication.UnlockReloadAssemblies();
                    batchReloadLocked = false;
                }
                if (!res.Ok)
                {
                    Debug.LogError("[PieVoiceSetup] PIE-VOICE-LOCAL-SETUP-FAIL: " + res.ErrorMessage);
                    EditorApplication.Exit(1);
                    return;
                }

                Debug.Log("[PieVoiceSetup] PIE-VOICE-LOCAL-SETUP-OK: " + res.Summary);
                EditorApplication.Exit(0);
            }
            catch (Exception ex)
            {
                if (batchReloadLocked)
                    EditorApplication.UnlockReloadAssemblies();
                Debug.LogError("[PieVoiceSetup] PIE-VOICE-LOCAL-SETUP-FAIL: " + ex);
                EditorApplication.Exit(1);
            }
        }

        private static async Task<bool> InstallDesktopCoreAsync(
            VoiceCoreArtifact core,
            string stagingRoot,
            bool force,
            Action<float> onProgress,
            Action<string> onLog,
            VoiceSetupResult result,
            List<KeyValuePair<string, string>> pendingDesktopPlugins,
            CancellationToken cancellationToken)
        {
            if (HasPackageBundledPlugin(core.unityPluginDir, core.fileName) && !force)
            {
                Log(onLog, $"Skipping {core.fileName}: already present in local package Runtime/Plugins/{core.unityPluginDir}/.");
                result.SkippedItems.Add(core.fileName);
                return false;
            }

            var pluginDirRel = $"{PluginsAssetRoot}/{core.unityPluginDir}";
            var pluginDirAbs = Path.Combine(ResolveProjectRoot(), pluginDirRel);
            var targetFile = Path.Combine(pluginDirAbs, core.fileName);

            if (!force && File.Exists(targetFile) && VerifyFileSha256Matches(targetFile, core.sha256))
            {
                Log(onLog, $"Verified existing {pluginDirRel}/{core.fileName} (SHA-256 OK).");
                pendingDesktopPlugins.Add(new KeyValuePair<string, string>($"{pluginDirRel}/{core.fileName}", core.os));
                result.SkippedItems.Add(core.fileName);
                return false;
            }

            var partPath = Path.Combine(stagingRoot, core.assetName + ".part");
            Log(onLog, $"Downloading {core.url}");
            await DownloadFileAsync(NormalizeUrlOrLocalPath(core.url), partPath, onProgress, cancellationToken);
            RequireValidSha256(partPath, core.sha256, core.assetName);

            Directory.CreateDirectory(pluginDirAbs);
            AtomicReplaceFile(partPath, targetFile);
            if (string.Equals(core.os, "macos", StringComparison.OrdinalIgnoreCase))
                EnsurePosixExecutableAndMacRpath(targetFile, isCoreDylib: true);
            else if (string.Equals(core.os, "linux", StringComparison.OrdinalIgnoreCase))
                EnsurePosixExecutable(targetFile);

            var assetPath = $"{pluginDirRel}/{core.fileName}";
            pendingDesktopPlugins.Add(new KeyValuePair<string, string>(assetPath, core.os));

            result.InstalledFiles.Add(assetPath);
            Log(onLog, $"Installed {assetPath} (SHA-256 verified).");
            return true;
        }

        private static async Task<bool> InstallDesktopSherpaRuntimeAsync(
            VoiceSherpaRuntime runtime,
            string stagingRoot,
            bool force,
            Action<float> onProgress,
            Action<string> onLog,
            VoiceSetupResult result,
            List<KeyValuePair<string, string>> pendingDesktopPlugins,
            CancellationToken cancellationToken)
        {
            var sentinelLib = string.Equals(runtime.os, "macos", StringComparison.OrdinalIgnoreCase)
                ? "libsherpa-onnx-c-api.dylib"
                : string.Equals(runtime.os, "windows", StringComparison.OrdinalIgnoreCase)
                    ? "sherpa-onnx-c-api.dll"
                    : "libsherpa-onnx-c-api.so";

            if (HasPackageBundledPlugin(runtime.unityPluginDir, sentinelLib) && !force)
            {
                Log(onLog, $"Skipping {runtime.id}: already present in local package Runtime/Plugins/{runtime.unityPluginDir}/.");
                result.SkippedItems.Add(runtime.id);
                return false;
            }

            var pluginDirRel = $"{PluginsAssetRoot}/{runtime.unityPluginDir}";
            var pluginDirAbs = Path.Combine(ResolveProjectRoot(), pluginDirRel);
            if (!force && File.Exists(Path.Combine(pluginDirAbs, sentinelLib)))
            {
                Log(onLog, $"Skipping {runtime.id}: {pluginDirRel}/{sentinelLib} already installed.");
                result.SkippedItems.Add(runtime.id);
                return false;
            }

            var archivePath = Path.Combine(stagingRoot, runtime.id + ".tar.bz2");
            Log(onLog, $"Downloading {runtime.url}");
            await DownloadFileAsync(NormalizeUrlOrLocalPath(runtime.url), archivePath, onProgress, cancellationToken);
            RequireValidSha256(archivePath, runtime.sha256, runtime.id);

            var extractDir = Path.Combine(stagingRoot, "extract-" + runtime.id);
            Directory.CreateDirectory(extractDir);
            ExtractTarBz2Safe(archivePath, extractDir);

            var rootDir = string.IsNullOrEmpty(runtime.archiveRootDir)
                ? extractDir
                : Path.Combine(extractDir, runtime.archiveRootDir);

            Directory.CreateDirectory(pluginDirAbs);
            var copiedAssets = new List<string>();
            var searchSubdirs = string.Equals(runtime.os, "windows", StringComparison.OrdinalIgnoreCase)
                ? new[] { "lib", "bin" }
                : new[] { "lib" };

            for (var s = 0; s < searchSubdirs.Length; s++)
            {
                var srcDir = Path.Combine(rootDir, searchSubdirs[s]);
                if (!Directory.Exists(srcDir))
                    continue;
                var files = Directory.GetFiles(srcDir);
                Array.Sort(files, StringComparer.Ordinal);
                for (var i = 0; i < files.Length; i++)
                {
                    var name = Path.GetFileName(files[i]);
                    if (!ShouldInstallSherpaLibrary(runtime.os, name))
                        continue;
                    var dst = Path.Combine(pluginDirAbs, name);
                    File.Copy(files[i], dst, overwrite: true);
                    if (string.Equals(runtime.os, "macos", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(runtime.os, "linux", StringComparison.OrdinalIgnoreCase))
                        EnsurePosixExecutable(dst);
                    copiedAssets.Add($"{pluginDirRel}/{name}");
                }
            }

            if (copiedAssets.Count == 0)
                throw new InvalidOperationException($"Extracted {runtime.id} contained no native libraries under {rootDir}.");

            for (var i = 0; i < copiedAssets.Count; i++)
            {
                pendingDesktopPlugins.Add(new KeyValuePair<string, string>(copiedAssets[i], runtime.os));
                result.InstalledFiles.Add(copiedAssets[i]);
            }

            Log(onLog, $"Installed {copiedAssets.Count} {runtime.id} plugin(s) into {pluginDirRel}/.");
            return true;
        }

        private static async Task<bool> InstallIosXcframeworkZipAsync(
            string id,
            string url,
            string expectedSha256,
            string expectedDirName,
            string stagingRoot,
            bool force,
            Action<float> onProgress,
            Action<string> onLog,
            VoiceSetupResult result,
            CancellationToken cancellationToken)
        {
            var iosDirRel = $"{PluginsAssetRoot}/iOS";
            var iosDirAbs = Path.Combine(ResolveProjectRoot(), iosDirRel);
            var targetXcf = Path.Combine(iosDirAbs, expectedDirName);
            if (!force && Directory.Exists(targetXcf))
            {
                Log(onLog, $"Skipping {id}: {iosDirRel}/{expectedDirName} already installed.");
                result.SkippedItems.Add(id);
                return false;
            }

            var zipPath = Path.Combine(stagingRoot, id + ".zip");
            Log(onLog, $"Downloading {url}");
            await DownloadFileAsync(NormalizeUrlOrLocalPath(url), zipPath, onProgress, cancellationToken);
            RequireValidSha256(zipPath, expectedSha256, id);

            var extractDir = Path.Combine(stagingRoot, "extract-" + id);
            Directory.CreateDirectory(extractDir);
            ExtractZipSafe(zipPath, extractDir);

            var found = FindDirectoryRecursive(extractDir, expectedDirName);
            if (string.IsNullOrEmpty(found))
                throw new InvalidOperationException($"Archive {id} did not contain expected directory '{expectedDirName}'.");

            Directory.CreateDirectory(iosDirAbs);
            TryDeleteDirectory(targetXcf);
            CopyDirectoryRecursive(found, targetXcf);

            var relAsset = $"{iosDirRel}/{expectedDirName}";
            result.InstalledFiles.Add(relAsset);
            Log(onLog, $"Installed iOS framework {relAsset} (SHA-256 verified).");
            return true;
        }

        private static async Task<bool> InstallModelAsync(
            VoiceModelEntry model,
            string modelsRoot,
            string stagingRoot,
            bool force,
            Action<float> onProgress,
            Action<string> onLog,
            VoiceSetupResult result,
            CancellationToken cancellationToken)
        {
            var subRoot = Path.Combine(modelsRoot, model.subdir);
            Directory.CreateDirectory(subRoot);

            if (string.Equals(model.archiveFormat, "raw", StringComparison.OrdinalIgnoreCase))
            {
                var fileName = string.IsNullOrEmpty(model.fileName) ? model.checkFile : model.fileName;
                var targetPath = Path.Combine(subRoot, fileName);
                if (!force && File.Exists(targetPath) && VerifyFileSha256Matches(targetPath, model.sha256))
                {
                    Log(onLog, $"Model '{model.id}' already installed and verified: {targetPath}");
                    result.SkippedItems.Add(model.id);
                    return false;
                }

                var partPath = Path.Combine(stagingRoot, model.id + ".part");
                Log(onLog, $"Downloading model '{model.id}' from {model.url}");
                await DownloadFileAsync(NormalizeUrlOrLocalPath(model.url), partPath, onProgress, cancellationToken);
                RequireValidSha256(partPath, model.sha256, model.id);

                AtomicReplaceFile(partPath, targetPath);
                result.InstalledFiles.Add(targetPath);
                Log(onLog, $"Installed model '{model.id}' -> {targetPath}");
                return true;
            }

            var targetDir = Path.Combine(subRoot, model.dirName);
            var checkFile = string.IsNullOrEmpty(model.checkFile) ? "tokens.txt" : model.checkFile;
            if (!force && File.Exists(Path.Combine(targetDir, checkFile)))
            {
                Log(onLog, $"Model '{model.id}' already installed: {targetDir}");
                result.SkippedItems.Add(model.id);
                return false;
            }

            var archivePath = Path.Combine(stagingRoot, model.id + ".tar.bz2");
            Log(onLog, $"Downloading model '{model.id}' from {model.url}");
            await DownloadFileAsync(NormalizeUrlOrLocalPath(model.url), archivePath, onProgress, cancellationToken);
            RequireValidSha256(archivePath, model.sha256, model.id);

            var extractDir = Path.Combine(stagingRoot, "extract-model-" + model.id);
            Directory.CreateDirectory(extractDir);
            ExtractTarBz2Safe(archivePath, extractDir);

            var extractedModelDir = Path.Combine(extractDir, model.dirName);
            if (!File.Exists(Path.Combine(extractedModelDir, checkFile)))
                throw new InvalidOperationException($"Extracted model '{model.id}' missing expected file '{checkFile}'.");

            var backupDir = targetDir + ".bak-" + Guid.NewGuid().ToString("N");
            var hadBackup = false;
            try
            {
                if (Directory.Exists(targetDir))
                {
                    Directory.Move(targetDir, backupDir);
                    hadBackup = true;
                }
                MoveOrCopyDirectory(extractedModelDir, targetDir);
                if (hadBackup)
                    TryDeleteDirectory(backupDir);
            }
            catch
            {
                if (hadBackup && !Directory.Exists(targetDir) && Directory.Exists(backupDir))
                    Directory.Move(backupDir, targetDir);
                throw;
            }

            result.InstalledFiles.Add(targetDir);
            Log(onLog, $"Installed model '{model.id}' -> {targetDir}");
            return true;
        }

        private static bool HasPackageBundledPlugin(string unityPluginDir, string fileName)
        {
            var pkgAsset = $"Packages/com.pie.voice.local/Runtime/Plugins/{unityPluginDir}/{fileName}";
            var full = Path.GetFullPath(pkgAsset);
            return File.Exists(full);
        }

        private static bool ShouldInstallSherpaLibrary(string os, string fileName)
        {
            var lower = fileName.ToLowerInvariant();
            if (lower.Contains("cxx-api"))
                return false;
            if (string.Equals(os, "macos", StringComparison.OrdinalIgnoreCase))
                return lower.EndsWith(".dylib", StringComparison.Ordinal);
            if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
                return lower.EndsWith(".dll", StringComparison.Ordinal);
            return lower.Contains(".so");
        }

        private static void ConfigureDesktopPluginImporter(string assetPath, string os)
        {
            var importer = AssetImporter.GetAtPath(assetPath) as PluginImporter;
            if (importer == null)
                return;

            var isMac = string.Equals(os, "macos", StringComparison.OrdinalIgnoreCase);
            var isWin = string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase);
            var isLinux = string.Equals(os, "linux", StringComparison.OrdinalIgnoreCase);

            importer.SetCompatibleWithAnyPlatform(false);
            importer.SetCompatibleWithEditor(isMac || isWin || isLinux);
            importer.SetEditorData("OS", isMac ? "OSX" : isWin ? "Windows" : "Linux");
            importer.SetEditorData("CPU", isMac ? "AnyCPU" : "x86_64");
            importer.SetCompatibleWithPlatform(BuildTarget.StandaloneOSX, isMac);
            importer.SetCompatibleWithPlatform(BuildTarget.StandaloneWindows64, isWin);
            importer.SetCompatibleWithPlatform(BuildTarget.StandaloneLinux64, isLinux);
            if (isMac)
                importer.SetPlatformData(BuildTarget.StandaloneOSX, "CPU", "AnyCPU");
            if (isWin)
                importer.SetPlatformData(BuildTarget.StandaloneWindows64, "CPU", "x86_64");
            if (isLinux)
                importer.SetPlatformData(BuildTarget.StandaloneLinux64, "CPU", "x86_64");
            importer.SaveAndReimport();
        }

        private static async Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken)
        {
            using (var req = UnityWebRequest.Get(url))
            {
                req.timeout = 60;
                await SendRequestAsync(req, null, cancellationToken);
                if (req.result != UnityWebRequest.Result.Success)
                    throw new InvalidOperationException($"GET {url} failed: {req.error} (HTTP {req.responseCode})");
                return req.downloadHandler.text ?? "";
            }
        }

        private static async Task DownloadFileAsync(string url, string destinationPath, Action<float> onProgress, CancellationToken cancellationToken)
        {
            var dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using (var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET))
            {
                var dl = new DownloadHandlerFile(destinationPath);
                dl.removeFileOnAbort = true;
                req.downloadHandler = dl;
                req.timeout = 0; // large models may take >60s on slow networks
                await SendRequestAsync(req, onProgress, cancellationToken);
                if (req.result != UnityWebRequest.Result.Success)
                {
                    TryDeleteFile(destinationPath);
                    throw new InvalidOperationException($"Download {url} failed: {req.error} (HTTP {req.responseCode})");
                }
            }
        }

        private static Task SendRequestAsync(UnityWebRequest req, Action<float> onProgress, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<bool>();
            var op = req.SendWebRequest();

            void Poll()
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    EditorApplication.update -= Poll;
                    req.Abort();
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                onProgress?.Invoke(op.progress);
                if (!op.isDone)
                    return;

                EditorApplication.update -= Poll;
                tcs.TrySetResult(true);
            }

            EditorApplication.update += Poll;
            return tcs.Task;
        }

        public static string ComputeFileSha256Hex(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(filePath))
            {
                var hash = sha.ComputeHash(stream);
                var sb = new StringBuilder(hash.Length * 2);
                for (var i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static bool VerifyFileSha256Matches(string filePath, string expectedSha256)
        {
            if (!VoiceCoreManifest.IsValidSha256Hex(expectedSha256))
                return false;
            return string.Equals(ComputeFileSha256Hex(filePath), expectedSha256, StringComparison.OrdinalIgnoreCase);
        }

        private static void RequireValidSha256(string filePath, string expectedSha256, string label)
        {
            if (!VoiceCoreManifest.IsValidSha256Hex(expectedSha256))
                throw new InvalidOperationException($"Manifest entry '{label}' is missing a valid 64-hex SHA-256 checksum.");

            var actual = ComputeFileSha256Hex(filePath);
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(filePath);
                throw new InvalidOperationException($"SHA-256 mismatch for {label}: expected {expectedSha256}, got {actual}. Downloaded file removed.");
            }
        }

        private static void ExtractTarBz2Safe(string archivePath, string destDir)
        {
            var tarExe = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "tar.exe" : "tar";
            var listOutput = RunProcessCapture(tarExe, $"-tjf \"{archivePath}\"", "inspect tar.bz2 entries");
            var lines = listOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < lines.Length; i++)
            {
                var entry = lines[i].Trim().Replace('\\', '/');
                if (entry.StartsWith("/", StringComparison.Ordinal) || entry.StartsWith("../", StringComparison.Ordinal) || entry.Contains("/../") || entry == "..")
                    throw new InvalidOperationException($"Refusing to extract unsafe tar entry: {entry}");
            }

            RunProcessCapture(tarExe, $"-xjf \"{archivePath}\" -C \"{destDir}\"", "extract tar.bz2");
        }

        private static void ExtractZipSafe(string zipPath, string destDir)
        {
            var fullRoot = Path.GetFullPath(destDir);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                fullRoot += Path.DirectorySeparatorChar;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                for (var i = 0; i < archive.Entries.Count; i++)
                {
                    var entry = archive.Entries[i];
                    var destPath = Path.GetFullPath(Path.Combine(destDir, entry.FullName));
                    if (!destPath.StartsWith(fullRoot, StringComparison.Ordinal))
                        throw new InvalidOperationException($"Refusing to extract unsafe zip entry: {entry.FullName}");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destPath);
                    }
                    else
                    {
                        var parent = Path.GetDirectoryName(destPath);
                        if (!string.IsNullOrEmpty(parent))
                            Directory.CreateDirectory(parent);
                        entry.ExtractToFile(destPath, overwrite: true);
                    }
                }
            }
        }

        private static string RunProcessCapture(string fileName, string arguments, string label)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            using (var proc = Process.Start(psi))
            {
                if (proc == null)
                    throw new InvalidOperationException($"Failed to launch '{fileName}' for {label}.");
                var stdout = proc.StandardOutput.ReadToEnd();
                var stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode != 0)
                    throw new InvalidOperationException($"{label} failed (exit {proc.ExitCode}): {stderr.Trim()}");
                return stdout;
            }
        }

        private static void EnsurePosixExecutable(string filePath)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;
            try { RunProcessCapture("chmod", $"+x \"{filePath}\"", "chmod"); } catch { /* best effort */ }
        }

        private static void EnsurePosixExecutableAndMacRpath(string dylibPath, bool isCoreDylib)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return;
            EnsurePosixExecutable(dylibPath);
            try
            {
                var otoolOut = RunProcessCapture("otool", $"-l \"{dylibPath}\"", "otool");
                var needsSign = false;
                if (isCoreDylib && !otoolOut.Contains("@rpath/libpie_voice_core.dylib"))
                {
                    RunProcessCapture("install_name_tool", $"-id \"@rpath/libpie_voice_core.dylib\" \"{dylibPath}\"", "install_name_tool -id");
                    needsSign = true;
                }
                if (!otoolOut.Contains("@loader_path"))
                {
                    RunProcessCapture("install_name_tool", $"-add_rpath \"@loader_path\" \"{dylibPath}\"", "install_name_tool -add_rpath");
                    needsSign = true;
                }
                if (needsSign)
                    RunProcessCapture("codesign", $"--force --sign - \"{dylibPath}\"", "codesign");
            }
            catch
            {
                // Best effort; prebuilt artifacts already carry valid rpaths and signatures.
            }
        }

        private static string NormalizeUrlOrLocalPath(string input)
        {
            if (input.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || input.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || input.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                return input;
            }
            return new Uri(Path.GetFullPath(input)).AbsoluteUri;
        }

        private static void AtomicReplaceFile(string srcPath, string dstPath)
        {
            var dir = Path.GetDirectoryName(dstPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            if (File.Exists(dstPath))
                File.Delete(dstPath);
            try
            {
                File.Move(srcPath, dstPath);
            }
            catch (IOException)
            {
                File.Copy(srcPath, dstPath, overwrite: true);
                TryDeleteFile(srcPath);
            }
        }

        private static void MoveOrCopyDirectory(string srcDir, string dstDir)
        {
            try
            {
                Directory.Move(srcDir, dstDir);
            }
            catch (IOException)
            {
                CopyDirectoryRecursive(srcDir, dstDir);
                TryDeleteDirectory(srcDir);
            }
        }

        private static void CopyDirectoryRecursive(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            var files = Directory.GetFiles(srcDir);
            for (var i = 0; i < files.Length; i++)
                File.Copy(files[i], Path.Combine(dstDir, Path.GetFileName(files[i])), overwrite: true);
            var subdirs = Directory.GetDirectories(srcDir);
            for (var i = 0; i < subdirs.Length; i++)
                CopyDirectoryRecursive(subdirs[i], Path.Combine(dstDir, Path.GetFileName(subdirs[i])));
        }

        private static string FindDirectoryRecursive(string rootDir, string targetName)
        {
            if (string.Equals(Path.GetFileName(rootDir), targetName, StringComparison.Ordinal))
                return rootDir;
            var subdirs = Directory.GetDirectories(rootDir);
            for (var i = 0; i < subdirs.Length; i++)
            {
                var hit = FindDirectoryRecursive(subdirs[i], targetName);
                if (!string.IsNullOrEmpty(hit))
                    return hit;
            }
            return "";
        }

        private static float CalcProgress(int completedSteps, int totalSteps, float stepProgress)
        {
            return 0.10f + 0.82f * ((completedSteps + Mathf.Clamp01(stepProgress)) / Math.Max(1, totalSteps));
        }

        private static void Log(Action<string> onLog, string message)
        {
            onLog?.Invoke(message);
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* ignore */ }
        }

        private static void TryDeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { /* ignore */ }
        }
    }
}
