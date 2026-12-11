using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace KeyboardSwitcher;

/// <summary>
/// One correction made by the user (recorded only while learning is on).
/// Kind: "undo" - an automatic switch was undone (Wrong is what the app produced, Right what was typed);
/// "manual" - a word the app left alone was converted by hand; "selection" - selected text was converted;
/// "missed" - converted by hand, but the app would have done it itself (auto-correction was off there, or the user
/// was faster); "auto" - an automatic switch (recorded only with Settings.LearnLogSwitches, for checking accuracy: Wrong is what
/// was typed, Right what the app made of it, Reason - why the detector decided so).
/// </summary>
public sealed record LearnEvent(DateTime Time, string Kind, string Wrong, string Right, string From, string To,
    string? Before = null, string? App = null, string? Reason = null);

/// <summary>A proposed rule. Type: "always" - always switch to Word in Lang; "never" - never switch Word; "forget" - remove Word from the never list.</summary>
public sealed record LearnRule(string Type, string Lang, string Word, string Why, int Count = 1)
{
    public string Key => $"{Type}:{Lang}:{Word.ToLowerInvariant()}";
}

/// <summary>The corrections journal: %APPDATA%\KeyboardSwitcher\learning.jsonl (one event per line).</summary>
public static class LearnLog
{
    public const int MaxEvents = 20000;
    private static readonly Encoding Utf8 = new UTF8Encoding(false);   // no BOM: one JSON object per line
    private static readonly object Sync = new();

    internal static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    /// <summary>For tests: another file.</summary>
    public static string? PathOverride { get; set; }
    public static string FilePath => PathOverride ?? Path.Combine(Settings.Dir, "learning.jsonl");

    public static void Add(LearnEvent e)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, JsonSerializer.Serialize(e, Json) + "\n", Utf8);
                // Keep the newest events only
                var fi = new FileInfo(FilePath);
                if (fi.Length > MaxEvents * 400L)
                {
                    var lines = File.ReadAllLines(FilePath, Encoding.UTF8);
                    if (lines.Length > MaxEvents) File.WriteAllLines(FilePath, lines[^MaxEvents..], Utf8);
                }
            }
        }
        catch (Exception ex) { Log.Write("Learning journal: " + ex.Message); }
    }

    public static List<LearnEvent> Read()
    {
        var list = new List<LearnEvent>();
        try
        {
            lock (Sync)
            {
                if (!File.Exists(FilePath)) return list;
                foreach (var line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    if (line.Trim().Length == 0) continue;
                    try { if (JsonSerializer.Deserialize<LearnEvent>(line, Json) is { } e) list.Add(e); }
                    catch (JsonException) { /* a damaged line */ }
                }
            }
        }
        catch (Exception ex) { Log.Write("Learning journal: " + ex.Message); }
        return list;
    }

    public static int Count()
    {
        try { lock (Sync) return File.Exists(FilePath) ? File.ReadLines(FilePath).Count(l => l.Trim().Length > 0) : 0; }
        catch { return 0; }
    }

    /// <summary>How many automatic switches the journal holds.</summary>
    public static int CountAuto()
    {
        try { lock (Sync) return File.Exists(FilePath) ? File.ReadLines(FilePath).Count(l => l.Contains("\"Kind\":\"auto\"")) : 0; }
        catch { return 0; }
    }

    public static void Clear()
    {
        try { lock (Sync) if (File.Exists(FilePath)) File.Delete(FilePath); }
        catch (Exception ex) { Log.Write("Learning journal: " + ex.Message); }
    }
}

/// <summary>Turns the journal into rules: simple counting here, the model can add more (see Prompt/ParseModelAnswer).</summary>
public static class LearnAnalysis
{
    /// <summary>Words of a converted selection, pairwise ("ghbdtn vbh" / "привет мир").</summary>
    private static IEnumerable<(string wrong, string right)> Pairs(LearnEvent e)
    {
        var a = e.Wrong.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var b = e.Right.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (a.Length != b.Length) yield break;
        for (int i = 0; i < a.Length; i++) yield return (a[i], b[i]);
    }

    private static string Trim(string w, Lang l) => LayoutDetector.Core(w, l);

    /// <summary>
    /// Rules from the journal without a model: a word converted by hand -> "always" (the app should have switched it);
    /// an undone switch -> "never" (already added automatically - proposed only if missing); a word in the never list
    /// later converted by hand -> "forget".
    /// </summary>
    public static List<LearnRule> Propose(IReadOnlyList<LearnEvent> events, ICollection<string> neverSwitch, ICollection<string> userWords)
    {
        var never = new HashSet<string>(neverSwitch, StringComparer.OrdinalIgnoreCase);
        var user = new HashSet<string>(userWords, StringComparer.OrdinalIgnoreCase);
        var rules = new Dictionary<string, LearnRule>();
        void Add(LearnRule r)
        {
            rules[r.Key] = rules.TryGetValue(r.Key, out var old) ? old with { Count = old.Count + 1 } : r;
        }

        foreach (var e in events)
        {
            if (e.Kind is "auto" or "missed") continue;   // not a correction / the app already knows the word
            if (UserWord.Parse(e.From) is not Lang from || UserWord.Parse(e.To) is not Lang to) continue;
            var pairs = e.Kind == "selection" ? Pairs(e) : new[] { (e.Wrong, e.Right) };
            foreach (var (wrongRaw, rightRaw) in pairs)
            {
                var wrong = Trim(wrongRaw, from);
                var right = Trim(rightRaw, to);
                if (e.Kind == "undo")
                {
                    // The app switched "right" (typed in "to") into "wrong": keep "right" as typed
                    if (right.Length >= 2 && !never.Contains(right)) Add(new LearnRule("never", e.To, right, $"undo: {wrong} -> {right}"));
                    continue;
                }
                if (right.Length < 2) continue;   // single letters are handled by the context rule
                if (never.Contains(wrong)) Add(new LearnRule("forget", e.From, wrong, $"{wrong} -> {right}"));
                if (!user.Contains(UserWord.Make(to, right))) Add(new LearnRule("always", e.To, right.ToLowerInvariant(), $"{wrong} -> {right}"));
            }
        }
        return rules.Values.OrderByDescending(r => r.Count).ThenBy(r => r.Type).ThenBy(r => r.Word).ToList();
    }

