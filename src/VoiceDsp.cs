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
    private static readonly Regex ClauseSplitRegex = new Regex(@"(?<=[,;:])\s+", RegexOptions.Compiled);
    private static readonly Regex ParenRegex = new Regex(@"\s*\(([^()]*)\)", RegexOptions.Compiled);
    // Pocket TTS stumbles on digits and run-together capitals ("ICS1", "1.1", "SBHabGateway"), so they are spelled out.
    private static readonly Regex CamelTokenRegex = new Regex(@"\b[A-Za-z]*(?:[a-z][A-Z]|[A-Z][A-Z][a-z])[A-Za-z]*\b", RegexOptions.Compiled);
    private static readonly Regex CamelRegex = new Regex(@"(?<=[a-z])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])", RegexOptions.Compiled);
    private static readonly Regex AcronymRegex = new Regex(@"\b([A-Z]{2,3})(\d*)\b", RegexOptions.Compiled);
    private static readonly Regex ShoutRegex = new Regex(@"\b[A-Z]{4,}\b", RegexOptions.Compiled);
    private static readonly Regex LetterDigitRegex = new Regex(@"(?<=[A-Za-z])(?=\d)|(?<=\d)(?=[A-Za-z])", RegexOptions.Compiled);
    private static readonly Regex PercentRegex = new Regex(@"(\d)\s*%", RegexOptions.Compiled);
    private static readonly Regex NumberRegex = new Regex(@"(?<![\w.])(-)?(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?(?![\w])", RegexOptions.Compiled);
    private static readonly HashSet<string> CapsWords = new HashSet<string>
        { "ON", "OFF", "OK", "ASK", "AND", "THE", "YES", "NO", "NOT", "ALL", "ADD", "SET", "GET", "LOW", "MAX", "MIN", "NEW", "OLD", "ONE", "TWO", "BUT", "FOR", "ARE", "YOU", "CAN" };
    private static readonly string[] Ones = { "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen" };
    private static readonly string[] Tens = { "", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety" };

    // Reference IDs after a name ("Coal Gateway 101828", "Start Base 85360 / 87525", "ID 145223"): 5+ digits,
    // no commas or decimals, after a capitalised word, ID, ref or #, and not followed by a unit. Skipped when spoken.
    private static readonly Regex IdRegex = new Regex(
        @"(?<=\b(?:[A-Z][\w-]*|ID|id|ref|reference)\s+|#)\d{5,}(?:\s*/\s*#?\d{5,})*(?![\w.,]|\s*(?:K|kPa|MPa|Pa|W|kW|kWh|Wh|mol|m|km|L|g|kg|s|J|kJ|%|°)(?![A-Za-z]))",
        RegexOptions.Compiled);
    private static readonly Regex EmptyParenRegex = new Regex(@"\(\s*\)", RegexOptions.Compiled);
    private static readonly Regex SpaceBeforePunctRegex = new Regex(@"\s+(?=[,.;:!?)])", RegexOptions.Compiled);

    private static readonly Regex CommaTidyRegex = new Regex(@",\s*(?=[,.;:!?])", RegexOptions.Compiled);

    private static readonly (Regex Pattern, string Replacement)[] UnitReplacements =
    {
        (new Regex(@"\bkPa\b", RegexOptions.Compiled), "kilopascals"),
        (new Regex(@"(?<=\d\s?)KPa\b", RegexOptions.Compiled), "kilopascals"),
        (new Regex(@"(?<=\d\s?)kmol\b", RegexOptions.Compiled), "kilomoles"),
        (new Regex(@"\bMPa\b", RegexOptions.Compiled), "megapascals"),
        (new Regex(@"\bkWh\b", RegexOptions.Compiled), "kilowatt hours"),
        (new Regex(@"\bkW\b", RegexOptions.Compiled), "kilowatts"),
        (new Regex(@"(?<=\d)\s*Wh\b", RegexOptions.Compiled), " watt hours"),
        (new Regex(@"(?<=\d)\s*W\b", RegexOptions.Compiled), " watts"),
        (new Regex(@"(?<=\d)\s*mol\b", RegexOptions.Compiled), " moles"),
        (new Regex(@"\(\s*g\s*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase), " in grams"),
        (new Regex(@"\(\s*kg\s*\)", RegexOptions.Compiled | RegexOptions.IgnoreCase), " in kilograms"),
        (new Regex(@"\(\s*kPa\s*\)", RegexOptions.Compiled), " in kilopascals"),
        (new Regex(@"\(\s*W\s*\)", RegexOptions.Compiled), " in watts"),
        (new Regex(@"\(\s*K\s*\)", RegexOptions.Compiled), " in Kelvin"),
        (new Regex(@"\(\s*mol\s*\)", RegexOptions.Compiled), " in moles"),
        (new Regex(@"(?<=\d)\s*kg\b", RegexOptions.Compiled), " kilograms"),
        (new Regex(@"(?<=\d)\s*g\b", RegexOptions.Compiled), " grams"),
        (new Regex(@"\b1\s*[×x]\s*(?=\d[\d,.]*\s*[A-Za-z])", RegexOptions.Compiled), ""),
        (new Regex(@"(?<=\d)\s*[×x]\s*(?=\d[\d,.]*\s*[A-Za-z])", RegexOptions.Compiled), " times "),
        (new Regex(@"(?<=\d)\s*m\b", RegexOptions.Compiled), " metres"),
        (new Regex(@"(?<=\d)\s*[×x]\s*(?=\d)", RegexOptions.Compiled), " by "),
        (new Regex(@"~\s*(?=\d)", RegexOptions.Compiled), "about "),
        (new Regex(@"(?<=\d)\s*km\b", RegexOptions.Compiled), " kilometres"),
        (new Regex(@"\bMW\b", RegexOptions.Compiled), "megawatts"),
        (new Regex(@"°\s*C\b", RegexOptions.Compiled), " degrees Celsius"),
        (new Regex(@"°\s*K\b", RegexOptions.Compiled), " Kelvin"),
        (new Regex(@"(?<=\d)\s*K\b", RegexOptions.Compiled), " Kelvin"),
        (new Regex(@"\bCO2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "C O 2"),
        (new Regex(@"\bO2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "oxygen"),
        (new Regex(@"\bN2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "nitrogen"),
        (new Regex(@"\bH2\b", RegexOptions.IgnoreCase | RegexOptions.Compiled), "hydrogen"),
        (new Regex(@"\bAI\b", RegexOptions.Compiled), "A I"),
        (new Regex(@"\bAIMeE\b", RegexOptions.Compiled), "Aimee"),
        // Game abbreviations spoken in full.
        (new Regex(@"\bAdv\.?(?=\s)", RegexOptions.Compiled), "Advanced"),
        (new Regex(@"\bTemp\b", RegexOptions.Compiled), "Temperature"),
        (new Regex(@"\bCtrl\b", RegexOptions.Compiled), "Control"),
    };

    public static string PrepareForSpeech(string raw, bool stationeersCleanup, bool consistentVoice, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string s = raw.Trim();
        if (stationeersCleanup)
        {
            s = FenceRegex.Replace(s, " Code block omitted. ");
            s = SpeakTables(s);
            // "MKII Drill" -> "Mark two Drill"; "1st" -> "first"; "APCs" -> "APC's" (spelled, then plural).
            s = Regex.Replace(s, @"(?i)\bmk\s?(iv|iii|ii|i)(?=[A-Z\s\W]|$)", m => "Mark " + new[] { "one", "two", "three", "four" }[Array.IndexOf(new[] { "i", "ii", "iii", "iv" }, m.Groups[1].Value.ToLowerInvariant())] + " ");
            s = Regex.Replace(s, @"(?<![\w.,])(\d{1,6})(st|nd|rd|th)\b", m => Ordinal(NumberWords(long.Parse(m.Groups[1].Value))));
            s = Regex.Replace(s, @"\b([A-Z]{2,6})s\b", "$1's");
            // Kokoro reads "Base—a" as one unknown word and skips it, so dashes between words become a pause.
            s = Regex.Replace(s, @"\s*[\u2014\u2013]\s*|(?<=\w)\s+-{1,2}\s+(?=\w)", ", ");
            // Pocket TTS reads clipped questions ("Want me to ...?") as a loud flat statement; with "Do you" in front
            // the pitch rose at the end in every test.
            s = Regex.Replace(s, @"(^|[.!?]\s+|\n\s*)(Want|Need) (me|us|it) to\b", m => m.Groups[1].Value + "Do you " + m.Groups[2].Value.ToLowerInvariant() + " " + m.Groups[3].Value + " to");
            s = RichTagRegex.Replace(s, "");
            s = LinkRegex.Replace(s, "$1");
            s = InlineCodeRegex.Replace(s, "$1");
            s = BoldRegex.Replace(s, "$1");
            s = ItalicRegex.Replace(s, "$1");
            // Tables: drop the |---| separator line (the header row is read).
            s = Regex.Replace(s, @"(?m)^[ \t]*\|?[ \t]*:?-{2,}[-:| \t]*$\n?", "");
            // Headings and list items have no full stop; give them one so they get a pause instead of running on.
            s = Regex.Replace(s, @"(?m)([^\s.!?:;,])[ \t]*$", "$1.");
            s = HeadingRegex.Replace(s, "");
            s = TableSepRegex.Replace(s, " ");
            s = BulletRegex.Replace(s, "");
            s = PipeRegex.Replace(s, ", ");
            s = Regex.Replace(s, @"\(\s*(g|kg|kPa|W|K|mol)\s*\)", m => " in " + UnitName(m.Groups[1].Value));
            s = Regex.Replace(s, @"(?:\b(?:ID|ref|reference)\s*:?\s*|#)\d{5,}", "");
            s = Regex.Replace(s, @"\(\s*#?\d{5,}(?:\s*[/,]\s*#?\d{5,})*\s*\)", ""); // "(146238)": an ID on its own
            s = IdRegex.Replace(s, "");
            s = EmptyParenRegex.Replace(s, "");
            s = SpaceBeforePunctRegex.Replace(s, "");
            s = ParenRegex.Replace(s, ", $1,");
            s = Regex.Replace(s, @"(?<=\w)_(?=\w)", " ");
            s = Regex.Replace(s, @"(^|[.!?]\s+)[,;:\s]+", "$1");
            s = Regex.Replace(s, @"\.{2,}", ".");
            s = CommaTidyRegex.Replace(s, "");

            foreach (var (pattern, repl) in UnitReplacements)
                s = pattern.Replace(s, repl);

            s = SpellForSpeech(s);
        }

        s = WhitespaceRegex.Replace(s, " ").Trim();
        if (stationeersCleanup)
        {
            s = Regex.Replace(s, @"\s*[,;:]+\s*(?=[.!?])|(?<=[.!?])[.,;:]+", "");
            s = Regex.Replace(s, @"([,;:])(?:\s*[,;:])+", "$1");
            s = s.TrimStart(',', ';', ':', ' ');
        }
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
    /// Cleans the text and splits it into blocks that are synthesized and played one after another, so speech
    /// starts after the first block instead of after the whole reply. The first block is kept short.
    /// </summary>
    private static string SpellForSpeech(string s)
    {
        // Run-together names ("NextWeatherEventTime", "SBHabGateway") are split, and their capitalised words are
        // lowercased: read as "next weather event time" Pocket TTS stops repeating parts of them.
        s = CamelTokenRegex.Replace(s, m =>
        {
            var parts = CamelRegex.Split(m.Value);
            for (int i = 0; i < parts.Length; i++)
                if (parts[i].Length > 1 && char.IsUpper(parts[i][0]) && !char.IsUpper(parts[i][1])) parts[i] = parts[i].ToLowerInvariant();
            return string.Join(" ", parts);
        });
        // Acronyms stay together: "ICS one" is read right, while "I C S one" loses the S. Common caps words are
        // lowercased so they are read as words, not letters.
        s = AcronymRegex.Replace(s, m =>
            CapsWords.Contains(m.Groups[1].Value) ? m.Value.ToLowerInvariant() : m.Value);
        // Caps words stay caps: Kokoro reads known ones ("WARNING") as words, and unknown ones are spelled ("XNOR").
        s = Regex.Replace(s, @"\b[a-z]{2,3}(?=\d)", m => m.Value.ToUpperInvariant()); // "ics1" is a code name: "ICS one"
        s = Regex.Replace(s, @"(?<=[A-Za-z0-9])-(?=[A-Za-z])|(?<=[A-Za-z])-(?=[0-9])", " ");
        s = LetterDigitRegex.Replace(s, " ");
        s = PercentRegex.Replace(s, "$1 percent");
        s = NumberRegex.Replace(s, m =>
        {
            string digits = m.Groups[2].Value.Replace(",", "");
            if (digits.Length > 9 || !long.TryParse(digits, out long n)) return m.Value;
            string words = (m.Groups[1].Success ? "minus " : "") + NumberWords(n);
            if (m.Groups[3].Success)
            {
                var frac = new List<string>();
                foreach (char c in m.Groups[3].Value) frac.Add(Ones[c - '0']);
                words += " point " + string.Join(" ", frac);
            }
            return words;
        });
        return s;
    }

    private static string Ordinal(string words)
    {
        int cut = Math.Max(words.LastIndexOf(' '), words.LastIndexOf('-')) + 1;
        string last = words.Substring(cut), head = words.Substring(0, cut);
        switch (last)
        {
            case "one": return head + "first";
            case "two": return head + "second";
            case "three": return head + "third";
            case "five": return head + "fifth";
            case "eight": return head + "eighth";
            case "nine": return head + "ninth";
            case "twelve": return head + "twelfth";
        }
        return head + (last.EndsWith("y") ? last.Substring(0, last.Length - 1) + "ieth" : last + "th");
    }

    private static string NumberWords(long n)
    {
        if (n < 20) return Ones[n];
        if (n < 100) return Tens[n / 10] + (n % 10 > 0 ? "-" + Ones[n % 10] : "");
        if (n < 1000) return Ones[n / 100] + " hundred" + (n % 100 > 0 ? " " + NumberWords(n % 100) : "");
        if (n < 1000000) return NumberWords(n / 1000) + " thousand" + (n % 1000 > 0 ? " " + NumberWords(n % 1000) : "");
        return NumberWords(n / 1000000) + " million" + (n % 1000000 > 0 ? " " + NumberWords(n % 1000000) : "");
    }

    public static List<string> PrepareBlocks(string raw, bool stationeersCleanup, bool consistentVoice, int maxChars,
        int firstBlockChars = 90, int blockChars = 130)
    {
        // Pocket TTS drops or loops the end of long inputs (a 164-character list sentence lost its last part; a
        // number-heavy 24-word block lost "Copper ..."), so blocks are sized in characters, not words: long
        // sentences are cut at commas, semicolons and colons, and long clauses at " and " / dashes.
        var result = new List<string>();
        string s = PrepareForSpeech(raw, stationeersCleanup, false, maxChars);
        if (string.IsNullOrEmpty(s)) return result;

        var pieces = new List<string>();
        foreach (string part in SentenceSplitRegex.Split(s))
        {
            string sent = part.Trim();
            if (sent.Length == 0) continue;
            if (sent.Length <= blockChars) { pieces.Add(sent); continue; }
            foreach (string clause in ClauseSplitRegex.Split(sent))
            {
                string c = clause.Trim();
                if (c.Length == 0) continue;
                if (c.Length <= blockChars) { pieces.Add(c); continue; }
                foreach (string sub in Regex.Split(c, @"(?=\s(?:and|but|so|while|because|then)\s)|(?<=\s[—–])\s"))
                    if (sub.Trim().Length > 0) pieces.Add(sub.Trim());
            }
        }

        var current = new List<string>();
        int currentChars = 0;
        foreach (string piece in pieces)
        {
            int budget = result.Count == 0 ? firstBlockChars : blockChars;
            // A short sentence ending stays with its sentence instead of opening the next block.
            bool shortEnd = piece.Length <= 20 && (piece.EndsWith(".") || piece.EndsWith("!") || piece.EndsWith("?"));
            if (current.Count > 0 && currentChars + piece.Length > budget && !shortEnd)
            {
                result.Add(RenderBlock(current, consistentVoice));
                current = new List<string>();
                currentChars = 0;
            }
            current.Add(piece);
            currentChars += piece.Length + 1;
        }
        // Very short inputs make Pocket TTS ramble ("ah, ah, ah ..."), so a short last block joins the one before.
        if (current.Count > 0)
        {
            if (currentChars < 30 && result.Count > 0)
                result[result.Count - 1] = result[result.Count - 1] + " " + RenderBlock(current, consistentVoice);
            else
                result.Add(RenderBlock(current, consistentVoice));
        }
        return result;
    }

    private static readonly Regex TableSepLine = new Regex(@"^\s*\|?\s*:?-{2,}[-:|\s]*$", RegexOptions.Compiled);

    // Markdown tables become sentences. Bare "Iron, 611; Copper, 819.5" lists made Pocket TTS drop the first
    // name or loop; "Iron is 611. Copper is 819.5." came out right every time in speech-recognizer tests.
    private static string SpeakTables(string s)
    {
        var lines = s.Replace("\r", "").Split('\n');
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < lines.Length; i++)
        {
            if (i + 1 < lines.Length && lines[i].Contains("|") && TableSepLine.IsMatch(lines[i + 1]))
            {
                string[] head = Cells(lines[i]);
                sb.Append(string.Join(", ", head)).Append(".\n");
                i += 2;
                for (; i < lines.Length && lines[i].Contains("|"); i++)
                {
                    string[] row = Cells(lines[i]);
                    if (row.Length == 0) continue;
                    if (row.Length == 2) sb.Append(row[0]).Append(" is ").Append(row[1]).Append(".\n");
                    else
                    {
                        var parts = new List<string>();
                        for (int c = 1; c < row.Length; c++)
                            parts.Add((c < head.Length && head[c].Length > 0 ? head[c] + " is " : "") + row[c]);
                        sb.Append(row[0]).Append(": ").Append(string.Join(", ", parts)).Append(".\n");
                    }
                }
                i--;
                continue;
            }
            sb.Append(lines[i]).Append('\n');
        }
        return sb.ToString();
    }

    private static string UnitName(string u)
    {
        switch (u.ToLowerInvariant())
        {
            case "g": return "grams";
            case "kg": return "kilograms";
            case "kpa": return "kilopascals";
            case "w": return "watts";
            case "k": return "Kelvin";
            case "mol": return "moles";
            default: return u;
        }
    }

    private static string[] Cells(string line)
    {
        var cells = new List<string>();
        foreach (var c in line.Trim().Trim('|').Split('|'))
        {
            string t = c.Trim();
            if (t.Length > 0) cells.Add(t);
        }
        return cells.ToArray();
    }

    private static readonly HashSet<string> NumberWordSet = new HashSet<string>(
        "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen twenty thirty forty fifty sixty seventy eighty ninety hundred thousand million point minus percent"
            .Split(' '));

    /// <summary>Share of the block's words that are spelled-out numbers (0..1). Pocket TTS reads these slower.</summary>
    public static float NumberWordShare(string block)
    {
        var words = block.ToLowerInvariant().Split(new[] { ' ', '-', ',', ';', ':', '.' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return 0f;
        int n = 0;
        foreach (var w in words) if (NumberWordSet.Contains(w)) n++;
        return n / (float)words.Length;
    }

    public static int WordCount(string s) => s.Split((char[])null, StringSplitOptions.RemoveEmptyEntries).Length;

    // Full stops are kept (consistentVoice no longer turns them into ';'): speech-recognizer tests showed no gain
    // from the ';' joining, and table rows read reliably only as separate sentences ("Iron is 611. Copper is 819.5.").
    private static string RenderBlock(List<string> block, bool consistentVoice) => string.Join(" ", block);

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
