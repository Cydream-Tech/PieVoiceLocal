#!/usr/bin/env node
/**
 * Downloads SHA-256 verified prebuilt `pie_voice_core`, `sherpa-onnx` shared
 * libraries, and default ASR/VAD/TTS models from `voice-core-manifest.json`
 * (zero Rust toolchain or Pie monorepo source required).
 *
 * Usage:
 *   node scripts/install-sherpa-onnx.mjs [--manifest <url-or-path>]
 *                                        [--platform macos|windows|linux|all]
 *                                        [--from-source] [--force]
 *                                        [--model zh-en-fast|zh-en-mobile|zh-tiny]
 *                                        [--offline-model sense-voice|paraformer-zh]
 *                                        [--tts-model melo-zh-en|vits-zh-ll|kokoro-multi]
 *                                        [--skip-native] [--skip-core]
 *                                        [--skip-model] [--skip-offline-model]
 *                                        [--skip-vad] [--skip-tts]
 */

import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import {
	buildPieVoiceCorePlugin,
	computeFileSha256,
	downloadVerifiedFile,
	isValidSha256Hex,
	loadVoiceCoreManifest,
	renderUnityPluginMeta,
	resolveDefaultManifestUrl,
	verifyFileSha256,
} from "./build-pie-voice-core.mjs";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pkgRoot = path.resolve(__dirname, "..");

const MODEL_PRESETS = {
	"zh-en-fast": {
		dirName: "sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05",
		archive: "sherpa-onnx-x-asr-160ms-streaming-zipformer-transducer-zh-en-punct-int8-2026-06-05.tar.bz2",
		description: "160ms streaming bilingual zh+en Zipformer Transducer INT8 with punctuation (~128MB)",
	},
	"zh-en-mobile": {
		dirName: "sherpa-onnx-streaming-zipformer-bilingual-zh-en-2023-02-20-mobile",
		archive: "sherpa-onnx-streaming-zipformer-bilingual-zh-en-2023-02-20-mobile.tar.bz2",
		description: "Streaming bilingual zh+en Zipformer mobile (~330MB)",
	},
	"zh-tiny": {
		dirName: "sherpa-onnx-streaming-zipformer-multi-zh-hans-int8-2023-12-13",
		archive: "sherpa-onnx-streaming-zipformer-multi-zh-hans-int8-2023-12-13.tar.bz2",
		description: "Compact streaming Chinese Zipformer INT8 (~59MB)",
	},
};

const OFFLINE_MODEL_PRESETS = {
	"sense-voice": {
		dirName: "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17",
		archive: "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17.tar.bz2",
		description: "Offline bidirectional multilingual SenseVoice-small INT8 (~155MB, ~50ms CPU)",
	},
	"paraformer-zh": {
		dirName: "sherpa-onnx-paraformer-zh-2024-03-09",
		archive: "sherpa-onnx-paraformer-zh-2024-03-09.tar.bz2",
		description: "Offline bidirectional Chinese Paraformer (~1GB, ~100ms)",
	},
};

const TTS_MODEL_PRESETS = {
	"melo-zh-en": {
		dirName: "vits-melo-tts-zh_en",
		archive: "vits-melo-tts-zh_en.tar.bz2",
		description: "Chinese+English neural VITS TTS, 44.1kHz (~159MB, fast CPU synthesis)",
	},
	"vits-zh-ll": {
		dirName: "sherpa-onnx-vits-zh-ll",
		archive: "sherpa-onnx-vits-zh-ll.tar.bz2",
		description: "5-speaker Chinese neural VITS TTS, 16kHz (~115MB)",
	},
	"kokoro-multi": {
		dirName: "kokoro-int8-multi-lang-v1_1",
		archive: "kokoro-int8-multi-lang-v1_1.tar.bz2",
		description: "103-speaker multilingual zh+en Kokoro INT8 TTS (~147MB)",
	},
};

function resolvePieHomeDir() {
	const raw = String(process.env.PIE_CODING_AGENT_DIR || "").trim();
	if (!raw) return path.join(os.homedir(), ".pie");
	if (raw === "~") return os.homedir();
	if (raw.startsWith("~/") || raw.startsWith("~\\")) return path.join(os.homedir(), raw.slice(2));
	return path.resolve(raw);
}

