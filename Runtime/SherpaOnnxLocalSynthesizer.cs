using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Pie.Voice.Local
{
    /// <summary>
    /// Background-thread offline neural TTS provider backed by <c>pie_voice_core</c> C ABI.
    /// Supports VITS (e.g. vits-melo-tts-zh_en, sherpa-onnx-vits-zh-ll), Kokoro, and Matcha
    /// on a dedicated native worker thread so synthesis never blocks Unity or ASR decoding.
    /// </summary>
    public sealed class SherpaOnnxLocalSynthesizer : IPieVoiceSynthesizer, IDisposable
    {
        private readonly object _gate = new object();
        private readonly HashSet<Action> _activeCancelCallbacks = new HashSet<Action>();
        private readonly ManualResetEventSlim _idleEvent = new ManualResetEventSlim(true);
        private int _inFlightNativeCalls;
        private PieVoiceCoreNative.TtsHandle _tts;

        private string _modelName = "";
        private string _statusMessage = "Not initialized";
        private volatile bool _available;
        private volatile bool _disposed;
        private volatile int _sampleRate;
        private volatile int _numSpeakers = 1;

        public string Id => "local:sherpa-onnx-tts";
        public bool IsReady => _available && !_disposed;
        public int NumSpeakers => _numSpeakers;
        public int SampleRate => _sampleRate;
        public string ModelName => _modelName;

        public string StatusMessage
        {
            get
            {
                lock (_gate)
                    return _statusMessage;
            }
        }

        public SherpaOnnxLocalSynthesizer(string modelDirOverride = null, int numThreads = 2, bool eagerWarmup = true)
        {
            var clampedThreads = (uint)Math.Max(1, Math.Min(numThreads, Math.Max(1, Environment.ProcessorCount / 2)));
            InitializeNativeTts(modelDirOverride, clampedThreads, eagerWarmup);
        }

        private void InitializeNativeTts(string modelDirOverride, uint numThreads, bool eagerWarmup)
        {
            if (!PieVoiceCoreNative.TryGetCoreVersion(out var coreVersion, out var probeErr))
            {
                SetStatus($"Native pie_voice_core library unavailable ({probeErr}). Open 'Pie / Voice / Setup Local Runtime & Models...' in the Unity Editor.");
                return;
            }

            try
            {
                var cfg = new PieVoiceCoreNative.TtsConfig();
                PieVoiceCoreNative.TtsConfigInit(ref cfg);
                cfg.NumThreads = numThreads;
                cfg.Preload = (byte)(eagerWarmup ? 1 : 0);

                var extraDirs = PieVoiceCoreNative.BuildUnityExtraSearchDirs();
                var winRuntimeDir = PieVoiceCoreNative.ResolveWindowsRuntimeDir();

                IntPtr rawTts;
                IntPtr errPtr;
                using (var arena = new PieVoiceCoreNative.Utf8Arena())
                {
                    if (!string.IsNullOrWhiteSpace(modelDirOverride))
                        cfg.ModelDirUtf8 = arena.Alloc(modelDirOverride);
                    if (!string.IsNullOrEmpty(winRuntimeDir))
                        cfg.RuntimeDirUtf8 = arena.Alloc(winRuntimeDir);
                    if (!string.IsNullOrEmpty(extraDirs))
                        cfg.ExtraSearchDirsUtf8 = arena.Alloc(extraDirs);

                    rawTts = PieVoiceCoreNative.TtsCreate(ref cfg, out errPtr);
                }

                var createErr = PieVoiceCoreNative.TakeNativeString(errPtr);
                if (rawTts == IntPtr.Zero)
                {
                    SetStatus(string.IsNullOrEmpty(createErr) ? "Failed to create pie_voice_core TTS engine." : createErr);
                    return;
                }

                _tts = new PieVoiceCoreNative.TtsHandle(rawTts);
                RefreshStatus(coreVersion);
            }
            catch (Exception ex)
            {
                SetStatus($"Native pie_voice_core TTS initialization failed: {ex.Message}");
            }
        }

        private void RefreshStatus(string fallbackVersion = "")
        {
            var handle = _tts;
            if (handle == null || handle.IsInvalid)
                return;

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (handle.IsClosed)
                    return;

                if (PieVoiceCoreNative.TtsGetStatus(handle.DangerousGetHandle(), out var statusPtr) == PieVoiceCoreNative.StatusOk
                    && statusPtr != IntPtr.Zero)
                {
                    try
                    {
                        var st = Marshal.PtrToStructure<PieVoiceCoreNative.TtsStatusInfo>(statusPtr);
                        lock (_gate)
                        {
                            if (_disposed)
                                return;
                            _available = st.Available != 0;
                            if (st.SampleRate > 0)
                                _sampleRate = (int)st.SampleRate;
                            if (st.NumSpeakers > 0)
                                _numSpeakers = (int)st.NumSpeakers;
                            _modelName = PieVoiceCoreNative.ReadUtf8(st.ModelName);
                            var msg = PieVoiceCoreNative.ReadUtf8(st.StatusMessage);
                            _statusMessage = string.IsNullOrEmpty(msg)
                                ? (_available ? $"Ready ({_modelName}, pie-voice-core {fallbackVersion})" : "Unavailable")
                                : msg;
                        }
                    }
                    finally { PieVoiceCoreNative.TtsStatusFree(statusPtr); }
                }
            }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        private bool TryEnterInFlight(out PieVoiceCoreNative.TtsHandle handle)
        {
            lock (_gate)
            {
                if (_disposed || _tts == null || _tts.IsInvalid)
                {
                    handle = null;
                    return false;
                }
                handle = _tts;
                _inFlightNativeCalls++;
                _idleEvent.Reset();
                return true;
            }
        }

        private void ExitInFlight()
        {
            lock (_gate)
            {
                _inFlightNativeCalls--;
                if (_inFlightNativeCalls <= 0)
                {
                    _inFlightNativeCalls = 0;
                    _idleEvent.Set();
                }
            }
        }

        public void WarmUpAsync()
        {
            if (!TryEnterInFlight(out var handle))
                return;

            Task.Run(() =>
            {
                var addedRef = false;
                try
                {
                    handle.DangerousAddRef(ref addedRef);
                    if (_disposed || handle.IsClosed)
                        return;
                    PieVoiceCoreNative.TtsWarmup(handle.DangerousGetHandle(), out var errPtr);
                    PieVoiceCoreNative.TakeNativeString(errPtr);
                    RefreshStatus();
                }
                catch { /* ignore background warmup races */ }
                finally
                {
                    if (addedRef) handle.DangerousRelease();
                    ExitInFlight();
                }
            });
        }

        public Task<PieVoiceTtsResult> SynthesizeAsync(
            string text,
            int speakerId,
            float speed,
            CancellationToken cancellationToken)
        {
            if (!IsReady)
                return Task.FromResult(PieVoiceTtsResult.Failure(StatusMessage, Id));

            var cleaned = (text ?? "").Trim();
            if (string.IsNullOrEmpty(cleaned))
                return Task.FromResult(PieVoiceTtsResult.Failure("TTS text is empty.", Id));
            if (cleaned.Length > 320)
                cleaned = cleaned.Substring(0, 320);
            if (cancellationToken.IsCancellationRequested)
                return Task.FromResult(PieVoiceTtsResult.Failure("TTS cancelled.", Id));

            var handle = _tts;
            if (handle == null || handle.IsInvalid)
                return Task.FromResult(PieVoiceTtsResult.Failure(StatusMessage, Id));

            return Task.Run(() => RunSynthesize(handle, cleaned, speakerId, speed, cancellationToken));
        }

        private PieVoiceTtsResult RunSynthesize(
            PieVoiceCoreNative.TtsHandle handle,
            string cleaned,
            int speakerId,
            float speed,
            CancellationToken cancellationToken)
        {
            var addedRef = false;
            var enteredInFlight = false;
            PieVoiceCoreNative.CancelTokenHandle cancelHandle = null;
            CancellationTokenRegistration cancelReg = default;
            Action cancelCallback = null;
            var cancelGate = new object();
            var cancelDisposed = false;

            try
            {
                if (!TryEnterInFlight(out var activeHandle))
                    return PieVoiceTtsResult.Failure("Local TTS synthesizer was disposed.", Id);
                enteredInFlight = true;
                handle = activeHandle;

                handle.DangerousAddRef(ref addedRef);
                if (_disposed || handle.IsClosed)
                    return PieVoiceTtsResult.Failure("Local TTS synthesizer was disposed.", Id);
                if (cancellationToken.IsCancellationRequested)
                    return PieVoiceTtsResult.Failure("TTS cancelled.", Id);

                var opts = new PieVoiceCoreNative.TtsOptions();
                PieVoiceCoreNative.TtsOptionsInit(ref opts);
                opts.SpeakerId = Math.Max(0, speakerId);
                opts.Speed = speed > 0f ? speed : 1.0f;

                var tokPtr = PieVoiceCoreNative.CancelTokenCreate();
                if (tokPtr != IntPtr.Zero)
                {
                    cancelHandle = new PieVoiceCoreNative.CancelTokenHandle(tokPtr);
                    opts.CancelToken = tokPtr;
                    cancelCallback = () =>
                    {
                        lock (cancelGate)
                        {
                            if (!cancelDisposed && !cancelHandle.IsInvalid && !cancelHandle.IsClosed)
                                PieVoiceCoreNative.CancelTokenCancel(cancelHandle.DangerousGetHandle());
                        }
                    };
                    lock (_gate)
                    {
                        if (_disposed)
                            cancelCallback();
                        else
                            _activeCancelCallbacks.Add(cancelCallback);
                    }
                    if (cancellationToken.CanBeCanceled)
                        cancelReg = cancellationToken.Register(cancelCallback);
                }

                int rc;
                IntPtr audioPtr;
                IntPtr errPtr;
                using (var arena = new PieVoiceCoreNative.Utf8Arena())
                {
                    rc = PieVoiceCoreNative.TtsSynthesize(
                        handle.DangerousGetHandle(),
                        arena.Alloc(cleaned),
                        ref opts,
                        out audioPtr,
                        out errPtr);
                }

                var errMsg = PieVoiceCoreNative.TakeNativeString(errPtr);
                if (rc != PieVoiceCoreNative.StatusOk || audioPtr == IntPtr.Zero)
                {
                    if (audioPtr != IntPtr.Zero)
                        PieVoiceCoreNative.TtsAudioFree(audioPtr);
                    return PieVoiceTtsResult.Failure(string.IsNullOrEmpty(errMsg) ? "Local TTS synthesis failed." : errMsg, Id);
                }

                try
                {
                    var audio = Marshal.PtrToStructure<PieVoiceCoreNative.TtsAudioInfo>(audioPtr);
                    var count = (int)Math.Min((ulong)int.MaxValue, audio.SampleCount.ToUInt64());
                    var pcm = new float[count];
                    if (count > 0 && audio.Samples != IntPtr.Zero)
                        Marshal.Copy(audio.Samples, pcm, 0, count);

                    var sr = (int)(audio.SampleRate > 0 ? audio.SampleRate : 16000u);
                    var ch = (int)(audio.Channels > 0 ? audio.Channels : 1u);
                    var model = PieVoiceCoreNative.ReadUtf8(audio.ModelName);
                    _sampleRate = sr;
                    if (!string.IsNullOrEmpty(model))
                        _modelName = model;

                    return PieVoiceTtsResult.Success(
                        pcm,
                        sr,
                        ch,
                        (int)Math.Min(int.MaxValue, audio.LatencyMs),
                        Id,
                        string.IsNullOrEmpty(model) ? _modelName : model);
                }
                finally { PieVoiceCoreNative.TtsAudioFree(audioPtr); }
            }
            catch (ObjectDisposedException)
            {
                return PieVoiceTtsResult.Failure("Local TTS synthesizer was disposed.", Id);
            }
            catch (Exception ex)
            {
                return PieVoiceTtsResult.Failure($"Local TTS error: {ex.Message}", Id);
            }
            finally
            {
                try { cancelReg.Dispose(); } catch { /* ignore */ }
                if (cancelCallback != null)
                {
                    lock (_gate)
                        _activeCancelCallbacks.Remove(cancelCallback);
                }
                lock (cancelGate)
                {
                    cancelDisposed = true;
                    cancelHandle?.Dispose();
                }
                if (addedRef) handle.DangerousRelease();
                if (enteredInFlight) ExitInFlight();
            }
        }

        public void Dispose()
        {
            Action[] cancelCallbacks;
            PieVoiceCoreNative.TtsHandle toDispose;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _available = false;
                _statusMessage = "Disposed";
                cancelCallbacks = new Action[_activeCancelCallbacks.Count];
                _activeCancelCallbacks.CopyTo(cancelCallbacks);
                _activeCancelCallbacks.Clear();
                toDispose = _tts;
                _tts = null;
            }
            for (var i = 0; i < cancelCallbacks.Length; i++)
            {
                try { cancelCallbacks[i](); } catch { /* ignore */ }
            }
            toDispose?.Dispose();
            _idleEvent.Wait(5000);
        }

        private void SetStatus(string message)
        {
            lock (_gate)
                _statusMessage = message ?? "";
        }
    }
}
