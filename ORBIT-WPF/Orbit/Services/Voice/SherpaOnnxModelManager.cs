using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Orbit.Core;

namespace Orbit.Services.Voice;

/// <summary>
/// Persistent local storage manager for the Sherpa-ONNX streaming Zipformer English FP32 model.
/// Stores all assets under %LOCALAPPDATA%\ORBIT\models\sherpa-onnx-streaming-zipformer-en-2023-06-21
/// without touching or removing existing Whisper GGML model files.
/// </summary>
public sealed class SherpaOnnxModelManager : ISherpaModelManager
{
    private const string LogCategory = "SHERPA_MODEL";
    private const string ModelFolderName = "sherpa-onnx-streaming-zipformer-en-2023-06-21";

    private const string BaseModelRepoUrl =
        "https://huggingface.co/csukuangfj/sherpa-onnx-streaming-zipformer-en-2023-06-21/resolve/main";
    private const string BpeModelUrl =
        "https://huggingface.co/marcoyang/icefall-libri-giga-pruned-transducer-stateless7-streaming-2023-04-04/resolve/main/data/lang_bpe_500/bpe.model";

    private const string EncoderRemoteName = "encoder-epoch-99-avg-1.onnx";
    private const string DecoderRemoteName = "decoder-epoch-99-avg-1.onnx";
    private const string JoinerRemoteName = "joiner-epoch-99-avg-1.onnx";
    private const string TokensRemoteName = "tokens.txt";

    private const long MinBytesEncoder = 300L * 1024 * 1024; // ~337 MB FP32 encoder
    private const long MinBytesDecoder = 1_500_000;          // ~2.0 MB FP32 decoder
    private const long MinBytesJoiner = 800_000;             // ~1.0 MB FP32 joiner
    private const long MinBytesTokens = 3_000;               // ~4.3 KB (502 lines)
    private const long MinBytesBpeVocab = 4_000;             // ~6+ KB (500 entries)
    private const long MinBytesHotwords = 200;               // technical hotwords list

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly string DefaultHotwordsContent = string.Join(
        "\n",
        "ORBIT :2.5",
        "WINDOWS :1.8",
        "CAMERA :2.5",
        "OPEN :1.8",
        "OPEN CAMERA :2.5",
        "CLOSE CAMERA :2.5",
        "CLOSE :1.8",
        "WRITE :2.2",
        "DRAW :2.2",
        "COLOR :2.2",
        "COLOR INSIDE :2.4",
        "FILL :2.0",
        "SHADE :2.0",
        "PAINT :2.0",
        "PURPLE :2.0",
        "RED :1.8",
        "GREEN :1.8",
        "BLUE :1.8",
        "YELLOW :2.0",
        "CYAN :2.0",
        "PINK :2.0",
        "ORANGE :2.0",
        "BOX :2.2",
        "CIRCLE :2.2",
        "ARROW :2.2",
        "LINE :2.0",
        "LABEL :2.2",
        "CARD :2.2",
        "CLEAR :2.0",
        "HUMAN :2.2",
        "ABOVE :1.8",
        "BELOW :1.8",
        "FRONT :2.2",
        "ACTIVE WINDOW :2.2",
        "SCROLL :2.0",
        "SCROLL DOWN :2.2",
        "SCROLL UP :2.2",
        "SEARCH :2.0",
        "CLICK :2.0",
        "TYPE :2.0",
        "NOTEPAD :2.2",
        "CALCULATOR :2.2",
        "SETTINGS :2.0",
        "WHATSAPP :2.2",
        "SPOTIFY :2.2",
        "DISCORD :2.2",
        "MUTE :2.2",
        "UNMUTE :2.2",
        "VOLUME :2.0",
        "BRIGHTNESS :2.0",
        "MINIMIZE :2.0",
        "SWITCH SCREEN :2.2",
        "ANDROID STUDIO :2.2",
        "VISUAL STUDIO CODE :2.2",
        "VS CODE :2.0",
        "ANTIGRAVITY :2.5",
        "KOTLIN :2.0",
        "JAVA :1.8",
        "C SHARP :2.0",
        "C PLUS PLUS :2.0",
        "JETPACK COMPOSE :2.2",
        "GRADLE :2.0",
        "GIT :1.8",
        "GITHUB :2.0",
        "FIREBASE :2.0",
        "OLLAMA :2.2",
        "QWEN :2.5",
        "WHISPER :2.0",
        "SHERPA :2.2",
        "RAM :2.0",
        "CPU :2.0",
        "GPU :2.0",
        "SSD :2.0",
        "HDD :2.0",
        "BLUETOOTH :2.0",
        "WI FI :2.0",
        "WIFI :2.0",
        "POWERSHELL :2.0",
        "FILE EXPLORER :2.0",
        "CHROME :2.0",
        "GOOGLE CHROME :2.0",
        "GMAIL :2.0",
        "MYNTRA :2.5",
        "AMAZON :2.0",
        "FLIPKART :2.5") + "\n";