function parseArgs(argv) {
	const pieHome = resolvePieHomeDir();
	const opts = {
		manifest: resolveDefaultManifestUrl(),
		model: "zh-en-fast",
		offlineModel: "sense-voice",
		ttsModel: "melo-zh-en",
		platform: process.platform === "darwin" ? "macos" : process.platform === "win32" ? "windows" : "linux",
		fromSource: false,
		force: false,
		skipModel: false,
		skipOfflineModel: false,
		skipTts: false,
		skipVad: false,
		skipNative: false,
		skipCapture: false,
		modelDir: path.join(pieHome, "models", "asr"),
		ttsDir: path.join(pieHome, "models", "tts"),
		vadDir: path.join(pieHome, "models", "vad"),
	};
	for (let i = 0; i < argv.length; i++) {
		const a = argv[i];
		if (a === "--manifest" && argv[i + 1]) opts.manifest = argv[++i].trim();
		else if (a === "--model" && argv[i + 1]) opts.model = argv[++i];
		else if (a === "--offline-model" && argv[i + 1]) opts.offlineModel = argv[++i];
		else if (a === "--tts-model" && argv[i + 1]) opts.ttsModel = argv[++i];
		else if (a === "--platform" && argv[i + 1]) opts.platform = argv[++i].toLowerCase();
		else if (a === "--model-dir" && argv[i + 1]) opts.modelDir = path.resolve(argv[++i]);
		else if (a === "--tts-dir" && argv[i + 1]) opts.ttsDir = path.resolve(argv[++i]);
		else if (a === "--vad-dir" && argv[i + 1]) opts.vadDir = path.resolve(argv[++i]);
		else if (a === "--from-source") opts.fromSource = true;
		else if (a === "--force") opts.force = true;
		else if (a === "--skip-model") opts.skipModel = true;
		else if (a === "--skip-offline-model") opts.skipOfflineModel = true;
		else if (a === "--skip-tts") opts.skipTts = true;
		else if (a === "--skip-vad") opts.skipVad = true;
		else if (a === "--skip-native") opts.skipNative = true;
		else if (a === "--skip-capture" || a === "--skip-core") opts.skipCapture = true;
		else if (a === "--help" || a === "-h") {
			console.log(
				"Usage: node scripts/install-sherpa-onnx.mjs [--manifest <url-or-path>] [--platform macos|windows|linux|all] [--from-source] [--force] [--model zh-en-fast|zh-en-mobile|zh-tiny] [--offline-model sense-voice|paraformer-zh] [--tts-model melo-zh-en|vits-zh-ll|kokoro-multi] [--skip-native] [--skip-core] [--skip-model] [--skip-offline-model] [--skip-tts] [--skip-vad]",
			);
			process.exit(0);
		}
	}
	return opts;
}

function runTarSafe(archivePath, destDir, label) {
	const tarCmd = process.platform === "win32" ? "tar.exe" : "tar";
	const listRes = spawnSync(tarCmd, ["-tjf", archivePath], { encoding: "utf8", shell: false });
	if (listRes.status !== 0) {
		throw new Error(`${label} failed to list archive entries: ${(listRes.stderr || "").trim()}`);
	}
	for (const rawLine of String(listRes.stdout || "").split(/\r?\n/)) {
		const entry = rawLine.trim().replace(/\\/g, "/");
		if (!entry) continue;
		if (entry.startsWith("/") || entry.startsWith("../") || entry.includes("/../") || entry === "..") {
			throw new Error(`Refusing to extract unsafe tar entry: ${entry}`);
		}
	}
	fs.mkdirSync(destDir, { recursive: true });
	const extractRes = spawnSync(tarCmd, ["-xjf", archivePath, "-C", destDir], { stdio: "inherit", shell: false });
	if (extractRes.status !== 0) {
		throw new Error(`${label} failed with exit code ${extractRes.status}`);
	}
}

function writePluginMeta(filePath, guidSeed, unityPlatform) {
	fs.writeFileSync(`${filePath}.meta`, renderUnityPluginMeta(guidSeed, unityPlatform), "utf8");
}

