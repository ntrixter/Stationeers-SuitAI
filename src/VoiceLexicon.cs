using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace SuitAI;

/// <summary>
/// Kokoro in sherpa-onnx 2.x reads words only through its lexicon and silently skips any word it does not know
/// ("Autolathe", "ICS"). Before synthesis, each unknown word is either given a derived pronunciation (plural or
/// compound of known words, saved to an auto lexicon) or spelled out as letters.
/// </summary>
internal sealed class VoiceLexicon
{
    public const string GameLexiconFile = "game-lexicon.txt";
    public const string AutoLexiconFile = "suitai-auto-lexicon.txt";

    private static readonly Regex WordRegex = new Regex(@"[A-Za-z][A-Za-z']*", RegexOptions.Compiled);
    private const string Voiceless = "ptkfθ";
    private const string Sibilant = "szʃʒʧʤ";

    private readonly Dictionary<string, string> _words = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly HashSet<string> _unsayable = new HashSet<string>(StringComparer.Ordinal);

    public string GamePath { get; }
    public string AutoPath { get; }
    public string StockPath { get; }

    public VoiceLexicon(string profileDir, string runtimeRoot, string modelDir)
    {
        GamePath = Path.Combine(profileDir, GameLexiconFile);
        AutoPath = Path.Combine(runtimeRoot, AutoLexiconFile);
        StockPath = Path.Combine(modelDir, "lexicon-us-en.txt");
        if (!File.Exists(AutoPath)) File.WriteAllText(AutoPath, "", new UTF8Encoding(false));
        Load(StockPath);
        Load(AutoPath);
        Load(GamePath);
    }

    /// <summary>Lexicon files in the order Kokoro should search them.</summary>
    public IList<string> Files => File.Exists(GamePath) ? new[] { GamePath, AutoPath, StockPath } : new[] { AutoPath, StockPath };

    private void Load(string path)
    {
        if (!File.Exists(path)) return;
        foreach (string line in File.ReadLines(path, Encoding.UTF8))
        {
            int sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            _words[line.Substring(0, sp).ToLowerInvariant()] = line.Substring(sp + 1).Trim();
        }
    }

    /// <summary>Returns text Kokoro can say in full. added is true when new words went into the auto lexicon.</summary>
    public string Prepare(string text, out bool added)
    {
        var newEntries = new List<string>();
        text = text.Replace('\u2019', '\''); // curly apostrophe
        string result = WordRegex.Replace(text, m =>
        {
            string w = m.Value;
            string lw = w.ToLowerInvariant();
            if (_words.ContainsKey(lw) || _unsayable.Contains(lw)) return w;
            string trimmed = lw.TrimEnd('\'');
            if (trimmed != lw && _words.ContainsKey(trimmed)) return w.Substring(0, trimmed.Length);

            // Acronym plurals and possessives: "APC's" -> "A P C's".
            var ac = Regex.Match(w, @"^([A-Z]{2,6})'s$");
            if (ac.Success) return string.Join(" ", ac.Groups[1].Value.ToCharArray()) + "'s";

            string ph = Derive(lw);
            if (ph != null)
            {
                _words[lw] = ph;
                newEntries.Add(lw + " " + ph);
                return w;
            }
            // Acronyms ("ICS", "SB") and vowel-less short words are spelled as letters: "I C S".
            if (lw.Length <= 6 && (w == w.ToUpperInvariant() || (lw.Length <= 3 && lw.IndexOfAny("aeiouy".ToCharArray()) < 0)))
                return string.Join(" ", w.ToUpperInvariant().ToCharArray());
            _unsayable.Add(lw);
            Log.Info("Voice: no pronunciation for '" + w + "'; Kokoro will skip it. Add it to Voice\\" + GameLexiconFile + ".");
            return w;
        });

        added = newEntries.Count > 0;
        if (added)
        {
            try { File.AppendAllText(AutoPath, string.Join("\n", newEntries) + "\n", new UTF8Encoding(false)); }
            catch (Exception e) { Log.Warn("Voice: could not save auto lexicon: " + e.Message); added = false; }
        }
        return result;
    }

    private string Derive(string w)
    {
        // Possessives: "Europa's" sounds like a plural of "Europa".
        if (w.EndsWith("'s") && w.Length > 3)
        {
            string stem = w.Substring(0, w.Length - 2);
            return Plural(stem) ?? (Derive(stem) is string d ? d + Suffix(d) : null);
        }
        if (w.Length < 4 || w.IndexOf('\'') >= 0) return null;
        // The stock lexicon lacks many inflected forms ("opened", "mysteries", "minutes"), so endings are added to known stems.
        if (w.EndsWith("ies") && _words.TryGetValue(w.Substring(0, w.Length - 3) + "y", out string y)) return y + " z";
        if (w.EndsWith("s"))
        {
            string ph = Plural(w.Substring(0, w.Length - 1));
            if (ph != null) return ph;
            if (w.EndsWith("es") && _words.TryGetValue(w.Substring(0, w.Length - 2), out string b2)) return b2 + " ɪ z";
        }
        if (w.EndsWith("ied") && _words.TryGetValue(w.Substring(0, w.Length - 3) + "y", out string yd)) return yd + " d";
        if (w.EndsWith("ed") && Stem(w, 2) is string ed)
        {
            char last = ed[ed.Length - 1];
            return ed + (last == 't' || last == 'd' ? " ɪ d" : Voiceless.IndexOf(last) >= 0 || last == 's' || last == 'ʃ' || last == 'ʧ' ? " t" : " d");
        }
        if (w.EndsWith("ing") && Stem(w, 3) is string ing) return ing + " ɪ ŋ";
        if (w.EndsWith("ly") && _words.TryGetValue(w.Substring(0, w.Length - 2), out string ly)) return ly + " l i";
        // Compounds of two or three known words, longest first part first: "autolathe", "hardsuit".
        return Compound(w, 0);
    }

    // Stem of an "-ed"/"-ing" word: "opened" -> open, "mutated" -> mutate, "stopped" -> stop.
    private string Stem(string w, int cut)
    {
        string b = w.Substring(0, w.Length - cut);
        if (b.Length < 2) return null;
        if (_words.TryGetValue(b, out string p)) return p;
        if (_words.TryGetValue(b + "e", out p)) return p;
        if (b.Length > 2 && b[b.Length - 1] == b[b.Length - 2] && _words.TryGetValue(b.Substring(0, b.Length - 1), out p)) return p;
        return null;
    }

    private string Plural(string stem)
    {
        return _words.TryGetValue(stem, out string b) ? b + Suffix(b) : null;
    }

    private static string Suffix(string phonemes)
    {
        char last = phonemes.Length > 0 ? phonemes[phonemes.Length - 1] : ' ';
        return Sibilant.IndexOf(last) >= 0 ? " ɪ z" : Voiceless.IndexOf(last) >= 0 ? " s" : " z";
    }

    private string Compound(string w, int depth)
    {
        if (depth > 2) return null;
        for (int cut = w.Length - 3; cut >= 3; cut--)
        {
            if (!_words.TryGetValue(w.Substring(0, cut), out string head)) continue;
            string rest = w.Substring(cut);
            if (_words.TryGetValue(rest, out string tail)) return head + " " + tail;
            if (rest.EndsWith("s") && rest.Length >= 4 && Plural(rest.Substring(0, rest.Length - 1)) is string pl) return head + " " + pl;
            if (Compound(rest, depth + 1) is string more) return head + " " + more;
        }
        return null;
    }
}
