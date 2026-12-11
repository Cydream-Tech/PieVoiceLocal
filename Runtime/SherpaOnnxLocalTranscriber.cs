using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Pie.Voice.Local
{
    /// <summary>
    /// Local offline + streaming ASR provider backed by the unified <c>pie_voice_core</c> C ABI.
    /// Delegates sherpa-onnx dynamic loading, SenseVoice/Paraformer offline refinement,
    /// Zipformer streaming partials, hotword BPE tokenization, Silero VAD endpointing, and
    /// isolated 80 Hz HPF audio conditioning to <c>native/pie-voice-core</c>.
    /// </summary>
    public sealed class SherpaOnnxLocalTranscriber : IPieVoiceTranscriber, IDisposable
    {
        private readonly object _gate = new object();
        private readonly HashSet<PieVoiceCoreStreamingSession> _activeSessions = new HashSet<PieVoiceCoreStreamingSession>();
        private readonly HashSet<Action> _activeCancelCallbacks = new HashSet<Action>();
        private readonly ManualResetEventSlim _idleEvent = new ManualResetEventSlim(true);
        private int _inFlightNativeCalls;
        private PieVoiceCoreNative.EngineHandle _engine;

        private string _nativeVersion = "";
        private string _statusMessage = "Not initialized";
        private string _offlineModelName = "";
        private string _offlineModelDir = "";
        private string _streamingModelName = "";
        private string _streamingModelDir = "";
        private string _vadModelPath = "";
        private volatile bool _available;
        private volatile bool _offlineAvailable;
        private volatile bool _streamingAvailable;
        private volatile bool _disposed;

        public string Id => "local:sherpa-onnx";
        public bool IsReady => _available && !_disposed;
        public bool SupportsStreaming => _streamingAvailable && !_disposed;
        public string VadModelPath => _vadModelPath;
        public bool HasVad => !string.IsNullOrEmpty(_vadModelPath);
        public bool HasOfflineModel => _offlineAvailable;
        public string OfflineModelName => _offlineModelName;
        public string ModelDirectory => !string.IsNullOrEmpty(_streamingModelDir) ? _streamingModelDir : _offlineModelDir;
        public string ModelName => !string.IsNullOrEmpty(_streamingModelName) ? _streamingModelName : _offlineModelName;
        public string NativeVersion => _nativeVersion;

        public string StatusMessage
        {
            get
            {
                lock (_gate)
                    return _statusMessage;
            }
        }

        public SherpaOnnxLocalTranscriber(string modelDirOverride = null, int numThreads = 2, bool eagerWarmup = true)
        {
            var clampedThreads = (uint)Math.Max(1, Math.Min(numThreads, Math.Max(1, Environment.ProcessorCount / 2)));
            InitializeNativeEngine(modelDirOverride, clampedThreads, eagerWarmup);
        }

        private void InitializeNativeEngine(string modelDirOverride, uint numThreads, bool eagerWarmup)
        {
            if (!PieVoiceCoreNative.TryGetCoreVersion(out var coreVersion, out var probeErr))
            {
                SetStatus($"Native pie_voice_core library unavailable ({probeErr}). Open 'Pie / Voice / Setup Local Runtime & Models...' in the Unity Editor.");
                return;
            }

            try
            {
                var cfg = new PieVoiceCoreNative.EngineConfigEx();
                PieVoiceCoreNative.EngineConfigExInit(ref cfg);
                cfg.Base.NumThreads = numThreads;
                cfg.Base.Preload = (byte)(eagerWarmup ? 1 : 0);

                var extraDirs = PieVoiceCoreNative.BuildUnityExtraSearchDirs();
                var winRuntimeDir = PieVoiceCoreNative.ResolveWindowsRuntimeDir();

                IntPtr rawEngine;
                IntPtr errPtr;
                using (var arena = new PieVoiceCoreNative.Utf8Arena())
                {
                    if (!string.IsNullOrWhiteSpace(modelDirOverride))
                    {
                        var dirPtr = arena.Alloc(modelDirOverride);
                        cfg.Base.ModelDirUtf8 = dirPtr;
                        cfg.StreamingModelDirUtf8 = dirPtr;
                    }
                    if (!string.IsNullOrEmpty(winRuntimeDir))
                        cfg.Base.RuntimeDirUtf8 = arena.Alloc(winRuntimeDir);
                    if (!string.IsNullOrEmpty(extraDirs))
                        cfg.ExtraSearchDirsUtf8 = arena.Alloc(extraDirs);

                    rawEngine = PieVoiceCoreNative.EngineCreateEx(ref cfg, out errPtr);
                }

                var createErr = PieVoiceCoreNative.TakeNativeString(errPtr);
                if (rawEngine == IntPtr.Zero)
                {
                    SetStatus(string.IsNullOrEmpty(createErr) ? "Failed to create pie_voice_core engine." : createErr);
                    return;
                }

                _engine = new PieVoiceCoreNative.EngineHandle(rawEngine);
                RefreshStatusAndCapabilities(coreVersion);
            }
            catch (Exception ex)
            {
                SetStatus($"Native pie_voice_core initialization failed: {ex.Message}");
            }
        }

        private void RefreshStatusAndCapabilities(string coreVersion)
        {
            var handle = _engine;
            if (handle == null || handle.IsInvalid)
                return;

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                var ptr = handle.DangerousGetHandle();

                var runtimeVer = "";
                var statusMsg = "";
                var baseAvailable = false;

                if (PieVoiceCoreNative.EngineGetStatus(ptr, out var statusPtr) == PieVoiceCoreNative.StatusOk && statusPtr != IntPtr.Zero)
                {
                    try
                    {
                        var st = Marshal.PtrToStructure<PieVoiceCoreNative.StatusInfo>(statusPtr);
                        baseAvailable = st.Available != 0;
                        runtimeVer = PieVoiceCoreNative.ReadUtf8(st.RuntimeVersion);
                        statusMsg = PieVoiceCoreNative.ReadUtf8(st.StatusMessage);
                    }
                    finally { PieVoiceCoreNative.StatusFree(statusPtr); }
                }

                if (PieVoiceCoreNative.EngineGetCapabilities(ptr, out var capsPtr) == PieVoiceCoreNative.StatusOk && capsPtr != IntPtr.Zero)
                {
                    try
                    {
                        var caps = Marshal.PtrToStructure<PieVoiceCoreNative.CapabilitiesInfo>(capsPtr);
                        _offlineAvailable = caps.OfflineAvailable != 0;
                        _streamingAvailable = caps.StreamingAvailable != 0;
                        _offlineModelName = PieVoiceCoreNative.ReadUtf8(caps.OfflineModelName);
                        _offlineModelDir = PieVoiceCoreNative.ReadUtf8(caps.OfflineModelDir);
                        _streamingModelName = PieVoiceCoreNative.ReadUtf8(caps.StreamingModelName);
                        _streamingModelDir = PieVoiceCoreNative.ReadUtf8(caps.StreamingModelDir);
                        _vadModelPath = PieVoiceCoreNative.ReadUtf8(caps.VadModelPath);
                    }
                    finally { PieVoiceCoreNative.CapabilitiesFree(capsPtr); }
                }

                _nativeVersion = !string.IsNullOrEmpty(runtimeVer) ? runtimeVer : coreVersion;
                _available = baseAvailable || _offlineAvailable || _streamingAvailable;
                SetStatus(string.IsNullOrEmpty(statusMsg) ? (_available ? $"Ready (pie-voice-core {coreVersion})" : "Unavailable") : statusMsg);
            }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        private bool TryEnterInFlight(out PieVoiceCoreNative.EngineHandle handle)
        {
            lock (_gate)
            {
                if (_disposed || _engine == null || _engine.IsInvalid)
                {
                    handle = null;
                    return false;
                }
                handle = _engine;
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
                    PieVoiceCoreNative.EngineWarmup(handle.DangerousGetHandle(), out var errPtr);
                    PieVoiceCoreNative.TakeNativeString(errPtr);
                }
                catch { /* ignore background warmup races */ }
                finally
                {
                    if (addedRef) handle.DangerousRelease();
                    ExitInFlight();
                }
            });
        }

        public IPieVoiceStreamingSession CreateStreamingSession(PieVoiceOptions options)
        {
            if (!SupportsStreaming)
                return null;

            PieVoiceCoreNative.EngineHandle handle;
            lock (_gate)
            {
                if (_disposed || _engine == null || _engine.IsInvalid)
                    return null;
                handle = _engine;
            }

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (_disposed || handle.IsClosed)
                    return null;

                var cfg = new PieVoiceCoreNative.StreamConfig();
                PieVoiceCoreNative.StreamConfigInit(ref cfg);
                cfg.ContinuousMode = (byte)(options != null && options.ContinuousMode ? 1 : 0);
                cfg.RefineWithOffline = 1;
                cfg.ApplyConditioner = 1;
                cfg.StripControlTags = 1;
                if (options != null && options.EndpointSilenceSeconds > 0f)
                    cfg.EndpointSilenceSecs = options.EndpointSilenceSeconds;
                if (options is PieVoiceRequest req && req.SilenceRmsThreshold > 0f)
                    cfg.SilenceRmsThreshold = req.SilenceRmsThreshold;
                if (options != null && options.HotwordsScore > 0f)
                    cfg.HotwordsScore = options.HotwordsScore;

                IntPtr rawStream;
                IntPtr errPtr;
                using (var arena = new PieVoiceCoreNative.Utf8Arena())
                {
                    if (options != null && !string.IsNullOrWhiteSpace(options.PreserveTerms))
                        cfg.PreserveTermsUtf8 = arena.Alloc(options.PreserveTerms);
                    if (options != null && !string.IsNullOrWhiteSpace(options.Language))
                        cfg.LanguageUtf8 = arena.Alloc(options.Language);

                    rawStream = PieVoiceCoreNative.StreamStart(handle.DangerousGetHandle(), ref cfg, out errPtr);
                }
                PieVoiceCoreNative.TakeNativeString(errPtr);
                if (rawStream == IntPtr.Zero)
                    return null;

                var session = new PieVoiceCoreStreamingSession(this, new PieVoiceCoreNative.StreamHandle(rawStream), options);
                lock (_gate)
                {
                    if (_disposed)
                    {
                        session.OnOwnerDisposed();
                        session.Dispose();
                        return null;
                    }
                    _activeSessions.Add(session);
                }
                return session;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        public Task<PieVoiceResult> TranscribePcmAsync(
            float[] samples,
            int sampleRate,
            int channels,
            PieVoiceOptions options,
            CancellationToken cancellationToken)
        {
            if (_disposed || !IsReady)
                return Task.FromResult(PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, StatusMessage));
            if (samples == null || samples.Length == 0)
                return Task.FromResult(PieVoiceResult.Failure(PieVoiceErrorCode.MissingAudioSource, "Audio buffer is empty."));
            if (cancellationToken.IsCancellationRequested)
                return Task.FromResult(PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Local transcription cancelled."));

            var safeRate = sampleRate >= 8000 ? sampleRate : 16000;
            var safeChannels = Math.Max(1, channels);
            var durationSeconds = samples.Length / (float)(safeRate * safeChannels);
            var pcmCopy = new float[samples.Length];
            Array.Copy(samples, pcmCopy, samples.Length);

            var handle = _engine;
            if (handle == null || handle.IsInvalid)
                return Task.FromResult(PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, StatusMessage, durationSeconds));

            return Task.Run(() => RunBatchTranscribe(handle, pcmCopy, safeRate, safeChannels, durationSeconds, options, cancellationToken));
        }

        private PieVoiceResult RunBatchTranscribe(
            PieVoiceCoreNative.EngineHandle handle,
            float[] pcmCopy,
            int sampleRate,
            int channels,
            float durationSeconds,
            PieVoiceOptions options,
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
                    return PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Local transcriber was disposed.", durationSeconds);
                enteredInFlight = true;
                handle = activeHandle;

                handle.DangerousAddRef(ref addedRef);
                if (_disposed || handle.IsClosed)
                    return PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Local transcriber was disposed.", durationSeconds);
                if (cancellationToken.IsCancellationRequested)
                    return PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Local transcription cancelled.", durationSeconds);

                var opts = new PieVoiceCoreNative.BatchOptions();
                PieVoiceCoreNative.BatchOptionsInit(ref opts);
                opts.Base.ApplyConditioner = 1;
                opts.Base.StripControlTags = 1;
                if (options != null && options.HotwordsScore > 0f)
                    opts.HotwordsScore = options.HotwordsScore;

                var tokPtr = PieVoiceCoreNative.CancelTokenCreate();
                if (tokPtr != IntPtr.Zero)
                {
                    cancelHandle = new PieVoiceCoreNative.CancelTokenHandle(tokPtr);
                    opts.Base.CancelToken = tokPtr;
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
                IntPtr resPtr;
                IntPtr errPtr;
                using (var arena = new PieVoiceCoreNative.Utf8Arena())
                {
                    if (options != null && !string.IsNullOrWhiteSpace(options.Language))
                        opts.Base.LanguageUtf8 = arena.Alloc(options.Language);
                    if (options != null && !string.IsNullOrWhiteSpace(options.PreserveTerms))
                        opts.PreserveTermsUtf8 = arena.Alloc(options.PreserveTerms);

                    rc = PieVoiceCoreNative.TranscribePcmF32Ex(
                        handle.DangerousGetHandle(),
                        pcmCopy,
                        (UIntPtr)pcmCopy.Length,
                        (uint)sampleRate,
                        (ushort)channels,
                        ref opts,
                        out resPtr,
                        out errPtr);
                }

                var errMsg = PieVoiceCoreNative.TakeNativeString(errPtr);
                if (rc != PieVoiceCoreNative.StatusOk || resPtr == IntPtr.Zero)
                {
                    if (resPtr != IntPtr.Zero)
                        PieVoiceCoreNative.ResultFree(resPtr);
                    var code = PieVoiceCoreNative.MapErrorCode(rc);
                    return PieVoiceResult.Failure(code, string.IsNullOrEmpty(errMsg) ? "Local transcription failed." : errMsg, durationSeconds);
                }

                try { return ConvertResult(resPtr, options, Id); }
                finally { PieVoiceCoreNative.ResultFree(resPtr); }
            }
            catch (ObjectDisposedException)
            {
                return PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Local transcriber was disposed.", durationSeconds);
            }
            catch (Exception ex)
            {
                return PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, $"Local ASR error: {ex.Message}", durationSeconds);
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

        internal static PieVoiceResult ConvertResult(IntPtr resPtr, PieVoiceOptions options, string backendId)
        {
            var info = Marshal.PtrToStructure<PieVoiceCoreNative.ResultInfo>(resPtr);
            var text = PieVoiceCoreNative.ReadUtf8(info.Text);
            var model = PieVoiceCoreNative.ReadUtf8(info.ModelName);
            return PieVoiceResult.Success(
                rawText: text,
                polishedText: text,
                warning: "",
                asrModel: model,
                llmModel: "",
                mode: options != null ? options.Mode.ToString().ToLowerInvariant() : "raw",
                contextHint: options != null ? options.ContextHint.ToString().ToLowerInvariant() : "",
                tone: options != null ? options.Tone.ToString().ToLowerInvariant() : "",
                targetLanguage: options != null ? (options.TargetLanguage ?? "") : "",
                durationSeconds: info.DurationSecs,
                backendUsed: backendId,
                latencyMs: (int)Math.Min(int.MaxValue, info.LatencyMs));
        }

        internal void UnregisterSession(PieVoiceCoreStreamingSession session)
        {
            lock (_gate)
                _activeSessions.Remove(session);
        }

        public void Dispose()
        {
            PieVoiceCoreStreamingSession[] sessions;
            Action[] cancelCallbacks;
            PieVoiceCoreNative.EngineHandle engineToDispose;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _available = false;
                _offlineAvailable = false;
                _streamingAvailable = false;
                _statusMessage = "Disposed";
                sessions = new PieVoiceCoreStreamingSession[_activeSessions.Count];
                _activeSessions.CopyTo(sessions);
                _activeSessions.Clear();
                cancelCallbacks = new Action[_activeCancelCallbacks.Count];
                _activeCancelCallbacks.CopyTo(cancelCallbacks);
                _activeCancelCallbacks.Clear();
                engineToDispose = _engine;
                _engine = null;
            }

            for (var i = 0; i < sessions.Length; i++)
                sessions[i].OnOwnerDisposed();
            for (var i = 0; i < cancelCallbacks.Length; i++)
            {
                try { cancelCallbacks[i](); } catch { /* ignore */ }
            }

            // Dispose the SafeHandle first so ReleaseHandle() -> EngineDestroy() runs
            // synchronously on either this thread (if idle) or the final unwinding
            // DangerousRelease() right before _idleEvent.Set().
            engineToDispose?.Dispose();
            _idleEvent.Wait(5000);
        }

        private void SetStatus(string message)
        {
            lock (_gate)
                _statusMessage = message ?? "";
        }

        /// <summary>Collapses inter-CJK spaces while preserving spaces between Latin tokens.</summary>
        public static string NormalizeTranscript(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "";
            var trimmed = text.Trim();
            var sb = new StringBuilder(trimmed.Length);
            var prevSpace = false;
            var prevCjk = false;
            for (var i = 0; i < trimmed.Length; i++)
            {
                var c = trimmed[i];
                if (char.IsWhiteSpace(c)) { prevSpace = true; continue; }
                var isCjk = (c >= '\u4E00' && c <= '\u9FFF') || (c >= '\u3400' && c <= '\u4DBF') || (c >= '\u3000' && c <= '\u303F');
                if (prevSpace && sb.Length > 0 && !(prevCjk && isCjk))
                    sb.Append(' ');
                sb.Append(c);
                prevSpace = false;
                prevCjk = isCjk;
            }
            return sb.ToString();
        }

        /// <summary>Downmixes interleaved multi-channel PCM float samples to mono.</summary>
        public static float[] DownmixToMono(float[] interleaved, int channels)
        {
            if (interleaved == null || interleaved.Length == 0)
                return Array.Empty<float>();
            if (channels <= 1)
                return interleaved;
            var frames = interleaved.Length / channels;
            var mono = new float[frames];
            var inv = 1f / channels;
            for (var f = 0; f < frames; f++)
            {
                var sum = 0f;
                var baseIdx = f * channels;
                for (var c = 0; c < channels; c++)
                    sum += interleaved[baseIdx + c];
                mono[f] = sum * inv;
            }
            return mono;
        }
    }

    internal sealed class PieVoiceCoreStreamingSession : IPieVoiceStreamingSession
    {
        private readonly SherpaOnnxLocalTranscriber _owner;
        private readonly PieVoiceOptions _options;
        private readonly object _gate = new object();
        private PieVoiceCoreNative.StreamHandle _stream;
        private volatile bool _cancelled;
        private volatile bool _disposed;

        public PieVoiceCoreStreamingSession(
            SherpaOnnxLocalTranscriber owner,
            PieVoiceCoreNative.StreamHandle stream,
            PieVoiceOptions options)
        {
            _owner = owner;
            _stream = stream;
            _options = options;
        }

        public void PushSamples(float[] samples, int sampleRate, int channels)
        {
            if (_cancelled || _disposed || samples == null || samples.Length == 0)
                return;
            var handle = _stream;
            if (handle == null || handle.IsInvalid)
                return;

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (_cancelled || _disposed || handle.IsClosed)
                    return;
                PieVoiceCoreNative.StreamPushF32(
                    handle.DangerousGetHandle(),
                    samples,
                    (UIntPtr)samples.Length,
                    (uint)(sampleRate >= 8000 ? sampleRate : 16000),
                    (ushort)Math.Max(1, channels));
            }
            catch { /* ignore concurrent dispose */ }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        public string PollPartialText()
        {
            if (_cancelled || _disposed)
                return "";
            var handle = _stream;
            if (handle == null || handle.IsInvalid)
                return "";

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (_cancelled || _disposed || handle.IsClosed)
                    return "";
                if (PieVoiceCoreNative.StreamPollPartial(handle.DangerousGetHandle(), out var textPtr) == PieVoiceCoreNative.StatusOk)
                    return PieVoiceCoreNative.TakeNativeString(textPtr);
                PieVoiceCoreNative.TakeNativeString(textPtr);
                return "";
            }
            catch { return ""; }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        public bool TryDequeueUtterance(out PieVoiceResult utterance)
        {
            utterance = null;
            if (_cancelled || _disposed)
                return false;
            var handle = _stream;
            if (handle == null || handle.IsInvalid)
                return false;

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (_cancelled || _disposed || handle.IsClosed)
                    return false;
                var rc = PieVoiceCoreNative.StreamTryDequeueUtterance(handle.DangerousGetHandle(), out var resPtr);
                if (rc == 1 && resPtr != IntPtr.Zero)
                {
                    try { utterance = SherpaOnnxLocalTranscriber.ConvertResult(resPtr, _options, _owner.Id); }
                    finally { PieVoiceCoreNative.ResultFree(resPtr); }
                    return true;
                }
                if (resPtr != IntPtr.Zero)
                    PieVoiceCoreNative.ResultFree(resPtr);
                return false;
            }
            catch { return false; }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        public void ResetUtterance()
        {
            if (_cancelled || _disposed)
                return;
            var handle = _stream;
            if (handle == null || handle.IsInvalid)
                return;

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (!_cancelled && !_disposed && !handle.IsClosed)
                    PieVoiceCoreNative.StreamResetUtterance(handle.DangerousGetHandle());
            }
            catch { /* ignore */ }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        public Task<PieVoiceResult> FinishAsync(CancellationToken cancellationToken)
        {
            if (_cancelled || _disposed || cancellationToken.IsCancellationRequested)
                return Task.FromResult(PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Streaming session cancelled."));

            var handle = _stream;
            if (handle == null || handle.IsInvalid)
                return Task.FromResult(PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Streaming session closed."));

            return Task.Run(() =>
            {
                var addedRef = false;
                CancellationTokenRegistration reg = default;
                try
                {
                    if (cancellationToken.CanBeCanceled)
                        reg = cancellationToken.Register(Cancel);

                    handle.DangerousAddRef(ref addedRef);
                    if (_cancelled || _disposed || handle.IsClosed)
                        return PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Streaming session cancelled.");

                    var rc = PieVoiceCoreNative.StreamFinish(handle.DangerousGetHandle(), out var resPtr, out var errPtr);
                    var errMsg = PieVoiceCoreNative.TakeNativeString(errPtr);
                    if (rc != PieVoiceCoreNative.StatusOk || resPtr == IntPtr.Zero)
                    {
                        if (resPtr != IntPtr.Zero)
                            PieVoiceCoreNative.ResultFree(resPtr);
                        var code = _cancelled ? PieVoiceErrorCode.Cancelled : PieVoiceCoreNative.MapErrorCode(rc);
                        return PieVoiceResult.Failure(code, string.IsNullOrEmpty(errMsg) ? "Streaming finish failed." : errMsg);
                    }

                    try { return SherpaOnnxLocalTranscriber.ConvertResult(resPtr, _options, _owner.Id); }
                    finally { PieVoiceCoreNative.ResultFree(resPtr); }
                }
                catch (ObjectDisposedException)
                {
                    return PieVoiceResult.Failure(PieVoiceErrorCode.Cancelled, "Streaming session closed.");
                }
                catch (Exception ex)
                {
                    return PieVoiceResult.Failure(PieVoiceErrorCode.InternalError, $"Streaming ASR error: {ex.Message}");
                }
                finally
                {
                    try { reg.Dispose(); } catch { /* ignore */ }
                    if (addedRef) handle.DangerousRelease();
                }
            });
        }

        public void Cancel()
        {
            _cancelled = true;
            var handle = _stream;
            if (handle == null || handle.IsInvalid)
                return;

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (!handle.IsClosed)
                    PieVoiceCoreNative.StreamCancel(handle.DangerousGetHandle());
            }
            catch { /* ignore */ }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        internal void OnOwnerDisposed()
        {
            Cancel();
        }

        public void Dispose()
        {
            Cancel();
            PieVoiceCoreNative.StreamHandle toDispose;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _cancelled = true;
                toDispose = _stream;
                _stream = null;
            }
            _owner.UnregisterSession(this);
            toDispose?.Dispose();
        }
    }
}
