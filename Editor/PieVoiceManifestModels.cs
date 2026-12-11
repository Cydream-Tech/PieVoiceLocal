using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Pie.Voice.Local.Editor
{
    /// <summary>
    /// Serializable models matching <c>voice-core-manifest.json</c> Schema v1.
    /// Flat array collections keep deserialization compatible with Unity's built-in
    /// <c>UnityEngine.JsonUtility</c> without external JSON package dependencies.
    /// </summary>
    [Serializable]
    public sealed class VoiceCoreManifest
    {
        public int schemaVersion;
        public string version = "";
        public int abiVersion;
        public string releaseTag = "";
        public string releaseUrl = "";
        public string publishedAt = "";
        public string sherpaOnnxVersion = "";
        public VoiceCoreArtifact[] cores = Array.Empty<VoiceCoreArtifact>();
        public VoiceSherpaRuntime[] sherpaRuntimes = Array.Empty<VoiceSherpaRuntime>();
        public VoiceModelEntry[] models = Array.Empty<VoiceModelEntry>();

        public const string DefaultManifestUrl =
            "https://github.com/Cydream-Tech/PieVoiceLocal/releases/download/v0.1.0/voice-core-manifest.json";

        public const string LatestManifestUrl =
            "https://github.com/Cydream-Tech/PieVoiceLocal/releases/latest/download/voice-core-manifest.json";

        public static string ResolveDefaultManifestUrl()
        {
            var env = Environment.GetEnvironmentVariable("PIE_VOICE_MANIFEST_URL");
            return string.IsNullOrWhiteSpace(env) ? DefaultManifestUrl : env.Trim();
        }

        public static string CurrentHostOs()
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                return "macos";
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return "windows";
            return "linux";
        }

        public static string CurrentHostArch()
        {
            switch (RuntimeInformation.OSArchitecture)
            {
                case Architecture.Arm64:
                    return "arm64";
                case Architecture.X64:
                    return "x64";
                case Architecture.Arm:
                    return "arm";
                default:
                    return "x86";
            }
        }

        public static bool IsValidSha256Hex(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length != 64)
                return false;
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                var ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok)
                    return false;
            }
            return true;
        }

        public void Validate()
        {
            if (schemaVersion != 1)
                throw new InvalidOperationException($"Unsupported voice-core-manifest schemaVersion={schemaVersion} (expected 1).");
            if (abiVersion != 1)
                throw new InvalidOperationException($"Unsupported pie_voice_core abiVersion={abiVersion} (expected 1).");
            if (cores == null || cores.Length == 0)
                throw new InvalidOperationException("voice-core-manifest.json contains no core artifacts.");
        }

        public VoiceCoreArtifact FindCoreForHost()
        {
            var os = CurrentHostOs();
            var arch = CurrentHostArch();
            if (cores == null)
                return null;

            for (var i = 0; i < cores.Length; i++)
            {
                var c = cores[i];
                if (c != null
                    && string.Equals(c.os, os, StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(c.arch, arch, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(c.arch, "universal2", StringComparison.OrdinalIgnoreCase)))
                {
                    return c;
                }
            }
            return null;
        }

        public VoiceCoreArtifact FindCoreForOs(string os)
        {
            if (cores == null || string.IsNullOrEmpty(os))
                return null;
            for (var i = 0; i < cores.Length; i++)
            {
                var c = cores[i];
                if (c != null && string.Equals(c.os, os, StringComparison.OrdinalIgnoreCase))
                    return c;
            }
            return null;
        }

        public List<VoiceSherpaRuntime> FindSherpaRuntimesForOs(string os)
        {
            var list = new List<VoiceSherpaRuntime>();
            if (sherpaRuntimes == null || string.IsNullOrEmpty(os))
                return list;
            for (var i = 0; i < sherpaRuntimes.Length; i++)
            {
                var r = sherpaRuntimes[i];
                if (r != null && string.Equals(r.os, os, StringComparison.OrdinalIgnoreCase))
                    list.Add(r);
            }
            return list;
        }

        public VoiceModelEntry FindModelById(string id)
        {
            if (models == null || string.IsNullOrWhiteSpace(id))
                return null;
            for (var i = 0; i < models.Length; i++)
            {
                var m = models[i];
                if (m != null && string.Equals(m.id, id.Trim(), StringComparison.OrdinalIgnoreCase))
                    return m;
            }
            return null;
        }
    }

    [Serializable]
    public sealed class VoiceCoreArtifact
    {
        public string id = "";
        public string os = "";
        public string arch = "";
        public string platformKey = "";
        public string unityPluginDir = "";
        public string cliRuntimeDir = "";
        public string fileName = "";
        public string assetName = "";
        public string archiveFormat = "raw";
        public string url = "";
        public long sizeBytes;
        public string sha256 = "";
    }

    [Serializable]
    public sealed class VoiceSherpaRuntime
    {
        public string id = "";
        public string os = "";
        public string arch = "";
        public string version = "";
        public string unityPluginDir = "";
        public string cliRuntimeDir = "";
        public string archiveFormat = "tar.bz2";
        public string archiveRootDir = "";
        public string url = "";
        public long sizeBytes;
        public string sha256 = "";
        public string[] libraryPatterns = Array.Empty<string>();
    }

    [Serializable]
    public sealed class VoiceModelEntry
    {
        public string id = "";
        public string kind = "";
        public bool defaultInstall;
        public string subdir = "";
        public string dirName = "";
        public string fileName = "";
        public string checkFile = "";
        public string archiveFormat = "tar.bz2";
        public string url = "";
        public long sizeBytes;
        public string sha256 = "";
        public string description = "";
    }
}
