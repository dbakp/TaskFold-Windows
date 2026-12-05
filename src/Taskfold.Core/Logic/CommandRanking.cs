using System.Globalization;
using System.Text;

namespace Taskfold.Core;

/// <summary>One command-bar candidate.</summary>
public sealed record CommandCandidate(string Id, string Title, string Detail = "", IReadOnlyList<string>? Keywords = null, int Boost = 0)
{
    /// <summary>Keywords, never null.</summary>
    public IReadOnlyList<string> KeywordList => Keywords ?? Array.Empty<string>();
}

/// <summary>A ranked command-bar hit.</summary>
public readonly record struct CommandMatch(string Id, int Score);

/// <summary>
/// Pure, fuzzy-ish ranking for the command bar. Every whitespace-separated term of the query must match the title,
/// a keyword, or the detail line. Per term the best of: exact title, title prefix, word prefix, substring,
/// initials/subsequence, keyword, detail. Higher is better.
/// </summary>
public static class CommandRanking
{
    /// <summary>
    /// Case, diacritic and width folding. (Swift's folding also applies full case folding; this uses invariant
    /// lower-casing, which differs only for rare characters such as the German sharp s.)
    /// </summary>
    public static string Normalize(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (ch is >= '！' and <= '～') sb.Append((char)(ch - 0xFEE0));
            else if (ch == '　') sb.Append(' ');
            else sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    /// <summary>Whitespace-separated normalized query terms.</summary>
    public static List<string> Terms(string query)
        => Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>Ranked matches, best first. Ties keep the input order. An empty query keeps every candidate, ordered by boost.</summary>
    public static List<CommandMatch> Rank(IReadOnlyList<CommandCandidate> candidates, string query, int? limit = null)
    {
        var words = Terms(query);
        var matches = new List<(CommandMatch Match, int Order)>();
        for (var order = 0; order < candidates.Count; order++)
            if (Score(words, candidates[order]) is { } value) matches.Add((new CommandMatch(candidates[order].Id, value), order));
        var result = matches.OrderByDescending(m => m.Match.Score).ThenBy(m => m.Order).Select(m => m.Match).ToList();
        return limit is { } l ? result.Take(Math.Max(0, l)).ToList() : result;
    }

    /// <summary>Score of one candidate for a query, null when a term does not match.</summary>
    public static int? Score(string query, CommandCandidate candidate) => Score(Terms(query), candidate);

    static int? Score(List<string> words, CommandCandidate candidate)
    {
        if (words.Count == 0) return candidate.Boost;
        var title = Normalize(candidate.Title); var detail = Normalize(candidate.Detail);
        var keywords = candidate.KeywordList.Select(Normalize).ToList();
        var total = 0;
        foreach (var word in words)
        {
            if (TermScore(word, title, keywords, detail) is not { } value) return null;
            total += value;
        }
        // A short title that matches beats a long one that merely contains the same letters.
        total -= Math.Min(40, Count(title) / 4);
        return total + candidate.Boost;
    }

    static int Count(string s) => new StringInfo(s).LengthInTextElements;

    static bool IsLetterOrNumber(string element)
    {
        var rune = Rune.GetRuneAt(element, 0);
        return Rune.IsLetter(rune) || Rune.IsNumber(rune);
    }

    static int? TermScore(string word, string title, List<string> keywords, string detail)
    {
        int? best = null;
        void Offer(int v) => best = Math.Max(best ?? int.MinValue, v);
        if (title == word) Offer(1000);
        else if (title.StartsWith(word, StringComparison.Ordinal)) Offer(800);
        else if (title.IndexOf(word, StringComparison.Ordinal) is var idx and >= 0)
        {
            var atWordStart = idx == 0;
            if (!atWordStart)
            {
                var start = idx - 1;
                if (char.IsLowSurrogate(title[start]) && start > 0) start--;
                atWordStart = !(Rune.IsLetter(Rune.GetRuneAt(title, start)) || Rune.IsNumber(Rune.GetRuneAt(title, start)));
            }
            Offer(atWordStart ? 600 : 400);
        }
        else if (Count(word) >= 2 && Subsequence(word, title) is { } sub) Offer(sub);
        foreach (var keyword in keywords)
        {
            if (keyword == word) Offer(500);
            else if (keyword.StartsWith(word, StringComparison.Ordinal)) Offer(350);
            else if (keyword.Contains(word, StringComparison.Ordinal)) Offer(200);
        }
        if (detail.Length > 0 && detail.Contains(word, StringComparison.Ordinal)) Offer(100);
        return best;
    }

    static List<string> Elements(string s)
    {
        var list = new List<string>();
        var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext()) list.Add((string)e.Current);
        return list;
    }

    /// <summary>Letters in order, e.g. "pt" in "Plan today" (initials). Initials score above scattered hits.</summary>
    static int? Subsequence(string word, string title)
    {
        var text = Elements(title); var letters = Elements(word);
        var position = 0; int? first = null; var last = 0; var initials = 0;
        foreach (var letter in letters)
        {
            var found = -1;
            for (var i = position; i < text.Count; i++) if (text[i] == letter) { found = i; break; }
            if (found < 0) return null;
            first ??= found;
            if (found == 0 || !IsLetterOrNumber(text[found - 1])) initials++;
            last = found; position = found + 1;
        }
        var span = last - (first ?? 0) + 1; var gaps = span - letters.Count;
        var baseScore = initials == letters.Count ? 330 : 150;
        return Math.Max(20, baseScore - gaps * 8 + initials * 4);
    }
}
