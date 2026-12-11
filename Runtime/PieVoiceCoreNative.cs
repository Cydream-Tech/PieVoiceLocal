using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;

namespace Pie.Voice.Local
{
    /// <summary>
    /// Thin P/Invoke bindings to the single-source-of-truth native library <c>pie_voice_core</c>
    /// (C ABI v1: offline + streaming ASR, hotwords, Silero VAD, neural TTS, and miniaudio capture).
    /// All structs are strictly blittable and match <c>native/pie-voice-core/include/pie_voice_core.h</c>.
    /// </summary>
    internal static class PieVoiceCoreNative
    {
#if UNITY_IOS && !UNITY_EDITOR
        internal const string LibraryName = "__Internal";
#else
        internal const string LibraryName = "pie_voice_core";
#endif

        internal const uint ExpectedAbiVersion = 1u;

        internal const int StatusOk = 0;
        internal const int StatusErrAudioTooShort = -23;
        internal const int StatusErrSilentAudio = -24;
        internal const int StatusErrCaptureUnavailable = -30;
        internal const int StatusErrCaptureFailed = -31;
        internal const int StatusErrCancelled = -40;
        internal const int StatusErrEngineDisposed = -41;

        [StructLayout(LayoutKind.Sequential)]
        internal struct EngineConfig
        {
            public uint StructSize;
            public IntPtr ModelDirUtf8;
            public IntPtr RuntimeDirUtf8;
            public IntPtr PieHomeDirUtf8;
            public IntPtr LanguageUtf8;
            public uint NumThreads;
            public uint IdleUnloadSecs;
            public byte Preload;
            public byte Reserved0;
            public byte Reserved1;
            public byte Reserved2;
            public float AsrPreampGain;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct EngineConfigEx
        {
            public uint StructSize;
            public EngineConfig Base;
            public IntPtr StreamingModelDirUtf8;
            public IntPtr VadModelPathUtf8;
            public IntPtr ExtraSearchDirsUtf8;
            public float VadPreampGain;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct StatusInfo
        {
            public byte Available;
            public byte CaptureAvailable;
            public byte RuntimeLoaded;
            public byte ModelLoaded;
            public IntPtr RuntimeVersion;
            public IntPtr RuntimePath;
            public IntPtr ModelFamily;
            public IntPtr ModelName;
            public IntPtr ModelDir;
            public IntPtr StatusMessage;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct CapabilitiesInfo
        {
            public byte OfflineAvailable;
            public byte OfflineModelLoaded;
            public byte StreamingAvailable;
            public byte StreamingModelLoaded;
            public byte VadAvailable;
            public byte TtsRuntimeSupported;
            public byte CaptureAvailable;
            public byte Reserved;
            public IntPtr OfflineModelFamily;
            public IntPtr OfflineModelName;
            public IntPtr OfflineModelDir;
            public IntPtr StreamingModelFamily;
            public IntPtr StreamingModelName;
            public IntPtr StreamingModelDir;
            public IntPtr VadModelPath;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TranscribeOptions
        {
            public uint StructSize;
            public IntPtr LanguageUtf8;
            public IntPtr CancelToken;
            public byte ApplyConditioner;
            public byte StripControlTags;
            public byte Reserved0;
            public byte Reserved1;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct BatchOptions
        {
            public uint StructSize;
            public TranscribeOptions Base;
            public IntPtr PreserveTermsUtf8;
            public float HotwordsScore;
            public byte PreferStreaming;
            public byte Reserved0;
            public byte Reserved1;
            public byte Reserved2;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct ResultInfo
        {
            public IntPtr Text;
            public IntPtr RawText;
            public IntPtr DetectedLanguage;
            public IntPtr Emotion;
            public IntPtr Event;
            public IntPtr ModelName;
            public float DurationSecs;
            public ulong LatencyMs;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct StreamConfig
        {
            public uint StructSize;
            public byte ContinuousMode;
            public byte RefineWithOffline;
            public byte ApplyConditioner;
            public byte StripControlTags;
            public float EndpointSilenceSecs;
            public float SilenceRmsThreshold;
            public float HotwordsScore;
            public IntPtr PreserveTermsUtf8;
            public IntPtr LanguageUtf8;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DeviceListInfo
        {
            public UIntPtr Count;
            public IntPtr NamesUtf8;
            public int DefaultIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TtsConfig
        {
            public uint StructSize;
            public IntPtr ModelDirUtf8;
            public IntPtr RuntimeDirUtf8;
            public IntPtr PieHomeDirUtf8;
            public IntPtr ExtraSearchDirsUtf8;
            public uint NumThreads;
            public uint IdleUnloadSecs;
            public byte Preload;
            public byte Reserved0;
            public byte Reserved1;
            public byte Reserved2;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TtsStatusInfo
        {
            public byte Available;
            public byte RuntimeLoaded;
            public byte ModelLoaded;
            public byte Reserved;
            public uint SampleRate;
            public uint NumSpeakers;
            public IntPtr RuntimeVersion;
            public IntPtr ModelFamily;
            public IntPtr ModelName;
            public IntPtr ModelDir;
            public IntPtr StatusMessage;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TtsOptions
        {
            public uint StructSize;
            public int SpeakerId;
            public float Speed;
            public IntPtr CancelToken;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TtsAudioInfo
        {
            public IntPtr Samples;
            public UIntPtr SampleCount;
            public uint SampleRate;
            public ushort Channels;
            public ushort Reserved;
            public float DurationSecs;
            public ulong LatencyMs;
            public IntPtr ModelName;
        }

        internal sealed class EngineHandle : SafeHandle
        {
            public EngineHandle(IntPtr ptr) : base(IntPtr.Zero, true) { SetHandle(ptr); }
            public override bool IsInvalid => handle == IntPtr.Zero;
            protected override bool ReleaseHandle()
            {
                try { EngineDestroy(handle); } catch { /* ignore teardown failures */ }
                return true;
            }
        }

        internal sealed class StreamHandle : SafeHandle
        {
            public StreamHandle(IntPtr ptr) : base(IntPtr.Zero, true) { SetHandle(ptr); }
            public override bool IsInvalid => handle == IntPtr.Zero;
            protected override bool ReleaseHandle()
            {
                try { StreamDestroy(handle); } catch { /* ignore teardown failures */ }
                return true;
            }
        }

        internal sealed class TtsHandle : SafeHandle
        {
            public TtsHandle(IntPtr ptr) : base(IntPtr.Zero, true) { SetHandle(ptr); }
            public override bool IsInvalid => handle == IntPtr.Zero;
            protected override bool ReleaseHandle()
            {
                try { TtsDestroy(handle); } catch { /* ignore teardown failures */ }
                return true;
            }
        }

        internal sealed class CaptureHandle : SafeHandle
        {
            public CaptureHandle(IntPtr ptr) : base(IntPtr.Zero, true) { SetHandle(ptr); }
            public override bool IsInvalid => handle == IntPtr.Zero;
            protected override bool ReleaseHandle()
            {
                try { CaptureDestroy(handle); } catch { /* ignore teardown failures */ }
                return true;
            }
        }

        internal sealed class CancelTokenHandle : SafeHandle
        {
            public CancelTokenHandle(IntPtr ptr) : base(IntPtr.Zero, true) { SetHandle(ptr); }
            public override bool IsInvalid => handle == IntPtr.Zero;
            protected override bool ReleaseHandle()
            {
                try { CancelTokenDestroy(handle); } catch { /* ignore teardown failures */ }
                return true;
            }
        }

        internal sealed class Utf8Arena : IDisposable
        {
            private readonly List<IntPtr> _allocs = new List<IntPtr>();

            public IntPtr Alloc(string value)
            {
                if (string.IsNullOrEmpty(value))
                    return IntPtr.Zero;
                var bytes = Encoding.UTF8.GetBytes(value);
                var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, ptr, bytes.Length);
                Marshal.WriteByte(ptr, bytes.Length, 0);
                _allocs.Add(ptr);
                return ptr;
            }

            public void Dispose()
            {
                for (var i = 0; i < _allocs.Count; i++)
                    Marshal.FreeHGlobal(_allocs[i]);
                _allocs.Clear();
            }
        }

        internal static string ReadUtf8(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero)
                return "";
            var len = 0;
            while (Marshal.ReadByte(ptr, len) != 0)
                len++;
            if (len == 0)
                return "";
            var buf = new byte[len];
            Marshal.Copy(ptr, buf, 0, len);
            return Encoding.UTF8.GetString(buf);
        }

        internal static string TakeNativeString(IntPtr ptr)
        {
            if (ptr == IntPtr.Zero)
                return "";
            try { return ReadUtf8(ptr); }
            finally { StringFree(ptr); }
        }

        internal static bool TryGetCoreVersion(out string version, out string error)
        {
            version = "";
            error = "";
            try
            {
                var abi = CoreAbiVersion();
                if (abi != ExpectedAbiVersion)
                {
                    error = $"pie_voice_core ABI mismatch: expected {ExpectedAbiVersion}, got {abi}.";
                    return false;
                }
                version = ReadUtf8(CoreVersion());
                if (string.IsNullOrEmpty(version))
                    version = "0.1.0";
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        internal static string BuildUnityExtraSearchDirs()
        {
            var dirs = new List<string>(2);
            TryAddPieRoot(dirs, SafePersistentDataPath());
            TryAddPieRoot(dirs, SafeStreamingAssetsPath());
            return dirs.Count > 0 ? string.Join("\n", dirs) : "";
        }

        internal static string ResolveWindowsRuntimeDir()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return "";
            var candidates = new[]
            {
                SafeCombine(SafeDataPath(), "Plugins", "PieVoiceLocal", "Windows"),
                SafeCombine(SafeDataPath(), "Plugins", "x86_64"),
                SafeCombine(SafeDataPath(), "Plugins"),
                AppContext.BaseDirectory,
            };
            for (var i = 0; i < candidates.Length; i++)
            {
                var dir = candidates[i];
                if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "sherpa-onnx-c-api.dll")))
                    return dir;
            }
            return "";
        }

        internal static PieVoiceErrorCode MapErrorCode(int statusCode)
        {
            switch (statusCode)
            {
                case StatusErrCancelled:
                case StatusErrEngineDisposed:
                    return PieVoiceErrorCode.Cancelled;
                case StatusErrAudioTooShort:
                    return PieVoiceErrorCode.RecordingTooShort;
                case StatusErrSilentAudio:
                    return PieVoiceErrorCode.SilentAudio;
                case StatusErrCaptureUnavailable:
                case StatusErrCaptureFailed:
                    return PieVoiceErrorCode.MicrophoneUnavailable;
                default:
                    return PieVoiceErrorCode.InternalError;
            }
        }

        private static void TryAddPieRoot(List<string> dirs, string basePath)
        {
            if (string.IsNullOrWhiteSpace(basePath))
                return;
            var candidate = Path.Combine(basePath, "Pie");
            if (!dirs.Contains(candidate))
                dirs.Add(candidate);
        }

        private static string SafePersistentDataPath() { try { return Application.persistentDataPath ?? ""; } catch { return ""; } }
        private static string SafeStreamingAssetsPath() { try { return Application.streamingAssetsPath ?? ""; } catch { return ""; } }
        private static string SafeDataPath() { try { return Application.dataPath ?? ""; } catch { return ""; } }
        private static string SafeCombine(string a, string b, string c = null, string d = null)
        {
            if (string.IsNullOrWhiteSpace(a)) return "";
            if (string.IsNullOrEmpty(c)) return Path.Combine(a, b);
            return string.IsNullOrEmpty(d) ? Path.Combine(a, b, c) : Path.Combine(a, b, c, d);
        }

        // ---- Version & Initializers ----

        [DllImport(LibraryName, EntryPoint = "pie_voice_core_abi_version", CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint CoreAbiVersion();

        [DllImport(LibraryName, EntryPoint = "pie_voice_core_version", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr CoreVersion();

        [DllImport(LibraryName, EntryPoint = "pie_voice_engine_config_ex_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void EngineConfigExInit(ref EngineConfigEx cfg);

        [DllImport(LibraryName, EntryPoint = "pie_voice_batch_options_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void BatchOptionsInit(ref BatchOptions opts);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_config_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void StreamConfigInit(ref StreamConfig cfg);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_config_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void TtsConfigInit(ref TtsConfig cfg);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_options_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void TtsOptionsInit(ref TtsOptions opts);

        // ---- Engine & Offline/Batch ASR ----

        [DllImport(LibraryName, EntryPoint = "pie_voice_engine_create_ex", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr EngineCreateEx(ref EngineConfigEx cfg, out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_engine_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void EngineDestroy(IntPtr engine);

        [DllImport(LibraryName, EntryPoint = "pie_voice_engine_get_status", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int EngineGetStatus(IntPtr engine, out IntPtr outStatus);

        [DllImport(LibraryName, EntryPoint = "pie_voice_engine_get_capabilities", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int EngineGetCapabilities(IntPtr engine, out IntPtr outCaps);

        [DllImport(LibraryName, EntryPoint = "pie_voice_engine_warmup", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int EngineWarmup(IntPtr engine, out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_transcribe_pcm_f32_ex", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int TranscribePcmF32Ex(
            IntPtr engine,
            [In] float[] samples,
            UIntPtr sampleCount,
            uint sampleRate,
            ushort channels,
            ref BatchOptions opts,
            out IntPtr outResult,
            out IntPtr outError);

        // ---- Cooperative Cancellation ----

        [DllImport(LibraryName, EntryPoint = "pie_voice_cancel_token_create", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr CancelTokenCreate();

        [DllImport(LibraryName, EntryPoint = "pie_voice_cancel_token_cancel", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void CancelTokenCancel(IntPtr token);

        [DllImport(LibraryName, EntryPoint = "pie_voice_cancel_token_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void CancelTokenDestroy(IntPtr token);

        // ---- Streaming ASR & Continuous VAD ----

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_start", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr StreamStart(IntPtr engine, ref StreamConfig cfg, out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_push_f32", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int StreamPushF32(
            IntPtr stream,
            [In] float[] samples,
            UIntPtr sampleCount,
            uint sampleRate,
            ushort channels);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_poll_partial", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int StreamPollPartial(IntPtr stream, out IntPtr outTextUtf8);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_try_dequeue_utterance", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int StreamTryDequeueUtterance(IntPtr stream, out IntPtr outResult);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_reset_utterance", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int StreamResetUtterance(IntPtr stream);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_finish", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int StreamFinish(IntPtr stream, out IntPtr outResult, out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_cancel", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void StreamCancel(IntPtr stream);

        [DllImport(LibraryName, EntryPoint = "pie_voice_stream_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void StreamDestroy(IntPtr stream);

        // ---- Offline Neural TTS ----

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_create", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr TtsCreate(ref TtsConfig cfg, out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void TtsDestroy(IntPtr tts);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_get_status", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int TtsGetStatus(IntPtr tts, out IntPtr outStatus);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_warmup", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int TtsWarmup(IntPtr tts, out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_synthesize", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int TtsSynthesize(
            IntPtr tts,
            IntPtr textUtf8,
            ref TtsOptions opts,
            out IntPtr outAudio,
            out IntPtr outError);

        // ---- Native Audio Capture (miniaudio) ----

        [DllImport(LibraryName, EntryPoint = "pie_voice_capture_list_devices", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CaptureListDevices(out IntPtr outList, out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_capture_start", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr CaptureStart(
            IntPtr deviceNameUtf8,
            int sampleRate,
            int channels,
            int bufferMs,
            out IntPtr outError);

        [DllImport(LibraryName, EntryPoint = "pie_voice_capture_read", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CaptureRead(IntPtr cap, IntPtr dst, int maxSamples);

        [DllImport(LibraryName, EntryPoint = "pie_voice_capture_get_info", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int CaptureGetInfo(
            IntPtr cap,
            out int outSampleRate,
            out int outChannels,
            [Out] byte[] outDeviceName,
            int outDeviceNameSize,
            [Out] byte[] outBackendName,
            int outBackendNameSize,
            out ulong outOverflowFrames);

        [DllImport(LibraryName, EntryPoint = "pie_voice_capture_stop", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void CaptureStop(IntPtr cap);

        [DllImport(LibraryName, EntryPoint = "pie_voice_capture_destroy", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void CaptureDestroy(IntPtr cap);

        // ---- Ownership-matched Deallocators ----

        [DllImport(LibraryName, EntryPoint = "pie_voice_result_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void ResultFree(IntPtr res);

        [DllImport(LibraryName, EntryPoint = "pie_voice_status_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void StatusFree(IntPtr status);

        [DllImport(LibraryName, EntryPoint = "pie_voice_capabilities_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void CapabilitiesFree(IntPtr caps);

        [DllImport(LibraryName, EntryPoint = "pie_voice_device_list_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void DeviceListFree(IntPtr list);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_status_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void TtsStatusFree(IntPtr status);

        [DllImport(LibraryName, EntryPoint = "pie_voice_tts_audio_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void TtsAudioFree(IntPtr audio);

        [DllImport(LibraryName, EntryPoint = "pie_voice_string_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void StringFree(IntPtr str);
    }
}
