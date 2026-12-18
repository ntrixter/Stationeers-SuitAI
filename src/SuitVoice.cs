using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Manages in-process CPU voice readback via sherpa-onnx Kokoro and plays synthesized speech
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
    private static VoiceLexicon _lexicon;
    private static string _loadedProfilePath;
    private static VoiceProfile _profile;

    // Clips ready to play, in order (main thread only).
    private static readonly Queue<ReadyClip> PlayQueue = new Queue<ReadyClip>();

    private static AudioSource _source;
    private static AudioClip _currentClip;
    private static volatile bool _isSynthesizing;
    private static volatile bool _isInstalling;
    private static string _statusOverride;
    private static bool _errorLogged;

    public static bool IsInstalling => _isInstalling;
    /// <summary>Speech is wanted but no audio has started yet (job waiting or first block synthesizing).</summary>
    public static bool IsPreparing =>
        (_pendingJob.HasValue || _isSynthesizing || PlayQueue.Count > 0) && !(_source != null && _source.isPlaying);

    /// <summary>Audio is playing (more blocks may still be on the way).</summary>
    public static bool IsPlaying => _source != null && _source.isPlaying;

    public static bool IsSpeaking => _isSynthesizing || PlayQueue.Count > 0 || (_source != null && _source.isPlaying);

    public static string StatusSummary()
    {
        if (_isInstalling) return _statusOverride ?? "Installing voice pack...";
        if (!string.IsNullOrEmpty(_statusOverride)) return _statusOverride;

        string runtimeRoot = VoiceRuntimeLocator.ResolveRuntimeRoot(SuitAiConfig.VoiceRuntimeDir?.Value);
        if (!VoiceRuntimeLocator.IsRuntimeInstalled(runtimeRoot, out _, out _, out string missing))
            return "Runtime not installed (" + missing + ")";

        string profileDir = VoiceRuntimeLocator.ResolveProfileDir(SuitAiConfig.VoiceProfileDir?.Value);
        if (_isSynthesizing) return "Synthesizing...";
        if (_source != null && _source.isPlaying) return "Speaking...";
        return _engine != null ? "Ready (Kokoro loaded)" : "Ready (loads on first speech)";
    }

    private static bool _available;
    private static float _nextAvailableCheck;

    /// <summary>Voice readback is on and the voice pack is installed (file check at most every 2 s; main thread).</summary>
    public static bool Available
    {
        get
        {
            if (Time.unscaledTime >= _nextAvailableCheck)
            {
                _nextAvailableCheck = Time.unscaledTime + 2f;
                string root = VoiceRuntimeLocator.ResolveRuntimeRoot(SuitAiConfig.VoiceRuntimeDir?.Value);
                _available = SuitAiConfig.Voice.Value && !_isInstalling && VoiceRuntimeLocator.IsRuntimeInstalled(root, out _, out _, out _);
            }
            return _available;
        }
    }

    /// <summary>Re-check Available on the next read (after the setting changes or an install ends).</summary>
    public static void RefreshAvailable() => _nextAvailableCheck = 0f;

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

        _statusOverride = null;
        EnsureWorkerRunning();

        long gen = Interlocked.Increment(ref _generation);
        if (interrupt) { PlayQueue.Clear(); StopPlaybackOnly(); }

        lock (QueueLock)
        {
            _pendingJob = new SynthJob(
                gen,
                rawText,
                Mathf.Clamp(SuitAiConfig.VoiceSpeed.Value, 0.75f, 1.60f),
                SuitAiConfig.VoiceMaxChars.Value <= 0 ? 0 : Mathf.Clamp(SuitAiConfig.VoiceMaxChars.Value, 100, 20000),
                runtimeRoot,
                profileDir);
        }
        Log.Info($"Voice: reply {gen} queued ({rawText.Length} chars).");
        Wake.Set();
    }

    public static void Test()
    {
        Speak("Voice check. Suit AI voice readback is online. Storm alerts and replies will be read aloud.", true);
    }

    private static string _queuedAlert;

    /// <summary>Speaks an alert now, or after the current speech ends so a reply is not cut off (main thread).</summary>
    public static void SpeakWhenFree(string text)
    {
        if (IsSpeaking || _pendingJob.HasValue) _queuedAlert = text; // a newer alert replaces an older one
        else { Speak(text); _alertGeneration = Interlocked.Read(ref _generation); }
    }

    private static long _alertGeneration = -1;

    /// <summary>The current speech is an alert, not a reply.</summary>
    public static bool SpeakingAlert => Interlocked.Read(ref _generation) == _alertGeneration;

    public static void Stop()
    {
        Interlocked.Increment(ref _generation);
        lock (QueueLock) { _pendingJob = null; }
        while (ReadyQueue.TryDequeue(out _)) { }
        PlayQueue.Clear();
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
                RefreshAvailable();
                _statusOverride = ok ? null : "Install failed: " + msg;
                if (!ok) Log.Error("Voice pack install failed: " + msg);
                else Log.Info("SuitAI Voice pack installed to " + runtimeRoot);
                onStateChanged?.Invoke();
            });
    }

    public static void Pump()
    {
        if (_queuedAlert != null && !IsSpeaking && !_pendingJob.HasValue)
        {
            string alert = _queuedAlert;
            _queuedAlert = null;
            Speak(alert);
            _alertGeneration = Interlocked.Read(ref _generation);
        }

        long current = Interlocked.Read(ref _generation);
        while (ReadyQueue.TryDequeue(out var ready))
        {
            if (ready.Generation == current) PlayQueue.Enqueue(ready);
        }
        while (PlayQueue.Count > 0 && PlayQueue.Peek().Generation != current) PlayQueue.Dequeue();

        // Next block once the previous one has finished.
        if (PlayQueue.Count > 0 && (_source == null || !_source.isPlaying))
        {
            var next = PlayQueue.Dequeue();
            PlayOnUnity(next.Samples, next.SampleRate, next.UnityPitch);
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
        _lexicon = null;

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
            Name = "SuitAI-VoiceTTS"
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

            string profilePath = Path.Combine(job.ProfileDir, "voice_profile.json");
            if (_profile == null || !string.Equals(_loadedProfilePath, profilePath, StringComparison.OrdinalIgnoreCase))
            {
                _profile = VoiceProfile.LoadOrDefault(profilePath);
                _loadedProfilePath = profilePath;
            }
            var profile = _profile ?? new VoiceProfile();

            if (_engine == null || !string.Equals(_loadedModelDir, modelDir, StringComparison.OrdinalIgnoreCase))
            {
                _engine?.Dispose();
                _engine = null;
                _lexicon = new VoiceLexicon(job.ProfileDir, job.RuntimeDir, modelDir);
                _engine = new SherpaPocketEngine(libDir, modelDir, _lexicon.Files, 4);
                _loadedModelDir = modelDir;
            }

            var blocks = VoiceTextCleaner.PrepareBlocks(
                job.Text,
                profile.StationeersCleanup,
                false,
                job.MaxChars,
                100,
                160);
            if (blocks.Count == 0) return;

            // Unknown words are resolved for the whole reply up front, so any lexicon reload (about 2 s) happens
            // before the first audio instead of as a gap mid-reply.
            bool lexiconAdded = false;
            for (int i = 0; i < blocks.Count; i++)
            {
                blocks[i] = _lexicon.Prepare(blocks[i], out bool added);
                lexiconAdded |= added;
            }
            if (lexiconAdded)
            {
                _engine.Dispose();
                _engine = null;
                _engine = new SherpaPocketEngine(libDir, modelDir, _lexicon.Files, 4);
            }

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < blocks.Count; i++)
            {
                if (job.Generation != Interlocked.Read(ref _generation)) { Log.Info($"Voice: reply {job.Generation} replaced after {i}/{blocks.Count} blocks."); return; }

                float[] raw = _engine.Generate(blocks[i], profile.SpeakerId, job.Speed, out int sampleRate);

                // Guard against runaway output: about 2.2 words/s is normal.
                int maxSamples = (int)(sampleRate * (2.0 + 0.75 * VoiceTextCleaner.WordCount(blocks[i])));
                if (raw.Length > maxSamples)
                {
                    Log.Warn($"Voice: block {i + 1} ran long ({raw.Length / sampleRate} s), cut to {maxSamples / sampleRate} s.");
                    Array.Resize(ref raw, maxSamples);
                }

                float[] processed = VoiceDsp.Process(raw, sampleRate, profile.Dsp);
                ReadyQueue.Enqueue(new ReadyClip(job.Generation, processed, sampleRate, 1f));
                if (i == 0) Log.Info($"Voice: reply {job.Generation}, {blocks.Count} blocks, first audio after {sw.ElapsedMilliseconds} ms.");
            }
            Log.Info($"Voice: reply {job.Generation} synthesized in {sw.ElapsedMilliseconds} ms.");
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
