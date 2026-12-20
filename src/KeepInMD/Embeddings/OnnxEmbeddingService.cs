using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace KeepInMD.Embeddings;

/// <summary>
/// In-process embedding service backed by an ONNX Runtime session (brief §8):
/// tokenizes with <see cref="XlmRobertaTokenizer"/>, runs the exported model,
/// pools <c>last_hidden_state</c> with a masked mean and L2-normalizes the
/// result. CPU-only; no external inference services, no resident model
/// processes. The session is created lazily on first use; ONNX Runtime
/// supports concurrent <c>Run</c> calls on a shared session.
/// <para>
/// Expected model I/O (verified on both candidate exports): inputs
/// <c>input_ids</c>, <c>attention_mask</c>, <c>token_type_ids</c> (int64) and
/// a single dense float output <c>last_hidden_state</c> shaped
/// <c>[batch, sequence, hidden]</c>.
/// </para>
/// </summary>
public sealed class OnnxEmbeddingService : IEmbeddingService, IDisposable
{
    /// <summary>e5-family task prefixes (brief §8.3 decision).</summary>
    private const string QueryPrefix = "query: ";
    private const string PassagePrefix = "passage: ";

    private readonly ITokenizer _tokenizer;
    private readonly bool _applyTaskPrefixes;
    private readonly Lazy<InferenceSession> _session;
    private readonly Lazy<int> _dimensions;
    private readonly Lazy<string> _fingerprint;
    private volatile bool _disposed;

    // Dispose/inference handshake (audit L5): in-flight tasks are counted,
    // and the session is only torn down when the count reaches zero — a task
    // already inside Run() finishes first, a new call fails fast instead.
    private int _inFlight;
    private int _sessionDisposed;

    /// <param name="onnxModelPath">Path of the exported ONNX model.</param>
    /// <param name="tokenizerJsonPath">
    /// Path of the model's <c>tokenizer.json</c> (distributed with the model).
    /// </param>
    /// <param name="tokenizerConfigPath">
    /// Optional <c>tokenizer_config.json</c>; when present, its
    /// <c>model_max_length</c> governs truncation.
    /// </param>
    /// <param name="applyTaskPrefixes">
    /// <c>true</c> for e5-family models, which prepend <c>"query: "</c> /
    /// <c>"passage: "</c> depending on the <see cref="EmbeddingPurpose"/>.
    /// <c>false</c> leaves the text untouched (e.g. MiniLM).
    /// </param>
    public OnnxEmbeddingService(
        string onnxModelPath,
        string tokenizerJsonPath,
        string? tokenizerConfigPath = null,
        bool applyTaskPrefixes = false)
    {
        ArgumentNullException.ThrowIfNull(onnxModelPath);
        ArgumentNullException.ThrowIfNull(tokenizerJsonPath);

        if (!File.Exists(onnxModelPath))
        {
            throw new FileNotFoundException("ONNX model not found.", onnxModelPath);
        }

        _tokenizer = XlmRobertaTokenizer.Load(tokenizerJsonPath, tokenizerConfigPath);
        _applyTaskPrefixes = applyTaskPrefixes;
        _session = new Lazy<InferenceSession>(
            () => new InferenceSession(onnxModelPath),
            LazyThreadSafetyMode.ExecutionAndPublication);
        _dimensions = new Lazy<int>(ResolveHiddenSize, LazyThreadSafetyMode.ExecutionAndPublication);
        _fingerprint = new Lazy<string>(
            () => ComputeFingerprint(onnxModelPath),
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public int Dimensions => _dimensions.Value;

    /// <inheritdoc />
    public string ModelFingerprint => _fingerprint.Value;

    /// <inheritdoc />
    public Task<float[]> EmbedAsync(
        string text,
        EmbeddingPurpose purpose = EmbeddingPurpose.Passage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var prefixed = !_applyTaskPrefixes
            ? text
            : purpose == EmbeddingPurpose.Query ? QueryPrefix + text : PassagePrefix + text;
        var ids = _tokenizer.Encode(prefixed);

        // Inference is CPU-bound and synchronous; hop to the thread pool so
        // callers are not blocked (the MCP server may serve concurrent calls).
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Register BEFORE re-checking disposal (audit L5): a
                // concurrent Dispose either sees this in-flight count and
                // defers the session teardown to this task's finally block,
                // or runs entirely before the check — never both "session
                // torn down" and "task reaches Run() on it".
                Interlocked.Increment(ref _inFlight);
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    return RunInference(ids);
                }
                finally
                {
                    if (Interlocked.Decrement(ref _inFlight) == 0)
                    {
                        DisposeSessionWhenIdle();
                    }
                }
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs the model on <paramref name="ids"/> and pools the hidden states:
    /// masked mean over <c>last_hidden_state</c> followed by L2 normalization.
    /// </summary>
    private float[] RunInference(IReadOnlyList<int> ids)
    {
        var length = ids.Count;
        var idBuffer = new long[length];
        for (var i = 0; i < length; i++)
        {
            idBuffer[i] = ids[i];
        }

        // attention_mask is all ones (single sequence, no padding) and
        // token_type_ids all zeros; both are required inputs of the exports.
        var onesBuffer = new long[length];
        Array.Fill(onesBuffer, 1L);
        var shape = new[] { 1, length };

        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(idBuffer, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(onesBuffer, shape)),
            NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[length], shape)),
        };

