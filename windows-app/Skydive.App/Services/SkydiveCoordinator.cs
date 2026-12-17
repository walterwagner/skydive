using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using Skydive.App.Views;
using Skydive.Core.Acp;
using Skydive.Core.Audio;
using Skydive.Core.Commands;
using Skydive.Core.Protocol;
using Skydive.Core.Safety;
using Skydive.Win32;

namespace Skydive.App.Services;

/// <summary>
/// Central desktop coordinator uniting:
/// - Python BrainHostProcess (freefall serve + HMAC + Win32 Job Object)
/// - BrainClient (WebSocket v1 protocol)
/// - Official unmodified Antigravity CLI (`agy acp` + MCP) for Google AI Ultra
/// - ScreenCaptureService (4K + UIA password pixel blackout) + UiaService
/// - InputExecutor (Dry-run / Background / Drive ABNT2 / Guide) + InputMonitor (Esc x2)
/// - AudioCaptureService (24 kHz mic) + SpeechService (Windows SAPI offline TTS)
/// - OverlayWindow + ConfirmPillWindow
/// </summary>
public sealed class SkydiveCoordinator : IAsyncDisposable
{
    private readonly OverlayWindow _overlay;
    private readonly Dispatcher _dispatcher;
    private readonly SecretStore _store = new();
    private readonly UiaService _uia = new();
    private readonly ScreenCaptureService _capture;
    private readonly InputExecutor _executor;
    private readonly KillSwitch _killSwitch;
    private readonly InputMonitor _monitor;
    private readonly AudioCaptureService _audio = new();
    private readonly AudioPlaybackService _playback = new();
    private readonly SpeechService _speech = new();

    private BrainHostProcess? _brainProc;
    private sealed record QueuedCommand(string Text, bool IsInstant, string? ThoughtOverride = null);

    private BrainClient? _brain;
    private AgyAcpClient? _acp;
    private CancellationTokenSource? _captureCts;
    private CancellationTokenSource? _execCts;
    private CancellationTokenSource? _activeTurnCts;
    private Task? _captureLoop;
    private CapturedFrame? _lastFrame;
    private uint _audioSeq;
    private volatile bool _acpTurnActive;
    private volatile bool _directBusy;
    private string? _activeTaskPrompt;
    private string? _activeTaskThoughtOverride;
    private volatile bool _executingDriveInput;
    private long _lastDriveInputUtcTicks;
    private int _stopping;
    private volatile bool _liveActive;
    private volatile bool _continuousVoice;
    private readonly SemaphoreSlim _sttGate = new(1, 1);
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly ConcurrentQueue<QueuedCommand> _commandQueue = new();
    private int _drainRunning;
    private int _acpTurnsSinceReset;
    private readonly Queue<string> _recentRecaps = new();
    private string? _lastInstantPrompt;
    private string? _lastLoggedToolEvent;
    private readonly List<string> _activeCmdIds = [];
    private readonly string _logPath;

    private bool IsAgentBusy => _acpTurnActive || _directBusy;

