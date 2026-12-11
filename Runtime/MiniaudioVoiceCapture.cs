using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Pie.Voice.Local
{
    /// <summary>
    /// Cross-platform OS-native microphone capture provider backed by <c>pie_voice_core</c>'s
    /// embedded miniaudio capture bridge (CoreAudio / WASAPI / ALSA / PulseAudio / AAudio / OpenSL ES).
    /// Replaces UnityEngine.Microphone's fixed-size AudioClip polling with a lock-free SPSC ring buffer.
    /// </summary>
    public sealed class MiniaudioVoiceCapture : IPieVoiceAudioCapture, IDisposable
    {
        private const int DefaultRingBufferMs = 4000;

        private readonly object _gate = new object();
        private readonly HashSet<MiniaudioCaptureSession> _activeSessions = new HashSet<MiniaudioCaptureSession>();
        private string _nativeVersion = "";
        private string _statusMessage = "Not initialized";
        private volatile bool _available;
        private volatile bool _disposed;

        public string Id => "local:miniaudio";
        public bool IsReady => _available && !_disposed;
        public string NativeVersion => _nativeVersion;

        public string StatusMessage
        {
            get
            {
                lock (_gate)
                    return _statusMessage;
            }
        }

        public MiniaudioVoiceCapture()
        {
            if (!PieVoiceCoreNative.TryGetCoreVersion(out var coreVer, out var probeErr))
            {
                SetStatus($"Native pie_voice_core capture unavailable ({probeErr}). Open 'Pie / Voice / Setup Local Runtime & Models...' in the Unity Editor.");
                return;
            }

            try
            {
                var rc = PieVoiceCoreNative.CaptureListDevices(out var listPtr, out var errPtr);
                var err = PieVoiceCoreNative.TakeNativeString(errPtr);
                if (listPtr != IntPtr.Zero)
                    PieVoiceCoreNative.DeviceListFree(listPtr);

                if (rc != PieVoiceCoreNative.StatusOk)
                {
                    SetStatus(string.IsNullOrEmpty(err) ? "Native audio capture unavailable." : err);
                    return;
                }

                _nativeVersion = coreVer.StartsWith("pie-voice-core/", StringComparison.Ordinal)
                    ? $"{coreVer} (miniaudio)"
                    : $"pie-voice-core/{coreVer} (miniaudio)";
                _available = true;
                SetStatus($"Ready ({_nativeVersion})");
            }
            catch (Exception ex)
            {
                SetStatus($"Native audio capture unavailable: {ex.Message}");
            }
        }

        public string[] ListDevices()
        {
            if (!IsReady)
                return Array.Empty<string>();

            try
            {
                var rc = PieVoiceCoreNative.CaptureListDevices(out var listPtr, out var errPtr);
                PieVoiceCoreNative.TakeNativeString(errPtr);
                if (rc != PieVoiceCoreNative.StatusOk || listPtr == IntPtr.Zero)
                {
                    if (listPtr != IntPtr.Zero)
                        PieVoiceCoreNative.DeviceListFree(listPtr);
                    return Array.Empty<string>();
                }

                try
                {
                    var list = Marshal.PtrToStructure<PieVoiceCoreNative.DeviceListInfo>(listPtr);
                    var count = (int)Math.Min((ulong)int.MaxValue, list.Count.ToUInt64());
                    if (count <= 0 || list.NamesUtf8 == IntPtr.Zero)
                        return Array.Empty<string>();

                    var names = new string[count];
                    for (var i = 0; i < count; i++)
                    {
                        var strPtr = Marshal.ReadIntPtr(list.NamesUtf8, i * IntPtr.Size);
                        names[i] = PieVoiceCoreNative.ReadUtf8(strPtr);
                    }
                    return names;
                }
                finally { PieVoiceCoreNative.DeviceListFree(listPtr); }
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        public IPieVoiceAudioCaptureSession StartCapture(
            string deviceName,
            int requestedSampleRate,
            int requestedChannels,
            out string error)
        {
            error = "";
            if (!IsReady)
            {
                error = StatusMessage;
                return null;
            }

            var safeRate = requestedSampleRate > 0 ? requestedSampleRate : 16000;
            var safeChannels = requestedChannels > 0 ? requestedChannels : 1;

            try
            {
                IntPtr rawCap;
                IntPtr errPtr;
                using (var arena = new PieVoiceCoreNative.Utf8Arena())
                {
                    rawCap = PieVoiceCoreNative.CaptureStart(
                        string.IsNullOrEmpty(deviceName) ? IntPtr.Zero : arena.Alloc(deviceName),
                        safeRate,
                        safeChannels,
                        DefaultRingBufferMs,
                        out errPtr);
                }

                var errMsg = PieVoiceCoreNative.TakeNativeString(errPtr);
                if (rawCap == IntPtr.Zero)
                {
                    error = string.IsNullOrEmpty(errMsg) ? "Failed to start native audio capture." : errMsg;
                    return null;
                }

                var handle = new PieVoiceCoreNative.CaptureHandle(rawCap);
                var session = new MiniaudioCaptureSession(this, handle, safeRate, safeChannels, deviceName ?? "");
                lock (_gate)
                {
                    if (_disposed)
                    {
                        session.Dispose();
                        error = "Native capture provider was disposed.";
                        return null;
                    }
                    _activeSessions.Add(session);
                }
                return session;
            }
            catch (Exception ex)
            {
                error = $"Native capture start failed: {ex.Message}";
                return null;
            }
        }

        internal void UnregisterSession(MiniaudioCaptureSession session)
        {
            lock (_gate)
                _activeSessions.Remove(session);
        }

        public void Dispose()
        {
            MiniaudioCaptureSession[] sessions;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _available = false;
                _statusMessage = "Disposed";
                sessions = new MiniaudioCaptureSession[_activeSessions.Count];
                _activeSessions.CopyTo(sessions);
                _activeSessions.Clear();
            }

            for (var i = 0; i < sessions.Length; i++)
            {
                try { sessions[i].Dispose(); } catch { /* ignore */ }
            }
        }

        private void SetStatus(string message)
        {
            lock (_gate)
                _statusMessage = message ?? "";
        }
    }

    /// <summary>
    /// Active native capture stream draining interleaved float PCM samples from <c>pie_voice_core</c>.
    /// </summary>
    public sealed class MiniaudioCaptureSession : IPieVoiceAudioCaptureSession
    {
        private readonly object _gate = new object();
        private readonly MiniaudioVoiceCapture _owner;
        private PieVoiceCoreNative.CaptureHandle _handle;
        private int _sampleRate;
        private int _channels;
        private string _deviceName;
        private string _backendName = "";
        private ulong _overflowFrames;
        private volatile bool _stopped;
        private volatile bool _disposed;

        public int SampleRate => _sampleRate;
        public int Channels => _channels;
        public string DeviceName => _deviceName;
        public string BackendName => _backendName;
        public ulong OverflowFrames
        {
            get
            {
                if (!_disposed && !_stopped)
                    RefreshInfo();
                return _overflowFrames;
            }
        }

        internal MiniaudioCaptureSession(
            MiniaudioVoiceCapture owner,
            PieVoiceCoreNative.CaptureHandle handle,
            int fallbackRate,
            int fallbackChannels,
            string fallbackDeviceName)
        {
            _owner = owner;
            _handle = handle;
            _sampleRate = fallbackRate;
            _channels = fallbackChannels;
            _deviceName = fallbackDeviceName ?? "";
            RefreshInfo();
        }

        public int ReadSamples(float[] destination, int offset, int maxSamples)
        {
            if (_disposed || destination == null || offset < 0 || maxSamples <= 0 || offset >= destination.Length)
                return 0;

            var handle = _handle;
            if (handle == null || handle.IsInvalid)
                return 0;

            var count = Math.Min(maxSamples, destination.Length - offset);
            var addedRef = false;
            GCHandle pinned = default;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (_disposed || handle.IsClosed)
                    return 0;

                pinned = GCHandle.Alloc(destination, GCHandleType.Pinned);
                var dstPtr = Marshal.UnsafeAddrOfPinnedArrayElement(destination, offset);
                var read = PieVoiceCoreNative.CaptureRead(handle.DangerousGetHandle(), dstPtr, count);
                return read > 0 ? read : 0;
            }
            catch { return 0; }
            finally
            {
                if (pinned.IsAllocated) pinned.Free();
                if (addedRef) handle.DangerousRelease();
            }
        }

        public void Stop()
        {
            PieVoiceCoreNative.CaptureHandle handle;
            lock (_gate)
            {
                if (_stopped || _disposed)
                    return;
                _stopped = true;
                handle = _handle;
            }

            if (handle == null || handle.IsInvalid)
                return;

            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (!handle.IsClosed)
                {
                    PieVoiceCoreNative.CaptureStop(handle.DangerousGetHandle());
                    RefreshInfoLocked(handle.DangerousGetHandle());
                }
            }
            catch { /* ignore */ }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        public void Dispose()
        {
            PieVoiceCoreNative.CaptureHandle toDispose;
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _stopped = true;
                toDispose = _handle;
                _handle = null;
            }
            _owner?.UnregisterSession(this);
            toDispose?.Dispose();
        }

        private void RefreshInfo()
        {
            var handle = _handle;
            if (handle == null || handle.IsInvalid)
                return;
            var addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                if (!handle.IsClosed)
                    RefreshInfoLocked(handle.DangerousGetHandle());
            }
            catch { /* ignore */ }
            finally
            {
                if (addedRef) handle.DangerousRelease();
            }
        }

        private void RefreshInfoLocked(IntPtr rawHandle)
        {
            var devBuf = new byte[256];
            var backBuf = new byte[128];
            if (PieVoiceCoreNative.CaptureGetInfo(
                rawHandle,
                out var sr,
                out var ch,
                devBuf,
                devBuf.Length,
                backBuf,
                backBuf.Length,
                out var overflow) != PieVoiceCoreNative.StatusOk)
            {
                return;
            }

            if (sr > 0) _sampleRate = sr;
            if (ch > 0) _channels = ch;
            var dev = DecodeCStringBuffer(devBuf);
            if (!string.IsNullOrEmpty(dev)) _deviceName = dev;
            var back = DecodeCStringBuffer(backBuf);
            if (!string.IsNullOrEmpty(back)) _backendName = back;
            _overflowFrames = overflow;
        }

        private static string DecodeCStringBuffer(byte[] buf)
        {
            var len = 0;
            while (len < buf.Length && buf[len] != 0)
                len++;
            return len > 0 ? Encoding.UTF8.GetString(buf, 0, len) : "";
        }
    }
}
