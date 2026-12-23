using System;
using System.Collections.Generic;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Alert sounds. Attention (info alerts, AI results, approvals) is the mod's own three-note chime and Alarm its own
/// two-tone sound, at every volume: the volume scales them evenly up to 100%, and above it the gain is baked into the
/// samples and soft-limited. Reply uses the game's own UI sound (UIAudioManager), which goes through the game's mixer
/// and follows its volume settings; above 100% that one cannot be made louder, so the mod plays its own notes.
/// </summary>
internal static class AlertSound
{
    public enum Kind { Reply, Attention, Alarm }

    private static readonly int ReplyHash = UIAudioManager.TaskCompleteHash;

    private static AudioSource _source;
    private static readonly Dictionary<(Kind, int), AudioClip> Clips = new Dictionary<(Kind, int), AudioClip>();
    private static float _lastPlayed = -10f;
    private static Kind _lastKind;
    private static bool _gameFailedLogged;

    /// <summary>Plays a sound at the Alerts volume (alarms at AlarmVolume). force = play even with Sound off (the volume test).</summary>
    public static void Play(Kind kind, bool force = false)
    {
        if (!force && !SuitAiConfig.Sound.Value) return;
        float vol = kind == Kind.Alarm ? SuitAiConfig.AlarmVolume.Value : SuitAiConfig.SoundVolume.Value;
        PlayAt(kind, vol);
    }

    public static void PlayAt(Kind kind, float vol)
    {
        vol = Mathf.Clamp(vol, 0f, 3f);
        if (vol <= 0f) return;
        float now = Time.unscaledTime;
        // A reply and an approval in the same moment: one sound. An alarm is never dropped behind a reply sound.
        if (now - _lastPlayed < 0.4f && !(kind == Kind.Alarm && _lastKind != Kind.Alarm)) return;
        _lastPlayed = now;
        _lastKind = kind;

        if (kind == Kind.Reply && vol <= 1f)
        {
            try
            {
                var src = UIAudioManager.Play(ReplyHash);
                if (src != null)
                {
                    src.GameAudioSource?.SetVolumeMultiplier(ReplyHash, vol);
                    return;
                }
            }
            catch (Exception e)
            {
                if (!_gameFailedLogged) { _gameFailedLogged = true; Log.Warn("Game UI sound failed, using the built-in chime: " + e.Message); }
            }
        }
        PlayOwn(kind, vol);
    }

    // The mod's own sound, louder than 100% when asked: the gain is in the samples, soft-limited so it does not clip.
    private static void PlayOwn(Kind kind, float vol)
    {
        try
        {
            if (!_source)
            {
                var go = new GameObject("SuitAI Alert Sound");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _source = go.AddComponent<AudioSource>();
                _source.playOnAwake = false;
                _source.spatialBlend = 0f;
            }
            float gain = Mathf.Max(1f, vol);
            int step = Mathf.RoundToInt(gain * 4f); // cache per 25% step
            if (!Clips.TryGetValue((kind, step), out var clip) || !clip)
            {
                clip = Make(kind, step / 4f);
                Clips[(kind, step)] = clip;
            }
            _source.PlayOneShot(clip, Mathf.Min(1f, vol) * 0.5f);
        }
        catch (Exception e) { Log.Warn("Alert sound failed: " + e.Message); }
    }

    private static AudioClip Make(Kind kind, float gain)
    {
        float[] data;
        switch (kind)
        {
            case Kind.Reply: data = Notes(0.11f, 18f, 880f, 1318.5f); break;
            case Kind.Attention: data = Notes(0.11f, 18f, 1318.5f, 987.8f, 1318.5f); break;
            default: data = Alarm(); break;
        }
        if (gain > 1f)
            for (int i = 0; i < data.Length; i++) data[i] = SoftLimit(data[i] * gain);
        var clip = AudioClip.Create("SuitAI " + kind + " x" + gain.ToString("0.##"), data.Length, 1, Rate, false);
        clip.SetData(data, 0);
        return clip;
    }

    private const int Rate = 44100;

    // tanh-like curve: unchanged near 0, never past ±1.
    private static float SoftLimit(float x)
    {
        float e = Mathf.Exp(2f * x);
        return (e - 1f) / (e + 1f);
    }

    // Short sine notes with a soft attack and decay.
    private static float[] Notes(float noteLen, float decay, params float[] notes)
    {
        int per = (int)(Rate * noteLen);
        int tail = (int)(Rate * 0.12f);
        var data = new float[per * notes.Length + tail];
        for (int n = 0; n < notes.Length; n++)
        {
            int len = per + (n == notes.Length - 1 ? tail : 0);
            for (int i = 0; i < len; i++)
            {
                float t = i / (float)Rate;
                float env = Mathf.Min(1f, i / (Rate * 0.005f)) * Mathf.Exp(-t * decay);
                data[n * per + i] += Mathf.Sin(2f * Mathf.PI * notes[n] * t) * env * 0.6f;
            }
        }
        return data;
    }

    // Two-tone alarm: lower, longer and harsher than the chime (a square-ish wave), played twice.
    private static float[] Alarm()
    {
        const float noteLen = 0.22f;
        float[] tones = { 660f, 440f, 660f, 440f };
        int per = (int)(Rate * noteLen);
        var data = new float[per * tones.Length + (int)(Rate * 0.05f)];
        for (int n = 0; n < tones.Length; n++)
        {
            for (int i = 0; i < per; i++)
            {
                float t = i / (float)Rate;
                float env = Mathf.Min(1f, i / (Rate * 0.01f)) * Mathf.Min(1f, (per - i) / (Rate * 0.02f));
                float s = Mathf.Sin(2f * Mathf.PI * tones[n] * t);
                s = s + 0.3f * Mathf.Sin(2f * Mathf.PI * tones[n] * 3f * t); // odd harmonic: harsher
                data[n * per + i] = s * env * 0.45f;
            }
        }
        return data;
    }
}
