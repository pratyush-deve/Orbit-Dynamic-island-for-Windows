using System;
using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.Voice;

/// <summary>
/// Service providing local, offline streaming speech-to-text inference using Sherpa-ONNX.
/// </summary>
public interface ISherpaTranscriptionService : IDisposable
{
    /// <summary>
    /// Gets whether the Sherpa-ONNX recognizer is currently loaded in memory and ready for streaming inference.
    /// </summary>
    bool IsModelLoaded { get; }

    /// <summary>
    /// Gets the name/variant of the currently loaded Sherpa-ONNX model.
    /// </summary>
    string LoadedModelName { get; }

    /// <summary>
    /// Gets the latest normalized partial transcript for the active streaming session.
    /// </summary>
    string CurrentPartialTranscript { get; }

    /// <summary>
    /// Raised when incremental decoding produces an updated partial transcript while speaking.
    /// Informational only: must never execute commands or activate Qwen.
    /// </summary>
    event EventHandler<string>? PartialTranscriptUpdated;

    /// <summary>
    /// Raised when Sherpa-ONNX endpoint detection triggers end-of-utterance in single-shot mode.
    /// </summary>
    event EventHandler<string>? EndpointDetected;

    /// <summary>
    /// Raised in continuous conversation mode whenever an utterance is finalized while streaming continues.
    /// </summary>
    event EventHandler<string>? UtteranceFinalized;

    /// <summary>
    /// Ensures model assets are verified and initializes the singleton OnlineRecognizer on CPU.
    /// </summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a new serialized streaming recognition session and its background audio consumer.
    /// </summary>
    Task StartStreamingSessionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a continuous streaming recognition session that emits <see cref="UtteranceFinalized"/>
    /// on pauses and resets the stream without stopping audio capture.
    /// </summary>
    Task StartContinuousStreamingSessionAsync(CancellationToken cancellationToken = default)
        => StartStreamingSessionAsync(cancellationToken);

    /// <summary>
    /// Enqueues a normalized 16 kHz mono float audio chunk without blocking the audio capture thread.
    /// </summary>
    void EnqueueAudioChunk(float[] samples16kHz);

    /// <summary>
    /// Completes audio input, drains remaining frames, and returns the finalized normalized transcript.
    /// </summary>
    Task<string> FinalizeStreamingSessionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Immediately cancels the active streaming session and disposes its stream once its consumer stops.
    /// </summary>
    void CancelStreamingSession();
}
