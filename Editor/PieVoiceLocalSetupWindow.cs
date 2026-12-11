using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEngine;

namespace Pie.Voice.Local.Editor
{
    /// <summary>
    /// Zero-CLI Unity Editor setup window for <c>com.pie.voice.local</c>.
    /// Open via <c>Pie / Voice / Setup Local Runtime &amp; Models...</c>.
    /// </summary>
    public sealed class PieVoiceLocalSetupWindow : EditorWindow
    {
        private string _manifestUrl = "";
        private VoiceCoreManifest _manifest;
        private string _manifestStatus = "Click 'Fetch Manifest' or 'Install / Verify Selected' to load release metadata.";
        private bool _installHostRuntime = true;
        private bool _installIosRuntime = false;
        private bool _installIntoStreamingAssets = false;
        private bool _forceRedownload = false;
        private readonly Dictionary<string, bool> _modelSelections = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private bool _isBusy;
        private string _progressPhase = "";
        private float _progressValue;
        private CancellationTokenSource _cts;
        private readonly StringBuilder _log = new StringBuilder();
        private Vector2 _logScroll;
        private Vector2 _mainScroll;

        [MenuItem("Pie/Voice/Setup Local Runtime & Models...", false, 210)]
        public static void ShowWindow()
        {
            var win = GetWindow<PieVoiceLocalSetupWindow>("Pie Voice Local Setup");
            win.minSize = new Vector2(560, 520);
            win.Show();
        }

        private void OnEnable()
        {
            if (string.IsNullOrEmpty(_manifestUrl))
                _manifestUrl = VoiceCoreManifest.ResolveDefaultManifestUrl();
            if (_modelSelections.Count == 0)
            {
                _modelSelections["sense-voice"] = true;
                _modelSelections["zh-en-fast"] = true;
                _modelSelections["silero-vad"] = true;
                _modelSelections["melo-zh-en"] = true;
            }
        }

        private void OnDisable()
        {
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }

        private void OnGUI()
        {
            _mainScroll = EditorGUILayout.BeginScrollView(_mainScroll);

            EditorGUILayout.LabelField("Pie Voice Local Setup (Zero-CLI)", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Downloads SHA-256 verified prebuilt pie_voice_core + sherpa-onnx native plugins into "
                + PieVoiceLocalInstaller.PluginsAssetRoot + "/ and optional local ASR/VAD/TTS models. "
                + "Zero Rust toolchain or Pie monorepo source required.",
                MessageType.Info);

            DrawProviderStatusSection();
            EditorGUILayout.Space(8);
            DrawManifestSection();
            EditorGUILayout.Space(8);
            DrawComponentsSection();
            EditorGUILayout.Space(8);
            DrawActionsSection();
            EditorGUILayout.Space(8);
            DrawLogSection();

            EditorGUILayout.EndScrollView();
        }

        private void DrawProviderStatusSection()
        {
            EditorGUILayout.LabelField("Current Local Providers", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                var asr = PieVoice.ActiveLocalTranscriber;
                var tts = PieVoice.ActiveLocalSynthesizer;
                var cap = PieVoice.ActiveLocalAudioCapture;

                EditorGUILayout.LabelField("ASR (IPieVoiceTranscriber):",
                    asr != null ? $"{(asr.IsReady ? "READY" : "NOT READY")} — {asr.StatusMessage}" : "Not registered");
                EditorGUILayout.LabelField("TTS (IPieVoiceSynthesizer):",
                    tts != null ? $"{(tts.IsReady ? "READY" : "NOT READY")} — {tts.StatusMessage}" : "Not registered");
                EditorGUILayout.LabelField("Capture (IPieVoiceAudioCapture):",
                    cap != null ? $"{(cap.IsReady ? "READY" : "NOT READY")} — {cap.StatusMessage}" : "Not registered");
                EditorGUILayout.LabelField("Models Root:", PieVoiceLocalInstaller.ResolveModelsRoot(_installIntoStreamingAssets));
            }
        }

        private void DrawManifestSection()
        {
            EditorGUILayout.LabelField("Release Manifest (voice-core-manifest.json)", EditorStyles.boldLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginDisabledGroup(_isBusy);
                _manifestUrl = EditorGUILayout.TextField(_manifestUrl);
                if (GUILayout.Button("Fetch Manifest", GUILayout.Width(110)))
                    _ = FetchManifestAsync();
                EditorGUI.EndDisabledGroup();
            }
            EditorGUILayout.LabelField(_manifestStatus, EditorStyles.miniLabel);
        }

