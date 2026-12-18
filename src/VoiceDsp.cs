using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace SuitAI;

internal sealed class VoiceDspSettings
{
    [JsonProperty("enabled")]
    public bool Enabled { get; set; } = true;
    [JsonProperty("highpass_hz")]
    public float HighpassHz { get; set; } = 120f;
    [JsonProperty("lowpass_hz")]
    public float LowpassHz { get; set; } = 9500f;
    [JsonProperty("presence_db")]
    public float PresenceDb { get; set; } = 2.5f;
    [JsonProperty("presence_hz")]
    public float PresenceHz { get; set; } = 2800f;
    [JsonProperty("ai_shimmer")]
    public float AiShimmer { get; set; } = 0.10f;
    [JsonProperty("compression")]
    public float Compression { get; set; } = 0.26f;
    [JsonProperty("gain_db")]
    public float GainDb { get; set; } = 0f;
}

/// <summary>
/// Mono float32 DSP chain matching the Python prototype: RBJ biquads, damped micro-delay AI shimmer,
/// smooth envelope compressor with soft tanh limiter, and peak safety clamp.
/// </summary>
internal static class VoiceDsp
{
    public static float[] Process(float[] input, int sampleRate, VoiceDspSettings cfg)
    {
        if (input == null || input.Length == 0) return input ?? Array.Empty<float>();
        cfg ??= new VoiceDspSettings();

        double[] buf = new double[input.Length];
        for (int i = 0; i < input.Length; i++) buf[i] = input[i];

        if (cfg.Enabled)
        {
            BiquadHighpassInPlace(buf, sampleRate, cfg.HighpassHz, 0.7071);
            BiquadLowpassInPlace(buf, sampleRate, cfg.LowpassHz, 0.7071);
            BiquadPeakingInPlace(buf, sampleRate, cfg.PresenceHz, cfg.PresenceDb, 1.2);
            buf = ApplyAiShimmer(buf, sampleRate, cfg.AiShimmer);
            ApplyCompressionInPlace(buf, sampleRate, cfg.Compression);
        }

        if (Math.Abs(cfg.GainDb) >= 0.05f)
        {
            double gain = Math.Pow(10.0, cfg.GainDb / 20.0);
            for (int i = 0; i < buf.Length; i++) buf[i] *= gain;
        }

        double peak = 0.0;
        for (int i = 0; i < buf.Length; i++)
        {
            double a = Math.Abs(buf[i]);
            if (a > peak) peak = a;
        }
        double scale = peak > 0.92 ? 0.92 / peak : 1.0;

        float[] result = new float[buf.Length];
        for (int i = 0; i < buf.Length; i++) result[i] = (float)(buf[i] * scale);
        return result;
    }

    private static void ApplyBiquadInPlace(double[] x, double b0, double b1, double b2, double a0, double a1, double a2)
    {
        double nb0 = b0 / a0, nb1 = b1 / a0, nb2 = b2 / a0;
        double na1 = a1 / a0, na2 = a2 / a0;
        double z1 = 0.0, z2 = 0.0;

        for (int i = 0; i < x.Length; i++)
        {
            double xi = x[i];
            double yi = nb0 * xi + z1;
            z1 = nb1 * xi - na1 * yi + z2;
            z2 = nb2 * xi - na2 * yi;
            x[i] = yi;
        }
    }

    private static void BiquadHighpassInPlace(double[] x, int sr, double cutoffHz, double q)
    {
        if (cutoffHz <= 20.0 || x.Length == 0) return;
        double fc = Math.Min(cutoffHz, sr * 0.45);
        double w0 = 2.0 * Math.PI * fc / sr;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        ApplyBiquadInPlace(x, (1.0 + cosW0) * 0.5, -(1.0 + cosW0), (1.0 + cosW0) * 0.5, 1.0 + alpha, -2.0 * cosW0, 1.0 - alpha);
    }

    private static void BiquadLowpassInPlace(double[] x, int sr, double cutoffHz, double q)
    {
        if (cutoffHz >= 11500.0 || x.Length == 0) return;
        double fc = Math.Max(100.0, Math.Min(cutoffHz, sr * 0.48));
        double w0 = 2.0 * Math.PI * fc / sr;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        ApplyBiquadInPlace(x, (1.0 - cosW0) * 0.5, 1.0 - cosW0, (1.0 - cosW0) * 0.5, 1.0 + alpha, -2.0 * cosW0, 1.0 - alpha);
    }

