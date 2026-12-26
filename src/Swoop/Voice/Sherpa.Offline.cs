// The offline (whole utterance) recogniser of the same sherpa-onnx 2.0.4 DLL.
using System.Runtime.InteropServices;

namespace Swoop.Voice;

internal sealed partial class Sherpa
{
    /// <summary>One loaded offline NeMo transducer model. Not thread safe: use it from one thread.</summary>
    internal sealed class Offline : IDisposable
    {
        // SherpaOnnxOfflineRecognizerConfig of c-api.h, member for member. Everything that is not set stays zero.
        [StructLayout(LayoutKind.Sequential)]
        struct Transducer { public nint encoder, decoder, joiner; }

        [StructLayout(LayoutKind.Sequential)]
        struct Whisper
        {
            public nint encoder, decoder, language, task;
            public int tailPaddings, tokenTimestamps, segmentTimestamps;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct SenseVoice { public nint model, language; public int useItn; }

        [StructLayout(LayoutKind.Sequential)]
        struct Moonshine { public nint preprocessor, encoder, uncachedDecoder, cachedDecoder, mergedDecoder; }

        [StructLayout(LayoutKind.Sequential)]
        struct FireRed { public nint encoder, decoder; }

        [StructLayout(LayoutKind.Sequential)]
        struct Canary { public nint encoder, decoder, srcLang, tgtLang; public int usePnc; }

        [StructLayout(LayoutKind.Sequential)]
        struct FunAsr
        {
            public nint encoderAdaptor, llm, embedding, tokenizer, systemPrompt, userPrompt;
            public int maxNewTokens;
            public float temperature, topP;
            public int seed;
            public nint language;
            public int itn;
            public nint hotwords;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Qwen3
        {
            public nint convFrontend, encoder, decoder, tokenizer;
            public int maxTotalLen, maxNewTokens;
            public float temperature, topP;
            public int seed;
            public nint hotwords;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Cohere { public nint encoder, decoder, language; public int usePunct, useItn; }

        [StructLayout(LayoutKind.Sequential)]
        struct OfflineModel
        {
            public Transducer transducer;
            public nint paraformer, nemoCtc;
            public Whisper whisper;
            public nint tdnn, tokens;
            public int threads, debug;
            public nint provider, modelType, modelingUnit, bpeVocab, telespeechCtc;
            public SenseVoice senseVoice;
            public Moonshine moonshine;
            public FireRed fireRed;
            public nint dolphin, zipformerCtc;
            public Canary canary;
            public nint wenetCtc, omnilingual, medAsr;
            public FunAsr funAsr;
            public nint fireRedCtc;
            public Qwen3 qwen3;
            public Cohere cohere;
            public nint w2vBert, kaldi;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LanguageModel { public nint model; public float scale; }

        [StructLayout(LayoutKind.Sequential)]
        struct Homophones { public nint dictDir, lexicon, ruleFsts; }

        [StructLayout(LayoutKind.Sequential)]
        struct CtcFst { public nint graph; public int maxActive; }

        [StructLayout(LayoutKind.Sequential)]
        struct OfflineConfig
        {
            public int sampleRate, featureDim;
            public OfflineModel model;
            public LanguageModel lm;
            public nint decodingMethod;
            public int maxActivePaths;
            public nint hotwordsFile;
            public float hotwordsScore;
            public nint ruleFsts, ruleFars;
            public float blankPenalty;
            public Homophones homophones;
            public CtcFst ctcFst;
        }

        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern nint SherpaOnnxCreateOfflineRecognizer(ref OfflineConfig config);
        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDestroyOfflineRecognizer(nint recognizer);
        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern nint SherpaOnnxCreateOfflineStream(nint recognizer);
        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDestroyOfflineStream(nint stream);
        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxAcceptWaveformOffline(nint stream, int rate, float[] samples, int count);
        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDecodeOfflineStream(nint recognizer, nint stream);
        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern nint SherpaOnnxGetOfflineStreamResult(nint stream);
        [DllImport(Api, CallingConvention = CallingConvention.Cdecl)] static extern void SherpaOnnxDestroyOfflineRecognizerResult(nint result);

        nint _recognizer;

        /// <param name="runtime">The folder the streaming recogniser was already loaded from.</param>
        public Offline(string runtime, string model, int threads)
        {
            var onnx = NativeLibrary.Load(Path.GetFullPath(Path.Combine(runtime, "onnxruntime.dll")));

            var strings = new List<nint>();
            nint Utf8(string text) { var p = Marshal.StringToCoTaskMemUTF8(text); strings.Add(p); return p; }
            try
            {
                var config = new OfflineConfig { sampleRate = 16000, featureDim = 80, decodingMethod = Utf8("greedy_search") };
                config.model.transducer.encoder = Utf8(Path.Combine(model, ModelFiles[0]));
                config.model.transducer.decoder = Utf8(Path.Combine(model, ModelFiles[1]));
                config.model.transducer.joiner = Utf8(Path.Combine(model, ModelFiles[2]));
                config.model.tokens = Utf8(Path.Combine(model, ModelFiles[3]));
                config.model.provider = Utf8("cpu");
                config.model.modelType = Utf8("nemo_transducer");
                _recognizer = Quietly(onnx, threads, allowed =>
                {
                    config.model.threads = allowed;
                    return SherpaOnnxCreateOfflineRecognizer(ref config);
                });
            }
            finally { strings.ForEach(Marshal.FreeCoTaskMem); } // sherpa copies them
            if (_recognizer == 0) throw new InvalidOperationException("sherpa-onnx could not load the model");
        }

        /// <summary>The words in a whole stretch of 16 kHz sound.</summary>
        public string Transcribe(float[] samples)
        {
            var stream = SherpaOnnxCreateOfflineStream(_recognizer);
            if (stream == 0) return "";
            try
            {
                SherpaOnnxAcceptWaveformOffline(stream, 16000, samples, samples.Length);
                SherpaOnnxDecodeOfflineStream(_recognizer, stream);
                var result = SherpaOnnxGetOfflineStreamResult(stream);
                if (result == 0) return "";
                var text = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(result)); // the first field
                SherpaOnnxDestroyOfflineRecognizerResult(result);
                return text?.Trim() ?? "";
            }
            finally { SherpaOnnxDestroyOfflineStream(stream); }
        }

        public void Dispose()
        {
            if (_recognizer != 0) SherpaOnnxDestroyOfflineRecognizer(_recognizer);
            _recognizer = 0;
        }
    }
}
