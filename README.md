# Pie Voice Local (`com.pie.voice.local`)

Standalone Unity UPM package providing **local offline & streaming ASR**, **Silero VAD continuous endpointing**, **offline neural TTS**, and **OS-native miniaudio microphone capture** for [`com.pie.agent`](https://github.com/Cydream-Tech/PieUnity) (`PieVoice`).

All native voice inference and capture run through a single prebuilt C ABI v1 native library (`pie_voice_core` + `sherpa-onnx`). Zero Rust toolchain, zero local build steps, and zero native dependencies in `com.pie.agent`.

## Installation (Zero-CLI)

### 1. Add the UPM Packages

Open **Window → Package Manager → + → Add package from git URL...** and install:

1. `com.pie.agent` (if not already installed):
   ```text
   https://github.com/Cydream-Tech/PieUnity.git
   ```
2. `com.pie.voice.local`:
   ```text
   https://github.com/Cydream-Tech/PieVoiceLocal.git#v0.1.0
   ```

Or add both directly to your Unity project's `Packages/manifest.json`:

```json
{
  "dependencies": {
    "com.pie.agent": "https://github.com/Cydream-Tech/PieUnity.git",
    "com.pie.voice.local": "https://github.com/Cydream-Tech/PieVoiceLocal.git#v0.1.0"
  }
}
```

### 2. Install Prebuilt Native Runtime & Models in Unity Editor

In the Unity Editor menu bar, open:

**Pie → Voice → Setup Local Runtime & Models...**

Click **Install / Verify Selected**. The setup window:

1. Fetches `voice-core-manifest.json` from the official [GitHub Release](https://github.com/Cydream-Tech/PieVoiceLocal/releases/tag/v0.1.0) (overrideable via `PIE_VOICE_MANIFEST_URL`).
2. Downloads prebuilt `pie_voice_core` and `sherpa-onnx` shared libraries for your host OS, verifies every **SHA-256** checksum before installation, and imports them into `Assets/Plugins/PieVoiceLocal/<Platform>/` with proper `PluginImporter` settings.
3. Downloads the selected ASR / VAD / TTS models (default: `sense-voice`, `zh-en-fast`, `silero-vad`, `melo-zh-en`) into `~/.pie/models/` (shared with Pie CLI) or optionally `Assets/StreamingAssets/Pie/models/` for shipping/mobile builds.
4. Calls `PieVoiceLocalBootstrap.Reload()` so local providers become immediately ready without restarting Unity.

### Batchmode / CI Installation

```bash
Unity -batchmode -nographics -projectPath <YourUnityProject> \
  -executeMethod Pie.Voice.Local.Editor.PieVoiceLocalInstaller.InstallDefaultsBatch
```

Optional environment variables for batchmode:
- `PIE_VOICE_MANIFEST_URL` — custom manifest URL or local file path
- `PIE_VOICE_INSTALL_MODELS` — `default`, `none`, or comma-separated IDs (e.g. `sense-voice,melo-zh-en`)
- `PIE_VOICE_MODEL_TARGET` — `streaming-assets` to place models in `Assets/StreamingAssets/Pie/models`

## Registered Local Voice SPIs

`PieVoiceLocalBootstrap` automatically registers three local providers into `PieVoice` (and tears them down cleanly on domain reload, Play Mode exit, and application quit):

- **`SherpaOnnxLocalTranscriber`** (`IPieVoiceTranscriber`) — Offline bidirectional ASR (`SenseVoice` / `Paraformer`), 160ms streaming partials (`Zipformer`), hotword boosting, and hands-free Continuous Silero VAD endpointing.
- **`SherpaOnnxLocalSynthesizer`** (`IPieVoiceSynthesizer`) — Dedicated worker-thread offline neural TTS (`MeloTTS` VITS / Kokoro / Matcha).
- **`MiniaudioVoiceCapture`** (`IPieVoiceAudioCapture`) — Native CoreAudio / WASAPI / ALSA / PulseAudio / AAudio microphone capture backed by a lock-free ring buffer.

## Platform Support

| Platform | Prebuilt Runtime in Release `v0.1.0` | Notes |
| --- | --- | --- |
| macOS Apple Silicon (`arm64`) | `libpie_voice_core.dylib` + `sherpa-onnx` universal2 | Ready out of the box via Editor Setup |
| Windows x64 | `pie_voice_core.dll` + `sherpa-onnx` win-x64 | Ready out of the box via Editor Setup |
| Linux x64 | `libpie_voice_core.so` + `sherpa-onnx` linux-x64 | Ready out of the box via Editor Setup |
| iOS (`arm64` device + simulator) | `PieVoiceCore.xcframework` + `SherpaOnnxC.xcframework` + `onnxruntime.xcframework` | Toggle **iOS Static XCFrameworks** in Setup Window (`[DllImport("__Internal")]`) |
| macOS Intel (`x86_64`) / Android | Build from source (`--from-source`) | Requires Pie monorepo Rust crate (`native/pie-voice-core`) |

## Optional Node CLI Scripts

If you cloned this package locally and prefer command-line installation:

```bash
npm run install:runtime
```

Pass `--manifest <url-or-path>` to point at a private mirror, or `--from-source` (inside the Pie monorepo with Rust installed) to compile `pie_voice_core` locally.

## License

Apache-2.0 — see [LICENSE](./LICENSE).
