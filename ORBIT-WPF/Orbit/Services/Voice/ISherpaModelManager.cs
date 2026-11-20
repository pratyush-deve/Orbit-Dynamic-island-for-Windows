using System.Threading;
using System.Threading.Tasks;

namespace Orbit.Services.Voice;

/// <summary>
/// Verified absolute file paths for all required Sherpa-ONNX streaming Transducer assets.
/// </summary>
public sealed record SherpaModelAssets(
    string ModelDirectory,
    string EncoderPath,
    string DecoderPath,
    string JoinerPath,
    string TokensPath,
    string BpeVocabPath,
    string HotwordsPath);

/// <summary>
/// Manages local storage, download, extraction, and integrity verification of Sherpa-ONNX speech assets.
/// </summary>
public interface ISherpaModelManager
{
    /// <summary>
    /// Gets the absolute local directory where Sherpa-ONNX model assets are stored.
    /// </summary>
    string ModelDirectory { get; }

    /// <summary>
    /// Gets the human-readable identifier of the configured Sherpa-ONNX model.
    /// </summary>
    string ModelName { get; }

    /// <summary>
    /// Checks whether all required Sherpa-ONNX model assets exist on local disk and meet integrity thresholds.
    /// </summary>
    bool IsModelAvailable { get; }

    /// <summary>
    /// Ensures all required Sherpa-ONNX model assets are present and verified on local disk.
    /// </summary>
    Task<SherpaModelAssets> EnsureModelAvailableAsync(CancellationToken cancellationToken = default);
}
