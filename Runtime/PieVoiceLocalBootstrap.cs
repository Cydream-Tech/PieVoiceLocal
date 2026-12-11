using System;
using UnityEngine;
using UnityEngine.Scripting;
#if UNITY_EDITOR
using UnityEditor;
#endif

[assembly: AlwaysLinkAssembly]

namespace Pie.Voice.Local
{
    /// <summary>
    /// Auto-registers SherpaOnnxLocalTranscriber into PieVoice whenever com.pie.voice.local
    /// is installed in a Unity project. Uses lazy initialization in Edit Mode / batchmode so
    /// Editor startup and batch tools never pay model-load overhead, and warms up eagerly on
    /// Play Mode / Player launch. Cleanly tears down the worker thread before domain reload
    /// or process exit so native ONNX handles never race with C++ static destructors.
    /// </summary>
    [Preserve]
#if UNITY_EDITOR
    [InitializeOnLoad]
#endif
    public static class PieVoiceLocalBootstrap
    {
        private static readonly object Gate = new object();
        private static SherpaOnnxLocalTranscriber _instance;
        private static SherpaOnnxLocalSynthesizer _ttsInstance;
        private static MiniaudioVoiceCapture _captureInstance;
        private static bool _hooksWired;

#if UNITY_EDITOR
        static PieVoiceLocalBootstrap()
        {
            EnsureRegistered(eagerWarmup: false);
        }
#endif

        [Preserve]
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void OnBeforeSceneLoad()
        {
            EnsureRegistered(eagerWarmup: true);
        }

        public static SherpaOnnxLocalTranscriber ActiveInstance
        {
            get
            {
                lock (Gate)
                    return _instance;
            }
        }

        public static SherpaOnnxLocalSynthesizer ActiveTtsInstance
        {
            get
            {
                lock (Gate)
                    return _ttsInstance;
            }
        }

        public static MiniaudioVoiceCapture ActiveCaptureInstance
        {
            get
            {
                lock (Gate)
                    return _captureInstance;
            }
        }

        public static void EnsureRegistered(string modelDirOverride = null, bool eagerWarmup = true, string ttsDirOverride = null)
        {
            lock (Gate)
            {
                if (!_hooksWired)
                {
                    _hooksWired = true;
                    Application.quitting += Shutdown;
#if UNITY_EDITOR
                    EditorApplication.quitting += Shutdown;
                    AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
                    EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
#endif
                }

                if (_instance != null && _instance.IsReady && string.IsNullOrEmpty(modelDirOverride))
                {
                    if (eagerWarmup)
                        _instance.WarmUpAsync();
                }
                else
                {
                    ShutdownAsrLocked();
                    var transcriber = new SherpaOnnxLocalTranscriber(modelDirOverride, eagerWarmup: eagerWarmup);
                    _instance = transcriber;
                    PieVoice.RegisterLocalTranscriber(transcriber);
                    if (!Application.isBatchMode)
                        Debug.Log($"[PieVoiceLocal] Bootstrap ASR registered: ready={transcriber.IsReady} vad={transcriber.HasVad} status={transcriber.StatusMessage}");
                }

                if (_ttsInstance != null && _ttsInstance.IsReady && string.IsNullOrEmpty(ttsDirOverride))
                {
                    if (eagerWarmup)
                        _ttsInstance.WarmUpAsync();
                }
                else
                {
                    ShutdownTtsLocked();
                    var synthesizer = new SherpaOnnxLocalSynthesizer(ttsDirOverride, eagerWarmup: eagerWarmup);
                    _ttsInstance = synthesizer;
                    PieVoice.RegisterLocalSynthesizer(synthesizer);
                    if (!Application.isBatchMode)
                        Debug.Log($"[PieVoiceLocal] Bootstrap TTS registered: ready={synthesizer.IsReady} status={synthesizer.StatusMessage}");
                }

                var captureOverride = Environment.GetEnvironmentVariable("PIE_VOICE_CAPTURE_BACKEND");
                if (string.Equals(captureOverride, "unity", StringComparison.OrdinalIgnoreCase))
                {
                    ShutdownCaptureLocked();
                    if (!Application.isBatchMode)
                        Debug.Log("[PieVoiceLocal] Bootstrap Capture skipped (PIE_VOICE_CAPTURE_BACKEND=unity); using UnityEngine.Microphone.");
                }
                else if (_captureInstance == null || !_captureInstance.IsReady)
                {
                    ShutdownCaptureLocked();
                    var capture = new MiniaudioVoiceCapture();
                    _captureInstance = capture;
                    PieVoice.RegisterLocalAudioCapture(capture);
                    if (!Application.isBatchMode)
                        Debug.Log($"[PieVoiceLocal] Bootstrap Capture registered: id={capture.Id} ready={capture.IsReady} status={capture.StatusMessage}");
                }
            }
        }

#if UNITY_EDITOR
        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingPlayMode)
                Shutdown();
            else if (state == PlayModeStateChange.EnteredEditMode)
                EnsureRegistered(eagerWarmup: false);
        }
#endif

        public static void Reload(bool eagerWarmup = false)
        {
            Shutdown();
            EnsureRegistered(eagerWarmup: eagerWarmup);
        }

        public static void Shutdown()
        {
            lock (Gate)
            {
                ShutdownCaptureLocked();
                ShutdownAsrLocked();
                ShutdownTtsLocked();
            }
        }

        private static void ShutdownCaptureLocked()
        {
            var existing = _captureInstance;
            _captureInstance = null;
            if (existing == null)
                return;

            PieVoice.UnregisterLocalAudioCapture(existing);
            try { existing.Dispose(); }
            catch (Exception ex) { Debug.LogWarning($"[PieVoiceLocal] Capture shutdown error: {ex.Message}"); }
        }

        private static void ShutdownAsrLocked()
        {
            var existing = _instance;
            _instance = null;
            if (existing == null)
                return;

            PieVoice.UnregisterLocalTranscriber(existing);
            try { existing.Dispose(); }
            catch (Exception ex) { Debug.LogWarning($"[PieVoiceLocal] ASR shutdown error: {ex.Message}"); }
        }

        private static void ShutdownTtsLocked()
        {
            var existing = _ttsInstance;
            _ttsInstance = null;
            if (existing == null)
                return;

            PieVoice.UnregisterLocalSynthesizer(existing);
            try { existing.Dispose(); }
            catch (Exception ex) { Debug.LogWarning($"[PieVoiceLocal] TTS shutdown error: {ex.Message}"); }
        }
    }
}