    public const string SystemPrompt =
        "You help tune a keyboard layout auto-switcher (English, Russian, Ukrainian, Hindi). When a word is typed in the wrong " +
        "layout, the app retypes it in the right one. Below is a journal of the user's corrections: 'undo' - the app switched a " +
        "word but the user wanted it as typed; 'manual' and 'selection' - the app did not switch and the user converted the text " +
        "by hand. Find the words the app should learn. Answer with JSON only, no other text: " +
        "{\"rules\":[{\"type\":\"always|never\",\"lang\":\"en|ru|uk|hi\",\"word\":\"...\",\"why\":\"short reason\"}]}. " +
        "'always' - when this word comes out in another layout, switch to it (lang - the language of the word); " +
        "'never' - never switch this word as typed (lang - the layout it is typed in). Words only, at least 2 letters, " +
        "lower case, no phrases. Add related forms the user is likely to type (other cases or plural of the same word, " +
        "related brand or tech names) only when you are confident. Do not repeat words from the lists of known rules.";

    /// <summary>The user's message for the model: the newest events that fit into budget characters.</summary>
    public static string Prompt(IReadOnlyList<LearnEvent> events, ICollection<string> neverSwitch, ICollection<string> userWords, int budget)
    {
        var sb = new StringBuilder();
        sb.Append("Known never-switch words: ").Append(string.Join(", ", neverSwitch.Take(80))).Append('\n');
        sb.Append("Known always-switch words: ").Append(string.Join(", ", userWords.Take(80))).Append('\n');
        sb.Append("Journal (kind | typed in -> converted to | text before -> text after | previous words):\n");
        var lines = new List<string>();
        int used = sb.Length + 200;
        for (int i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            if (e.Kind is "auto" or "missed") continue;
            var line = $"{e.Kind} | {e.From}->{e.To} | {Cut(e.Wrong)} -> {Cut(e.Right)}" + (string.IsNullOrEmpty(e.Before) ? "" : $" | {Cut(e.Before!)}");
            if (used + line.Length + 1 > budget) break;
            lines.Insert(0, line);
            used += line.Length + 1;
        }
        foreach (var l in lines) sb.Append(l).Append('\n');
        return sb.ToString();
    }

    private static string Cut(string s) => (s.Length > 80 ? s[..80] + "..." : s).Replace('\n', ' ').Replace('\r', ' ');

    /// <summary>Rules from the model's answer (JSON, possibly inside ``` or with text around it). Invalid entries are skipped.</summary>
    public static List<LearnRule> ParseModelAnswer(string answer)
    {
        var list = new List<LearnRule>();
        int a = answer.IndexOf('{'), b = answer.LastIndexOf('}');
        if (a < 0 || b <= a) return list;
        try
        {
            using var doc = JsonDocument.Parse(answer[a..(b + 1)]);
            if (!doc.RootElement.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array) return list;
            foreach (var r in rules.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;
                string Get(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
                var type = Get("type").ToLowerInvariant();
                var word = Get("word").ToLowerInvariant();
                if (type is not ("always" or "never") || UserWord.Parse(Get("lang")) is not Lang lang) continue;
                // One word that can actually be typed in that layout
                if (word.Length < 2 || word.Length > 40 || word.Any(char.IsWhiteSpace) || Layouts.KeysFor(word, lang) == null) continue;
                list.Add(new LearnRule(type, UserWord.Code(lang), word, "AI: " + Get("why")));
            }
        }
        catch (JsonException) { }
        return list.GroupBy(r => r.Key).Select(g => g.First()).ToList();
    }

    /// <summary>Apply the chosen rules to the settings. Returns how many changed something.</summary>
    public static int Apply(IEnumerable<LearnRule> rules, Settings s)
    {
        int n = 0;
        foreach (var r in rules)
        {
            if (UserWord.Parse(r.Lang) is not Lang lang) continue;
            switch (r.Type)
            {
                case "always":
                    var entry = UserWord.Make(lang, r.Word);
                    if (!s.UserWords.Contains(entry, StringComparer.OrdinalIgnoreCase)) { s.UserWords.Add(entry); n++; }
                    // The user wants it switched: it must not stay in the never list
                    n += s.NeverSwitch.RemoveAll(w => w.Equals(r.Word, StringComparison.OrdinalIgnoreCase)) > 0 ? 1 : 0;
                    break;
                case "never":
                    if (!s.NeverSwitch.Contains(r.Word, StringComparer.OrdinalIgnoreCase)) { s.NeverSwitch.Add(r.Word); n++; }
                    break;
                case "forget":
                    n += s.NeverSwitch.RemoveAll(w => w.Equals(r.Word, StringComparison.OrdinalIgnoreCase)) > 0 ? 1 : 0;
                    break;
            }
        }
        return n;
    }
}
