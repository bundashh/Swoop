// The sherpa-onnx 2.0.4 C API, loaded from disk (adapted from the author's earlier project).
using System.Runtime.InteropServices;

namespace Swoop.Voice;

/// <summary>One loaded streaming transducer model. Not thread safe: use it from one thread.</summary>
internal sealed partial class Sherpa : IDisposable
{
    const string Api = "sherpa-onnx-c-api.dll";
    static readonly string[] ModelFiles = ["encoder.int8.onnx", "decoder.int8.onnx", "joiner.int8.onnx", "tokens.txt"];

    // The layout of c-api.h. Everything that is not set stays zero.
    [StructLayout(LayoutKind.Sequential)]
    struct Model
    {
        public nint encoder, decoder, joiner, paraformerEncoder, paraformerDecoder, zipformer2Ctc, tokens;
        public int threads;
        public nint provider;
        public int debug;
        public nint modelType, modelingUnit, bpeVocab, tokensBuf;
        public int tokensBufSize;
        public nint nemoCtc, toneCtc, kaldi;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Config
    {
        public int sampleRate, featureDim;
        public Model model;
        public nint decodingMethod;
        public int maxActivePaths, enableEndpoint;
        public float rule1, rule2, rule3;
        public nint hotwordsFile;
        public float hotwordsScore;
        public nint graph;
        public int maxActive;
        public nint ruleFsts, ruleFars;
        public float blankPenalty;
        public nint hotwordsBuf;
        public int hotwordsBufSize;
        public nint dictDir, lexicon, replacerFsts;
    }

    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern nint SherpaOnnxCreateOnlineRecognizer(ref Config config);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDestroyOnlineRecognizer(nint recognizer);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern nint SherpaOnnxCreateOnlineStream(nint recognizer);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDestroyOnlineStream(nint stream);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxOnlineStreamAcceptWaveform(nint stream, int rate, float[] samples, int count);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern int SherpaOnnxIsOnlineStreamReady(nint recognizer, nint stream);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDecodeOnlineStream(nint recognizer, nint stream);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern nint SherpaOnnxGetOnlineStreamResult(nint recognizer, nint stream);
    [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDestroyOnlineRecognizerResult(nint result);

    /// <summary>The runtime and model folders under <paramref name="root"/>, or why there are none.</summary>
    public static (string Runtime, string Model)? Find(string root, out string? problem)
    {
        problem = null;
        try
        {
            if (!Directory.Exists(root)) { problem = $"speech folder not found: {root}"; return null; }
            var runtime = Directory.EnumerateFiles(root, Api, SearchOption.AllDirectories)
                .Select(Path.GetDirectoryName).FirstOrDefault(d => File.Exists(Path.Combine(d!, "onnxruntime.dll")));
            var model = Directory.EnumerateDirectories(root) // the second pass model has the same file names
                .FirstOrDefault(d => !Path.GetFileName(d).Equals(SecondPass.Folder, StringComparison.OrdinalIgnoreCase) && HasModel(d));
            if (runtime != null && model != null) return (runtime, model);
            problem = runtime == null ? $"sherpa-onnx runtime ({Api}) not found under {root}" : $"speech model ({string.Join(", ", ModelFiles)}) not found under {root}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            problem = $"speech folder unreadable: {e.Message}";
        }
        return null;
    }

    static bool HasModel(string folder) => ModelFiles.All(f => File.Exists(Path.Combine(folder, f)));

    /// <summary>The second pass model under <paramref name="root"/>, or null when it is not there.</summary>
    public static string? FindSecond(string root)
    {
        var folder = Path.Combine(root, SecondPass.Folder);
        if (!Directory.Exists(folder)) return null;
        if (HasModel(folder)) return folder;
        Console.Error.WriteLine($"second speech model not used: files are missing in {folder}");
        return null;
    }

    nint _recognizer;

    // onnxruntime's idle threads spin waiting for the next piece of sound, which during talk cost several cores.
    // sherpa-onnx has no setting for it, so while the recogniser is being made onnxruntime's CreateSessionOptions is
    // wrapped to say so. OrtApi only ever grows at the end, so these places in it do not move.
    const int CreateSessionOptions = 10, AddSessionConfigEntry = 130;
    static readonly object Making = new();
    static unsafe delegate* unmanaged<nint*, nint> _createOptions;
    static unsafe delegate* unmanaged<nint, byte*, byte*, nint> _addEntry;

    [DllImport("kernel32.dll")] static extern bool VirtualProtect(nint address, nint size, int protect, out int old);

    [UnmanagedCallersOnly]
    static unsafe nint QuietOptions(nint* options)
    {
        var status = _createOptions(options);
        if (status == 0)
            fixed (byte* key = "session.intra_op.allow_spinning"u8, off = "0"u8)
                _addEntry(*options, key, off); // a status here only means spinning stays on
        return status;
    }

    /// <summary>Puts <paramref name="value"/> in a slot of the function table and returns what was there, or 0 if it cannot.</summary>
    static unsafe nint Swap(nint* slot, nint value)
    {
        if (!VirtualProtect((nint)slot, nint.Size, 4 /* read and write */, out var old)) return 0;
        var was = *slot;
        *slot = value;
        VirtualProtect((nint)slot, nint.Size, old, out _);
        return was;
    }

    /// <summary>The slot that was wrapped, or null when onnxruntime would not have it.</summary>
    static unsafe nint* Quieten(nint runtime)
    {
        if (!NativeLibrary.TryGetExport(runtime, "OrtGetApiBase", out var export)) return null;
        var apiBase = ((delegate* unmanaged<nint*>)export)();
        nint* api = ((delegate* unmanaged<uint, nint*>)apiBase[0])(17);
        if (api == null) return null;
        _createOptions = (delegate* unmanaged<nint*, nint>)api[CreateSessionOptions];
        _addEntry = (delegate* unmanaged<nint, byte*, byte*, nint>)api[AddSessionConfigEntry];
        var slot = api + CreateSessionOptions;
        return Swap(slot, (nint)(delegate* unmanaged<nint*, nint>)&QuietOptions) == 0 ? null : slot;
    }

    /// <summary>Makes a recogniser with onnxruntime's thread spinning off, telling it how many threads it may use.</summary>
    static unsafe nint Quietly(nint onnx, int threads, Func<int, nint> make)
    {
        lock (Making)
        {
            var wrapped = Quieten(onnx);
            try { return make(wrapped != null ? threads : Math.Min(threads, 2)); }
            finally { if (wrapped != null) Swap(wrapped, (nint)_createOptions); }
        }
    }

    /// <param name="threads">How many to decode with; only one more than two if their spinning could be turned off.</param>
    public unsafe Sherpa(string runtime, string model, int threads)
    {
        // By full path and in this order: Windows has an older onnxruntime.dll of its own that must not be picked up.
        var onnx = NativeLibrary.Load(Path.GetFullPath(Path.Combine(runtime, "onnxruntime.dll")));
        NativeLibrary.Load(Path.GetFullPath(Path.Combine(runtime, Api)));

        var strings = new List<nint>();
        nint Utf8(string text) { var p = Marshal.StringToCoTaskMemUTF8(text); strings.Add(p); return p; }
        try
        {
            var config = new Config { sampleRate = 16000, featureDim = 80, decodingMethod = Utf8("greedy_search") };
            config.model.encoder = Utf8(Path.Combine(model, ModelFiles[0]));
            config.model.decoder = Utf8(Path.Combine(model, ModelFiles[1]));
            config.model.joiner = Utf8(Path.Combine(model, ModelFiles[2]));
            config.model.tokens = Utf8(Path.Combine(model, ModelFiles[3]));
            config.model.provider = Utf8("cpu");
            _recognizer = Quietly(onnx, threads, allowed =>
            {
                config.model.threads = allowed;
                return SherpaOnnxCreateOnlineRecognizer(ref config);
            });
        }
        finally { strings.ForEach(Marshal.FreeCoTaskMem); } // sherpa copies them
        if (_recognizer == 0) throw new InvalidOperationException("sherpa-onnx could not load the model");
    }

    public nint NewStream() => SherpaOnnxCreateOnlineStream(_recognizer);
    public void Free(nint stream) => SherpaOnnxDestroyOnlineStream(stream);

    /// <summary>Takes in 16 kHz sound. True when that was enough to decode more of it.</summary>
    public bool Accept(nint stream, float[] samples)
    {
        SherpaOnnxOnlineStreamAcceptWaveform(stream, 16000, samples, samples.Length);
        bool decoded = false;
        while (SherpaOnnxIsOnlineStreamReady(_recognizer, stream) != 0)
        {
            SherpaOnnxDecodeOnlineStream(_recognizer, stream);
            decoded = true;
        }
        return decoded;
    }

    public string Text(nint stream)
    {
        var result = SherpaOnnxGetOnlineStreamResult(_recognizer, stream);
        if (result == 0) return "";
        var text = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(result)); // the first field
        SherpaOnnxDestroyOnlineRecognizerResult(result);
        return text?.Trim() ?? "";
    }

    public void Dispose()
    {
        if (_recognizer != 0) SherpaOnnxDestroyOnlineRecognizer(_recognizer);
        _recognizer = 0;
    }
}