    private static void BiquadPeakingInPlace(double[] x, int sr, double centerHz, double gainDb, double q)
    {
        if (Math.Abs(gainDb) < 0.05 || x.Length == 0) return;
        double fc = Math.Max(80.0, Math.Min(centerHz, sr * 0.45));
        double aAmp = Math.Pow(10.0, gainDb / 40.0);
        double w0 = 2.0 * Math.PI * fc / sr;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        ApplyBiquadInPlace(x, 1.0 + alpha * aAmp, -2.0 * cosW0, 1.0 - alpha * aAmp, 1.0 + alpha / aAmp, -2.0 * cosW0, 1.0 - alpha / aAmp);
    }

    private static double[] ApplyAiShimmer(double[] x, int sr, double amount)
    {
        double amt = Math.Max(0.0, Math.Min(1.0, amount));
        if (amt <= 0.005 || x.Length == 0) return x;

        int d1 = Math.Max(1, (int)Math.Round(0.0075 * sr));
        int d2 = Math.Max(1, (int)Math.Round(0.0113 * sr));
        double[] wet = new double[x.Length];
        for (int i = d1; i < x.Length; i++) wet[i] += 0.6 * x[i - d1];
        for (int i = d2; i < x.Length; i++) wet[i] += 0.4 * x[i - d2];

        BiquadLowpassInPlace(wet, sr, 5500.0, 0.7071);

        double wetMix = 0.20 * amt;
        double dryMix = 1.0 - 0.10 * amt;
        double[] outArr = new double[x.Length];
        for (int i = 0; i < x.Length; i++)
            outArr[i] = dryMix * x[i] + wetMix * wet[i];
        return outArr;
    }

    private static void ApplyCompressionInPlace(double[] x, int sr, double amount)
    {
        double amt = Math.Max(0.0, Math.Min(1.0, amount));
        if (amt <= 0.005 || x.Length == 0) return;

        double attackCoeff = Math.Exp(-1.0 / Math.Max(1.0, 0.005 * sr));
        double releaseCoeff = Math.Exp(-1.0 / Math.Max(1.0, 0.080 * sr));
        double threshold = 0.35 - 0.20 * amt;
        double ratio = 1.0 + 5.0 * amt;
        double makeup = 1.0 + 0.45 * amt;
        double drive = 1.0 + 0.3 * amt;
        double norm = Math.Tanh(drive);
        const double eps = 1e-6;

        double env = 0.0;
        for (int i = 0; i < x.Length; i++)
        {
            double level = Math.Abs(x[i]);
            double coeff = level > env ? attackCoeff : releaseCoeff;
            env = coeff * env + (1.0 - coeff) * level;

            double gain = 1.0;
            if (env > threshold)
            {
                double targetEnv = threshold + (env - threshold) / ratio;
                gain = targetEnv / (env + eps);
            }
            x[i] = Math.Tanh(x[i] * gain * makeup * drive) / norm;
        }
    }
}

