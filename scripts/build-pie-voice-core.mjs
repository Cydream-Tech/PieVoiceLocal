#!/usr/bin/env node
/**
 * Installs prebuilt `pie_voice_core` native plugins from `voice-core-manifest.json`
 * (with strict SHA-256 verification) or builds from `native/pie-voice-core` when
 * `--from-source` is explicitly requested.
 *
 * Usage:
 *   node scripts/build-pie-voice-core.mjs [--platform host|macos|windows|linux|android]
 *                                         [--manifest <url-or-path>]
 *                                         [--from-source]
 *                                         [--android-abis arm64-v8a,armeabi-v7a,x86_64]
 *                                         [--prebuilt-url <url>] [--sha256 <hex>] [--force]
 */

import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const pkgRoot = path.resolve(__dirname, "..");
const repoRoot = path.resolve(pkgRoot, "..", "..");
const crateDir = path.join(repoRoot, "native", "pie-voice-core");
const manifestCargoPath = path.join(crateDir, "Cargo.toml");

export const DEFAULT_MANIFEST_URL =
	"https://github.com/Cydream-Tech/PieVoiceLocal/releases/download/v0.1.0/voice-core-manifest.json";

export function resolveDefaultManifestUrl() {
	const env = String(process.env.PIE_VOICE_MANIFEST_URL || "").trim();
	return env || DEFAULT_MANIFEST_URL;
}

export const ANDROID_ABI_TARGETS = {
	"arm64-v8a": {
		rustTarget: "aarch64-linux-android",
		unityCpu: "ARM64",
		libName: "libpie_voice_core.so",
	},
	"armeabi-v7a": {
		rustTarget: "armv7-linux-androideabi",
		unityCpu: "ARMv7",
		libName: "libpie_voice_core.so",
	},
	x86_64: {
		rustTarget: "x86_64-linux-android",
		unityCpu: "x86_64",
		libName: "libpie_voice_core.so",
	},
};

export const DESKTOP_PLATFORM_CONFIG = {
	macos: {
		pluginSubdir: "macOS",
		libName: "libpie_voice_core.dylib",
		legacyCaptureName: "libpie_voice_capture.dylib",
		unityPlatform: "macOS",
		defaultArch: "arm64",
	},
	windows: {
		pluginSubdir: "Windows",
		libName: "pie_voice_core.dll",
		legacyCaptureName: "pie_voice_capture.dll",
		unityPlatform: "Windows",
		defaultArch: "x64",
	},
	linux: {
		pluginSubdir: "Linux",
		libName: "libpie_voice_core.so",
		legacyCaptureName: "libpie_voice_capture.so",
		unityPlatform: "Linux",
		defaultArch: "x64",
	},
};

export function hostPlatformKey(nodePlatform = process.platform) {
	if (nodePlatform === "darwin") return "macos";
	if (nodePlatform === "win32") return "windows";
	return "linux";
}

export function hostArchKey(nodeArch = process.arch) {
	if (nodeArch === "arm64") return "arm64";
	if (nodeArch === "x64") return "x64";
	return nodeArch;
}

export function isValidSha256Hex(value) {
	return typeof value === "string" && /^[0-9a-f]{64}$/i.test(value.trim());
}

export function computeFileSha256(filePath) {
	const hash = crypto.createHash("sha256");
	const fd = fs.openSync(filePath, "r");
	const buf = Buffer.allocUnsafe(1024 * 1024);
	try {
		while (true) {
			const bytesRead = fs.readSync(fd, buf, 0, buf.length, null);
			if (bytesRead <= 0) break;
			hash.update(bytesRead === buf.length ? buf : buf.subarray(0, bytesRead));
		}
	} finally {
		fs.closeSync(fd);
	}
	return hash.digest("hex");
}