function ensureCachedArchive(cacheDir, fileName, url, expectedSha256, force) {
	fs.mkdirSync(cacheDir, { recursive: true });
	const archivePath = path.join(cacheDir, fileName);
	if (!force && fs.existsSync(archivePath)) {
		if (!expectedSha256) return archivePath;
		if (computeFileSha256(archivePath).toLowerCase() === expectedSha256.toLowerCase()) {
			return archivePath;
		}
		console.log(`[sherpa-onnx] Cached ${fileName} checksum mismatch; re-downloading.`);
		fs.rmSync(archivePath, { force: true });
	}
	downloadVerifiedFile(url, archivePath, expectedSha256, fileName);
	return archivePath;
}

function installNativeForTarget(manifest, target, force) {
	const runtime = (manifest.sherpaRuntimes || []).find(
		(entry) => entry && String(entry.os).toLowerCase() === target,
	);
	if (!runtime) {
		throw new Error(`No sherpa-onnx runtime entry in manifest for platform '${target}'.`);
	}
	if (!isValidSha256Hex(runtime.sha256)) {
		throw new Error(`Manifest entry ${runtime.id} is missing a valid SHA-256 checksum.`);
	}

	const cacheDir = path.join(pkgRoot, ".cache");
	const archiveName = `${runtime.id}.tar.bz2`;
	const archivePath = ensureCachedArchive(cacheDir, archiveName, runtime.url, runtime.sha256, force);
	const extractDir = path.join(cacheDir, `extract-${runtime.id}`);
	fs.rmSync(extractDir, { recursive: true, force: true });
	runTarSafe(archivePath, extractDir, `extract ${runtime.id}`);

	const rootDir = runtime.archiveRootDir ? path.join(extractDir, runtime.archiveRootDir) : extractDir;
	const outDir = path.join(pkgRoot, "Runtime", "Plugins", runtime.unityPluginDir);
	fs.mkdirSync(outDir, { recursive: true });

	const unityPlatform = runtime.unityPluginDir;
	const searchDirs = target === "windows" ? ["lib", "bin"] : ["lib"];
	let copied = 0;

	for (const sub of searchDirs) {
		const srcDir = path.join(rootDir, sub);
		if (!fs.existsSync(srcDir)) continue;
		for (const entry of fs.readdirSync(srcDir).sort()) {
			const lower = entry.toLowerCase();
			if (lower.includes("cxx-api")) continue;
			const match =
				target === "macos"
					? lower.endsWith(".dylib")
					: target === "windows"
						? lower.endsWith(".dll")
						: lower.includes(".so");
			if (!match) continue;

			const realFile = fs.realpathSync(path.join(srcDir, entry));
			const dstFile = path.join(outDir, entry);
			fs.copyFileSync(realFile, dstFile);
			if (target === "macos" && process.platform === "darwin") {
				spawnSync("chmod", ["+x", dstFile], { stdio: "ignore" });
			}
			writePluginMeta(dstFile, `pie-voice-local:${target}:${entry}`, unityPlatform);
			copied++;
		}
	}

	if (copied === 0) {
		throw new Error(`No ${target} native libraries found inside ${rootDir}`);
	}
	console.log(`[sherpa-onnx] Installed ${copied} ${target} library file(s) into ${outDir} (SHA-256 verified)`);
}

function findManifestModel(manifest, id) {
	return (manifest.models || []).find((m) => m && String(m.id).toLowerCase() === String(id).toLowerCase()) || null;
}

