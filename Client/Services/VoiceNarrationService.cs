using Imperial2030.Shared.Helpers;
using Imperial2030.Shared.Models;
using Microsoft.JSInterop;

namespace Imperial2030.Client.Services;

public sealed class VoiceSettings
{
    public bool Enabled { get; set; }
    public string Engine { get; set; } = VoiceNarrationService.BrowserEngine;
    public string BrowserVoice { get; set; } = VoiceNarrationService.AutoVoice;
    public string KokoroVoice { get; set; } = VoiceNarrationService.DefaultKokoroVoice;
    public double Rate { get; set; } = VoiceNarrationService.DefaultRate;
    public bool KeyEventsOnly { get; set; }
}

public sealed class VoiceOption
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public sealed class KokoroEngineStatus
{
    public string State { get; set; } = "idle"; // idle | loading | ready | error
    public int Percent { get; set; }
    public double LoadedMb { get; set; }
    public double TotalMb { get; set; }
    public string Device { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

/// <summary>
/// Manages free client-side English voice narration for game actions (hybrid Browser Web Speech +
/// optional Kokoro-82M Neural HD Web Worker). Persists user preferences in localStorage and filters
/// actions via <see cref="ActionSpeechFormatter"/>.
/// </summary>
public sealed class VoiceNarrationService : IAsyncDisposable
{
    public const string BrowserEngine = "browser";
    public const string KokoroEngine = "kokoro";
    public const string AutoVoice = "auto";
    public const string DefaultKokoroVoice = "af_heart";
    public const double DefaultRate = 1.0;

    private readonly IJSRuntime _js;
    private DotNetObjectReference<VoiceNarrationService>? _dotNetRef;
    private bool _initialized;

    public VoiceSettings Settings { get; private set; } = new();
    public KokoroEngineStatus KokoroStatus { get; private set; } = new();
    public int KokoroEstimatedMb { get; private set; } = 93;
    public List<VoiceOption> BrowserVoices { get; private set; } = new();
    public List<VoiceOption> KokoroVoices { get; private set; } = new();
    public bool IsSupported { get; private set; } = true;
    public int PendingCount { get; private set; }

    public event Action? StateChanged;
    public event Action<int>? PendingCountChanged;

    public VoiceNarrationService(IJSRuntime js)
    {
        _js = js;
    }

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            IsSupported = await _js.InvokeAsync<bool>("imperialVoice.isSpeechSupported");
            var loaded = await _js.InvokeAsync<VoiceSettings>("imperialVoice.getSettings");
            if (loaded != null) Settings = loaded;

            var status = await _js.InvokeAsync<KokoroEngineStatus>("imperialVoice.getKokoroStatus");
            if (status != null) KokoroStatus = status;

            KokoroEstimatedMb = await _js.InvokeAsync<int>("imperialVoice.getKokoroEstimatedMb");

            KokoroVoices = await _js.InvokeAsync<List<VoiceOption>>("imperialVoice.getKokoroVoices") ?? new();
            await RefreshBrowserVoicesAsync();

            _dotNetRef = DotNetObjectReference.Create(this);
            await _js.InvokeVoidAsync("imperialVoice.registerCallback", _dotNetRef);
        }
        catch
        {
            IsSupported = false;
        }
    }

    public async Task RefreshBrowserVoicesAsync()
    {
        try
        {
            BrowserVoices = await _js.InvokeAsync<List<VoiceOption>>("imperialVoice.getBrowserVoices") ?? new();
        }
        catch
        {
            BrowserVoices = new();
        }
    }

    public async Task ToggleEnabledAsync()
    {
        await InitializeAsync();
        Settings.Enabled = !Settings.Enabled;
        await SaveAndSyncAsync(unlockAudio: Settings.Enabled);
    }

    public async Task SetEngineAsync(string engine)
    {
        await InitializeAsync();
        Settings.Engine = engine == KokoroEngine ? KokoroEngine : BrowserEngine;
        await SaveAndSyncAsync(unlockAudio: true);
    }

    public async Task SetBrowserVoiceAsync(string voiceId)
    {
        await InitializeAsync();
        Settings.BrowserVoice = string.IsNullOrWhiteSpace(voiceId) ? AutoVoice : voiceId;
        await SaveAndSyncAsync(unlockAudio: false);
    }

    public async Task SetKokoroVoiceAsync(string voiceId)
    {
        await InitializeAsync();
        Settings.KokoroVoice = string.IsNullOrWhiteSpace(voiceId) ? DefaultKokoroVoice : voiceId;
        await SaveAndSyncAsync(unlockAudio: false);
    }

    public async Task SetRateAsync(double rate)
    {
        await InitializeAsync();
        Settings.Rate = Math.Clamp(Math.Round(rate, 2), 0.75, 1.6);
        await SaveAndSyncAsync(unlockAudio: false);
    }

    public async Task SetKeyEventsOnlyAsync(bool keyEventsOnly)
    {
        await InitializeAsync();
        Settings.KeyEventsOnly = keyEventsOnly;
        await SaveAndSyncAsync(unlockAudio: false);
    }

    public async Task SpeakSampleAsync()
    {
        await InitializeAsync();
        try
        {
            await _js.InvokeVoidAsync("imperialVoice.unlock");
            await _js.InvokeVoidAsync("imperialVoice.speakSample", "China moves to Taxation. Russia moves a fleet from Sea Of Japan to capture China Sea.");
        }
        catch
        {
            // Ignore audio playback errors if browser blocks audio.
        }
    }

    public async Task<int> GetPendingCountAsync()
    {
        if (!_initialized || !Settings.Enabled || !IsSupported) return 0;
        try
        {
            int count = await _js.InvokeAsync<int>("imperialVoice.getPendingCount");
            PendingCount = Math.Max(0, count);
            return PendingCount;
        }
        catch
        {
            return 0;
        }
    }

    public async Task<int> SpeakLinesAsync(IEnumerable<SpeechLine> lines)
    {
        if (!Settings.Enabled || !IsSupported) return 0;
        var payload = lines
            .Where(l => !string.IsNullOrWhiteSpace(l.Text))
            .Select(l => new
            {
                text = l.Text,
                priority = l.Priority == SpeechPriority.High ? "high" : "normal"
            })
            .ToArray();

        if (payload.Length == 0) return 0;

        try
        {
            int count = await _js.InvokeAsync<int>("imperialVoice.enqueueBatch", (object)payload);
            PendingCount = Math.Max(0, count);
            return PendingCount;
        }
        catch
        {
            // Best effort — never break gameplay if audio interop throws.
            return 0;
        }
    }

    public async Task CancelAsync()
    {
        if (!_initialized) return;
        try
        {
            await _js.InvokeVoidAsync("imperialVoice.cancel");
        }
        catch
        {
            // Ignored during circuit teardown.
        }
    }

    [JSInvokable]
    public void OnKokoroStatusChanged(string state, int percent, double loadedMb, double totalMb, string device, string error)
    {
        KokoroStatus = new KokoroEngineStatus
        {
            State = state ?? "idle",
            Percent = percent,
            LoadedMb = loadedMb,
            TotalMb = totalMb,
            Device = device ?? string.Empty,
            Error = error ?? string.Empty
        };
        StateChanged?.Invoke();
    }

    [JSInvokable]
    public void OnPendingCountChanged(int pendingCount)
    {
        int normalized = Math.Max(0, pendingCount);
        if (normalized == PendingCount) return;
        PendingCount = normalized;
        PendingCountChanged?.Invoke(normalized);
    }

    private async Task SaveAndSyncAsync(bool unlockAudio)
    {
        try
        {
            if (unlockAudio)
            {
                await _js.InvokeVoidAsync("imperialVoice.unlock");
            }
            var synced = await _js.InvokeAsync<VoiceSettings>("imperialVoice.updateSettings", Settings);
            if (synced != null) Settings = synced;
        }
        catch
        {
            // Keep in-memory settings on failure.
        }
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await CancelAsync();
        if (_dotNetRef != null)
        {
            try { await _js.InvokeVoidAsync("imperialVoice.unregisterCallback"); } catch { }
            _dotNetRef.Dispose();
            _dotNetRef = null;
        }
    }
}
