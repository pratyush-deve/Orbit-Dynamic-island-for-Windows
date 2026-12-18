using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Orbit.Core;
using SherpaOnnx;

namespace Orbit.Services.Voice;

/// <summary>
/// Dedicated offline streaming speech-to-text service powered by Sherpa-ONNX (OnlineRecognizer / OnlineStream)
/// running in-process on CPU with contextual hotword biasing and built-in endpoint detection.
/// </summary>
public sealed class SherpaOnnxTranscriptionService : ISherpaTranscriptionService
{
    private const string LogCategory = "SHERPA_SERVICE";
    private const int SampleRate = 16000;
    private const int FeatureDim = 80;

    private static readonly (Regex Pattern, string Replacement)[] VocabularyCasingRules = BuildVocabularyCasingRules();

    private readonly ISherpaModelManager _modelManager;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly object _sessionSync = new();

    private OnlineRecognizer? _recognizer;
    private string _loadedModelName = "None";

    private Channel<float[]>? _audioChannel;
    private CancellationTokenSource? _sessionCts;
    private Task<string>? _consumerTask;
    private volatile string _currentPartialTranscript = string.Empty;
    private bool _disposed;

    public bool IsModelLoaded => _recognizer != null && !_disposed;
    public string LoadedModelName => _loadedModelName;
    public string CurrentPartialTranscript => _currentPartialTranscript;

    public event EventHandler<string>? PartialTranscriptUpdated;
    public event EventHandler<string>? EndpointDetected;
    public event EventHandler<string>? UtteranceFinalized;

    private volatile bool _isContinuousMode;

    public SherpaOnnxTranscriptionService(ISherpaModelManager modelManager)
    {
        _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (IsModelLoaded) return;

        await _initLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsModelLoaded || _disposed) return;

            var sw = Stopwatch.StartNew();
            OrbitLogger.Info(LogCategory, $"Initializing Sherpa-ONNX streaming recognizer ({_modelManager.ModelName})...");

            SherpaModelAssets assets = await _modelManager.EnsureModelAvailableAsync(cancellationToken).ConfigureAwait(false);

            OnlineRecognizer recognizer = await Task.Run(() => CreateRecognizerWithFallback(assets), cancellationToken).ConfigureAwait(false);

            _recognizer = recognizer;
            _loadedModelName = _modelManager.ModelName;
            sw.Stop();

            OrbitLogger.Info(LogCategory, $"Sherpa-ONNX recognizer ({_loadedModelName}) initialized on CPU in {sw.ElapsedMilliseconds}ms.");
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static OnlineRecognizer CreateRecognizerWithFallback(SherpaModelAssets assets)
    {
        int threads = Math.Clamp(Environment.ProcessorCount / 4, 2, 4);

        OnlineRecognizerConfig BuildConfig(bool includeHotwords)
        {
            var config = new OnlineRecognizerConfig();
            config.FeatConfig.SampleRate = SampleRate;
            config.FeatConfig.FeatureDim = FeatureDim;

            config.ModelConfig.Transducer.Encoder = assets.EncoderPath;
            config.ModelConfig.Transducer.Decoder = assets.DecoderPath;
            config.ModelConfig.Transducer.Joiner = assets.JoinerPath;
            config.ModelConfig.Tokens = assets.TokensPath;
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.NumThreads = threads;
            config.ModelConfig.Debug = 0;
            config.ModelConfig.ModelType = "zipformer";
            config.ModelConfig.ModelingUnit = "bpe";
            config.ModelConfig.BpeVocab = includeHotwords ? assets.BpeVocabPath : string.Empty;

            config.DecodingMethod = includeHotwords ? "modified_beam_search" : "greedy_search";
            config.MaxActivePaths = 4;
            config.HotwordsFile = includeHotwords ? assets.HotwordsPath : string.Empty;
            config.HotwordsScore = 1.5f;

            config.EnableEndpoint = 1;
            config.Rule1MinTrailingSilence = 3.0f;
            config.Rule2MinTrailingSilence = 1.35f;
            config.Rule3MinUtteranceLength = 20.0f;

            return config;
        }

        try
        {
            var config = BuildConfig(includeHotwords: true);
            var recognizer = new OnlineRecognizer(config);
            if (ValidateRecognizerNativeHandle(recognizer))
            {
                OrbitLogger.Info(LogCategory, $"Sherpa-ONNX OnlineRecognizer loaded with modified_beam_search + hotwords ({threads} CPU threads).");
                return recognizer;
            }

            recognizer.Dispose();
            OrbitLogger.Warn(LogCategory, "OnlineRecognizer initialization with hotwords returned an invalid native handle. Retrying without hotwords...");
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"OnlineRecognizer initialization with hotwords failed ({ex.Message}). Retrying without hotwords...");
        }