/// <summary>
/// Cleans AI chat markdown, expands Stationeers units for speech, and stabilizes Pocket TTS sentence pauses.
/// </summary>
internal static class VoiceTextCleaner
{
    private static readonly Regex FenceRegex = new Regex(@"```[\s\S]*?```", RegexOptions.Compiled);
    private static readonly Regex InlineCodeRegex = new Regex(@"`([^`]+)`", RegexOptions.Compiled);
    private static readonly Regex LinkRegex = new Regex(@"\[([^\]]+)\]\([^\)]+\)", RegexOptions.Compiled);
    private static readonly Regex BoldRegex = new Regex(@"\*\*([^*]+)\*\*", RegexOptions.Compiled);
    private static readonly Regex ItalicRegex = new Regex(@"\*([^*]+)\*", RegexOptions.Compiled);
    private static readonly Regex HeadingRegex = new Regex(@"^#{1,6}\s*", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex BulletRegex = new Regex(@"^\s*[-*+]\s+", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex PipeRegex = new Regex(@"\|", RegexOptions.Compiled);
    private static readonly Regex TableSepRegex = new Regex(@"^\s*[-:|\s]{3,}\s*$", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex RichTagRegex = new Regex(@"</?(?:color|b|i|size|mark|sprite)[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new Regex(@"\s+", RegexOptions.Compiled);
    private static readonly Regex SentenceSplitRegex = new Regex(@"(?<=[.!?])\s+", RegexOptions.Compiled);

    private static readonly (Regex Pattern, string Replacement)[] UnitReplacements =
    {
        (new Regex(@"\bkPa\b", RegexOptions.Compiled), "kilopascals"),
        (new Regex(@"\bMPa\b", RegexOptions.Compiled), "megapascals"),
        (new Regex(@"\bkW\b", RegexOptions.Compiled), "kilowatts"),
        (new Regex(@"\bMW\b", RegexOptions.Compiled), "megawatts"),
        (new Regex(@"°\s*C\b", RegexOptions.Compiled), " degrees Celsius"),
        (new Regex(@"°\s*K\b", RegexOptions.Compiled), " Kelvin"),
        (new Regex(@"(?<=\d)\s*K\b", RegexOptions.Compiled), " Kelvin"),
        (new Regex(@"\bCO2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "C O 2"),
        (new Regex(@"\bO2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "oxygen"),
        (new Regex(@"\bN2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "nitrogen"),
        (new Regex(@"\bH2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "hydrogen"),
        (new Regex(@"\bAI\b", RegexOptions.Compiled), "A I"),
    };

    public static string PrepareForSpeech(string raw, bool stationeersCleanup, bool consistentVoice, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string s = raw.Trim();
        if (stationeersCleanup)
        {
            s = FenceRegex.Replace(s, " Code block omitted. ");
            s = RichTagRegex.Replace(s, "");
            s = LinkRegex.Replace(s, "$1");
            s = InlineCodeRegex.Replace(s, "$1");
            s = BoldRegex.Replace(s, "$1");
            s = ItalicRegex.Replace(s, "$1");
            s = HeadingRegex.Replace(s, "");
            s = TableSepRegex.Replace(s, " ");
            s = BulletRegex.Replace(s, "");
            s = PipeRegex.Replace(s, ", ");

            foreach (var (pattern, repl) in UnitReplacements)
                s = pattern.Replace(s, repl);
        }

        s = WhitespaceRegex.Replace(s, " ").Trim();
        if (string.IsNullOrEmpty(s)) return string.Empty;

        if (maxChars > 0 && s.Length > maxChars)
        {
            int cut = s.LastIndexOf('.', Math.Min(maxChars, s.Length - 1));
            if (cut < maxChars / 2) cut = s.LastIndexOf(' ', maxChars);
            if (cut <= 0) cut = maxChars;
            s = s.Substring(0, cut).TrimEnd(',', ';', ' ');
            if (!s.EndsWith(".") && !s.EndsWith("!") && !s.EndsWith("?")) s += ".";
        }

        return consistentVoice ? StabilizePocketSentences(s, 42) : s;
    }

    /// <summary>
    /// Converts internal '.' and '!' within ~42-word blocks to ';' so Pocket TTS keeps one voice timbre.
    /// </summary>
    public static string StabilizePocketSentences(string text, int maxWordsPerBlock = 42)
    {
        string[] rawSentences = SentenceSplitRegex.Split(text.Trim());
        var sentences = new List<string>(rawSentences.Length);
        foreach (string part in rawSentences)
        {
            string trimmed = part.Trim();
            if (!string.IsNullOrEmpty(trimmed)) sentences.Add(trimmed);
        }
        if (sentences.Count <= 1) return text.Trim();

        var blocks = new List<List<string>>();
        var current = new List<string>();
        int currentWords = 0;

        foreach (string sent in sentences)
        {
            int words = sent.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (current.Count > 0 && currentWords + words > maxWordsPerBlock)
            {
                blocks.Add(current);
                current = new List<string> { sent };
                currentWords = words;
            }
            else
            {
                current.Add(sent);
                currentWords += words;
            }
        }
        if (current.Count > 0) blocks.Add(current);

        var rendered = new List<string>(sentences.Count);
        foreach (var block in blocks)
        {
            for (int i = 0; i < block.Count; i++)
            {
                string sent = block[i];
                if (i < block.Count - 1 && (sent.EndsWith(".") || sent.EndsWith("!")))
                    rendered.Add(sent.Substring(0, sent.Length - 1) + ";");
                else
                    rendered.Add(sent);
            }
        }
        return string.Join(" ", rendered);
    }
}