export function verifyFileSha256(filePath, expectedSha256, label = filePath) {
	if (!isValidSha256Hex(expectedSha256)) {
		throw new Error(`Missing or invalid 64-hex SHA-256 digest for ${label}`);
	}
	const actual = computeFileSha256(filePath);
	if (actual.toLowerCase() !== expectedSha256.trim().toLowerCase()) {
		throw new Error(`SHA-256 mismatch for ${label}: expected ${expectedSha256}, got ${actual}`);
	}
	return actual;
}

export function parseArgs(argv) {
	const opts = {
		platform: "host",
		arch: "",
		androidAbis: ["arm64-v8a", "armeabi-v7a", "x86_64"],
		manifest: "",
		prebuiltUrl: "",
		sha256: "",
		fromSource: false,
		force: false,
	};
	for (let i = 0; i < argv.length; i++) {
		const a = argv[i];
		if (a === "--platform" && argv[i + 1]) opts.platform = argv[++i].toLowerCase();
		else if (a === "--arch" && argv[i + 1]) opts.arch = argv[++i].toLowerCase();
		else if (a === "--manifest" && argv[i + 1]) opts.manifest = argv[++i].trim();
		else if (a === "--android-abis" && argv[i + 1]) {
			opts.androidAbis = argv[++i]
				.split(",")
				.map((s) => s.trim())
				.filter(Boolean);
		} else if (a === "--prebuilt-url" && argv[i + 1]) opts.prebuiltUrl = argv[++i].trim();
		else if (a === "--sha256" && argv[i + 1]) opts.sha256 = argv[++i].trim().toLowerCase();
		else if (a === "--from-source") opts.fromSource = true;
		else if (a === "--force") opts.force = true;
		else if (a === "--help" || a === "-h") {
			console.log(
				"Usage: node scripts/build-pie-voice-core.mjs [--platform host|macos|windows|linux|android] [--arch arm64|x64] [--manifest <url-or-path>] [--from-source] [--android-abis arm64-v8a,armeabi-v7a,x86_64] [--prebuilt-url <url>] [--sha256 <hex>] [--force]",
			);
			process.exit(0);
		}
	}
	return opts;
}

export function deterministicGuid(seed) {
	let h1 = 0x811c9dc5;
	let h2 = 0x9e3779b9;
	let h3 = 0x85ebca6b;
	let h4 = 0xc2b2ae35;
	for (let i = 0; i < seed.length; i++) {
		const c = seed.charCodeAt(i);
		h1 = Math.imul(h1 ^ c, 0x01000193) >>> 0;
		h2 = Math.imul(h2 ^ (c + i), 0x85ebca6b) >>> 0;
		h3 = Math.imul(h3 ^ (c * 31), 0xc2b2ae35) >>> 0;
		h4 = Math.imul(h4 ^ (c * 17 + i), 0x27d4eb2f) >>> 0;
	}
	return [h1, h2, h3, h4].map((v) => v.toString(16).padStart(8, "0")).join("");
}

export function renderUnityPluginMeta(guidSeed, platform, androidCpu = "ARM64") {
	const guid = deterministicGuid(guidSeed);
	const isMac = platform === "macOS";
	const isWin = platform === "Windows";
	const isLinux = platform === "Linux";
	const isAndroid = platform === "Android";
	const isEditor = isMac || isWin || isLinux;
	return `fileFormatVersion: 2
guid: ${guid}
PluginImporter:
  externalObjects: {}
  serializedVersion: 2
  iconMap: {}
  executionOrder: {}
  defineConstraints: []
  isPreloaded: 0
  isOverridable: 0
  isExplicitlyReferenced: 0
  validateReferences: 1
  platformData:
  - first:
      Any: 
    second:
      enabled: 0
      settings: {}
  - first:
      Editor: Editor
    second:
      enabled: ${isEditor ? 1 : 0}
      settings:
        CPU: AnyCPU
        DefaultValueInitialized: true
        OS: ${isMac ? "OSX" : isWin ? "Windows" : "Linux"}
  - first:
      Standalone: OSXUniversal
    second:
      enabled: ${isMac ? 1 : 0}
      settings:
        CPU: AnyCPU
  - first:
      Standalone: Win64
    second:
      enabled: ${isWin ? 1 : 0}
      settings:
        CPU: x86_64
  - first:
      Standalone: Linux64
    second:
      enabled: ${isLinux ? 1 : 0}
      settings:
        CPU: x86_64
  - first:
      Android: Android
    second:
      enabled: ${isAndroid ? 1 : 0}
      settings:
        CPU: ${androidCpu}
  userData: 
  assetBundleName: 
  assetBundleVariant: 
`;
}