function installArchiveModel(manifest, presetMap, presetName, label, modelRootDir, force) {
	const manifestModel = findManifestModel(manifest, presetName);
	const preset = presetMap[presetName];
	if (!manifestModel && !preset) {
		throw new Error(`Unknown ${label} preset "${presetName}". Available: ${Object.keys(presetMap).join(", ")}`);
	}

	const dirName = manifestModel?.dirName || preset.dirName;
	const checkFile = manifestModel?.checkFile || "tokens.txt";
	const targetDir = path.join(modelRootDir, dirName);
	if (!force && fs.existsSync(path.join(targetDir, checkFile))) {
		console.log(`[sherpa-onnx] ${label} already installed: ${targetDir}`);
		return targetDir;
	}

	const cacheDir = path.join(pkgRoot, ".cache");
	const archiveName = `${presetName}.tar.bz2`;
	const url =
		manifestModel?.url ||
		`https://github.com/k2-fsa/sherpa-onnx/releases/download/${presetMap === TTS_MODEL_PRESETS ? "tts-models" : "asr-models"}/${preset.archive}`;
	const sha256 = manifestModel?.sha256 || "";

	const archivePath = ensureCachedArchive(cacheDir, archiveName, url, sha256, force);
	const stagingExtract = path.join(cacheDir, `extract-model-${presetName}-${Date.now()}`);
	fs.rmSync(stagingExtract, { recursive: true, force: true });
	try {
		runTarSafe(archivePath, stagingExtract, `extract ${presetName}`);
		const extractedDir = path.join(stagingExtract, dirName);
		if (!fs.existsSync(path.join(extractedDir, checkFile))) {
			throw new Error(`Extracted model directory missing ${checkFile}: ${extractedDir}`);
		}
		fs.mkdirSync(modelRootDir, { recursive: true });
		if (fs.existsSync(targetDir)) {
			fs.rmSync(targetDir, { recursive: true, force: true });
		}
		fs.renameSync(extractedDir, targetDir);
	} finally {
		fs.rmSync(stagingExtract, { recursive: true, force: true });
	}
	console.log(`[sherpa-onnx] ${label} ready: ${targetDir}`);
	return targetDir;
}

function installVad(manifest, vadRootDir, force) {
	fs.mkdirSync(vadRootDir, { recursive: true });
	const manifestModel = findManifestModel(manifest, "silero-vad");
	const fileName = manifestModel?.fileName || "silero_vad.onnx";
	const dst = path.join(vadRootDir, fileName);
	const expectedSha = manifestModel?.sha256 || "";
	if (!force && fs.existsSync(dst)) {
		if (!expectedSha || computeFileSha256(dst).toLowerCase() === expectedSha.toLowerCase()) {
			console.log(`[sherpa-onnx] Silero VAD already installed: ${dst}`);
			return dst;
		}
	}
	const url = manifestModel?.url || "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx";
	downloadVerifiedFile(url, dst, expectedSha, fileName);
	if (expectedSha) verifyFileSha256(dst, expectedSha, fileName);
	console.log(`[sherpa-onnx] Silero VAD ready: ${dst}`);
	return dst;
}

const opts = parseArgs(process.argv.slice(2));
const manifest = loadVoiceCoreManifest(opts.manifest);
console.log(
	`[sherpa-onnx] Loaded manifest v${manifest.version} (tag=${manifest.releaseTag}, sherpa-onnx=${manifest.sherpaOnnxVersion})`,
);

const targets = opts.platform === "all" ? ["macos", "windows", "linux"] : [opts.platform];
if (!opts.skipNative) {
	for (const target of targets) {
		installNativeForTarget(manifest, target, opts.force);
	}
}
if (!opts.skipNative && !opts.skipCapture) {
	const coreTargets = opts.fromSource ? [targets[0]] : targets;
	for (const target of coreTargets) {
		buildPieVoiceCorePlugin({
			platform: target,
			manifest: opts.manifest,
			fromSource: opts.fromSource,
			force: opts.force,
		});
	}
}
if (!opts.skipModel) {
	installArchiveModel(manifest, MODEL_PRESETS, opts.model, "Streaming ASR model", opts.modelDir, opts.force);
}
if (!opts.skipOfflineModel) {
	installArchiveModel(manifest, OFFLINE_MODEL_PRESETS, opts.offlineModel, "Offline PTT ASR model", opts.modelDir, opts.force);
}
if (!opts.skipVad) {
	installVad(manifest, opts.vadDir, opts.force);
}
if (!opts.skipTts) {
	installArchiveModel(manifest, TTS_MODEL_PRESETS, opts.ttsModel, "TTS model", opts.ttsDir, opts.force);
}
console.log("[sherpa-onnx] Done.");
