// Background module Web Worker running Kokoro-82M Neural TTS 100% locally in the browser
// (Apache 2.0, zero server load). Uses WebGPU when available and falls back to WASM q8 (~86 MB cached once).

const MODEL_ID = "onnx-community/Kokoro-82M-v1.0-ONNX";
const DEFAULT_SAMPLE_RATE = 24000;
const KOKORO_ESM_URL = "https://cdn.jsdelivr.net/npm/kokoro-js@1.2.1/+esm";

let tts = null;
let initPromise = null;
let activeDevice = "wasm";

async function detectWebGpu() {
    try {
        if (typeof navigator === "undefined" || !navigator.gpu) return false;
        const adapter = await navigator.gpu.requestAdapter();
        return Boolean(adapter);
    } catch {
        return false;
    }
}

async function ensureModelLoaded() {
    if (tts) return tts;
    if (initPromise) return initPromise;

    initPromise = (async () => {
        self.postMessage({ type: "status", state: "loading", percent: 0, device: "checking" });

        const mod = await import(KOKORO_ESM_URL);
        const KokoroTTS = mod.KokoroTTS || mod.default?.KokoroTTS;
        if (!KokoroTTS) {
            throw new Error("KokoroTTS export not found in kokoro-js bundle.");
        }

        const hasWebGpu = await detectWebGpu();
        const attempts = hasWebGpu
            ? [{ device: "webgpu", dtype: "fp32" }, { device: "wasm", dtype: "q8" }]
            : [{ device: "wasm", dtype: "q8" }];

        let lastError = null;
        for (const cfg of attempts) {
            try {
                activeDevice = cfg.device;
                self.postMessage({ type: "status", state: "loading", percent: 0, loadedMb: 0, totalMb: 0, device: cfg.device });

                let lastPostTime = 0;
                const loaded = await KokoroTTS.from_pretrained(MODEL_ID, {
                    dtype: cfg.dtype,
                    device: cfg.device,
                    progress_callback: (info) => {
                        if (!info) return;
                        const now = Date.now();
                        const hasBytes = typeof info.loaded === "number" && typeof info.total === "number" && info.total > 0;
                        const pct = typeof info.progress === "number" && Number.isFinite(info.progress)
                            ? Math.max(0, Math.min(100, Math.round(info.progress)))
                            : (hasBytes ? Math.max(0, Math.min(100, Math.round((info.loaded / info.total) * 100))) : null);

                        if (pct === null) return;
                        if (pct < 100 && now - lastPostTime < 150) return;
                        lastPostTime = now;

                        const loadedMb = hasBytes ? Math.round((info.loaded / (1024 * 1024)) * 10) / 10 : 0;
                        const totalMb = hasBytes ? Math.round((info.total / (1024 * 1024)) * 10) / 10 : 0;
                        self.postMessage({
                            type: "status",
                            state: "loading",
                            percent: pct,
                            loadedMb,
                            totalMb,
                            device: cfg.device
                        });
                    }
                });

                tts = loaded;
                self.postMessage({ type: "status", state: "ready", percent: 100, loadedMb: 0, totalMb: 0, device: cfg.device });
                return tts;
            } catch (err) {
                lastError = err;
            }
        }

        throw lastError || new Error("Failed to initialize Kokoro TTS.");
    })().catch((err) => {
        initPromise = null;
        self.postMessage({ type: "status", state: "error", error: err?.message || String(err) });
        throw err;
    });

    return initPromise;
}

self.onmessage = async (event) => {
    const msg = event.data;
    if (!msg) return;

    if (msg.type === "warmup") {
        try {
            await ensureModelLoaded();
        } catch {
            // Error status was already posted.
        }
        return;
    }

    if (msg.type === "synthesize") {
        const { id, text, voice } = msg;
        try {
            const model = await ensureModelLoaded();
            const result = await model.generate(text, { voice: voice || "af_heart" });
            const rawAudio = result?.audio instanceof Float32Array
                ? result.audio
                : new Float32Array(result?.audio || []);
            const sampleRate = result?.sampling_rate || result?.sample_rate || DEFAULT_SAMPLE_RATE;

            self.postMessage(
                { type: "audio", id, audio: rawAudio, sampleRate },
                [rawAudio.buffer]
            );
        } catch (err) {
            self.postMessage({ type: "synth_error", id, error: err?.message || String(err) });
        }
    }
};