function writeUnityPluginMeta(filePath, guidSeed, platform, androidCpu) {
	fs.writeFileSync(`${filePath}.meta`, renderUnityPluginMeta(guidSeed, platform, androidCpu), "utf8");
}

function runCommand(cmd, args, label) {
	const res = spawnSync(cmd, args, { stdio: "inherit", shell: false });
	if (res.error) throw new Error(`${label} failed to spawn ${cmd}: ${res.error.message}`);
	if (res.status !== 0) throw new Error(`${label} failed with exit code ${res.status}`);
}

function isHttpUrl(value) {
	return /^https?:\/\//i.test(value);
}

function resolveLocalFileSource(source) {
	if (source.startsWith("file://")) {
		return fileURLToPath(source);
	}
	return path.resolve(source);
}

export function loadVoiceCoreManifest(manifestSource = resolveDefaultManifestUrl()) {
	const source = String(manifestSource || "").trim() || resolveDefaultManifestUrl();
	let rawText = "";
	if (isHttpUrl(source)) {
		const res = spawnSync("curl", ["-fsSL", "--retry", "3", "--retry-delay", "2", source], {
			encoding: "utf8",
			shell: false,
		});
		if (res.error) throw new Error(`Failed to spawn curl for manifest ${source}: ${res.error.message}`);
		if (res.status !== 0) {
			throw new Error(`Failed to fetch voice-core-manifest.json from ${source}: ${(res.stderr || "").trim()}`);
		}
		rawText = res.stdout;
	} else {
		const localPath = resolveLocalFileSource(source);
		rawText = fs.readFileSync(localPath, "utf8");
	}
	const manifest = JSON.parse(rawText);
	if (!manifest || manifest.schemaVersion !== 1 || manifest.abiVersion !== 1 || !Array.isArray(manifest.cores)) {
		throw new Error(`Invalid voice-core-manifest.json from ${source} (expected schemaVersion=1, abiVersion=1).`);
	}
	return manifest;
}

export function findCoreArtifact(manifest, targetPlatform, targetArch = "") {
	const cfg = DESKTOP_PLATFORM_CONFIG[targetPlatform];
	const wantedArch = targetArch || (targetPlatform === hostPlatformKey() ? hostArchKey() : cfg?.defaultArch || "");
	const match = manifest.cores.find(
		(entry) =>
			entry &&
			String(entry.os).toLowerCase() === targetPlatform &&
			(String(entry.arch).toLowerCase() === wantedArch || String(entry.arch).toLowerCase() === "universal2"),
	);
	if (!match) {
		throw new Error(
			`No prebuilt pie_voice_core artifact found in manifest for ${targetPlatform}-${wantedArch}. ` +
				`Pass --from-source to build locally with Rust.`,
		);
	}
	return match;
}

export function downloadVerifiedFile(sourceUrl, dstPath, expectedSha256, label = path.basename(dstPath)) {
	fs.mkdirSync(path.dirname(dstPath), { recursive: true });
	const tmpPath = `${dstPath}.part-${process.pid}-${Date.now()}`;
	try {
		if (isHttpUrl(sourceUrl)) {
			console.log(`[pie-voice-core] Downloading ${label} from ${sourceUrl}`);
			runCommand(
				"curl",
				["-fL", "--retry", "3", "--retry-delay", "2", "-o", tmpPath, sourceUrl],
				`download ${label}`,
			);
		} else {
			const localPath = resolveLocalFileSource(sourceUrl);
			fs.copyFileSync(localPath, tmpPath);
		}

		if (expectedSha256) {
			verifyFileSha256(tmpPath, expectedSha256, label);
		}
		fs.renameSync(tmpPath, dstPath);
	} catch (err) {
		fs.rmSync(tmpPath, { force: true });
		throw err;
	}
}