    private bool IsDrivingInput =>
        Settings.StopOnMouseMove
        && (_executingDriveInput
            || (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastDriveInputUtcTicks)) < TimeSpan.FromMilliseconds(450).Ticks);

    private static readonly Regex VoiceStopRegex = new(
        @"^(?:(?:ei|hey|ok)\s+)?(?:skydive[\s,]+)?(?:par(?:a|ar|e)(?:\s+tudo)?|cancel(?:a|ar|e)(?:\s+tudo)?|stop(?:\s+all)?|chega|paus(?:a|ar|e)|esper(?:a|ar|e)|interromp(?:e|er|a))(?:\s+por\s+favor)?[.!?\s]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private const string SelfNamePattern = @"(?:skydive|sky\s*d[ai][vy][ea]?|escard\w*|esse\s+painel|este\s+painel|essa\s+aplica[çc][aã]o|o\s+painel)";

    private static readonly Regex SelfHideRegex = new(
        $@"\b(?:minimiz\w*|escond\w*|ocult\w*|tir\w*\s+da\s+frente|fech\w*\s+o\s+painel)\b.*{SelfNamePattern}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SelfShowRegex = new(
        $@"(?:\b(?:mostr\w*|exib\w*|aparec\w*|volt\w*|traz\w*|traga|restaur\w*|abr\w*)\b.*{SelfNamePattern}|{SelfNamePattern}.*\b(?:primeiro\s+plano|na\s+tela|de\s+volta|vis[ií]vel)\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SelfCornerRegex = new(
        $@"\b(?:coloc\w*|mov\w*|jog\w*|arrast\w*|lev\w*)\b.*(?:{SelfNamePattern}|\bele\b).*\b(?:cant(?:o|inho)|lado|borda)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SelfStopContinuousRegex = new(
        @"\b(?:par\w*|deslig\w*|desativ\w*)\b.*\b(?:modo\s+cont[ií]nuo|voz\s+cont[ií]nua|de\s+ouvir)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SelfQuitRegex = new(
        @"(?:\b(?:encerr\w*|fech\w*|sair\s+d[eo]|deslig\w*)\b.*\b(?:skydive|sky\s*d[ai][vy][ea]?|por\s+aqui)\b|^\s*(?:ok(?:ay)?[,\s]+)?(?:pode\s+encerrar|vamos\s+encerrar|encerrar\s+por\s+aqui)[.!?\s]*$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> FillerNoises = new(StringComparer.OrdinalIgnoreCase)
    {
        "mm", "mmm", "hm", "hmm", "hmmm", "ah", "ahh", "uh", "uhh", "eh", "oh", "um", "hum", "é", "a", "o", "e"
    };

    public AppSettings Settings { get; private set; }
    public Dictionary<string, string> Secrets { get; private set; }
    public AgentMode CurrentMode { get; private set; }
    public EngineKind CurrentEngine { get; private set; }
    public VisibleWindow? PrivateTarget { get; private set; }
    public string? RepoRoot { get; private set; }
    public string? PythonExe { get; private set; }
    public string? AgyExe { get; private set; }
    public bool IsLiveActive => _liveActive;
    public bool IsRecordingVoice => _audio.IsRecording;
    public bool IsContinuousVoice => _continuousVoice;
    public bool IsPanelHidden { get; set; }
    public IReadOnlyList<AcpConfigOption> AcpConfigOptions => _acp?.ConfigOptions ?? [];

    public event Action<string, CompanionVisualState>? StatusChanged;
    public event Action<string>? ActivityAppended;
    public event Action<string>? StreamChunkReceived;
    public event Action<bool>? LiveStateUpdated;
    public event Action<bool>? VoiceRecordingUpdated;
    public event Action<bool>? ContinuousVoiceUpdated;
    public event Action<float>? VoiceLevelChanged;
    public event Action<string>? PanelActionRequested;
    public event Action<string, string>? SubtitleEmitted;
    public event Action<string>? ProfileChanged;

    public SkydiveCoordinator(OverlayWindow overlay, Dispatcher dispatcher)
    {
        _overlay = overlay;
        _dispatcher = dispatcher;
        Settings = _store.LoadSettings();
        if (string.IsNullOrWhiteSpace(Settings.AcpModel))
        {
            Settings.AcpModel = "gemini-4-neon";
            Settings.AcpThoughtLevel = "low";
            _store.SaveSettings(Settings);
        }
        Secrets = _store.LoadSecrets();
        CurrentMode = Settings.DefaultMode;
        CurrentEngine = Settings.Engine;

        _capture = new ScreenCaptureService(_uia);
        _executor = new InputExecutor(_uia);
        _killSwitch = new KillSwitch(_executor.OwnEventTag);
        // Only trigger mouse/keyboard UserTakeover while physically driving OS input — never while thinking!
        _monitor = new InputMonitor(_killSwitch, () => CurrentMode, () => IsDrivingInput);
        _monitor.DecisionRaised += OnMonitorDecision;

        _audio.ChunkCaptured += OnAudioChunkCaptured;
        _audio.SpeechDetectedChanged += OnSpeechDetectedChanged;
        _audio.UtteranceCompleted += utterance => _ = HandleSpokenUtteranceAsync(utterance);
        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skydive");
        Directory.CreateDirectory(logDir);
        _logPath = Path.Combine(logDir, "skydive.log");
        ActivityAppended += line =>
        {
            try { File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}"); } catch { }
        };
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        RepoRoot = BrainHostProcess.FindRepoRoot();
        if (RepoRoot is null)
            throw new DirectoryNotFoundException("Repositório Skydive não encontrado.");

        PythonExe = BrainHostProcess.FindPythonExecutable(RepoRoot);
        if (PythonExe is null)
            throw new FileNotFoundException($"Ambiente .venv Python não encontrado em '{RepoRoot}\\.venv'.");

        AgyExe = AgyAcpClient.FindAgyExecutable();

        try
        {
            _monitor.Start();
        }
        catch (Exception ex)
        {
            ActivityAppended?.Invoke($"Aviso nos hooks globais: {ex.Message}");
        }

        await RestartBrainAndSessionAsync(ct);

        if (CurrentEngine == EngineKind.AntigravityAcp && AgyExe is not null)
            await EnsureAcpConnectedAsync(ct);
    }

    public async Task RestartBrainAndSessionAsync(CancellationToken ct = default)
    {
        _captureCts?.Cancel();
        if (_captureLoop is not null) { try { await _captureLoop; } catch { } }

        if (_brain is not null)
        {
            await _brain.DisposeAsync();
            _brain = null;
        }
        _brainProc?.Dispose();
        _brainProc = null;

        EmitStatus("Iniciando cérebro...", CompanionVisualState.Thinking);

        _brainProc = new BrainHostProcess();
        _brainProc.LogLine += line =>
        {
            if (line.StartsWith("note:") || line.StartsWith("error:"))
                ActivityAppended?.Invoke($"[brain] {line}");
        };

        await _brainProc.StartAsync(
            RepoRoot!,
            PythonExe!,
            Settings.BrainPort,
            Settings.DirectProvider,
            Settings.DirectDecider,
            Settings.SttProvider,
            Settings.Language,
            Secrets,
            ct);

        await ConnectBrainSessionAsync(ct);
    }

    public async Task ConnectBrainSessionAsync(CancellationToken ct = default)
    {
        if (_brainProc is null) return;

        _captureCts?.Cancel();
        if (_captureLoop is not null) { try { await _captureLoop; } catch { } }
        if (_brain is not null)
        {
            await _brain.DisposeAsync();
            _brain = null;
        }

        var displays = ScreenCaptureService.EnumerateDisplays();
        var handshake = new SessionCreateData(
            Client: "Skydive.Windows/0.2",
            Displays: displays,
            Modes: ["dry-run", "background", "drive", "guide"],
            Mode: CurrentMode.ToWire(),
            InputBackend: CurrentMode == AgentMode.Drive ? "sendinput" : "uia",
            TargetApp: PrivateTarget?.ProcessName,
            Capabilities: ["ax.query", "ax.elements", "live", "voice.out", "draw"],
            DriveConsent: Settings.DriveConsent,
            Capture: PrivateTarget is not null ? "app" : "screen",
            Confirmations: Settings.ConfirmationsEnabled,
            Platform: "windows",
            AppNotes: true,
            OwnerNonce: null,
            OwnerProof: null);

        var client = new BrainClient();
        WireBrainEvents(client);

        var created = await client.ConnectAsync(_brainProc.WebSocketUrl, handshake, _brainProc.OwnerToken, ct);
        _brain = client;

        ActivityAppended?.Invoke(
            $"Conectado ao cérebro ({created.Brain}, HMAC verificado · provedor direto: {created.Provider ?? "local"}).");

        // Push initial frame immediately so observe/act are ready
        CaptureAndPushFrame(force: true);

        _captureCts = new CancellationTokenSource();
        _captureLoop = Task.Run(() => CaptureLoopAsync(_captureCts.Token));

        var readyLabel = CurrentEngine == EngineKind.AntigravityAcp
            ? "Pronto · Antigravity Ultra"
            : $"Pronto · {Settings.DirectProvider}";
        EmitStatus(readyLabel, CompanionVisualState.Idle);
    }

    public async Task EnsureAcpConnectedAsync(CancellationToken ct = default)
    {
        if (_acp is { IsRunning: true }) return;
        if (AgyExe is null)
        {
            ActivityAppended?.Invoke("Antigravity CLI (`agy.exe`) não encontrado. Use o motor Freefall Direto ou instale o `agy`.");
            return;
        }

        EmitStatus("Conectando Antigravity Ultra (ACP)...", CompanionVisualState.Thinking);
        _acp = new AgyAcpClient();
        _acp.TextChunkReceived += chunk => StreamChunkReceived?.Invoke(chunk);
        _acp.ToolCallUpdated += (title, status) =>
        {
            if (status.Equals("pending", StringComparison.OrdinalIgnoreCase)
                && title.Contains("freefall", StringComparison.OrdinalIgnoreCase))
                return;
            var shortTitle = CompactToolTitle(title);
            var key = $"{shortTitle}|{status}";
            if (!string.Equals(_lastLoggedToolEvent, key, StringComparison.Ordinal))
            {
                _lastLoggedToolEvent = key;
                ActivityAppended?.Invoke($"[Antigravity] {shortTitle} ({status})");
            }
            EmitStatus($"Agindo: {shortTitle}", CompanionVisualState.Working);
        };
        _acp.StatusLog += msg => ActivityAppended?.Invoke($"[ACP] {msg}");
        _acp.PermissionRequested += OnAcpPermissionRequestedAsync;

        var mcp = new AcpMcpServer(
            Name: "freefall",
            Command: PythonExe!,
            Args: ["-m", "freefall.cli", "mcp"],
            Env: new Dictionary<string, string>
            {
                ["FREEFALL_PORT"] = Settings.BrainPort.ToString(),
                ["PYTHONUTF8"] = "1"
            });

        await _acp.StartAsync(AgyExe, RepoRoot!, [mcp], ct);

        var modelToSet = string.IsNullOrWhiteSpace(Settings.AcpModel) ? "gemini-4-neon" : Settings.AcpModel;
        try { await _acp.SetConfigOptionAsync("model", modelToSet, ct); } catch { }
        var thoughtToSet = string.IsNullOrWhiteSpace(Settings.AcpThoughtLevel) ? "low" : Settings.AcpThoughtLevel;
        try { await _acp.SetConfigOptionAsync("thought_level", thoughtToSet, ct); } catch { }

        EmitStatus($"Pronto · {ShortModelLabel()}", CompanionVisualState.Idle);
    }

    public string CurrentProfileTag =>
        CurrentEngine == EngineKind.FreefallDirect
            ? "direct"
            : $"acp:{(string.IsNullOrWhiteSpace(Settings.AcpModel) ? "gemini-4-neon" : Settings.AcpModel)}:{(string.IsNullOrWhiteSpace(Settings.AcpThoughtLevel) ? "low" : Settings.AcpThoughtLevel)}";

    private string ShortModelLabel()
    {
        if (CurrentEngine == EngineKind.FreefallDirect) return Settings.DirectProvider;
        return Settings.AcpModel switch
        {
            "gemini-4-hydrogen" => "Hydrogen ⚡",
            "gemini-4-neon" => "Neon 🧠",
            "gemini-4-carbon" => "Carbon 🎯",
            "gemini-pro-orchestrator" or "gemini-pro-orchestrator-neon" => "Orchestrator 🤖",
            _ => string.IsNullOrWhiteSpace(Settings.AcpModel) ? "Antigravity Ultra" : Settings.AcpModel
        };
    }

    public async Task SetSpeedProfileAsync(string profileTag)
    {
        if (profileTag == "direct")
        {
            CurrentEngine = EngineKind.FreefallDirect;
            Settings.Engine = EngineKind.FreefallDirect;
            _store.SaveSettings(Settings);
            EmitStatus($"Pronto · {Settings.DirectProvider}", CompanionVisualState.Idle);
            ActivityAppended?.Invoke($"Motor alterado para Freefall Direto ({Settings.DirectProvider}).");
            return;
        }

        var parts = profileTag.Split(':');
        if (parts.Length >= 3 && parts[0] == "acp")
        {
            CurrentEngine = EngineKind.AntigravityAcp;
            Settings.Engine = EngineKind.AntigravityAcp;
            Settings.AcpModel = parts[1];
            Settings.AcpThoughtLevel = parts[2];
            _store.SaveSettings(Settings);

            await EnsureAcpConnectedAsync();
            if (_acp is { IsRunning: true })
            {
                try { await _acp.SetConfigOptionAsync("model", Settings.AcpModel); } catch { }
                try { await _acp.SetConfigOptionAsync("thought_level", Settings.AcpThoughtLevel); } catch { }
            }
            EmitStatus($"Pronto · {ShortModelLabel()}", CompanionVisualState.Idle);
            ActivityAppended?.Invoke($"Modelo Antigravity alterado para {Settings.AcpModel} ({Settings.AcpThoughtLevel}).");
        }
    }

    public async Task SetModeAsync(AgentMode mode)
    {
        if (mode == AgentMode.Drive && !Settings.DriveConsent)
        {
            ActivityAppended?.Invoke("Modo Drive bloqueado: ative 'Permitir modo Drive' nas Configurações (⚙) primeiro.");
            return;
        }
        if (mode == AgentMode.Background && PrivateTarget is null)
        {
            ActivityAppended?.Invoke("Modo Background precisa selecionar um app-alvo no seletor 'Privado / App' acima.");
            return;
        }
        CurrentMode = mode;
        Settings.DefaultMode = mode;
        _store.SaveSettings(Settings);
        await ConnectBrainSessionAsync();
    }

    public async Task SetEngineAsync(EngineKind engine)
    {
        CurrentEngine = engine;
        Settings.Engine = engine;
        _store.SaveSettings(Settings);
        if (engine == EngineKind.AntigravityAcp)
            await EnsureAcpConnectedAsync();
        EmitStatus(engine == EngineKind.AntigravityAcp ? "Pronto · Antigravity Ultra" : $"Pronto · {Settings.DirectProvider}",
            CompanionVisualState.Idle);
    }

    public async Task SetPrivateTargetAsync(VisibleWindow? target)
    {
        if (target is not null && target.ProcessName.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase))
        {
            ActivityAppended?.Invoke("Modo Privado recusa WindowsTerminal (abas podem hospedar outros apps). Escolha outro app.");
            return;
        }
        PrivateTarget = target;
        await ConnectBrainSessionAsync();
    }

    public async Task ApplySettingsAsync(AppSettings updated, Dictionary<string, string> updatedSecrets)
    {
        Settings = updated;
        Secrets = updatedSecrets;
        _store.SaveSettings(Settings);
        _store.SaveSecrets(Secrets);
        CurrentEngine = Settings.Engine;
        if (!Settings.DriveConsent && CurrentMode == AgentMode.Drive)
            CurrentMode = AgentMode.DryRun;

        await RestartBrainAndSessionAsync();
        if (CurrentEngine == EngineKind.AntigravityAcp)
            await EnsureAcpConnectedAsync();
    }

    public async Task SubmitPromptAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _speech.Stop();
        ActivityAppended?.Invoke($"Você: {text}");
        if (await TryHandleSelfControlAsync(text)) return;
        var (handledEffort, effectiveText, thoughtOverride) = await TryHandleEffortDirectiveAsync(text);
        if (handledEffort) return;
        if (TryHandleFastLocalCommand(effectiveText)) return;
        await EnqueueOrRunCommandAsync(effectiveText, isInstant: false, thoughtOverride);
    }

    private async Task<(bool Handled, string EffectiveText, string? ThoughtOverride)> TryHandleEffortDirectiveAsync(string text)
    {
        var dir = EffortDirectiveParser.TryParse(text);
        if (dir is null)
            return (false, text, null);

        if (dir.IsStandalone)
        {
            var model = dir.ModelId ?? (string.IsNullOrWhiteSpace(Settings.AcpModel) ? "gemini-4-neon" : Settings.AcpModel);
            var level = dir.ThoughtLevel ?? (string.IsNullOrWhiteSpace(Settings.AcpThoughtLevel) ? "low" : Settings.AcpThoughtLevel);
            await SetSpeedProfileAsync($"acp:{model}:{level}");
            ProfileChanged?.Invoke(CurrentProfileTag);
            var msg = $"Esforço do Skydive alterado para {ShortModelLabel()} ({EffortDirectiveParser.FriendlyLevel(level)}).";
            ActivityAppended?.Invoke($"🎛 {msg}");
            if (IsPanelHidden)
                SubtitleEmitted?.Invoke("Skydive", msg);
            return (true, "", null);
        }

        var baseLevel = string.IsNullOrWhiteSpace(Settings.AcpThoughtLevel) ? "low" : Settings.AcpThoughtLevel;
        ActivityAppended?.Invoke(
            $"🎯 Este pedido rodará em esforço {dir.HumanLabel} (depois volta automaticamente para {EffortDirectiveParser.FriendlyLevel(baseLevel)}).");
        if (IsPanelHidden)
            SubtitleEmitted?.Invoke("Skydive", $"Usando esforço {dir.HumanLabel} só neste pedido...");
        return (false, dir.CleanedPrompt, dir.ThoughtLevel);
    }

    private bool TryHandleFastLocalCommand(string text)
    {
        if (CurrentMode != AgentMode.Drive || !Settings.DriveConsent)
            return false;

        var fast = FastLocalCommands.TryMatch(text, allowCloseWindow: !Settings.ConfirmationsEnabled);
        if (fast is null)
            return false;

        var (ok, detail) = _executor.ExecuteFastLocalAction(fast);
        if (!ok)
            return false; // e.g. app not found locally -> fall through cleanly to Neon!

        ActivityAppended?.Invoke($"⚡ {fast.Description} ({detail})");
        if (IsPanelHidden)
            SubtitleEmitted?.Invoke("Skydive ⚡", fast.Description);
        return true;
    }

    private async Task<bool> TryHandleSelfControlAsync(string text)
    {
        if (SelfQuitRegex.IsMatch(text))
        {
            ActivityAppended?.Invoke("Encerrando o Skydive por comando de voz...");
            await CancelActiveWorkOnlyAsync();
            PanelActionRequested?.Invoke("quit");
            return true;
        }
        if (SelfStopContinuousRegex.IsMatch(text))
        {
            if (_continuousVoice) ToggleContinuousVoice();
            else ActivityAppended?.Invoke("Voz contínua já está desligada.");
            return true;
        }
        if (SelfHideRegex.IsMatch(text))
        {
            IsPanelHidden = true;
            PanelActionRequested?.Invoke("hide");
            SubtitleEmitted?.Invoke("Skydive", "Painel recolhido para a Mini-Pílula (diga 'volta o Skydive' ou Ctrl+Space).");
            ActivityAppended?.Invoke("Painel do Skydive recolhido para a Mini-Pílula.");
            return true;
        }
        if (SelfCornerRegex.IsMatch(text))
        {
            var low = text.ToLowerInvariant();
            var pos = low.Contains("esquerd")
                ? (low.Contains("cima") || low.Contains("superior") ? "corner-tl" : "corner-bl")
                : (low.Contains("cima") || low.Contains("superior") ? "corner-tr" : "corner-br");
            IsPanelHidden = false;
            PanelActionRequested?.Invoke(pos);
            ActivityAppended?.Invoke("Painel do Skydive movido para o canto da tela.");
            return true;
        }
        if (SelfShowRegex.IsMatch(text))
        {
            IsPanelHidden = false;
            PanelActionRequested?.Invoke("show");
            ActivityAppended?.Invoke("Painel do Skydive exibido em primeiro plano.");
            return true;
        }
        return false;
    }

    private string? GetGeminiApiKey() =>
        Secrets.TryGetValue("GEMINI_API_KEY", out var s) && !string.IsNullOrWhiteSpace(s)
            ? s
            : Environment.GetEnvironmentVariable("GEMINI_API_KEY");

    private async Task EnqueueOrRunCommandAsync(string text, bool isInstant, string? thoughtOverride = null)
    {
        // Pure offline instant commands (scroll, next tab, zoom) run immediately when idle!
        if (isInstant && _brain is { IsConnected: true } && !IsAgentBusy)
        {
            _lastInstantPrompt = text;
            _directBusy = true;
            await _brain.SendTextRequestAsync(text);
            return;
        }

        if (IsAgentBusy)
        {
            var activePrompt = _activeTaskPrompt ?? "";
            var activeOverride = _activeTaskThoughtOverride;
            var decision = await TurnInterruptTriage.ClassifyAsync(activePrompt, text, GetGeminiApiKey());

            if (decision == InterruptDecision.Ignore)
            {
                ActivityAppended?.Invoke($"↪ Mantendo tarefa em andamento (sem reiniciar por \"{text}\").");
                return;
            }

            if (decision == InterruptDecision.InterruptAndMerge && !string.IsNullOrWhiteSpace(activePrompt))
            {
                var merged = TurnInterruptTriage.MergePrompts(activePrompt, text);
                var mergedOverride = thoughtOverride ?? activeOverride;
                ActivityAppended?.Invoke($"↪ Interrompendo tarefa atual para incorporar sua atualização: \"{text}\"");
                if (IsPanelHidden)
                    SubtitleEmitted?.Invoke("Skydive", "Ajustando tarefa atual com sua correção...");
                await CancelActiveWorkOnlyAsync(clearQueue: false);
                _commandQueue.Enqueue(new QueuedCommand(merged, false, mergedOverride));
                _ = DrainCommandQueueAsync();
                return;
            }

            if (decision == InterruptDecision.InterruptAndReplace)
            {
                ActivityAppended?.Invoke($"↪ Interrompendo tarefa anterior e mudando para: \"{text}\"");
                if (IsPanelHidden)
                    SubtitleEmitted?.Invoke("Skydive", "Interrompendo anterior e iniciando novo pedido...");
                await CancelActiveWorkOnlyAsync(clearQueue: true);
                _commandQueue.Enqueue(new QueuedCommand(text, isInstant, thoughtOverride));
                _ = DrainCommandQueueAsync();
                return;
            }

            // QueueAfter: preserve full ordered queue without silently discarding earlier follow-ups
            ActivityAppended?.Invoke($"📥 Adicionado à fila (após terminar o atual): {text}");
        }

        _commandQueue.Enqueue(new QueuedCommand(text, isInstant, thoughtOverride));
        _ = DrainCommandQueueAsync();
    }

    private async Task DrainCommandQueueAsync()
    {
        if (Interlocked.Exchange(ref _drainRunning, 1) == 1) return;
        try
        {
            while (_commandQueue.TryDequeue(out var next))
            {
                await _turnGate.WaitAsync();
                try
                {
                    if (next.IsInstant && _brain is { IsConnected: true })
                    {
                        _lastInstantPrompt = next.Text;
                        _activeTaskPrompt = next.Text;
                        _directBusy = true;
                        EmitStatus("Executando...", CompanionVisualState.Working);
                        await _brain.SendTextRequestAsync(next.Text);
                        var t0 = Environment.TickCount64;
                        while (_directBusy && (Environment.TickCount64 - t0) < 3500)
                            await Task.Delay(50);
                    }
                    else if (CurrentEngine == EngineKind.AntigravityAcp)
                    {
                        _lastInstantPrompt = null;
                        await SubmitToAntigravityAcpAsync(next.Text, next.ThoughtOverride);
                    }
                    else if (_brain is { IsConnected: true })
                    {
                        _lastInstantPrompt = null;
                        _activeTaskPrompt = next.Text;
                        _directBusy = true;
                        EmitStatus("Pensando...", CompanionVisualState.Thinking);
                        await _brain.SendTextRequestAsync(next.Text);
                        var t0 = Environment.TickCount64;
                        while (_directBusy && (Environment.TickCount64 - t0) < 30_000)
                            await Task.Delay(100);
                    }
                }
                finally
                {
                    _activeTaskPrompt = null;
                    _activeTaskThoughtOverride = null;
                    _turnGate.Release();
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _drainRunning, 0);
            if (!_commandQueue.IsEmpty)
                _ = DrainCommandQueueAsync();
            else if (_continuousVoice && !IsAgentBusy)
                EmitStatus("Voz contínua ativa — pode falar!", CompanionVisualState.Listening);
        }
    }

    private async Task CancelActiveWorkOnlyAsync(bool clearQueue = true)
    {
        if (clearQueue)
            while (_commandQueue.TryDequeue(out _)) { }
        _execCts?.Cancel();
        _executingDriveInput = false;
        Interlocked.Exchange(ref _lastDriveInputUtcTicks, 0);
        _directBusy = false;
        var released = _executor.ReleaseAllHeld();
        List<string> ids;
        lock (_activeCmdIds) { ids = [.. _activeCmdIds]; _activeCmdIds.Clear(); }
        if (_acp is { IsRunning: true })
        {
            try { await _acp.CancelTurnAsync(); } catch { }
        }
        // Give agy acp a brief moment to emit its clean "cancelled" response before forcing client-side cancel
        var turnCts = _activeTurnCts;
        if (turnCts is not null && !turnCts.IsCancellationRequested)
        {
            var deadline = Environment.TickCount64 + 650;
            while (_acpTurnActive && Environment.TickCount64 < deadline)
                await Task.Delay(40);
            if (_acpTurnActive)
                try { turnCts.Cancel(); } catch { }
        }
        if (_brain is { IsConnected: true })
        {
            try { await _brain.SendInputNackAsync("escape", ids, released); } catch { }
        }
    }

    private async Task SubmitToAntigravityAcpAsync(string text, string? thoughtOverride = null)
    {
        var baseThought = string.IsNullOrWhiteSpace(Settings.AcpThoughtLevel) ? "low" : Settings.AcpThoughtLevel;
        var appliedOverride = !string.IsNullOrWhiteSpace(thoughtOverride)
            && !string.Equals(thoughtOverride, baseThought, StringComparison.OrdinalIgnoreCase);

        try
        {
            await EnsureAcpConnectedAsync();
            if (_acp is null || !_acp.IsRunning)
            {
                ActivityAppended?.Invoke("Antigravity ACP indisponível; enviando para o cérebro Freefall Direto.");
                if (_brain is { IsConnected: true })
                    await _brain.SendTextRequestAsync(text);
                return;
            }

            // Auto-rotate ACP session every 5 turns (<150 ms) so old screenshots NEVER bloat latency to 20s!
            if (_acpTurnsSinceReset >= 5)
            {
                try
                {
                    var mcp = new AcpMcpServer(
                        Name: "freefall",
                        Command: PythonExe!,
                        Args: ["-m", "freefall.cli", "mcp"],
                        Env: new Dictionary<string, string>
                        {
                            ["FREEFALL_PORT"] = Settings.BrainPort.ToString(),
                            ["PYTHONUTF8"] = "1"
                        });
                    await _acp.ResetSessionAsync(RepoRoot!, [mcp]);
                    var modelToSet = string.IsNullOrWhiteSpace(Settings.AcpModel) ? "gemini-4-neon" : Settings.AcpModel;
                    try { await _acp.SetConfigOptionAsync("model", modelToSet); } catch { }
                    try { await _acp.SetConfigOptionAsync("thought_level", baseThought); } catch { }
                    _acpTurnsSinceReset = 0;
                }
                catch { }
            }

            if (appliedOverride)
            {
                try { await _acp.SetConfigOptionAsync("thought_level", thoughtOverride!); } catch { }
            }

            // Capture fresh 720p frame synchronously BEFORE prompting so coordinates match the latest screen
            await CaptureAndPushFrameAsync(force: true, pushElements: false);
            var modeGuide = BuildAcpModeInstructions();
            _activeTaskPrompt = text;
            _activeTaskThoughtOverride = thoughtOverride;
            _acpTurnActive = true;
            _activeTurnCts?.Dispose();
            _activeTurnCts = new CancellationTokenSource();
            var turnCt = _activeTurnCts.Token;

            var replyBuf = new System.Text.StringBuilder();
            void OnChunk(string c) => replyBuf.Append(c);
            _acp.TextChunkReceived += OnChunk;
            string stopReason = "end_turn";
            try
            {
                stopReason = await _acp.PromptAsync(text, modeGuide, _lastFrame?.JpegBytes, turnCt);
                _acpTurnsSinceReset++;
                ActivityAppended?.Invoke($"[ACP] turno concluído ({stopReason})");
            }
            catch (OperationCanceledException)
            {
                stopReason = "cancelled";
                ActivityAppended?.Invoke("[ACP] turno interrompido.");
            }
            finally
            {
                _acp.TextChunkReceived -= OnChunk;
                _acpTurnActive = false;
                if (appliedOverride && _acp is { IsRunning: true })
                {
                    var restoreTo = string.IsNullOrWhiteSpace(Settings.AcpThoughtLevel) ? "low" : Settings.AcpThoughtLevel;
                    try { await _acp.SetConfigOptionAsync("thought_level", restoreTo); } catch { }
                }
            }

            if (stopReason == "cancelled")
                return;

            var finalReply = replyBuf.ToString().Trim();
            if (!string.IsNullOrEmpty(finalReply))
            {
                _recentRecaps.Enqueue($"Usuário: {text} -> Skydive: {(finalReply.Length > 90 ? finalReply[..90] + "…" : finalReply)}");
                while (_recentRecaps.Count > 3) _recentRecaps.Dequeue();
                try { File.AppendAllText(_logPath, $"[{DateTime.Now:HH:mm:ss}] Skydive: {finalReply}{Environment.NewLine}"); } catch { }
                if (IsPanelHidden)
                    SubtitleEmitted?.Invoke("Skydive", finalReply);
                if (Settings.SpeakReplies)
                    _speech.Speak(finalReply);
            }

            EmitStatus("Concluído", CompanionVisualState.Done);
        }
        catch (Exception ex)
        {
            _acpTurnActive = false;
            ActivityAppended?.Invoke($"Erro Antigravity ACP: {ex.Message}");
            EmitStatus("Erro", CompanionVisualState.Error);
        }
    }

    private string BuildAcpModeInstructions()
    {
        var fgApp = UiaService.GetForegroundAppName(PrivateTarget?.ProcessName) ?? "desconhecida";
        var desktopWindows = UiaService.ListDesktopWindows((uint)Environment.ProcessId, includeMinimized: true);
        var winSb = new System.Text.StringBuilder();
        winSb.AppendLine($"Janela em foco agora: {fgApp}");
        if (_recentRecaps.Count > 0)
        {
            winSb.AppendLine("Resumo dos últimos turnos:");
            foreach (var r in _recentRecaps) winSb.AppendLine($"- {r}");
        }
        winSb.AppendLine("Janelas abertas/minimizadas no Windows agora:");
        foreach (var w in desktopWindows.Take(20))
        {
            var state = w.IsMinimized ? "minimizada" : "visível";
            var adminTag = w.IsElevated ? " · ADMIN/UIPI bloqueia teclas/cliques internos" : "";
            var title = w.Title.Length > 60 ? w.Title[..60] + "…" : w.Title;
            winSb.AppendLine($"- [{state}{adminTag}] {w.ProcessName} — \"{title}\"");
        }
        var desktopContext = winSb.ToString().TrimEnd();

        const string coreGuidance =
            "Você é o Skydive, um agente autônomo rápido e inteligente para Windows 11 capaz de operar qualquer aplicativo com qualidade profissional. " +
            "Entenda a intenção real do usuário mesmo com pequenos desvios de voz. " +
            "PRINCÍPIOS UNIVERSAIS E VELOCIDADE: " +
            "(1) Escolha o melhor mecanismo para cada objetivo: combine controle visual (`freefall_act`, `freefall_elements`, `freefall_observe`), terminal/CLI/automação nativa (`run_command`), pesquisa web (`search_web`) e skills instaladas (`Available skills`). " +
            "Para alternar/restaurar qualquer janela ou abrir apps, use `open \"Nome\"` no `freefall_act` (leva 50 ms) — NUNCA escreva scripts PowerShell `Add-Type EnumWindows` só para focar uma janela! " +
            "Nunca chute cliques em ícones minúsculos nem invente referências reais/visuais de cabeça quando CLI, automação/API, skills ou pesquisa entregarem resultado superior. " +
            "(2) LATÊNCIA (CRÍTICO!): mantenha `observe=False` (padrão) em ações determinísticas (`open`, `press`, `type`, cliques simples) — passar `observe=True` salva `media_0.jpg` e adiciona +10s extras! Só passe `observe=True` ou chame `freefall_observe` quando precisar inspecionar um passo intermediário incerto ou o resultado final de uma criação visual. " +
            "(3) CONTRATO DO `freefall_act`: passe SEMPRE `coordinate_space=\"norm1000\"` (grade `0..1000`, `0 0` topo esquerdo, `1000 1000` base direita; barra de tarefas `Y ≈ 975`; `freefall_elements()` já traz `norm_center: [nx, ny]`). " +
            "Verbos válidos: `click X Y [left|right]`, `double X Y`, `move X Y`, `drag X1 Y1 X2 Y2`, `scroll X Y DX DY` (DY > 0 desce/rola para baixo, DY < 0 sobe/rola para cima; ex: `scroll 500 500 0 600`), `type \"texto\"`, `press tecla`, `hold tecla`, `release tecla`, `open \"App ou URL\"`, `wait MS` (não existem `rclick`, `dclick` nem `printscreen`). " +
            "(4) Agrupe passos determinísticos numa única chamada `freefall_act`. Para janelas marcadas `ADMIN/UIPI`, o Windows bloqueia entrada sintética dentro delas — abra uma nova janela normal ou use `run_command`/avise sobre `skydive-admin.cmd`. " +
            "(5) Nunca clique na janela do Antigravity IDE para tentar alterar o esforço/modelo do próprio Skydive — o Skydive gerencia isso nativamente por voz ou pelo seletor do painel. Responda em português em 1 frase curta e honesta somente após executar de verdade.";

        return CurrentMode switch
        {
            AgentMode.Guide =>
                $"[Skydive Windows · Modo GUIDE — NUNCA clique nem digite]\n{desktopContext}\n" +
                coreGuidance + " " +
                "No modo Guide use APENAS `freefall_observe`, `freefall_elements` e `freefall_draw(..., coordinate_space=\"norm1000\")` " +
                "(`point X Y \"texto\"`, `circle X Y R \"texto\"`, `arrow X1 Y1 X2 Y2 \"texto\"`, `box X Y W H`, `step 1 X Y \"passo\"`, `answer \"resumo\"`). NUNCA chame `freefall_act`.",

            AgentMode.Background =>
                $"[Skydive Windows · Modo BACKGROUND no app '{PrivateTarget?.ProcessName}']\n{desktopContext}\n" +
                coreGuidance + " " +
                "Prefira comandos UIA de elemento (`press #N`, `type #N \"texto\"`).",

            AgentMode.Drive =>
                $"[Skydive Windows · Modo DRIVE (controle real)]\n{desktopContext}\n" +
                coreGuidance + " " +
                "Exemplos: `freefall_act(lines=['click 405 975'], coordinate_space='norm1000')`, `open \"Chrome\"`, `type \"texto\"`, `press ctrl+t`, `press win+d`, `drag 250 300 650 700`.",

            _ =>
                $"[Skydive Windows · Modo DRY-RUN (simulação)]\n{desktopContext}\n" +
                coreGuidance
        };
    }

    private async Task<string?> OnAcpPermissionRequestedAsync(AcpPermissionRequest req)
    {
        var decision = AcpPermissionPolicy.Evaluate(req, requireAllConfirmations: Settings.ConfirmationsEnabled);
        if (decision is AcpPermissionDecision.AllowAlways or AcpPermissionDecision.AllowOnce)
            return AcpPermissionPolicy.SelectOptionId(req.Options, decision);

        // Destructive/sensitive command (or write tool in Conservative mode) asks via ConfirmPillWindow
        var approved = await ShowConfirmPillAsync($"Confirmar ação sensível: {req.ToolTitle}", 45);
        return AcpPermissionPolicy.SelectOptionId(req.Options, decision, userApproved: approved);
    }

    public void StartVoicePushToTalk()
    {
        if (_audio.IsRecording) return;
        _speech.Stop();
        try
        {
            _audio.Start(enableAutoVad: true, preferredSampleRate: 48000);
            VoiceRecordingUpdated?.Invoke(true);
            EmitStatus($"Ouvindo ({_audio.ActiveDeviceName}) — fale agora...", CompanionVisualState.Listening);
            ActivityAppended?.Invoke($"Microfone ativo (WASAPI 32-bit float): {_audio.ActiveDeviceName} ({_audio.ActiveSampleRate} Hz, {_audio.ActiveChannels}ch · STT {Settings.SttProvider}). Fale naturalmente — envio automático após pausa (~0,8s) ou clique ⏹.");
        }
        catch (Exception ex)
        {
            ActivityAppended?.Invoke($"Erro no microfone: {ex.Message}");
        }
    }

    public void ToggleContinuousVoice()
    {
        if (_continuousVoice)
        {
            _continuousVoice = false;
            _audio.Stop();
            ContinuousVoiceUpdated?.Invoke(false);
            VoiceRecordingUpdated?.Invoke(false);
            VoiceLevelChanged?.Invoke(0f);
            _overlay.SetVoiceLevel(0);
            EmitStatus("Voz contínua desligada", CompanionVisualState.Idle);
            ActivityAppended?.Invoke("Voz contínua (mãos livres) desativada.");
        }
        else
        {
            _speech.Stop();
            try
            {
                _continuousVoice = true;
                _audio.Start(enableAutoVad: true, preferredSampleRate: 48000);
                ContinuousVoiceUpdated?.Invoke(true);
                VoiceRecordingUpdated?.Invoke(true);
                EmitStatus("Voz contínua ativa — pode falar!", CompanionVisualState.Listening);
                ActivityAppended?.Invoke($"Voz contínua ativada (WASAPI 32-bit float): {_audio.ActiveDeviceName} ({_audio.ActiveSampleRate} Hz, {_audio.ActiveChannels}ch · STT {Settings.SttProvider}). Basta falar e pausar ~0,8s.");
            }
            catch (Exception ex)
            {
                _continuousVoice = false;
                ActivityAppended?.Invoke($"Erro ao ativar voz contínua: {ex.Message}");
            }
        }
    }

    public async Task StopVoicePushToTalkAsync()
    {
        if (!_audio.IsRecording) return;
        _continuousVoice = false;
        ContinuousVoiceUpdated?.Invoke(false);
        var flushed = _audio.StopAndFlush();
        VoiceRecordingUpdated?.Invoke(false);
        VoiceLevelChanged?.Invoke(0f);
        _overlay.SetVoiceLevel(0);

        if (_liveActive) return;

        if (flushed is not null)
        {
            await HandleSpokenUtteranceAsync(flushed);
            return;
        }

        EmitStatus("Pronto", CompanionVisualState.Idle);
    }

    private void OnSpeechDetectedChanged(bool speaking)
    {
        if (!_audio.IsRecording || _liveActive) return;
        if (speaking)
            EmitStatus(IsAgentBusy ? "🎙 Ouvindo você (enquanto age)..." : "🎙 Falando...", CompanionVisualState.Listening);
        else if (!IsAgentBusy)
            EmitStatus(_continuousVoice ? "Voz contínua ativa — pode falar!" : $"Ouvindo ({_audio.ActiveDeviceName})...",
                CompanionVisualState.Listening);
    }

    private static bool IsFillerNoise(string text)
    {
        var clean = text.Trim().TrimEnd('.', ',', '!', '?', '…');
        if (clean.Length <= 1) return true;
        return FillerNoises.Contains(clean);
    }

    private async Task HandleSpokenUtteranceAsync(VadUtterance utterance)
    {
        if (utterance.Pcm16.Length < utterance.SampleRate * 2 / 10)
            return;

        // Single-shot mic closes after utterance; continuous mic STAYS 100% LIVE while agent works!
        if (!_continuousVoice)
        {
            _audio.Stop();
            VoiceRecordingUpdated?.Invoke(false);
            VoiceLevelChanged?.Invoke(0f);
            _overlay.SetVoiceLevel(0);
        }

        await _sttGate.WaitAsync();
        string text;
        bool isInstant;
        string backend;
        try
        {
            if (!IsAgentBusy)
                EmitStatus($"Transcrevendo ({Settings.SttProvider})...", CompanionVisualState.Thinking);

            (text, isInstant, backend) = await BrainControlClient.TranscribeAsync(
                Settings.BrainPort, utterance.Pcm16, utterance.SampleRate);
        }
        catch (Exception ex)
        {
            ActivityAppended?.Invoke($"Erro na transcrição de voz: {ex.Message}");
            if (!IsAgentBusy) EmitStatus("Erro de voz", CompanionVisualState.Error);
            return;
        }
        finally
        {
            _sttGate.Release();
        }

        var sttTag = string.IsNullOrEmpty(backend) ? Settings.SttProvider : backend;
        if (string.IsNullOrWhiteSpace(text) || IsFillerNoise(text))
        {
            if (!IsAgentBusy)
            {
                EmitStatus(_continuousVoice ? "Voz contínua ativa — pode falar!" : "Pronto",
                    _continuousVoice ? CompanionVisualState.Listening : CompanionVisualState.Idle);
            }
            return;
        }

        ActivityAppended?.Invoke(
            $"Você (voz · {sttTag} · {utterance.DurationSeconds:F1}s · {utterance.PeakDb:F0} dBFS): {text}");
        if (IsPanelHidden)
            SubtitleEmitted?.Invoke("Você", text);

        // Instant hands-free VOICE STOP: interrupts active action/thought without turning off continuous mic!
        if (VoiceStopRegex.IsMatch(text))
        {
            await EmergencyStopAsync("voice-stop");
            return;
        }

        // Instant self-control commands for Skydive itself (hide, show, move to corner, stop continuous, quit)
        if (await TryHandleSelfControlAsync(text))
            return;

        // Voice control of Skydive's own model/effort (permanent OR one-shot per request!)
        var (handledEffort, effectiveText, thoughtOverride) = await TryHandleEffortDirectiveAsync(text);
        if (handledEffort)
            return;

        // Instant <20 ms media, window, and single-app commands — execute immediately even while Neon is busy!
        if (TryHandleFastLocalCommand(effectiveText))
            return;

        await EnqueueOrRunCommandAsync(effectiveText, isInstant && thoughtOverride is null, thoughtOverride);
    }

    public async Task ToggleLiveModeAsync()
    {
        if (_brain is null || !_brain.IsConnected) return;
        if (_liveActive)
        {
            _audio.Stop();
            _playback.Clear();
            await _brain.SendLiveStopAsync();
            _liveActive = false;
            LiveStateUpdated?.Invoke(false);
            VoiceRecordingUpdated?.Invoke(false);
            VoiceLevelChanged?.Invoke(0f);
            _overlay.SetVoiceLevel(0);
            EmitStatus("Live encerrado", CompanionVisualState.Idle);
            ActivityAppended?.Invoke("Modo ● Live (tempo real) encerrado.");
        }
        else
        {
            try
            {
                _speech.Stop();
                _playback.Clear();
                if (_continuousVoice)
                {
                    _continuousVoice = false;
                    ContinuousVoiceUpdated?.Invoke(false);
                }
                _audio.Stop();
                _audio.Start(enableAutoVad: false, preferredSampleRate: 24000);
                _playback.EnsureStarted(24000);
                await _brain.SendLiveStartAsync(Settings.LiveProvider, speak: true, allowCloud: true);
                _liveActive = true;
                LiveStateUpdated?.Invoke(true);
                VoiceRecordingUpdated?.Invoke(true);
                EmitStatus("● Live (tempo real · ouvindo + vendo)", CompanionVisualState.Listening);
                ActivityAppended?.Invoke($"Modo ● Live ativado ({Settings.LiveProvider}, áudio+vídeo em tempo real + voz neural). Pode falar naturalmente!");
            }
            catch (Exception ex)
            {
                _audio.Stop();
                _playback.Clear();
                VoiceRecordingUpdated?.Invoke(false);
                ActivityAppended?.Invoke($"Não foi possível iniciar Live mode: {ex.Message}");
            }
        }
    }

    public async Task EmergencyStopAsync(string reason = "escape")
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 1) return;
        try
        {
            var isHardEscape = reason == "escape";
            var isVoiceStop = reason == "voice-stop";
            while (_commandQueue.TryDequeue(out _)) { }
            _speech.Stop();
            _playback.Clear();
            if (isHardEscape)
            {
                _continuousVoice = false;
                ContinuousVoiceUpdated?.Invoke(false);
                _audio.Stop();
                VoiceRecordingUpdated?.Invoke(false);
                VoiceLevelChanged?.Invoke(0f);
            }
            _execCts?.Cancel();
            _activeTurnCts?.Cancel();
            _executingDriveInput = false;
            Interlocked.Exchange(ref _lastDriveInputUtcTicks, 0);
            _directBusy = false;
            _acpTurnActive = false;

            var released = _executor.ReleaseAllHeld();
            List<string> ids;
            lock (_activeCmdIds) { ids = [.. _activeCmdIds]; _activeCmdIds.Clear(); }

            if (_acp is { IsRunning: true })
            {
                try { await _acp.CancelTurnAsync(); } catch { }
            }
            if (_brain is { IsConnected: true })
            {
                var scope = reason == "user-input" ? "user-input" : "escape";
                try { await _brain.SendInputNackAsync(scope, ids, released); } catch { }
                if (isHardEscape && _liveActive)
                {
                    _liveActive = false;
                    LiveStateUpdated?.Invoke(false);
                    try { await _brain.SendLiveStopAsync(); } catch { }
                }
            }

            if (isHardEscape || isVoiceStop)
                _overlay.ClearAllDrawings();

            if (isVoiceStop)
            {
                EmitStatus(_continuousVoice ? "Parado por voz · ouvindo..." : "Parado por voz",
                    _continuousVoice ? CompanionVisualState.Listening : CompanionVisualState.Paused);
                ActivityAppended?.Invoke("🛑 Parado por comando de voz.");
            }
            else if (isHardEscape)
            {
                EmitStatus("Parado (Esc 2x)", CompanionVisualState.Paused);
                ActivityAppended?.Invoke("Parada de emergência (Esc 2x).");
            }
            else
            {
                EmitStatus("Pausado (você assumiu o controle)", CompanionVisualState.Paused);
                ActivityAppended?.Invoke("Pausado: controle devolvido ao usuário.");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _stopping, 0);
        }
    }

    private void OnMonitorDecision(MonitorDecision decision)
    {
        switch (decision)
        {
            case MonitorDecision.ClearDrawings:
                _speech.Stop();
                _overlay.ClearAllDrawings();
                if (_brain is { IsConnected: true })
                    _ = _brain.SendDrawEventAsync("cleared", by: "user");
                break;

            case MonitorDecision.KillAll:
                _ = EmergencyStopAsync("escape");
                break;

            case MonitorDecision.UserTakeover:
                _ = EmergencyStopAsync("user-input");
                break;
        }
    }

    private void OnAudioChunkCaptured(byte[] pcm16, float rms)
    {
        _overlay.SetVoiceLevel(rms);
        VoiceLevelChanged?.Invoke(rms);
        if (_liveActive && pcm16.Length > 0 && _brain is { IsConnected: true })
        {
            var seq = Interlocked.Increment(ref _audioSeq);
            _ = _brain.SendBinaryAsync(MediaKind.AudioIn, seq, pcm16);
        }
    }

    private void WireBrainEvents(BrainClient client)
    {
        client.LabelUpdated += lbl =>
        {
            var st = lbl.Label switch
            {
                "Thinking" => CompanionVisualState.Thinking,
                "Working" => CompanionVisualState.Working,
                "Paused" => CompanionVisualState.Paused,
                "Waiting for you" => CompanionVisualState.Paused,
                "Listening" => _audio.IsRecording ? CompanionVisualState.Listening : CompanionVisualState.Idle,
                _ => CompanionVisualState.Idle
            };
            if (lbl.Label is "Listening" or "Paused")
            {
                _directBusy = false;
                _executor.ReleaseAllHeld();
            }
            EmitStatus(lbl.Detail is { Length: > 0 } ? $"{lbl.Label} · {lbl.Detail}" : lbl.Label, st);
        };

        client.SafetyStarted += ss =>
        {
            if (ss.Target is { } t)
                _overlay.MoveCompanionToFramePoint(t.X, t.Y, _lastFrame, "Verificando...");
        };

        client.CommandsReceived += cmds => _ = HandleCommandsAsync(client, cmds);

        client.ConfirmRequested += req => _ = HandleConfirmRequestAsync(client, req);

        client.Said += say =>
        {
            ActivityAppended?.Invoke($"Skydive: {say.Text}");
            if (IsPanelHidden)
                SubtitleEmitted?.Invoke("Skydive", say.Text);
            if (Settings.SpeakReplies)
                _speech.Speak(say.Text);
        };

        client.ErrorReceived += err =>
        {
            if (err.Code == "instant" && CurrentEngine == EngineKind.AntigravityAcp
                && !string.IsNullOrWhiteSpace(_lastInstantPrompt))
            {
                var escalate = _lastInstantPrompt;
                _lastInstantPrompt = null;
                _directBusy = false;
                ActivityAppended?.Invoke($"Atalho rápido não aplicável; encaminhando para Antigravity Ultra: \"{escalate}\"");
                _ = SubmitToAntigravityAcpAsync(escalate);
                return;
            }
            ActivityAppended?.Invoke($"[erro:{err.Code}] {err.Message}");
            EmitStatus($"Erro: {err.Code}", CompanionVisualState.Error);
        };

        client.InkDrawReceived += ink => _overlay.RenderInk(ink, _lastFrame);

        client.LiveStateChanged += ls =>
        {
            _liveActive = ls.On;
            LiveStateUpdated?.Invoke(ls.On);
            if (!ls.On)
            {
                _playback.Clear();
                if (!_continuousVoice)
                {
                    _audio.Stop();
                    VoiceRecordingUpdated?.Invoke(false);
                    VoiceLevelChanged?.Invoke(0f);
                }
            }
            if (!string.IsNullOrEmpty(ls.Error))
                ActivityAppended?.Invoke($"[Live] {ls.Error}");
        };

        client.LiveTranscriptReceived += lt =>
        {
            if (string.IsNullOrWhiteSpace(lt.Text)) return;
            if (string.Equals(lt.Role, "user", StringComparison.OrdinalIgnoreCase))
            {
                _playback.Clear(); // Instant barge-in when user starts speaking over Live voice
                if (IsPanelHidden) SubtitleEmitted?.Invoke("Você · Live", lt.Text);
                if (lt.Final == true)
                {
                    ActivityAppended?.Invoke($"[Live:você] {lt.Text}");
                    _ = TryHandleSelfControlAsync(lt.Text);
                }
            }
            else
            {
                if (IsPanelHidden) SubtitleEmitted?.Invoke("Skydive · Live", lt.Text);
                if (lt.Final == true)
                    ActivityAppended?.Invoke($"[Live:skydive] {lt.Text}");
            }
        };

        client.VoiceOutReceived += frame => _playback.EnqueuePcm24k(frame.Payload.ToArray());

        client.AxQueryReceived += q => _ = HandleAxQueryAsync(client, q);

        client.Disconnected += reason =>
        {
            _directBusy = false;
            _acpTurnActive = false;
            EmitStatus($"Desconectado ({reason})", CompanionVisualState.Error);
        };
    }

    private async Task HandleCommandsAsync(BrainClient client, CommandsData batch)
    {
        _execCts?.Cancel();
        _execCts = new CancellationTokenSource();
        var ct = _execCts.Token;

        if (!_acpTurnActive) _directBusy = true;
        var results = new List<CommandResult>();
        try
        {
            foreach (var wc in batch.Cmds)
            {
                ct.ThrowIfCancellationRequested();
                lock (_activeCmdIds) _activeCmdIds.Add(wc.CmdId);

                if (!CommandLineParser.TryParse(wc.Line, out var parsed, out var parseErr) || parsed is null)
                {
                    results.Add(new CommandResult(wc.CmdId, false, client.SessionNowSeconds, Error: $"bad_command: {parseErr}"));
                    continue;
                }

                if (parsed.Category == CommandCategory.Draw)
                {
                    AxElementInfo? elInfo = null;
                    if (parsed.ElementId is { } elN) _uia.TryGetCachedElement(elN, out elInfo);
                    _overlay.RenderDrawCommand(parsed, _lastFrame, elInfo);
                    results.Add(new CommandResult(wc.CmdId, true, client.SessionNowSeconds, Observed: new() { ["via"] = "overlay" }));
                    continue;
                }

                // Allow AI `open "Skydive"` to cleanly show our own floating panel instead of failing!
                if (parsed.Verb == "open" && parsed.Text is { Length: > 0 } openTxt
                    && WindowsAppResolver.Compact(openTxt) is "skydive" or "skydave" or "skydiva")
                {
                    IsPanelHidden = false;
                    PanelActionRequested?.Invoke("show");
                    results.Add(new CommandResult(wc.CmdId, true, client.SessionNowSeconds, Observed: new() { ["via"] = "panel-show" }));
                    ActivityAppended?.Invoke("[ação] open \"Skydive\" (panel-show)");
                    continue;
                }

                if (wc.Target is { } tgt)
                    _overlay.MoveCompanionToFramePoint(tgt.X, tgt.Y, _lastFrame, parsed.Verb);
                else if (parsed.X.HasValue && parsed.Y.HasValue)
                    _overlay.MoveCompanionToFramePoint(parsed.X.Value, parsed.Y.Value, _lastFrame, parsed.Verb);

                var effectiveMode = wc.Mode is not null ? AgentModeExtensions.ParseWire(wc.Mode) : CurrentMode;
                var isPhysicalDrive = effectiveMode == AgentMode.Drive
                    && parsed.Category is CommandCategory.Action or CommandCategory.ElementAction
                    && parsed.Verb is not ("wait" or "open" or "copy");

                if (isPhysicalDrive)
                    _executingDriveInput = true;
                CommandResult res;
                try
                {
                    res = await _executor.ExecuteAsync(
                        wc, parsed, effectiveMode, Settings.DriveConsent,
                        _lastFrame, PrivateTarget?.Handle ?? 0, client.SessionNowSeconds, ct);
                }
                finally
                {
                    if (isPhysicalDrive)
                    {
                        Interlocked.Exchange(ref _lastDriveInputUtcTicks, DateTime.UtcNow.Ticks);
                        _executingDriveInput = false;
                    }
                }
                results.Add(res);

                if (res.Ok)
                    ActivityAppended?.Invoke($"[ação] {wc.Line} ({res.Observed?.GetValueOrDefault("via") ?? "ok"})");
                else
                    ActivityAppended?.Invoke($"Comando '{wc.Line}' recusado: {res.Error}");
            }
        }
        catch (OperationCanceledException)
        {
            // Handled by EmergencyStopAsync / nack
        }
        finally
        {
            lock (_activeCmdIds) _activeCmdIds.Clear();
            if (!_acpTurnActive) _directBusy = false;
        }

        if (results.Count > 0 && client.IsConnected)
        {
            // Let Windows paint the post-action UI, then push a fresh frame BEFORE returning results
            // so freefall_act's automatic post-action screenshot always reflects the new screen state!
            var hadNonDraw = results.Any(r => r.Ok && r.Observed?.GetValueOrDefault("via")?.ToString() != "overlay");
            if (hadNonDraw)
            {
                try { await Task.Delay(180); } catch { }
                await CaptureAndPushFrameAsync(force: true, pushElements: false);
            }
            await client.SendCommandResultsAsync(results);
        }
    }

    private async Task HandleConfirmRequestAsync(BrainClient client, ConfirmRequestData req)
    {
        // In Fluid mode (ConfirmationsEnabled = false), hard deny rules in SafetyGate still block destructive commands
        // outright; only close shortcuts (Alt+F4 / Ctrl+W) reach here — auto-approve them so closing windows flows smoothly.
        if (!Settings.ConfirmationsEnabled && IsCloseShortcutConfirm(req.Summary))
        {
            if (client.IsConnected)
                await client.SendConfirmReplyAsync(req.ConfirmId, true);
            return;
        }
        var approved = await ShowConfirmPillAsync(req.Summary, req.CountdownS);
        if (client.IsConnected)
            await client.SendConfirmReplyAsync(req.ConfirmId, approved);
    }

    private static bool IsCloseShortcutConfirm(string summary)
    {
        if (string.IsNullOrWhiteSpace(summary)) return false;
        var s = summary.Trim().ToLowerInvariant();
        return s.Contains("alt+f4") || s.Contains("option+f4")
            || s.Contains("ctrl+w") || s.Contains("control+w")
            || s.Contains("ctrl+f4") || s.Contains("control+f4")
            || s.Contains("ctrl+q") || s.Contains("control+q");
    }

    private static string CompactToolTitle(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "tool";
        var oneLine = Regex.Replace(raw.Trim(), @"\s+", " ");
        return oneLine.Length <= 110 ? oneLine : oneLine[..107] + "...";
    }

    private Task<bool> ShowConfirmPillAsync(string summary, double countdownSeconds)
    {
        var compact = CompactToolTitle(summary);
        ActivityAppended?.Invoke($"[permissão] Solicitada: {compact}");
        var tcs = new TaskCompletionSource<bool>();
        _dispatcher.Invoke(async () =>
        {
            var pill = new ConfirmPillWindow(compact, countdownSeconds);
            pill.Show();
            var approved = await pill.WaitForDecisionAsync();
            ActivityAppended?.Invoke(approved ? "[permissão] Aprovada pelo usuário." : "[permissão] Recusada/expirada.");
            tcs.TrySetResult(approved);
        });
        return tcs.Task;
    }

    private Task HandleAxQueryAsync(BrainClient client, AxQueryData q) =>
        Task.Run(async () =>
        {
            var frame = _lastFrame;
            if (frame is null) return;
            var ownPid = (uint)Environment.ProcessId;
            var hwnd = PrivateTarget?.Handle ?? NativeMethods.GetForegroundWindow();
            if (PrivateTarget is null && hwnd != 0)
            {
                NativeMethods.GetWindowThreadProcessId(hwnd, out var fgPid);
                if (fgPid == ownPid)
                    hwnd = UiaService.ListVisibleWindows(ownPid).FirstOrDefault()?.Handle ?? hwnd;
            }
            var scaleX = (double)frame.Width / Math.Max(1, frame.SourceRect.Width);
            var scaleY = (double)frame.Height / Math.Max(1, frame.SourceRect.Height);
            var table = _uia.ReadElementTable(hwnd, frame.Seq, frame.Width, frame.Height, frame.SourceRect, scaleX, scaleY);
            string? app = PrivateTarget?.ProcessName;
            if (app is null && hwnd != 0)
            {
                NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
                app = NativeMethods.GetProcessName(pid);
            }
            await client.SendEventAsync("ax.result", new AxResultData(
                QueryId: q.QueryId,
                App: app,
                Elements: table?.Elements ?? [],
                Frame: [frame.Width, frame.Height]));
        });

    private async Task CaptureLoopAsync(CancellationToken ct)
    {
        var uiaTick = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                CaptureAndPushFrame(force: false, pushElements: (uiaTick++ % 3) == 0);
            }
            catch { }
            try { await Task.Delay(_liveActive ? 900 : 450, ct); } catch { break; }
        }
    }

    private void CaptureAndPushFrame(bool force, bool pushElements = true) =>
        _ = Task.Run(() => CaptureAndPushFrameAsync(force, pushElements));

    private async Task CaptureAndPushFrameAsync(bool force, bool pushElements = true)
    {
        var client = _brain;
        if (client is null || !client.IsConnected) return;

        var frame = _capture.Capture(client.SessionNowSeconds, PrivateTarget?.Handle ?? 0, forceEmit: force);
        if (frame is null) return;
        _lastFrame = frame;

        var meta = new FrameMetaData(
            Seq: frame.Seq,
            Width: frame.Width,
            Height: frame.Height,
            Display: frame.DisplayId,
            Scale: frame.Scale,
            Region: PrivateTarget is not null
                ? [frame.SourceRect.Left, frame.SourceRect.Top, frame.SourceRect.Width, frame.SourceRect.Height]
                : null,
            Captured: frame.CapturedAtSeconds);

        try
        {
            await client.SendEventAsync("media.frame.meta", meta);
            await client.SendBinaryAsync(MediaKind.ScreenFrame, frame.Seq, frame.JpegBytes, frame.CapturedAtSeconds);

            // Push client state (pointer, held keys, frontmost app, ax_focus)
            NativeMethods.GetCursorPos(out var pt);
            var fgApp = UiaService.GetForegroundAppName(PrivateTarget?.ProcessName);
            var focus = _uia.GetFocusedElementInfo(PrivateTarget?.ProcessName);
            await client.SendEventAsync("client.state", new ClientStateData(
                Held: _executor.HeldSummary,
                Pointer: new PointCoord(pt.X, pt.Y),
                FrontmostApp: fgApp,
                DriveConsent: Settings.DriveConsent,
                AxFocus: focus));

            // In Private mode, push live UIA element table so #N commands work natively
            if (pushElements && PrivateTarget is not null)
            {
                var sx = (double)frame.Width / Math.Max(1, frame.SourceRect.Width);
                var sy = (double)frame.Height / Math.Max(1, frame.SourceRect.Height);
                var table = _uia.ReadElementTable(PrivateTarget.Handle, frame.Seq, frame.Width, frame.Height, frame.SourceRect, sx, sy);
                if (table is not null)
                    await client.SendEventAsync("ax.elements", table);
            }
        }
        catch { }
    }

    private void EmitStatus(string text, CompanionVisualState visual)
    {
        StatusChanged?.Invoke(text, visual);
        _overlay.SetCompanionState(visual, visual is CompanionVisualState.Idle ? null : text);
    }

    public async ValueTask DisposeAsync()
    {
        _captureCts?.Cancel();
        _execCts?.Cancel();
        _executor.ReleaseAllHeld();
        _monitor.Dispose();
        _audio.Dispose();
        _playback.Dispose();
        _speech.Dispose();
        if (_acp is not null) await _acp.DisposeAsync();
        if (_brain is not null) await _brain.DisposeAsync();
        _brainProc?.Dispose();
    }
}
