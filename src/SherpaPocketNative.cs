using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace SuitAI;

/// <summary>
/// Minimal P/Invoke wrapper around sherpa-onnx-c-api.dll (v2.0.4) for Pocket TTS offline CPU synthesis.
/// Native DLLs are loaded explicitly from %LOCALAPPDATA%\SuitAI\Voice\lib\ so LaunchPad never scans them.
/// </summary>
internal sealed class SherpaPocketEngine : IDisposable
{
    private const uint LoadWithAlteredSearchPath = 0x00000008;

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadLibraryExW(string lpLibFileName, IntPtr hFile, uint dwFlags);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectoryW(string lpPathName);

    [DllImport("sherpa-onnx-c-api", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxCreateOfflineTts(ref SherpaOnnxOfflineTtsConfig config);

    [DllImport("sherpa-onnx-c-api", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOfflineTts(IntPtr tts);

    [DllImport("sherpa-onnx-c-api", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SherpaOnnxOfflineTtsSampleRate(IntPtr tts);

    [DllImport("sherpa-onnx-c-api", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxOfflineTtsGenerateWithConfig(
        IntPtr tts,
        IntPtr text,
        ref SherpaOnnxGenerationConfig config,
        IntPtr callback,
        IntPtr arg);

    [DllImport("sherpa-onnx-c-api", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOfflineTtsGeneratedAudio(IntPtr p);

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsVitsModelConfig
    {
        public IntPtr Model;
        public IntPtr Lexicon;
        public IntPtr Tokens;
        public IntPtr DataDir;
        public float NoiseScale;
        public float NoiseScaleW;
        public float LengthScale;
        public IntPtr DictDir;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsMatchaModelConfig
    {
        public IntPtr AcousticModel;
        public IntPtr Vocoder;
        public IntPtr Lexicon;
        public IntPtr Tokens;
        public IntPtr DataDir;
        public float NoiseScale;
        public float LengthScale;
        public IntPtr DictDir;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsKokoroModelConfig
    {
        public IntPtr Model;
        public IntPtr Voices;
        public IntPtr Tokens;
        public IntPtr DataDir;
        public float LengthScale;
        public IntPtr DictDir;
        public IntPtr Lexicon;
        public IntPtr Lang;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsKittenModelConfig
    {
        public IntPtr Model;
        public IntPtr Voices;
        public IntPtr Tokens;
        public IntPtr DataDir;
        public float LengthScale;
        public IntPtr Lexicon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsZipvoiceModelConfig
    {
        public IntPtr Tokens;
        public IntPtr Encoder;
        public IntPtr Decoder;
        public IntPtr Vocoder;
        public IntPtr DataDir;
        public IntPtr Lexicon;
        public float FeatScale;
        public float TShift;
        public float TargetRms;
        public float GuidanceScale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsPocketModelConfig
    {
        public IntPtr LmFlow;
        public IntPtr LmMain;
        public IntPtr Encoder;
        public IntPtr Decoder;
        public IntPtr TextConditioner;
        public IntPtr VocabJson;
        public IntPtr TokenScoresJson;
        public int VoiceEmbeddingCacheCapacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsSupertonicModelConfig
    {
        public IntPtr DurationPredictor;
        public IntPtr TextEncoder;
        public IntPtr VectorEstimator;
        public IntPtr Vocoder;
        public IntPtr TtsJson;
        public IntPtr UnicodeIndexer;
        public IntPtr VoiceStyle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsModelConfig
    {
        public SherpaOnnxOfflineTtsVitsModelConfig Vits;
        public int NumThreads;
        public int Debug;
        public IntPtr Provider;
        public SherpaOnnxOfflineTtsMatchaModelConfig Matcha;
        public SherpaOnnxOfflineTtsKokoroModelConfig Kokoro;
        public SherpaOnnxOfflineTtsKittenModelConfig Kitten;
        public SherpaOnnxOfflineTtsZipvoiceModelConfig Zipvoice;
        public SherpaOnnxOfflineTtsPocketModelConfig Pocket;
        public SherpaOnnxOfflineTtsSupertonicModelConfig Supertonic;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxOfflineTtsConfig
    {
        public SherpaOnnxOfflineTtsModelConfig Model;
        public IntPtr RuleFsts;
        public int MaxNumSentences;
        public IntPtr RuleFars;
        public float SilenceScale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxGenerationConfig
    {
        public float SilenceScale;
        public float Speed;
        public int Sid;
        public IntPtr ReferenceAudio;
        public int ReferenceAudioLen;
        public int ReferenceSampleRate;
        public IntPtr ReferenceText;
        public int NumSteps;
        public IntPtr Extra;
        public IntPtr PhonemeCodepoints;
        public IntPtr PhonemeCodepointsLens;
        public int PhonemeCodepointsNumSentences;
        public IntPtr Tokens;
        public IntPtr TokensLens;
        public int TokensNumSentences;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SherpaOnnxGeneratedAudio
    {
        public IntPtr Samples;
        public int N;
        public int SampleRate;
    }

    private sealed class Utf8Arena : IDisposable
    {
        private readonly List<IntPtr> _ptrs = new List<IntPtr>();

        public IntPtr Alloc(string value)
        {
            if (value == null) return IntPtr.Zero;
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            IntPtr mem = Marshal.AllocHGlobal(utf8.Length + 1);
            Marshal.Copy(utf8, 0, mem, utf8.Length);
            Marshal.WriteByte(mem, utf8.Length, 0);
            _ptrs.Add(mem);
            return mem;
        }

        public void Dispose()
        {
            for (int i = 0; i < _ptrs.Count; i++)
            {
                if (_ptrs[i] != IntPtr.Zero)
                    Marshal.FreeHGlobal(_ptrs[i]);
            }
            _ptrs.Clear();
        }
    }

    private static readonly object LoadLock = new object();
    private static bool _dllsLoaded;

    private readonly object _synthLock = new object();
    private IntPtr _ttsHandle;
    private bool _disposed;

    public int SampleRate { get; }

    public SherpaPocketEngine(string libDir, string modelDir, int numThreads = 4)
    {
        EnsureNativeLibrariesLoaded(libDir);

        using var arena = new Utf8Arena();
        var config = new SherpaOnnxOfflineTtsConfig
        {
            Model = new SherpaOnnxOfflineTtsModelConfig
            {
                NumThreads = Math.Max(1, numThreads),
                Debug = 0,
                Provider = arena.Alloc("cpu"),
                Pocket = new SherpaOnnxOfflineTtsPocketModelConfig
                {
                    LmFlow = arena.Alloc(Path.Combine(modelDir, "lm_flow.int8.onnx")),
                    LmMain = arena.Alloc(Path.Combine(modelDir, "lm_main.int8.onnx")),
                    Encoder = arena.Alloc(Path.Combine(modelDir, "encoder.onnx")),
                    Decoder = arena.Alloc(Path.Combine(modelDir, "decoder.int8.onnx")),
                    TextConditioner = arena.Alloc(Path.Combine(modelDir, "text_conditioner.onnx")),
                    VocabJson = arena.Alloc(Path.Combine(modelDir, "vocab.json")),
                    TokenScoresJson = arena.Alloc(Path.Combine(modelDir, "token_scores.json")),
                    VoiceEmbeddingCacheCapacity = 50,
                }
            },
            RuleFsts = IntPtr.Zero,
            MaxNumSentences = 1,
            RuleFars = IntPtr.Zero,
            SilenceScale = 0.2f,
        };

        _ttsHandle = SherpaOnnxCreateOfflineTts(ref config);
        if (_ttsHandle == IntPtr.Zero)
            throw new InvalidOperationException("SherpaOnnxCreateOfflineTts returned null. Check Pocket TTS model paths.");

        SampleRate = SherpaOnnxOfflineTtsSampleRate(_ttsHandle);
    }

    private static void EnsureNativeLibrariesLoaded(string libDir)
    {
        lock (LoadLock)
        {
            if (_dllsLoaded) return;

            string ortPath = Path.Combine(libDir, "onnxruntime.dll");
            string apiPath = Path.Combine(libDir, "sherpa-onnx-c-api.dll");
            if (!File.Exists(ortPath) || !File.Exists(apiPath))
                throw new FileNotFoundException($"Missing native sherpa-onnx DLLs in '{libDir}'.");

            SetDllDirectoryW(libDir);
            IntPtr hOrt = LoadLibraryExW(ortPath, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (hOrt == IntPtr.Zero)
                throw new DllNotFoundException($"Failed to load onnxruntime.dll (Win32 error {Marshal.GetLastWin32Error()}).");

            IntPtr hApi = LoadLibraryExW(apiPath, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (hApi == IntPtr.Zero)
                throw new DllNotFoundException($"Failed to load sherpa-onnx-c-api.dll (Win32 error {Marshal.GetLastWin32Error()}).");

            _dllsLoaded = true;
        }
    }

    public float[] Generate(
        string text,
        float[] referenceAudio,
        int referenceSampleRate,
        float speed,
        int numSteps,
        float temperature,
        int seed,
        out int outputSampleRate)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Input text cannot be empty.", nameof(text));
        if (referenceAudio == null || referenceAudio.Length == 0)
            throw new ArgumentException("Reference audio cannot be empty.", nameof(referenceAudio));

        lock (_synthLock)
        {
            if (_disposed || _ttsHandle == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(SherpaPocketEngine));

            using var arena = new Utf8Arena();
            IntPtr textPtr = arena.Alloc(text);
            string extraJson = string.Format(
                CultureInfo.InvariantCulture,
                "{{\"temperature\": {0:0.00}, \"seed\": {1}, \"max_reference_audio_len\": 10.0}}",
                Math.Max(0.10f, Math.Min(0.90f, temperature)),
                seed);
            IntPtr extraPtr = arena.Alloc(extraJson);

            GCHandle refHandle = GCHandle.Alloc(referenceAudio, GCHandleType.Pinned);
            IntPtr audioPtr = IntPtr.Zero;
            try
            {
                var genCfg = new SherpaOnnxGenerationConfig
                {
                    SilenceScale = 0.2f,
                    Speed = Math.Max(0.50f, Math.Min(2.00f, speed)),
                    Sid = 0,
                    ReferenceAudio = refHandle.AddrOfPinnedObject(),
                    ReferenceAudioLen = referenceAudio.Length,
                    ReferenceSampleRate = referenceSampleRate,
                    ReferenceText = IntPtr.Zero,
                    NumSteps = Math.Max(1, Math.Min(20, numSteps)),
                    Extra = extraPtr,
                    PhonemeCodepoints = IntPtr.Zero,
                    PhonemeCodepointsLens = IntPtr.Zero,
                    PhonemeCodepointsNumSentences = 0,
                    Tokens = IntPtr.Zero,
                    TokensLens = IntPtr.Zero,
                    TokensNumSentences = 0,
                };

                audioPtr = SherpaOnnxOfflineTtsGenerateWithConfig(_ttsHandle, textPtr, ref genCfg, IntPtr.Zero, IntPtr.Zero);
                if (audioPtr == IntPtr.Zero)
                    throw new InvalidOperationException("SherpaOnnxOfflineTtsGenerateWithConfig returned null.");

                var audio = Marshal.PtrToStructure<SherpaOnnxGeneratedAudio>(audioPtr);
                if (audio.Samples == IntPtr.Zero || audio.N <= 0)
                    throw new InvalidOperationException("Pocket TTS generated zero audio samples.");

                float[] samples = new float[audio.N];
                Marshal.Copy(audio.Samples, samples, 0, audio.N);
                outputSampleRate = audio.SampleRate > 0 ? audio.SampleRate : SampleRate;
                return samples;
            }
            finally
            {
                if (audioPtr != IntPtr.Zero)
                    SherpaOnnxDestroyOfflineTtsGeneratedAudio(audioPtr);
                if (refHandle.IsAllocated)
                    refHandle.Free();
            }
        }
    }

    public void Dispose()
    {
        lock (_synthLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_ttsHandle != IntPtr.Zero)
            {
                SherpaOnnxDestroyOfflineTts(_ttsHandle);
                _ttsHandle = IntPtr.Zero;
            }
        }
    }
}