function ensureMacOsPluginIdAndRpath(dylibPath) {
	if (process.platform !== "darwin" || !fs.existsSync(dylibPath)) return;
	const otool = spawnSync("otool", ["-l", dylibPath], { encoding: "utf8" });
	const hasLoaderPath = String(otool.stdout || "").includes("@loader_path");
	const hasCorrectId = String(otool.stdout || "").includes("@rpath/libpie_voice_core.dylib");
	let changed = false;
	if (!hasCorrectId) {
		spawnSync("install_name_tool", ["-id", "@rpath/libpie_voice_core.dylib", dylibPath], { stdio: "ignore" });
		changed = true;
	}
	if (!hasLoaderPath) {
		spawnSync("install_name_tool", ["-add_rpath", "@loader_path", dylibPath], { stdio: "ignore" });
		changed = true;
	}
	if (changed) {
		spawnSync("codesign", ["--force", "--sign", "-", dylibPath], { stdio: "ignore" });
	}
}

function removeLegacyCapturePlugin(outDir, legacyName) {
	for (const candidate of [path.join(outDir, legacyName), path.join(outDir, `${legacyName}.meta`)]) {
		if (fs.existsSync(candidate)) {
			fs.rmSync(candidate, { force: true });
			console.log(`[pie-voice-core] Removed legacy capture artifact: ${path.basename(candidate)}`);
		}
	}
}

export function buildDesktopPlugin(
	targetPlatform,
	{ prebuiltUrl = "", sha256 = "", manifest = "", arch = "", fromSource = false, force = false } = {},
) {
	const cfg = DESKTOP_PLATFORM_CONFIG[targetPlatform];
	if (!cfg) {
		throw new Error(`Unsupported desktop platform: ${targetPlatform} (expected macos, windows, or linux)`);
	}
	const outDir = path.join(pkgRoot, "Runtime", "Plugins", cfg.pluginSubdir);
	fs.mkdirSync(outDir, { recursive: true });
	const outLib = path.join(outDir, cfg.libName);

	removeLegacyCapturePlugin(outDir, cfg.legacyCaptureName);

	if (fromSource) {
		const hostKey = hostPlatformKey();
		if (targetPlatform !== hostKey) {
			throw new Error(`Cannot --from-source cargo-build ${targetPlatform} plugin on ${hostKey} host.`);
		}
		if (!fs.existsSync(manifestCargoPath)) {
			throw new Error(`Missing native/pie-voice-core Cargo.toml at ${manifestCargoPath}`);
		}
		const cargoCheck = spawnSync("cargo", ["--version"], { stdio: "ignore" });
		if (cargoCheck.status !== 0) {
			throw new Error("Rust toolchain (`cargo`) not found on PATH; install Rust or omit --from-source to use prebuilt binaries.");
		}
		console.log(`[pie-voice-core] Building release cdylib from source for ${targetPlatform}...`);
		runCommand(
			"cargo",
			["build", "--manifest-path", manifestCargoPath, "--release"],
			`cargo build pie-voice-core (${targetPlatform})`,
		);
		const builtLib = path.join(crateDir, "target", "release", cfg.libName);
		if (!fs.existsSync(builtLib)) {
			throw new Error(`Expected release library not found at ${builtLib}`);
		}
		fs.copyFileSync(builtLib, outLib);
	} else if (prebuiltUrl) {
		const alreadyMatches =
			!force &&
			fs.existsSync(outLib) &&
			(!sha256 || computeFileSha256(outLib).toLowerCase() === sha256.toLowerCase());
		if (!alreadyMatches) {
			downloadVerifiedFile(prebuiltUrl, outLib, sha256, cfg.libName);
		}
	} else {
		const loadedManifest = loadVoiceCoreManifest(manifest || resolveDefaultManifestUrl());
		const artifact = findCoreArtifact(loadedManifest, targetPlatform, arch);
		if (!isValidSha256Hex(artifact.sha256)) {
			throw new Error(`Manifest artifact ${artifact.id} is missing a valid SHA-256 checksum.`);
		}
		const alreadyMatches =
			!force &&
			fs.existsSync(outLib) &&
			computeFileSha256(outLib).toLowerCase() === artifact.sha256.toLowerCase();
		if (alreadyMatches) {
			console.log(`[pie-voice-core] Verified existing ${outLib} (SHA-256 OK).`);
		} else {
			downloadVerifiedFile(artifact.url, outLib, artifact.sha256, artifact.assetName || cfg.libName);
		}
	}

	if (targetPlatform === "macos") {
		ensureMacOsPluginIdAndRpath(outLib);
	}
	writeUnityPluginMeta(outLib, `pie-voice-local:${targetPlatform}:${cfg.libName}`, cfg.unityPlatform);
	console.log(`[pie-voice-core] Installed ${outLib}`);
	return outLib;
}

