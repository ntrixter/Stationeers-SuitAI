using System;
using UnityEngine;

namespace SuitAI;

/// <summary>
/// Alert sounds for a reply or an approval while the panel is closed. Uses the game's own UI sounds
/// (UIAudioManager), which go through the game's mixer and so follow its volume settings; the mod's
/// volume setting scales them. If the game's sound cannot be played, a short generated chime is used.
/// </summary>
internal static class AlertSound
{
    public enum Kind { Reply, Attention }

    private static readonly int ReplyHash = UIAudioManager.TaskCompleteHash;
    private static readonly int AttentionHash = UIAudioManager.PointOfInterestDiscovered;

    private static AudioSource _fallback;
    private static AudioClip _replyClip, _attentionClip;
    private static float _lastPlayed = -10f;
    private static bool _gameFailedLogged;

    public static void Play(Kind kind)
    {
        if (!SuitAiConfig.Sound.Value) return;
        float vol = Mathf.Clamp01(SuitAiConfig.SoundVolume.Value);
        if (vol <= 0f) return;
        if (Time.unscaledTime - _lastPlayed < 0.4f) return; // a reply and an approval in the same moment: one sound
        _lastPlayed = Time.unscaledTime;

        try
        {
            var hash = kind == Kind.Reply ? ReplyHash : AttentionHash;
            var src = UIAudioManager.Play(hash);
            if (src != null)
            {
                src.GameAudioSource?.SetVolumeMultiplier(hash, vol);
                return;
            }
        }
        catch (Exception e)
        {
            if (!_gameFailedLogged) { _gameFailedLogged = true; Log.Warn("Game UI sound failed, using the built-in chime: " + e.Message); }
        }
        PlayChime(kind, vol);
    }

    private static void PlayChime(Kind kind, float vol)
    {
        try
        {
            if (!_fallback)
            {
                var go = new GameObject("SuitAI Alert Sound");
                UnityEngine.Object.DontDestroyOnLoad(go);
                _fallback = go.AddComponent<AudioSource>();
                _fallback.playOnAwake = false;
                _fallback.spatialBlend = 0f;
            }
            var clip = kind == Kind.Reply
                ? (_replyClip ? _replyClip : _replyClip = Chime("SuitAI reply", 880f, 1318.5f))
                : (_attentionClip ? _attentionClip : _attentionClip = Chime("SuitAI attention", 1318.5f, 987.8f, 1318.5f));
            _fallback.PlayOneShot(clip, vol * 0.5f);
        }
        catch (Exception e) { Log.Warn("Alert chime failed: " + e.Message); }
    }

    // Short sine notes with a soft attack and decay.
    private static AudioClip Chime(string name, params float[] notes)
    {
        const int rate = 44100;
        const float noteLen = 0.11f;
        int per = (int)(rate * noteLen);
        int tail = (int)(rate * 0.12f);
        var data = new float[per * notes.Length + tail];
        for (int n = 0; n < notes.Length; n++)
        {
            int len = per + (n == notes.Length - 1 ? tail : 0);
            for (int i = 0; i < len; i++)
            {
                float t = i / (float)rate;
                float env = Mathf.Min(1f, i / (rate * 0.005f)) * Mathf.Exp(-t * 18f);
                data[n * per + i] += Mathf.Sin(2f * Mathf.PI * notes[n] * t) * env * 0.6f;
            }
        }
        var clip = AudioClip.Create(name, data.Length, 1, rate, false);
        clip.SetData(data, 0);
        return clip;
    }
}
