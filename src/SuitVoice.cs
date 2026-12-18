using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Manages in-process CPU voice readback via sherpa-onnx Pocket TTS and plays synthesized speech
/// on a dedicated Unity AudioSource without blocking the game's main thread.
/// </summary>
internal static class SuitVoice
{
    private readonly struct SynthJob
    {
        public readonly long Generation;
        public readonly string Text;
        public readonly float Speed;
        public readonly int MaxChars;
        public readonly string RuntimeDir;
        public readonly string ProfileDir;

        public SynthJob(long generation, string text, float speed, int maxChars, string runtimeDir, string profileDir)
        {
            Generation = generation;
            Text = text;
            Speed = speed;
            MaxChars = maxChars;
            RuntimeDir = runtimeDir;
            ProfileDir = profileDir;
        }
    }

    private readonly struct ReadyClip
    {
        public readonly long Generation;
        public readonly float[] Samples;
        public readonly int SampleRate;
        public readonly float UnityPitch;

        public ReadyClip(long generation, float[] samples, int sampleRate, float unityPitch)
        {
            Generation = generation;
            Samples = samples;
            SampleRate = sampleRate;
            UnityPitch = unityPitch;
        }
    }

    private static readonly object QueueLock = new object();
    private static readonly AutoResetEvent Wake = new AutoResetEvent(false);
    private static readonly ConcurrentQueue<ReadyClip> ReadyQueue = new ConcurrentQueue<ReadyClip>();

    private static Thread _worker;
    private static bool _shuttingDown;
    private static SynthJob? _pendingJob;
    private static long _generation;

    private static SherpaPocketEngine _engine;
    private static string _loadedModelDir;
    private static float[] _refAudio;
    private static int _refSampleRate;
    private static string _loadedRefPath;
    private static VoiceProfile _profile;

    private static AudioSource _source;
    private static AudioClip _currentClip;
    private static volatile bool _isSynthesizing;
    private static volatile bool _isInstalling;
    private static string _statusOverride;
    private static bool _errorLogged;

    public static bool IsInstalling => _isInstalling;
    public static bool IsSpeaking => _isSynthesizing || (_source != null && _source.isPlaying);

    public static string StatusSummary()
    {
        if (_isInstalling) return _statusOverride ?? "Installing voice pack...";
        if (!string.IsNullOrEmpty(_statusOverride)) return _statusOverride;

        string runtimeRoot = VoiceRuntimeLocator.ResolveRuntimeRoot(SuitAiConfig.VoiceRuntimeDir?.Value);
        if (!VoiceRuntimeLocator.IsRuntimeInstalled(runtimeRoot, out _, out _, out string missing))
            return "Runtime not installed (" + missing + ")";

        string profileDir = VoiceRuntimeLocator.ResolveProfileDir(SuitAiConfig.VoiceProfileDir?.Value);
        if (!File.Exists(Path.Combine(profileDir, "skippy_reference.wav")))
            return "Missing Voice\\skippy_reference.wav";

        if (_isSynthesizing) return "Synthesizing...";
        if (_source != null && _source.isPlaying) return "Speaking...";
        return _engine != null ? "Ready (Pocket TTS loaded)" : "Ready (loads on first speech)";
    }

    public static void Speak(string rawText, bool interrupt = true)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return;

        string runtimeRoot = VoiceRuntimeLocator.ResolveRuntimeRoot(SuitAiConfig.VoiceRuntimeDir?.Value);
        if (!VoiceRuntimeLocator.IsRuntimeInstalled(runtimeRoot, out _, out _, out string missing))
        {
            _statusOverride = "Runtime not installed";
            if (!_errorLogged)
            {
                _errorLogged = true;
                Log.Warn("SuitAI Voice skipped: " + missing + ". Use Settings -> VOICE -> Download Voice Pack.");
            }
            return;
        }