export function buildAndroidPlugins({ androidAbis = ["arm64-v8a"], force = false } = {}) {
	if (!fs.existsSync(manifestCargoPath)) {
		throw new Error(`Missing native/pie-voice-core Cargo.toml at ${manifestCargoPath}`);
	}
	const outputs = [];
	for (const abi of androidAbis) {
		const spec = ANDROID_ABI_TARGETS[abi];
		if (!spec) {
			throw new Error(`Unsupported Android ABI: ${abi} (supported: ${Object.keys(ANDROID_ABI_TARGETS).join(", ")})`);
		}
		const outDir = path.join(pkgRoot, "Runtime", "Plugins", "Android", "libs", abi);
		fs.mkdirSync(outDir, { recursive: true });
		const outLib = path.join(outDir, spec.libName);
		removeLegacyCapturePlugin(outDir, "libpie_voice_capture.so");

		if (force || !fs.existsSync(outLib)) {
			console.log(`[pie-voice-core] Building Android ${abi} (${spec.rustTarget})...`);
			runCommand(
				"cargo",
				["build", "--manifest-path", manifestCargoPath, "--release", "--target", spec.rustTarget],
				`cargo build pie-voice-core (${abi})`,
			);
			const builtLib = path.join(crateDir, "target", spec.rustTarget, "release", spec.libName);
			if (!fs.existsSync(builtLib)) {
				throw new Error(`Expected Android release library not found at ${builtLib}`);
			}
			fs.copyFileSync(builtLib, outLib);
		}
		writeUnityPluginMeta(outLib, `pie-voice-local:android:${abi}:${spec.libName}`, "Android", spec.unityCpu);
		outputs.push(outLib);
	}
	return outputs;
}

export function buildPieVoiceCorePlugin(options = {}) {
	const platform = options.platform && options.platform !== "host" ? options.platform : hostPlatformKey();
	if (platform === "android") {
		return buildAndroidPlugins({
			androidAbis: options.androidAbis || ["arm64-v8a", "armeabi-v7a", "x86_64"],
			force: Boolean(options.force),
		});
	}
	return buildDesktopPlugin(platform, {
		prebuiltUrl: options.prebuiltUrl || "",
		sha256: options.sha256 || "",
		manifest: options.manifest || "",
		arch: options.arch || "",
		fromSource: Boolean(options.fromSource),
		force: Boolean(options.force),
	});
}

const isMain = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (isMain) {
	const opts = parseArgs(process.argv.slice(2));
	buildPieVoiceCorePlugin(opts);
}