        var fallbackConfig = BuildConfig(includeHotwords: false);
        var fallbackRecognizer = new OnlineRecognizer(fallbackConfig);
        if (!ValidateRecognizerNativeHandle(fallbackRecognizer))
        {
            fallbackRecognizer.Dispose();
            throw new InvalidOperationException("Failed to create Sherpa-ONNX OnlineRecognizer native instance.");
        }

        OrbitLogger.Info(LogCategory, $"Sherpa-ONNX OnlineRecognizer loaded in fallback greedy_search mode ({threads} CPU threads).");
        return fallbackRecognizer;
    }

    private static bool ValidateRecognizerNativeHandle(OnlineRecognizer recognizer)
    {
        try
        {
            using var probeStream = recognizer.CreateStream();
            return probeStream != null && probeStream.Handle != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    public Task StartStreamingSessionAsync(CancellationToken cancellationToken = default)
        => StartStreamingSessionInternalAsync(continuousMode: false, cancellationToken);

    public Task StartContinuousStreamingSessionAsync(CancellationToken cancellationToken = default)
        => StartStreamingSessionInternalAsync(continuousMode: true, cancellationToken);

    private Task StartStreamingSessionInternalAsync(bool continuousMode, CancellationToken cancellationToken)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SherpaOnnxTranscriptionService));

        var channel = Channel.CreateUnbounded<float[]>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        Task<string>? previousTask;
        CancellationTokenSource? previousCts;
        Channel<float[]>? previousChannel;
        CancellationTokenSource sessionCts;

        lock (_sessionSync)
        {
            if (_disposed)
            {
                channel.Writer.TryComplete();
                throw new ObjectDisposedException(nameof(SherpaOnnxTranscriptionService));
            }

            previousTask = _consumerTask;
            previousCts = _sessionCts;
            previousChannel = _audioChannel;

            _isContinuousMode = continuousMode;
            _currentPartialTranscript = string.Empty;
            sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _audioChannel = channel;
            _sessionCts = sessionCts;
            _consumerTask = Task.Run(
                () => RunStreamingLoopAsync(previousTask, previousCts, previousChannel, channel, sessionCts.Token),
                CancellationToken.None);
        }

        OrbitLogger.Debug(LogCategory, "Started Sherpa-ONNX streaming recognition session.");
        return Task.CompletedTask;
    }

    public void EnqueueAudioChunk(float[] samples16kHz)
    {
        if (_disposed || samples16kHz == null || samples16kHz.Length == 0) return;

        Channel<float[]>? channel;
        lock (_sessionSync)
        {
            channel = _audioChannel;
        }

        // Non-blocking lock-free enqueue from the WASAPI capture thread
        channel?.Writer.TryWrite(samples16kHz);
    }

    public async Task<string> FinalizeStreamingSessionAsync(CancellationToken cancellationToken = default)
    {
        Task<string>? consumerTask;
        Channel<float[]>? channel;

        lock (_sessionSync)
        {
            channel = _audioChannel;
            consumerTask = _consumerTask;
        }

        if (consumerTask == null)
        {
            return _currentPartialTranscript;
        }

        channel?.Writer.TryComplete();

        try
        {
            return await consumerTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            OrbitLogger.Debug(LogCategory, "Sherpa-ONNX stream finalization cancelled.");
            throw;
        }
    }

    public void CancelStreamingSession()
    {
        CancellationTokenSource? cts;
        Channel<float[]>? channel;

        lock (_sessionSync)
        {
            cts = _sessionCts;
            channel = _audioChannel;
            _currentPartialTranscript = string.Empty;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore cancellation race
        }

        channel?.Writer.TryComplete();
        OrbitLogger.Debug(LogCategory, "Cancelled active Sherpa-ONNX streaming session.");
    }

    private async Task<string> RunStreamingLoopAsync(
        Task<string>? previousTask,
        CancellationTokenSource? previousCts,
        Channel<float[]>? previousChannel,
        Channel<float[]> channel,
        CancellationToken ct)
    {
        if (previousTask != null)
        {
            try
            {
                previousCts?.Cancel();
                previousChannel?.Writer.TryComplete();
                await previousTask.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OrbitLogger.Debug(LogCategory, $"Previous Sherpa consumer teardown: {ex.Message}");
            }
            finally
            {
                previousCts?.Dispose();
            }
        }
        else
        {
            previousCts?.Dispose();
        }

        if (ct.IsCancellationRequested || _disposed)
        {
            return string.Empty;
        }

        if (!IsModelLoaded)
        {
            await InitializeAsync(ct).ConfigureAwait(false);
        }

        var recognizer = _recognizer;
        if (recognizer == null || _disposed || ct.IsCancellationRequested)
        {
            return string.Empty;
        }

        OnlineStream? stream = null;
        string finalTranscript = string.Empty;
        bool endpointHit = false;
        var sw = Stopwatch.StartNew();

        try
        {
            stream = recognizer.CreateStream();
            if (stream == null || stream.Handle == IntPtr.Zero)
            {
                OrbitLogger.Error(LogCategory, "Failed to allocate native Sherpa-ONNX OnlineStream.");
                return string.Empty;
            }

            while (!ct.IsCancellationRequested && !endpointHit)
            {
                bool hasMore;
                try
                {
                    hasMore = await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (!hasMore)
                {
                    break;
                }

                while (!ct.IsCancellationRequested && channel.Reader.TryRead(out float[]? samples))
                {
                    if (samples.Length == 0) continue;

                    stream.AcceptWaveform(SampleRate, samples);

                    while (!ct.IsCancellationRequested && recognizer.IsReady(stream))
                    {
                        recognizer.Decode(stream);
                    }

                    var result = recognizer.GetResult(stream);
                    string partial = NormalizeTranscript(result?.Text);

                    if (!string.IsNullOrEmpty(partial) &&
                        !string.Equals(partial, _currentPartialTranscript, StringComparison.Ordinal))
                    {
                        _currentPartialTranscript = partial;
                        PartialTranscriptUpdated?.Invoke(this, partial);
                    }

                    if (!ct.IsCancellationRequested && recognizer.IsEndpoint(stream))
                    {
                        if (_isContinuousMode)
                        {
                            stream.InputFinished();
                            while (!ct.IsCancellationRequested && recognizer.IsReady(stream))
                            {
                                recognizer.Decode(stream);
                            }

                            var segResult = recognizer.GetResult(stream);
                            string finalizedSeg = NormalizeTranscript(segResult?.Text);

                            stream.Dispose();
                            stream = recognizer.CreateStream();
                            _currentPartialTranscript = string.Empty;
                            PartialTranscriptUpdated?.Invoke(this, string.Empty);

                            if (!string.IsNullOrWhiteSpace(finalizedSeg))
                            {
                                OrbitLogger.Info(LogCategory, $"Continuous utterance finalized (length={finalizedSeg.Length}).");
                                _ = Task.Run(() =>
                                {
                                    try { UtteranceFinalized?.Invoke(this, finalizedSeg); }
                                    catch (Exception ex) { OrbitLogger.Warn(LogCategory, $"UtteranceFinalized listener error: {ex.Message}"); }
                                });
                            }
                            continue;
                        }

                        endpointHit = true;
                        OrbitLogger.Info(LogCategory, $"Sherpa-ONNX endpoint detected at {sw.ElapsedMilliseconds}ms.");
                        break;
                    }
                }
            }

            if (ct.IsCancellationRequested)
            {
                return string.Empty;
            }

            // Drain any remaining audio buffered in the feature extractor when finalizing or after endpoint
            stream.InputFinished();
            while (!ct.IsCancellationRequested && recognizer.IsReady(stream))
            {
                recognizer.Decode(stream);
            }

            var finalResult = recognizer.GetResult(stream);
            finalTranscript = NormalizeTranscript(finalResult?.Text);
            _currentPartialTranscript = finalTranscript;

            sw.Stop();
            OrbitLogger.Info(
                LogCategory,
                $"[{_loadedModelName}] Streaming utterance finalized in {sw.ElapsedMilliseconds}ms (length={finalTranscript.Length}).");
        }
        catch (OperationCanceledException)
        {
            return string.Empty;
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Sherpa-ONNX streaming decode error: {ex.Message}", ex);
            return string.Empty;
        }
        finally
        {
            // Guarantee OnlineStream is disposed strictly on the single consumer thread after Decode() has finished
            try
            {
                stream?.Dispose();
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error disposing Sherpa-ONNX OnlineStream: {ex.Message}");
            }
        }

        if (endpointHit && !ct.IsCancellationRequested)
        {
            try
            {
                EndpointDetected?.Invoke(this, finalTranscript);
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Error notifying EndpointDetected listener: {ex.Message}");
            }
        }

        return finalTranscript;
    }

    /// <summary>
    /// Normalizes Sherpa-ONNX raw output (typically uppercase without punctuation) into clean sentence-cased
    /// English while preserving technical vocabulary and proper nouns without altering command semantics.
    /// </summary>
    public static string NormalizeTranscript(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

        string cleaned = Regex.Replace(rawText.Trim(), @"\s+", " ");
        cleaned = cleaned.Trim('"', '\'', '`', ' ');
        if (string.IsNullOrWhiteSpace(cleaned)) return string.Empty;

        string normalized = cleaned.ToLowerInvariant();

        foreach (var (pattern, replacement) in VocabularyCasingRules)
        {
            normalized = pattern.Replace(normalized, replacement);
        }

        // Capitalize first alphabetic character if still lowercase
        if (normalized.Length > 0 && char.IsLower(normalized[0]))
        {
            normalized = char.ToUpperInvariant(normalized[0]) + normalized[1..];
        }

        return normalized;
    }

    private static (Regex Pattern, string Replacement)[] BuildVocabularyCasingRules()
    {
        var rules = new List<(Regex, string)>
        {
            // Multi-word technical phrases first
            (WholeWord("android studio"), "Android Studio"),
            (WholeWord("visual studio code"), "Visual Studio Code"),
            (WholeWord("vs code"), "VS Code"),
            (WholeWord("jetpack compose"), "Jetpack Compose"),
            (WholeWord("file explorer"), "File Explorer"),
            (WholeWord("google chrome"), "Google Chrome"),
            (WholeWord("windows terminal"), "Windows Terminal"),
            (WholeWord("task manager"), "Task Manager"),
            (WholeWord("command prompt"), "Command Prompt"),
            (WholeWord("antigravity ide"), "Antigravity IDE"),
            (WholeWord("c sharp"), "C#"),
            (WholeWord("c plus plus"), "C++"),
            (WholeWord("wi fi"), "Wi-Fi"),
            (WholeWord("wifi"), "Wi-Fi"),

            // Single-word technical terms, brands, acronyms, and proper nouns
            (WholeWord("orbit"), "ORBIT"),
            (WholeWord("windows"), "Windows"),
            (WholeWord("antigravity"), "Antigravity"),
            (WholeWord("kotlin"), "Kotlin"),
            (WholeWord("java"), "Java"),
            (WholeWord("python"), "Python"),
            (WholeWord("gradle"), "Gradle"),
            (WholeWord("github"), "GitHub"),
            (WholeWord("git"), "Git"),
            (WholeWord("firebase"), "Firebase"),
            (WholeWord("ollama"), "Ollama"),
            (WholeWord("qwen"), "Qwen"),
            (WholeWord("whisper"), "Whisper"),
            (WholeWord("sherpa"), "Sherpa"),
            (WholeWord("onnx"), "ONNX"),
            (WholeWord("ram"), "RAM"),
            (WholeWord("cpu"), "CPU"),
            (WholeWord("gpu"), "GPU"),
            (WholeWord("ssd"), "SSD"),
            (WholeWord("hdd"), "HDD"),
            (WholeWord("bluetooth"), "Bluetooth"),
            (WholeWord("powershell"), "PowerShell"),
            (WholeWord("chrome"), "Chrome"),
            (WholeWord("google"), "Google"),
            (WholeWord("gmail"), "Gmail"),
            (WholeWord("myntra"), "Myntra"),
            (WholeWord("amazon"), "Amazon"),
            (WholeWord("flipkart"), "Flipkart"),
            (WholeWord("youtube"), "YouTube"),
            (WholeWord("reddit"), "Reddit"),
            (WholeWord("wikipedia"), "Wikipedia"),
            (WholeWord("whatsapp"), "WhatsApp"),
            (WholeWord("desktop"), "Desktop"),
            (WholeWord("documents"), "Documents"),
            (WholeWord("downloads"), "Downloads"),
            (WholeWord("vscode"), "VS Code"),
            (WholeWord("ide"), "IDE"),

            // English first-person pronoun and contractions
            (WholeWord("i"), "I"),
            (new Regex(@"\bi(?='(?:m|ve|ll|d)\b)", RegexOptions.Compiled), "I"),

            // Standalone C programming language references
            (new Regex(@"\bc(?=\s+(?:program|programming|file|code|script|language)\b)", RegexOptions.Compiled), "C"),
            (new Regex(@"(?<=\bin\s+)c\b", RegexOptions.Compiled), "C")
        };

        return rules.ToArray();
    }

    private static Regex WholeWord(string phrase) =>
        new($@"\b{Regex.Escape(phrase)}\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Task<string>? activeConsumer;
        CancellationTokenSource? cts;
        Channel<float[]>? channel;

        lock (_sessionSync)
        {
            activeConsumer = _consumerTask;
            cts = _sessionCts;
            channel = _audioChannel;
            _consumerTask = null;
            _sessionCts = null;
            _audioChannel = null;
        }

        try
        {
            cts?.Cancel();
            channel?.Writer.TryComplete();
            activeConsumer?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex)
        {
            OrbitLogger.Debug(LogCategory, $"Sherpa consumer wait during dispose: {ex.Message}");
        }
        finally
        {
            cts?.Dispose();
        }

        try
        {
            _recognizer?.Dispose();
            _recognizer = null;
            _initLock.Dispose();
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Error disposing Sherpa-ONNX recognizer resources: {ex.Message}");
        }
    }
}