        using var results = _session.Value.Run(inputs);

        // Prefer the named last_hidden_state output; fall back to the first
        // dense float output (exports differ in whether pooler_output exists
        // and in which order outputs appear).
        DenseTensor<float>? hidden = null;
        foreach (var result in results)
        {
            if (result.Name == "last_hidden_state" && result.Value is DenseTensor<float> named)
            {
                hidden = named;
                break;
            }

            hidden ??= result.Value as DenseTensor<float>;
        }

        if (hidden is null)
        {
            throw new InvalidOperationException(
                "The model produced no dense float output (expected last_hidden_state).");
        }

        var dimensions = hidden.Dimensions;
        if (dimensions.Length != 3)
        {
            throw new InvalidOperationException(
                $"Unexpected output rank {dimensions.Length}; expected [batch, sequence, hidden].");
        }

        var sequenceLength = dimensions[1];
        var hiddenSize = dimensions[2];
        var buffer = hidden.Buffer.Span;

        // Masked mean pooling; double accumulators keep float32 inputs stable.
        var sums = new double[hiddenSize];
        var kept = 0;
        for (var position = 0; position < sequenceLength; position++)
        {
            if (onesBuffer[position] == 0)
            {
                continue;
            }

            var offset = position * hiddenSize;
            for (var j = 0; j < hiddenSize; j++)
            {
                sums[j] += buffer[offset + j];
            }

            kept++;
        }

        if (kept == 0)
        {
            throw new InvalidOperationException(
                "Every attention mask entry is zero; cannot pool an embedding.");
        }

        var vector = new float[hiddenSize];
        var squaredNorm = 0.0;
        for (var j = 0; j < hiddenSize; j++)
        {
            vector[j] = (float)(sums[j] / kept);
            squaredNorm += (double)vector[j] * vector[j];
        }

        var norm = Math.Sqrt(squaredNorm);
        if (norm == 0)
        {
            throw new InvalidOperationException(
                "The pooled vector has zero norm; cannot L2-normalize.");
        }

        for (var j = 0; j < hiddenSize; j++)
        {
            vector[j] /= (float)norm;
        }

        return vector;
    }

    /// <summary>
    /// Reads the hidden size from the model output's static shape (the last
    /// dimension of <c>last_hidden_state</c>, preferring the named output).
    /// Iterating instead of indexing keeps this working whether the metadata
    /// exposes an array, a list or a span.
    /// </summary>
    private int ResolveHiddenSize()
    {
        var metadata = _session.Value.OutputMetadata;
        var selected = metadata.TryGetValue("last_hidden_state", out var named)
            ? named
            : metadata.First().Value;

        long hiddenSize = 0;
        var rank = 0;
        foreach (var dimension in selected.Dimensions)
        {
            hiddenSize = dimension;
            rank++;
        }

        if (rank == 0 || hiddenSize <= 0)
        {
            throw new InvalidDataException(
                "The ONNX model output has a fully dynamic shape; cannot determine the embedding size.");
        }

        return (int)hiddenSize;
    }

    private static string ComputeFingerprint(string modelPath)
    {
        using var stream = File.OpenRead(modelPath);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>
    /// Disposes the ONNX session when it has been created. Inference tasks
    /// already running are not interrupted: the session is released once the
    /// last of them finishes (audit L5), so a shutdown racing a call can
    /// never <c>Run</c> on a torn-down session.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeSessionWhenIdle();
    }

    /// <summary>
    /// Releases the session unless an inference task is still running; when
    /// one is, that task performs the release on completion instead. No-op
    /// while the service is alive (no dispose requested).
    /// </summary>
    private void DisposeSessionWhenIdle()
    {
        if (!_disposed)
        {
            return;
        }

        if (Volatile.Read(ref _inFlight) != 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _sessionDisposed, 1) != 0)
        {
            return;
        }

        if (_session.IsValueCreated)
        {
            _session.Value.Dispose();
        }
    }
}