    private readonly SemaphoreSlim _downloadLock = new(1, 1);
    private readonly string _modelDirectory;
    private readonly string _encoderPath;
    private readonly string _decoderPath;
    private readonly string _joinerPath;
    private readonly string _tokensPath;
    private readonly string _bpeVocabPath;
    private readonly string _hotwordsPath;

    public string ModelDirectory => _modelDirectory;
    public string ModelName => "sherpa-onnx-streaming-zipformer-en-2023-06-21 (FP32)";

    public bool IsModelAvailable =>
        CheckFile(_encoderPath, MinBytesEncoder) &&
        CheckFile(_decoderPath, MinBytesDecoder) &&
        CheckFile(_joinerPath, MinBytesJoiner) &&
        CheckFile(_tokensPath, MinBytesTokens) &&
        CheckFile(_bpeVocabPath, MinBytesBpeVocab) &&
        CheckFile(_hotwordsPath, MinBytesHotwords);

    public SherpaOnnxModelManager()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _modelDirectory = Path.Combine(localAppData, "ORBIT", "models", ModelFolderName);
        _encoderPath = Path.Combine(_modelDirectory, "encoder.onnx");
        _decoderPath = Path.Combine(_modelDirectory, "decoder.onnx");
        _joinerPath = Path.Combine(_modelDirectory, "joiner.onnx");
        _tokensPath = Path.Combine(_modelDirectory, "tokens.txt");
        _bpeVocabPath = Path.Combine(_modelDirectory, "bpe.vocab");
        _hotwordsPath = Path.Combine(_modelDirectory, "hotwords.txt");
    }

    public SherpaModelAssets GetAssetPaths() => new(
        _modelDirectory,
        _encoderPath,
        _decoderPath,
        _joinerPath,
        _tokensPath,
        _bpeVocabPath,
        _hotwordsPath);

    public static bool CheckFile(string path, long minExpectedBytes)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            return info.Length >= minExpectedBytes;
        }
        catch
        {
            return false;
        }
    }

    public async Task<SherpaModelAssets> EnsureModelAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (IsModelAvailable)
        {
            EnsureHotwordsFileAvailable();
            OrbitLogger.Debug(LogCategory, $"Sherpa-ONNX FP32 model assets verified locally at: {_modelDirectory}");
            return GetAssetPaths();
        }

        await _downloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsModelAvailable)
            {
                return GetAssetPaths();
            }

            Directory.CreateDirectory(_modelDirectory);
            OrbitLogger.Info(LogCategory, $"Ensuring Sherpa-ONNX FP32 model assets in: {_modelDirectory}");

            using var httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(20)
            };
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("ORBIT-Voice-Assistant/2.0");

            await EnsureAssetDownloadedAsync(
                httpClient,
                $"{BaseModelRepoUrl}/{TokensRemoteName}",
                _tokensPath,
                MinBytesTokens,
                "tokens.txt",
                cancellationToken).ConfigureAwait(false);

            await EnsureAssetDownloadedAsync(
                httpClient,
                $"{BaseModelRepoUrl}/{JoinerRemoteName}",
                _joinerPath,
                MinBytesJoiner,
                "joiner.onnx (FP32)",
                cancellationToken).ConfigureAwait(false);

            await EnsureAssetDownloadedAsync(
                httpClient,
                $"{BaseModelRepoUrl}/{DecoderRemoteName}",
                _decoderPath,
                MinBytesDecoder,
                "decoder.onnx (FP32)",
                cancellationToken).ConfigureAwait(false);

            await EnsureAssetDownloadedAsync(
                httpClient,
                $"{BaseModelRepoUrl}/{EncoderRemoteName}",
                _encoderPath,
                MinBytesEncoder,
                "encoder.onnx (FP32)",
                cancellationToken).ConfigureAwait(false);

            await EnsureBpeVocabAvailableAsync(httpClient, cancellationToken).ConfigureAwait(false);
            EnsureHotwordsFileAvailable();

            if (!IsModelAvailable)
            {
                throw new InvalidOperationException("One or more Sherpa-ONNX model assets failed integrity verification after download.");
            }

            OrbitLogger.Info(LogCategory, $"All Sherpa-ONNX FP32 assets verified successfully at: {_modelDirectory}");
            return GetAssetPaths();
        }
        catch (OperationCanceledException)
        {
            OrbitLogger.Warn(LogCategory, "Sherpa-ONNX model asset download cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed ensuring Sherpa-ONNX model assets: {ex.Message}", ex);
            throw;
        }
        finally
        {
            _downloadLock.Release();
        }
    }

    private static async Task EnsureAssetDownloadedAsync(
        HttpClient httpClient,
        string url,
        string destinationPath,
        long minExpectedBytes,
        string displayName,
        CancellationToken cancellationToken)
    {
        if (CheckFile(destinationPath, minExpectedBytes))
        {
            OrbitLogger.Debug(LogCategory, $"Asset already present and verified: {displayName}");
            return;
        }

        string tempPath = destinationPath + ".tmp";
        CleanupTempFile(tempPath);

        OrbitLogger.Info(LogCategory, $"Downloading {displayName} from {url}...");

        try
        {
            using var response = await httpClient.GetAsync(
                url,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var downloadStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await downloadStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            }

            var info = new FileInfo(tempPath);
            if (info.Length < minExpectedBytes)
            {
                throw new InvalidOperationException(
                    $"Downloaded '{displayName}' is smaller than expected ({info.Length} bytes < {minExpectedBytes} bytes).");
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            OrbitLogger.Info(LogCategory, $"Verified and saved {displayName} ({info.Length:N0} bytes).");
        }
        catch
        {
            CleanupTempFile(tempPath);
            throw;
        }
    }

    private async Task EnsureBpeVocabAvailableAsync(HttpClient httpClient, CancellationToken cancellationToken)
    {
        if (CheckFile(_bpeVocabPath, MinBytesBpeVocab))
        {
            OrbitLogger.Debug(LogCategory, "Asset already present and verified: bpe.vocab");
            return;
        }

        string tempPath = _bpeVocabPath + ".tmp";
        CleanupTempFile(tempPath);

        try
        {
            OrbitLogger.Info(LogCategory, $"Downloading SentencePiece bpe.model from {BpeModelUrl} to build bpe.vocab...");
            byte[] modelBytes = await httpClient.GetByteArrayAsync(BpeModelUrl, cancellationToken).ConfigureAwait(false);

            var vocabEntries = ExtractSentencePieceVocab(modelBytes);
            if (vocabEntries.Count == 0)
            {
                throw new InvalidDataException("Extracted zero entries from SentencePiece bpe.model.");
            }

            await WriteAtomicLinesAsync(tempPath, _bpeVocabPath, vocabEntries, cancellationToken).ConfigureAwait(false);
            OrbitLogger.Info(LogCategory, $"Generated bpe.vocab from SentencePiece bpe.model ({vocabEntries.Count} entries).");
        }
        catch (OperationCanceledException)
        {
            CleanupTempFile(tempPath);
            throw;
        }
        catch (Exception ex)
        {
            CleanupTempFile(tempPath);
            OrbitLogger.Warn(LogCategory, $"Failed extracting bpe.vocab from bpe.model ({ex.Message}). Falling back to tokens.txt derivation.");

            var fallbackEntries = BuildFallbackBpeVocabFromTokens(_tokensPath);
            if (fallbackEntries.Count == 0)
            {
                throw new InvalidOperationException("Failed to build bpe.vocab from both bpe.model and tokens.txt.", ex);
            }

            await WriteAtomicLinesAsync(tempPath, _bpeVocabPath, fallbackEntries, cancellationToken).ConfigureAwait(false);
            OrbitLogger.Info(LogCategory, $"Generated fallback bpe.vocab from tokens.txt ({fallbackEntries.Count} entries).");
        }
    }

    private void EnsureHotwordsFileAvailable()
    {
        try
        {
            if (File.Exists(_hotwordsPath))
            {
                string existing = File.ReadAllText(_hotwordsPath, Utf8NoBom);
                if (string.Equals(existing, DefaultHotwordsContent, StringComparison.Ordinal))
                {
                    OrbitLogger.Debug(LogCategory, "Asset already present and up to date: hotwords.txt");
                    return;
                }
            }
        }
        catch
        {
            // Fall through to rewrite hotwords.txt
        }

        string tempPath = _hotwordsPath + ".tmp";
        try
        {
            Directory.CreateDirectory(_modelDirectory);
            File.WriteAllText(tempPath, DefaultHotwordsContent, Utf8NoBom);
            File.Move(tempPath, _hotwordsPath, overwrite: true);
            OrbitLogger.Info(LogCategory, $"Updated default technical hotwords.txt at: {_hotwordsPath}");
        }
        catch
        {
            CleanupTempFile(tempPath);
            throw;
        }
    }

    private static async Task WriteAtomicLinesAsync(
        string tempPath,
        string destinationPath,
        IEnumerable<string> lines,
        CancellationToken cancellationToken)
    {
        string content = string.Join("\n", lines) + "\n";
        await File.WriteAllTextAsync(tempPath, content, Utf8NoBom, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, destinationPath, overwrite: true);
    }

    /// <summary>
    /// Extracts SentencePiece vocabulary entries ("piece\tscore") from a binary SentencePiece ModelProto file
    /// without requiring Python or native protobuf dependencies.
    /// </summary>
    private static List<string> ExtractSentencePieceVocab(byte[] modelBytes)
    {
        var entries = new List<string>(512);
        int pos = 0;

        while (pos < modelBytes.Length)
        {
            uint tag = ReadVarint32(modelBytes, ref pos);
            int fieldNum = (int)(tag >> 3);
            int wireType = (int)(tag & 0x07);

            if (fieldNum == 1 && wireType == 2)
            {
                int msgLen = (int)ReadVarint32(modelBytes, ref pos);
                int msgEnd = Math.Min(modelBytes.Length, pos + msgLen);

                string piece = string.Empty;
                float score = 0f;

                while (pos < msgEnd)
                {
                    uint subTag = ReadVarint32(modelBytes, ref pos);
                    int subField = (int)(subTag >> 3);
                    int subWire = (int)(subTag & 0x07);

                    if (subField == 1 && subWire == 2)
                    {
                        int strLen = (int)ReadVarint32(modelBytes, ref pos);
                        piece = Encoding.UTF8.GetString(modelBytes, pos, strLen);
                        pos += strLen;
                    }
                    else if (subField == 2 && subWire == 5)
                    {
                        score = BinaryPrimitives.ReadSingleLittleEndian(modelBytes.AsSpan(pos, 4));
                        pos += 4;
                    }
                    else
                    {
                        SkipProtobufField(modelBytes, ref pos, subWire);
                    }
                }

                if (!string.IsNullOrEmpty(piece))
                {
                    entries.Add($"{piece}\t{score.ToString("G", CultureInfo.InvariantCulture)}");
                }
            }
            else
            {
                SkipProtobufField(modelBytes, ref pos, wireType);
            }
        }

        return entries;
    }

    private static List<string> BuildFallbackBpeVocabFromTokens(string tokensPath)
    {
        var entries = new List<string>(512);
        foreach (string rawLine in File.ReadLines(tokensPath, Encoding.UTF8))
        {
            string line = rawLine.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            int lastSpace = line.LastIndexOf(' ');
            if (lastSpace <= 0) continue;

            string token = line[..lastSpace].Trim();
            if (string.IsNullOrEmpty(token)) continue;

            if (!int.TryParse(line[(lastSpace + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                continue;
            }

            float score = id <= 2 ? 0f : -(id * 0.01f);
            entries.Add($"{token}\t{score.ToString("G", CultureInfo.InvariantCulture)}");
        }
        return entries;
    }

    private static uint ReadVarint32(byte[] data, ref int pos)
    {
        uint result = 0;
        int shift = 0;
        while (pos < data.Length)
        {
            byte b = data[pos++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }
            shift += 7;
            if (shift >= 35)
            {
                throw new InvalidDataException("Malformed protobuf varint in bpe.model.");
            }
        }
        throw new EndOfStreamException("Unexpected end of protobuf stream in bpe.model.");
    }

    private static void SkipProtobufField(byte[] data, ref int pos, int wireType)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint32(data, ref pos);
                break;
            case 1:
                pos += 8;
                break;
            case 2:
                int len = (int)ReadVarint32(data, ref pos);
                pos += len;
                break;
            case 5:
                pos += 4;
                break;
            default:
                throw new InvalidDataException($"Unsupported protobuf wire type {wireType} in bpe.model.");
        }
    }

    private static void CleanupTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }
}