        string profileDir = VoiceRuntimeLocator.ResolveProfileDir(SuitAiConfig.VoiceProfileDir?.Value);
        if (!File.Exists(Path.Combine(profileDir, "skippy_reference.wav")))
        {
            _statusOverride = "Missing skippy_reference.wav";
            if (!_errorLogged)
            {
                _errorLogged = true;
                Log.Warn("SuitAI Voice skipped: missing " + Path.Combine(profileDir, "skippy_reference.wav"));
            }
            return;
        }

        _statusOverride = null;
        EnsureWorkerRunning();

        long gen = Interlocked.Increment(ref _generation);
        if (interrupt) StopPlaybackOnly();

        lock (QueueLock)
        {
            _pendingJob = new SynthJob(
                gen,
                rawText,
                Mathf.Clamp(SuitAiConfig.VoiceSpeed.Value, 0.75f, 1.60f),
                Mathf.Clamp(SuitAiConfig.VoiceMaxChars.Value, 100, 2000),
                runtimeRoot,
                profileDir);
        }
        Wake.Set();
    }

    public static void Test()
    {
        Speak("Please, hold your applause. Suit A I voice readback is online and ready to supervise your questionable engineering decisions, monkey.", true);
    }

    public static void Stop()
    {
        Interlocked.Increment(ref _generation);
        lock (QueueLock) { _pendingJob = null; }
        while (ReadyQueue.TryDequeue(out _)) { }
        StopPlaybackOnly();
    }

    public static void StartInstall(Action onStateChanged = null)
    {
        if (_isInstalling) return;
        _isInstalling = true;
        _errorLogged = false;
        _statusOverride = "Starting download...";
        onStateChanged?.Invoke();

        string runtimeRoot = VoiceRuntimeLocator.ResolveRuntimeRoot(SuitAiConfig.VoiceRuntimeDir?.Value);
        VoiceRuntimeLocator.StartInstall(
            runtimeRoot,
            msg => { _statusOverride = msg; },
            (ok, msg) =>
            {
                _isInstalling = false;
                _statusOverride = ok ? null : "Install failed: " + msg;
                if (!ok) Log.Error("Voice pack install failed: " + msg);
                else Log.Info("SuitAI Voice pack installed to " + runtimeRoot);
                onStateChanged?.Invoke();
            });
    }

    public static void Pump()
    {
        while (ReadyQueue.TryDequeue(out var ready))
        {
            if (ready.Generation != Interlocked.Read(ref _generation)) continue;
            PlayOnUnity(ready.Samples, ready.SampleRate, ready.UnityPitch);
        }

        if (_source != null && _source.isPlaying)
        {
            float vol = Mathf.Clamp01(SuitAiConfig.VoiceVolume.Value);
            if (Mathf.Abs(_source.volume - vol) > 0.01f) _source.volume = vol;
        }
    }

    public static void Shutdown()
    {
        _shuttingDown = true;
        Interlocked.Increment(ref _generation);
        lock (QueueLock) { _pendingJob = null; }
        Wake.Set();

        try { _worker?.Join(1500); } catch { }
        _worker = null;

        try { _engine?.Dispose(); } catch { }
        _engine = null;
        _loadedModelDir = null;

        StopPlaybackOnly();
        if (_source != null)
        {
            UnityEngine.Object.Destroy(_source.gameObject);
            _source = null;
        }
    }

    private static void EnsureWorkerRunning()
    {
        if (_worker != null && _worker.IsAlive) return;
        _shuttingDown = false;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "SuitAI-PocketTTS"
        };
        _worker.Start();
    }

    private static void WorkerLoop()
    {
        while (!_shuttingDown)
        {
            SynthJob? job = null;
            lock (QueueLock)
            {
                if (_pendingJob.HasValue)
                {
                    job = _pendingJob;
                    _pendingJob = null;
                }
            }

            if (!job.HasValue)
            {
                Wake.WaitOne(250);
                continue;
            }

            RunJob(job.Value);
        }
    }

    private static void RunJob(SynthJob job)
    {
        if (job.Generation != Interlocked.Read(ref _generation)) return;

        _isSynthesizing = true;
        try
        {
            if (!VoiceRuntimeLocator.IsRuntimeInstalled(job.RuntimeDir, out string libDir, out string modelDir, out string missing))
            {
                _statusOverride = missing;
                return;
            }

            if (_engine == null || !string.Equals(_loadedModelDir, modelDir, StringComparison.OrdinalIgnoreCase))
            {
                _engine?.Dispose();
                _engine = new SherpaPocketEngine(libDir, modelDir, 4);
                _loadedModelDir = modelDir;
            }

            string refWavPath = Path.Combine(job.ProfileDir, "skippy_reference.wav");
            string profilePath = Path.Combine(job.ProfileDir, "skippy_voice_profile.json");
            if (_refAudio == null || !string.Equals(_loadedRefPath, refWavPath, StringComparison.OrdinalIgnoreCase))
            {
                _refAudio = VoiceProfile.ReadMonoPcm16Wav(refWavPath, out _refSampleRate);
                _profile = VoiceProfile.LoadOrDefault(profilePath);
                _loadedRefPath = refWavPath;
            }
            var profile = _profile ?? new VoiceProfile();

            string speechText = VoiceTextCleaner.PrepareForSpeech(
                job.Text,
                profile.StationeersCleanup,
                profile.KeepConsistentVoice,
                job.MaxChars);
            if (string.IsNullOrEmpty(speechText)) return;
            if (job.Generation != Interlocked.Read(ref _generation)) return;

            float pitchFactor = (float)Math.Pow(2.0, profile.PitchSemitones / 12.0);
            float pocketSpeed = Math.Max(0.50f, Math.Min(2.00f, job.Speed / pitchFactor));

            float[] raw = _engine.Generate(
                speechText,
                _refAudio,
                _refSampleRate,
                pocketSpeed,
                profile.NumSteps,
                profile.Temperature,
                profile.Seed,
                out int sampleRate);

            if (job.Generation != Interlocked.Read(ref _generation)) return;

            float[] processed = VoiceDsp.Process(raw, sampleRate, profile.Dsp);
            if (job.Generation != Interlocked.Read(ref _generation)) return;

            ReadyQueue.Enqueue(new ReadyClip(job.Generation, processed, sampleRate, pitchFactor));
            _statusOverride = null;
        }
        catch (Exception e)
        {
            _statusOverride = "Voice error: " + e.Message;
            Log.Error("SuitAI Voice synthesis failed", e);
        }
        finally
        {
            _isSynthesizing = false;
        }
    }

    private static void PlayOnUnity(float[] samples, int sampleRate, float unityPitch)
    {
        if (samples == null || samples.Length == 0 || sampleRate <= 0) return;

        if (_source == null)
        {
            var go = new GameObject("SuitAI Voice");
            UnityEngine.Object.DontDestroyOnLoad(go);
            _source = go.AddComponent<AudioSource>();
            _source.playOnAwake = false;
            _source.spatialBlend = 0f;
            _source.ignoreListenerPause = true;
        }

        StopPlaybackOnly();

        var clip = AudioClip.Create("SuitAI Voice", samples.Length, 1, sampleRate, false);
        clip.SetData(samples, 0);
        _currentClip = clip;
        _source.clip = clip;
        _source.pitch = Mathf.Clamp(unityPitch, 0.5f, 2.0f);
        _source.volume = Mathf.Clamp01(SuitAiConfig.VoiceVolume.Value);
        _source.Play();
    }

    private static void StopPlaybackOnly()
    {
        if (_source != null)
        {
            _source.Stop();
            _source.clip = null;
        }
        if (_currentClip != null)
        {
            UnityEngine.Object.Destroy(_currentClip);
            _currentClip = null;
        }
    }
}