        private void DrawComponentsSection()
        {
            EditorGUILayout.LabelField("Components to Install", EditorStyles.boldLabel);
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUI.BeginDisabledGroup(_isBusy);
                var hostLabel = $"Host Native Runtime ({VoiceCoreManifest.CurrentHostOs()}-{VoiceCoreManifest.CurrentHostArch()}: pie_voice_core + sherpa-onnx)";
                _installHostRuntime = EditorGUILayout.ToggleLeft(hostLabel, _installHostRuntime);
                _installIosRuntime = EditorGUILayout.ToggleLeft("iOS Static XCFrameworks (PieVoiceCore + SherpaOnnxC + onnxruntime)", _installIosRuntime);
                _installIntoStreamingAssets = EditorGUILayout.ToggleLeft("Install models into Assets/StreamingAssets/Pie/models (for shipping/mobile builds)", _installIntoStreamingAssets);
                _forceRedownload = EditorGUILayout.ToggleLeft("Force re-download existing files", _forceRedownload);

                EditorGUILayout.Space(4);
                EditorGUILayout.LabelField("Models:", EditorStyles.miniBoldLabel);
                if (_manifest != null && _manifest.models != null && _manifest.models.Length > 0)
                {
                    for (var i = 0; i < _manifest.models.Length; i++)
                    {
                        var m = _manifest.models[i];
                        if (m == null) continue;
                        var selected = _modelSelections.TryGetValue(m.id, out var v) ? v : m.defaultInstall;
                        var installed = PieVoiceLocalInstaller.IsModelInstalled(m, _installIntoStreamingAssets);
                        var mb = m.sizeBytes > 0 ? $"{m.sizeBytes / (1024f * 1024f):F1} MB" : "";
                        var tag = installed ? "[installed]" : "[missing]";
                        var label = $"{m.id} ({m.kind}, {mb}) {tag} — {m.description}";
                        _modelSelections[m.id] = EditorGUILayout.ToggleLeft(label, selected);
                    }
                }
                else
                {
                    DrawFallbackModelToggle("sense-voice", "Offline ASR: SenseVoice-small INT8 (~155 MB)");
                    DrawFallbackModelToggle("zh-en-fast", "Streaming ASR: Zipformer 160ms zh+en INT8 (~128 MB)");
                    DrawFallbackModelToggle("silero-vad", "VAD: Silero VAD ONNX (~0.6 MB)");
                    DrawFallbackModelToggle("melo-zh-en", "Local TTS: MeloTTS zh+en VITS (~159 MB)");
                }
                EditorGUI.EndDisabledGroup();
            }
        }

        private void DrawFallbackModelToggle(string id, string label)
        {
            var current = _modelSelections.TryGetValue(id, out var v) && v;
            _modelSelections[id] = EditorGUILayout.ToggleLeft(label, current);
        }

        private void DrawActionsSection()
        {
            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginDisabledGroup(_isBusy);
                if (GUILayout.Button("Install / Verify Selected", GUILayout.Height(28)))
                    _ = RunInstallAsync();
                if (GUILayout.Button("Reload Local Voice Providers", GUILayout.Height(28)))
                {
                    PieVoiceLocalBootstrap.Reload(eagerWarmup: false);
                    AppendLog("Reloaded PieVoiceLocalBootstrap providers.");
                    Repaint();
                }
                EditorGUI.EndDisabledGroup();

                if (_isBusy && GUILayout.Button("Cancel", GUILayout.Width(80), GUILayout.Height(28)))
                    _cts?.Cancel();
            }

            if (_isBusy || _progressValue > 0f)
            {
                var rect = EditorGUILayout.GetControlRect(false, 20);
                EditorGUI.ProgressBar(rect, Mathf.Clamp01(_progressValue), _progressPhase);
            }
        }

        private void DrawLogSection()
        {
            EditorGUILayout.LabelField("Setup Log", EditorStyles.boldLabel);
            _logScroll = EditorGUILayout.BeginScrollView(_logScroll, GUILayout.MinHeight(120), GUILayout.MaxHeight(200));
            EditorGUILayout.TextArea(_log.ToString(), GUILayout.ExpandHeight(true));
            EditorGUILayout.EndScrollView();
        }

        private async System.Threading.Tasks.Task FetchManifestAsync()
        {
            _isBusy = true;
            _progressPhase = "Fetching manifest...";
            _progressValue = 0.2f;
            _cts = new CancellationTokenSource();
            Repaint();
            try
            {
                _manifest = await PieVoiceLocalInstaller.FetchManifestAsync(_manifestUrl, _cts.Token);
                _manifestStatus = $"Loaded v{_manifest.version} (tag {_manifest.releaseTag}, ABI v{_manifest.abiVersion}, sherpa-onnx {_manifest.sherpaOnnxVersion})";
                if (_manifest.models != null)
                {
                    for (var i = 0; i < _manifest.models.Length; i++)
                    {
                        var m = _manifest.models[i];
                        if (m != null && !_modelSelections.ContainsKey(m.id))
                            _modelSelections[m.id] = m.defaultInstall;
                    }
                }
                AppendLog(_manifestStatus);
            }
            catch (Exception ex)
            {
                _manifestStatus = "Failed to fetch manifest: " + ex.Message;
                AppendLog("ERROR: " + ex.Message);
            }
            finally
            {
                _isBusy = false;
                _progressValue = 0f;
                _cts?.Dispose();
                _cts = null;
                Repaint();
            }
        }

        private async System.Threading.Tasks.Task RunInstallAsync()
        {
            _isBusy = true;
            _progressPhase = "Starting...";
            _progressValue = 0.02f;
            _cts = new CancellationTokenSource();
            Repaint();

            try
            {
                var selectedIds = new List<string>();
                foreach (var kv in _modelSelections)
                {
                    if (kv.Value)
                        selectedIds.Add(kv.Key);
                }

                var opts = new VoiceSetupOptions
                {
                    ManifestUrl = _manifestUrl,
                    InstallHostRuntime = _installHostRuntime,
                    InstallIosRuntime = _installIosRuntime,
                    SelectedModelIds = selectedIds,
                    InstallModelsIntoStreamingAssets = _installIntoStreamingAssets,
                    ForceRedownload = _forceRedownload,
                };

                var res = await PieVoiceLocalInstaller.InstallAsync(
                    opts,
                    (phase, progress) =>
                    {
                        _progressPhase = phase;
                        _progressValue = progress;
                        Repaint();
                    },
                    AppendLog,
                    _cts.Token);

                if (!res.Ok)
                    Debug.LogError("[PieVoiceLocalSetup] " + res.ErrorMessage);
            }
            finally
            {
                _isBusy = false;
                _cts?.Dispose();
                _cts = null;
                Repaint();
            }
        }

        private void AppendLog(string line)
        {
            _log.Append('[').Append(DateTime.Now.ToString("HH:mm:ss")).Append("] ").AppendLine(line);
            Repaint();
        }
    }
}
