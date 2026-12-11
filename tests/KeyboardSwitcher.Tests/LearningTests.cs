using KeyboardSwitcher;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KeyboardSwitcher.Tests;

/// <summary>Learning from corrections: the journal, the counted rules, the model's answer, applying rules.</summary>
[TestClass]
public class LearningTests
{
    private static LearnEvent Ev(string kind, string wrong, string right, string from, string to) =>
        new(new DateTime(2026, 12, 1), kind, wrong, right, from, to);

    [TestMethod]
    public void JournalRoundTrip()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ks-learn-" + Guid.NewGuid().ToString("N"));
        LearnLog.PathOverride = Path.Combine(dir, "learning.jsonl");
        try
        {
            Assert.AreEqual(0, LearnLog.Count());
            Assert.AreEqual(0, LearnLog.Read().Count);
            LearnLog.Add(Ev("manual", "ыйдф", "sqla", "ru", "en") with { Before = "у меня", App = "notepad.exe" });
            LearnLog.Add(Ev("undo", "руддщ", "hello", "ru", "en"));
            LearnLog.Add(Ev("auto", "ghbdtn", "привет", "en", "ru") with { Reason = "alt-known(5)" });
            File.AppendAllText(LearnLog.FilePath, "{damaged\n");
            var list = LearnLog.Read();
            Assert.AreEqual(3, list.Count);
            Assert.AreEqual(1, LearnLog.CountAuto());
            Assert.AreEqual("alt-known(5)", list[2].Reason);
            Assert.AreEqual("sqla", list[0].Right);
            Assert.AreEqual("у меня", list[0].Before);
            Assert.AreEqual("undo", list[1].Kind);
            Assert.IsNull(list[1].Before);
            LearnLog.Clear();
            Assert.AreEqual(0, LearnLog.Count());
        }
        finally
        {
            LearnLog.PathOverride = null;
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [TestMethod]
    public void ProposeCountsAndSkipsKnown()
    {
        var events = new List<LearnEvent>
        {
            Ev("manual", "ыйдф", "sqla", "ru", "en"),
            Ev("manual", "ЫЙДФ,", "SQLA,", "ru", "en"),        // case and punctuation don't matter
            Ev("manual", "b", "и", "en", "ru"),                 // single letters are not rules
            Ev("undo", "руддщ", "hello", "ru", "en"),          // already in the never list
            Ev("undo", "ьфсщы", "macos", "ru", "en"),
            Ev("selection", "ghbdtn vbh", "привет мир", "en", "ru"),
            Ev("manual", "ghbdtn", "привет", "en", "ru"),
            Ev("manual", "rjl", "код", "en", "ru"),            // a word from the never list converted by hand
            Ev("manual", "ыщьу", "some", "xx", "en"),          // unknown language - skipped
            Ev("auto", "ghbdtn", "привет", "en", "ru") with { Reason = "alt-known(5)" },   // not a correction
            Ev("missed", "ltkfk", "делал", "en", "uk"),        // the app would have done it itself
        };
        var rules = LearnAnalysis.Propose(events, new List<string> { "hello", "rjl" }, new List<string> { "ru:мир" });
        string Keys() => string.Join(" ", rules.Select(r => r.Key + "*" + r.Count));
        Assert.AreEqual(2, rules.First(r => r.Key == "always:en:sqla").Count, Keys());
        Assert.AreEqual(2, rules.First(r => r.Key == "always:ru:привет").Count, Keys());
        Assert.IsTrue(rules.Any(r => r.Key == "never:en:macos"), Keys());
        Assert.IsTrue(rules.Any(r => r.Key == "forget:en:rjl"), Keys());
        Assert.IsTrue(rules.Any(r => r.Key == "always:ru:код"), Keys());
        Assert.IsFalse(rules.Any(r => r.Word == "hello" || r.Word == "мир" || r.Word == "и" || r.Word == "some" || r.Word == "делал"), Keys());
        Assert.AreEqual(2, rules.First(r => r.Key == "always:ru:привет").Count, "auto events are not counted");
    }

    [TestMethod]
    public void ParseModelAnswer()
    {
        var answer = "<think>hm</think> Here you go:\n```json\n{\"rules\":[" +
            "{\"type\":\"always\",\"lang\":\"en\",\"word\":\"Kubectl\",\"why\":\"tool\"}," +
            "{\"type\":\"never\",\"lang\":\"ru\",\"word\":\"ок\",\"why\":\"\"}," +
            "{\"type\":\"always\",\"lang\":\"ru\",\"word\":\"два слова\"}," +   // a phrase
            "{\"type\":\"always\",\"lang\":\"ru\",\"word\":\"hello\"}," +       // not typeable in Russian
            "{\"type\":\"maybe\",\"lang\":\"en\",\"word\":\"foo\"}," +
            "{\"type\":\"always\",\"lang\":\"de\",\"word\":\"hallo\"}," +
            "{\"type\":\"always\",\"lang\":\"en\",\"word\":\"x\"}," +
            "{\"type\":\"always\",\"lang\":\"en\",\"word\":\"kubectl\"}]}\n```";
        var rules = LearnAnalysis.ParseModelAnswer(answer);
        Assert.AreEqual(2, rules.Count, string.Join(" ", rules.Select(r => r.Key)));
        Assert.AreEqual("always:en:kubectl", rules[0].Key);
        Assert.IsTrue(rules[0].Why.StartsWith("AI"));
        Assert.AreEqual("never:ru:ок", rules[1].Key);
        Assert.AreEqual(0, LearnAnalysis.ParseModelAnswer("no json here").Count);
        Assert.AreEqual(0, LearnAnalysis.ParseModelAnswer("{\"rules\": 5}").Count);
        Assert.AreEqual(0, LearnAnalysis.ParseModelAnswer("{broken").Count);
    }

    [TestMethod]
    public void PromptFitsTheBudget()
    {
        var events = Enumerable.Range(0, 500).Select(i => Ev("manual", "ыйдф" + i, "sqla" + i, "ru", "en")).ToList();
        events.Add(Ev("auto", "ghbdtn", "привет", "en", "ru"));
        var p = LearnAnalysis.Prompt(events, new List<string> { "https" }, new List<string> { "en:git" }, 2000);
        Assert.IsTrue(p.Length <= 2000, p.Length.ToString());
        Assert.IsTrue(p.Contains("sqla499"), "the newest events go first");
        Assert.IsFalse(p.Contains("привет"), "automatic switches are not sent to the model");
        Assert.IsFalse(p.Contains("sqla0 "));
        Assert.IsTrue(p.Contains("https") && p.Contains("en:git"));
    }

    [TestMethod]
    public void ApplyRules()
    {
        var s = new Settings { NeverSwitch = new() { "https", "Kod" }, UserWords = new() };
        int n = LearnAnalysis.Apply(new[]
        {
            new LearnRule("always", "ru", "код", ""),
            new LearnRule("always", "ru", "Код", ""),          // duplicate
            new LearnRule("never", "en", "macos", ""),
            new LearnRule("forget", "en", "kod", ""),
            new LearnRule("always", "xx", "foo", ""),
        }, s);
        CollectionAssert.AreEqual(new[] { "ru:код" }, s.UserWords);
        CollectionAssert.AreEqual(new[] { "https", "macos" }, s.NeverSwitch);
        Assert.AreEqual(3, n);
        // "always" takes the word out of the never list
        s.NeverSwitch.Add("sqla");
        LearnAnalysis.Apply(new[] { new LearnRule("always", "en", "sqla", "") }, s);
        Assert.IsFalse(s.NeverSwitch.Contains("sqla"));
    }

    [TestMethod]
    public void UserWordEntries()
    {
        Assert.IsTrue(UserWord.TryParse("ru:Слово", out var l, out var w));
        Assert.AreEqual(Lang.Ru, l);
        Assert.AreEqual("Слово", w);
        Assert.IsFalse(UserWord.TryParse("ru:я", out _, out _));
        Assert.IsFalse(UserWord.TryParse("word", out _, out _));
        Assert.IsFalse(UserWord.TryParse("de:wort", out _, out _));
        Assert.AreEqual("uk:слово", UserWord.Make(Lang.Uk, " Слово "));
        Assert.AreEqual(Lang.Hi, UserWord.Parse("HI"));
    }
}
