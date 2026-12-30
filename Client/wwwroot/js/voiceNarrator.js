// Hybrid free client-side Voice Narrator for Imperial 2030.
// Supports:
//  1) "browser" — built-in Web Speech API (instant, 0 MB download, auto-ranks natural OS voices)
//  2) "kokoro"  — Kokoro-82M Neural HD running locally in a Web Worker (Apache 2.0, ~86 MB cached once),
//                 with automatic silent fallback to "browser" while loading or if unsupported.
(function () {
    const STORAGE_KEY = "Imperial2030.voiceSettings.v1";
    const MAX_QUEUE_SIZE = 5;
    const DEFAULT_RATE = 1.0;
    const KOKORO_VOICES = [
        { id: "af_heart", label: "Heart (US Female)" },
        { id: "af_bella", label: "Bella (US Female)" },
        { id: "af_sky", label: "Sky (US Female)" },
        { id: "am_michael", label: "Michael (US Male)" },
        { id: "am_adam", label: "Adam (US Male)" },
        { id: "bm_george", label: "George (UK Male)" },
        { id: "bf_emma", label: "Emma (UK Female)" }
    ];

    const defaultSettings = {
        enabled: false,
        engine: "browser",       // "browser" | "kokoro"
        browserVoice: "auto",    // "auto" or voice.voiceURI
        kokoroVoice: "af_heart",
        rate: DEFAULT_RATE,
        keyEventsOnly: false     // false = speak all moves except End actions
    };

    let settings = loadSettings();
    let queue = [];
    let isSpeaking = false;
    let activeGeneration = 0;
    let activeBrowserTimer = null;
    let activeAudioSource = null;
    let audioCtx = null;

    let kokoroWorker = null;
    let kokoroStatus = { state: "idle", percent: 0, loadedMb: 0, totalMb: 0, device: "", error: "" };
    let nextSynthId = 1;
    let pendingSynth = new Map();
    let dotNetCallback = null;
    let lastNotifiedPendingCount = -1;

    function notifyPendingCount() {
        const pending = queue.length + (isSpeaking ? 1 : 0);
        if (pending === lastNotifiedPendingCount) return;
        lastNotifiedPendingCount = pending;
        if (!dotNetCallback) return;
        try {
            dotNetCallback.invokeMethodAsync("OnPendingCountChanged", pending);
        } catch {
            // Component disposed.
        }
    }

    function loadSettings() {
        try {
            const raw = localStorage.getItem(STORAGE_KEY);
            if (!raw) return { ...defaultSettings };
            const parsed = JSON.parse(raw);
            return {
                enabled: Boolean(parsed.enabled),
                engine: parsed.engine === "kokoro" ? "kokoro" : "browser",
                browserVoice: typeof parsed.browserVoice === "string" ? parsed.browserVoice : "auto",
                kokoroVoice: typeof parsed.kokoroVoice === "string" ? parsed.kokoroVoice : "af_heart",
                rate: typeof parsed.rate === "number" ? Math.max(0.75, Math.min(1.6, parsed.rate)) : DEFAULT_RATE,
                keyEventsOnly: Boolean(parsed.keyEventsOnly)
            };
        } catch {
            return { ...defaultSettings };
        }
    }

    function saveSettings() {
        try {
            localStorage.setItem(STORAGE_KEY, JSON.stringify(settings));
        } catch {
            // Storage blocked (private mode) — keep in-memory settings.
        }
    }

    function notifyStatus() {
        if (!dotNetCallback) return;
        try {
            dotNetCallback.invokeMethodAsync(
                "OnKokoroStatusChanged",
                kokoroStatus.state,
                kokoroStatus.percent || 0,
                kokoroStatus.loadedMb || 0,
                kokoroStatus.totalMb || 0,
                kokoroStatus.device || "",
                kokoroStatus.error || ""
            );
        } catch {
            // Component disposed.
        }
    }

    function getAudioContext() {
        const Ctx = window.AudioContext || window.webkitAudioContext;
        if (!Ctx) return null;
        if (!audioCtx) {
            audioCtx = new Ctx();
        }
        if (audioCtx.state === "suspended") {
            audioCtx.resume().catch(() => {});
        }
        return audioCtx;
    }

    function scoreBrowserVoice(v) {
        const lang = (v.lang || "").toLowerCase();
        if (!lang.startsWith("en")) return -100;

        let score = 0;
        const name = (v.name || "").toLowerCase();
        if (lang === "en-us" || lang === "en_us") score += 20;
        else if (lang === "en-gb" || lang === "en_gb") score += 18;
        else score += 10;

        // Prefer modern neural/natural voices on Edge, Chrome, Android, and macOS/iOS.
        if (name.includes("natural")) score += 60;
        if (name.includes("neural") || name.includes("online")) score += 35;
        if (name.includes("aria") || name.includes("ava") || name.includes("andrew") || name.includes("guy") || name.includes("ryan")) score += 20;
        if (name.includes("google")) score += 45;
        if (name.includes("enhanced") || name.includes("premium") || name.includes("siri")) score += 40;
        if (name.includes("samantha") || name.includes("daniel") || name.includes("karen")) score += 25;
        if (name.includes("espeak") || name.includes("david") || name.includes("zira")) score -= 10;
        if (v.default) score += 4;
        return score;
    }

    function getEnglishBrowserVoices() {
        if (!("speechSynthesis" in window)) return [];
        const all = window.speechSynthesis.getVoices() || [];
        return all
            .filter(v => (v.lang || "").toLowerCase().startsWith("en"))
            .sort((a, b) => scoreBrowserVoice(b) - scoreBrowserVoice(a));
    }

    function pickBrowserVoice() {
        const voices = getEnglishBrowserVoices();
        if (voices.length === 0) return null;
        if (settings.browserVoice && settings.browserVoice !== "auto") {
            const match = voices.find(v => v.voiceURI === settings.browserVoice || v.name === settings.browserVoice);
            if (match) return match;
        }
        return voices[0];
    }

    function ensureKokoroWorker() {
        if (kokoroWorker) return kokoroWorker;
        if (typeof Worker === "undefined") {
            kokoroStatus = { state: "error", percent: 0, device: "", error: "Web Workers unavailable." };
            notifyStatus();
            return null;
        }
        try {
            kokoroWorker = new Worker("js/kokoroWorker.js", { type: "module" });
            kokoroWorker.onmessage = (event) => {
                const msg = event.data;
                if (!msg) return;

                if (msg.type === "status") {
                    kokoroStatus = {
                        state: msg.state || "loading",
                        percent: msg.percent || 0,
                        loadedMb: msg.loadedMb || 0,
                        totalMb: msg.totalMb || 0,
                        device: msg.device || "",
                        error: msg.error || ""
                    };
                    notifyStatus();
                    return;
                }

                if (msg.type === "audio" && pendingSynth.has(msg.id)) {
                    const resolver = pendingSynth.get(msg.id);
                    pendingSynth.delete(msg.id);
                    resolver.resolve({ audio: msg.audio, sampleRate: msg.sampleRate || 24000 });
                    return;
                }

                if (msg.type === "synth_error" && pendingSynth.has(msg.id)) {
                    const resolver = pendingSynth.get(msg.id);
                    pendingSynth.delete(msg.id);
                    resolver.reject(new Error(msg.error || "Kokoro synthesis failed."));
                }
            };
            kokoroWorker.onerror = (err) => {
                kokoroStatus = { state: "error", percent: 0, device: "", error: err?.message || "Worker load failed." };
                notifyStatus();
                for (const [, resolver] of pendingSynth) {
                    resolver.reject(new Error("Kokoro worker error."));
                }
                pendingSynth.clear();
            };
            kokoroWorker.postMessage({ type: "warmup" });
            return kokoroWorker;
        } catch (err) {
            kokoroStatus = { state: "error", percent: 0, device: "", error: err?.message || String(err) };
            notifyStatus();
            return null;
        }
    }

    function synthesizeWithKokoro(text, voice) {
        return new Promise((resolve, reject) => {
            const worker = ensureKokoroWorker();
            if (!worker) {
                reject(new Error("Kokoro worker unavailable."));
                return;
            }
            const id = nextSynthId++;
            pendingSynth.set(id, { resolve, reject });
            worker.postMessage({ type: "synthesize", id, text, voice });
        });
    }

    function speakWithBrowser(text, rate, generation) {
        return new Promise((resolve) => {
            if (!("speechSynthesis" in window)) {
                resolve();
                return;
            }
            try {
                const utter = new SpeechSynthesisUtterance(text);
                utter.lang = "en-US";
                utter.rate = rate;
                const voice = pickBrowserVoice();
                if (voice) utter.voice = voice;

                let settled = false;
                const finish = () => {
                    if (settled) return;
                    settled = true;
                    if (activeBrowserTimer) {
                        clearTimeout(activeBrowserTimer);
                        activeBrowserTimer = null;
                    }
                    resolve();
                };

                utter.onend = finish;
                utter.onerror = finish;

                // Safety watchdog: Chrome desktop occasionally drops onend callbacks on speechSynthesis.
                const maxMs = Math.max(4500, Math.round((text.length * 145) / Math.max(0.75, rate)));
                activeBrowserTimer = setTimeout(() => {
                    if (generation === activeGeneration) {
                        try { window.speechSynthesis.cancel(); } catch {}
                    }
                    finish();
                }, maxMs);

                window.speechSynthesis.speak(utter);
            } catch {
                resolve();
            }
        });
    }

    function playPcmBuffer(audioData, sampleRate, rate, generation) {
        return new Promise((resolve) => {
            const ctx = getAudioContext();
            if (!ctx || !audioData || audioData.length === 0) {
                resolve();
                return;
            }
            try {
                const buffer = ctx.createBuffer(1, audioData.length, sampleRate);
                buffer.copyToChannel(audioData, 0);

                const source = ctx.createBufferSource();
                source.buffer = buffer;
                source.playbackRate.value = Math.max(0.75, Math.min(1.6, rate));
                source.connect(ctx.destination);
                activeAudioSource = source;

                let settled = false;
                const finish = () => {
                    if (settled) return;
                    settled = true;
                    if (activeAudioSource === source) activeAudioSource = null;
                    resolve();
                };

                source.onended = finish;
                if (generation !== activeGeneration) {
                    finish();
                    return;
                }
                source.start();
            } catch {
                resolve();
            }
        });
    }

    async function drainQueue() {
        if (isSpeaking) return;
        isSpeaking = true;
        const myGeneration = activeGeneration;

        try {
            while (queue.length > 0 && myGeneration === activeGeneration) {
                const item = queue.shift();
                notifyPendingCount();
                if (!item || !item.text) continue;

                const useKokoro = settings.engine === "kokoro" && kokoroStatus.state === "ready";
                if (useKokoro) {
                    try {
                        const result = await synthesizeWithKokoro(item.text, settings.kokoroVoice);
                        if (myGeneration !== activeGeneration) break;
                        await playPcmBuffer(result.audio, result.sampleRate, settings.rate, myGeneration);
                        continue;
                    } catch {
                        if (myGeneration !== activeGeneration) break;
                        // Seamless fallback to Browser Voice if Kokoro synthesis fails.
                    }
                }

                await speakWithBrowser(item.text, settings.rate, myGeneration);
            }
        } finally {
            if (myGeneration === activeGeneration) {
                isSpeaking = false;
                notifyPendingCount();
                if (queue.length > 0) {
                    drainQueue();
                }
            }
        }
    }

    function enqueueItem(text, priority) {
        const cleaned = (text || "").trim();
        if (!cleaned) return;

        // Avoid repeating the exact same phrase back-to-back.
        if (queue.length > 0 && queue[queue.length - 1].text === cleaned) return;

        const prio = priority === "high" ? "high" : "normal";
        queue.push({ text: cleaned, priority: prio });

        // Keep queue bounded during rapid bot bursts or high-speed replays:
        // evict the oldest low-priority item first so high-priority events stay intact.
        while (queue.length > MAX_QUEUE_SIZE) {
            const dropIdx = queue.findIndex(q => q.priority !== "high");
            queue.splice(dropIdx >= 0 ? dropIdx : 0, 1);
        }

        notifyPendingCount();
        drainQueue();
    }

    function cancelAll() {
        activeGeneration++;
        queue = [];
        isSpeaking = false;
        notifyPendingCount();

        if (activeBrowserTimer) {
            clearTimeout(activeBrowserTimer);
            activeBrowserTimer = null;
        }
        if ("speechSynthesis" in window) {
            try { window.speechSynthesis.cancel(); } catch {}
        }
        if (activeAudioSource) {
            try { activeAudioSource.stop(); } catch {}
            activeAudioSource = null;
        }
        for (const [, resolver] of pendingSynth) {
            resolver.reject(new Error("Cancelled."));
        }
        pendingSynth.clear();
    }

    window.imperialVoice = {
        getSettings: () => ({ ...settings }),

        updateSettings: (next) => {
            if (!next) return { ...settings };
            const prevEngine = settings.engine;
            settings = {
                enabled: Boolean(next.enabled),
                engine: next.engine === "kokoro" ? "kokoro" : "browser",
                browserVoice: typeof next.browserVoice === "string" ? next.browserVoice : "auto",
                kokoroVoice: typeof next.kokoroVoice === "string" ? next.kokoroVoice : "af_heart",
                rate: typeof next.rate === "number" ? Math.max(0.75, Math.min(1.6, next.rate)) : DEFAULT_RATE,
                keyEventsOnly: Boolean(next.keyEventsOnly)
            };
            saveSettings();

            if (!settings.enabled) {
                cancelAll();
            } else if (settings.engine === "kokoro" && (prevEngine !== "kokoro" || kokoroStatus.state === "idle" || kokoroStatus.state === "error")) {
                ensureKokoroWorker();
            }
            return { ...settings };
        },

        unlock: () => {
            // Must be called inside a user gesture (click/tap) so iOS Safari and Android Chrome
            // allow subsequent async SignalR-triggered audio playback.
            getAudioContext();
            if ("speechSynthesis" in window) {
                try {
                    window.speechSynthesis.resume();
                    window.speechSynthesis.getVoices();
                } catch {}
            }
            if (settings.enabled && settings.engine === "kokoro" && kokoroStatus.state === "idle") {
                ensureKokoroWorker();
            }
        },

        registerCallback: (dotNetObjRef) => {
            dotNetCallback = dotNetObjRef;
            lastNotifiedPendingCount = -1;
            notifyStatus();
            notifyPendingCount();
        },

        unregisterCallback: () => {
            dotNetCallback = null;
        },

        getBrowserVoices: () => {
            return getEnglishBrowserVoices().slice(0, 20).map(v => ({
                id: v.voiceURI || v.name,
                label: `${v.name} (${v.lang})`
            }));
        },

        getKokoroVoices: () => KOKORO_VOICES.map(v => ({ ...v })),

        getKokoroStatus: () => ({ ...kokoroStatus }),

        getKokoroEstimatedMb: async () => {
            try {
                if (typeof navigator !== "undefined" && navigator.gpu) {
                    const adapter = await navigator.gpu.requestAdapter();
                    if (adapter) return 326; // WebGPU fp32 weights (~326 MB)
                }
            } catch {}
            return 93; // WASM q8 weights (~93 MB)
        },

        isSpeechSupported: () => ("speechSynthesis" in window) || Boolean(window.AudioContext || window.webkitAudioContext),

        getPendingCount: () => queue.length + (isSpeaking ? 1 : 0),

        enqueueBatch: (items) => {
            if (!settings.enabled || !Array.isArray(items) || items.length === 0) {
                return queue.length + (isSpeaking ? 1 : 0);
            }
            for (const it of items) {
                if (it && it.text) {
                    enqueueItem(it.text, it.priority);
                }
            }
            return queue.length + (isSpeaking ? 1 : 0);
        },

        speakSample: (text) => {
            getAudioContext();
            if ("speechSynthesis" in window) {
                try { window.speechSynthesis.resume(); } catch {}
            }
            cancelAll();
            if (settings.engine === "kokoro" && kokoroStatus.state === "idle") {
                ensureKokoroWorker();
            }
            enqueueItem(text || "China moves to Taxation. Battle in North Africa!", "high");
        },

        cancel: () => cancelAll()
    };
})();
