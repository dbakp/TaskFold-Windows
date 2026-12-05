using System.Globalization;
using System.Text;

namespace Taskfold.Core;

/// <summary>
/// Pure, fuzzy-ish ranking for the command bar (Swift <c>CommandRanking</c>). Every whitespace-separated term of the query
/// must match the title, a keyword or the detail line. Per term the best of: exact title, title prefix, word prefix,
/// substring, initials/subsequence, keyword, detail. Higher is better.
/// </summary>
public static class CommandRanking
{
    /// <summary>One rankable item.</summary>
    /// <param name="Id">Stable id.</param>
    /// <param name="Title">Main text.</param>
    /// <param name="Detail">Secondary line (matched weakly).</param>
    /// <param name="Keywords">Extra words the item answers to.</param>
    /// <param name="Boost">Added to the score.</param>
    public sealed record Candidate(string Id, string Title, string Detail = "", IReadOnlyList<string>? Keywords = null, int Boost = 0);

    /// <summary>A ranked hit.</summary>
    public sealed record Match(string Id, int Score);

    /// <summary>Case, diacritic and width folded text.</summary>
    public static string Normalize(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var rune in decomposed.EnumerateRunes())
        {
            var cat = Rune.GetUnicodeCategory(rune);
            if (cat is UnicodeCategory.NonSpacingMark) continue;
            sb.Append(Rune.ToLowerInvariant(rune).ToString());
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Normalised whitespace-separated words of a query.</summary>
    public static List<string> Terms(string query) => Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>Ranked matches, best first; ties keep input order. An empty query keeps every candidate, ordered by boost.</summary>
    public static List<Match> Rank(IReadOnlyList<Candidate> candidates, string query, int? limit = null)
    {
        var words = Terms(query);
        var matches = new List<(Match Match, int Order)>();
        for (int order = 0; order < candidates.Count; order++)
            if (Score(words, candidates[order]) is { } value) matches.Add((new Match(candidates[order].Id, value), order));
        var result = matches.OrderByDescending(m => m.Match.Score).ThenBy(m => m.Order).Select(m => m.Match).ToList();
        return limit is { } l ? result.Take(Math.Max(0, l)).ToList() : result;
    }

    /// <summary>Score of one candidate, or null when a term does not match.</summary>
    public static int? Score(string query, Candidate candidate) => Score(Terms(query), candidate);

    static int? Score(List<string> words, Candidate candidate)
    {
        if (words.Count == 0) return candidate.Boost;
        var title = Normalize(candidate.Title); var detail = Normalize(candidate.Detail);
        var keywords = (candidate.Keywords ?? []).Select(Normalize).ToList();
        int total = 0;
        foreach (var word in words)
        {
            if (TermScore(word, title, keywords, detail) is not { } value) return null;
            total += value;
        }
        total -= Math.Min(40, Count(title) / 4);
        return total + candidate.Boost;
    }

    static int Count(string s) => new StringInfo(s).LengthInTextElements;

    static List<string> Characters(string s)
    {
        var list = new List<string>(); var e = StringInfo.GetTextElementEnumerator(s);
        while (e.MoveNext()) list.Add((string)e.Current);
        return list;
    }

    static bool IsLetterOrNumber(string character)
    {
        foreach (var r in character.EnumerateRunes()) return Rune.IsLetter(r) || Rune.IsNumber(r);
        return false;
    }

    static int? TermScore(string word, string title, List<string> keywords, string detail)
    {
        int? best = null;
        void Offer(int v) => best = Math.Max(best ?? int.MinValue, v);
        if (title == word) Offer(1000);
        else if (title.StartsWith(word, StringComparison.Ordinal)) Offer(800);
        else if (title.IndexOf(word, StringComparison.Ordinal) is var at and >= 0)
        {
            bool atWordStart = at == 0;
            if (!atWordStart)
            {
                var chars = Characters(title[..at]);
                atWordStart = chars.Count == 0 || !IsLetterOrNumber(chars[^1]);
            }
            Offer(atWordStart ? 600 : 400);
        }
        else if (Count(word) >= 2 && Subsequence(word, title) is { } v) Offer(v);
        foreach (var keyword in keywords)
        {
            if (keyword == word) Offer(500); else if (keyword.StartsWith(word, StringComparison.Ordinal)) Offer(350); else if (keyword.Contains(word, StringComparison.Ordinal)) Offer(200);
        }
        if (detail.Length > 0 && detail.Contains(word, StringComparison.Ordinal)) Offer(100);
        return best;
    }

    /// <summary>Letters in order, for example "pt" in "Plan today" (initials). Initials score above scattered hits.</summary>
    static int? Subsequence(string word, string title)
    {
        var text = Characters(title); var letters = Characters(word);
        int position = 0, last = 0, initials = 0; int? first = null;
        foreach (var letter in letters)
        {
            int found = -1;
            for (int i = position; i < text.Count; i++) if (text[i] == letter) { found = i; break; }
            if (found < 0) return null;
            first ??= found;
            if (found == 0 || !IsLetterOrNumber(text[found - 1])) initials++;
            last = found; position = found + 1;
        }
        int span = last - (first ?? 0) + 1, gaps = span - letters.Count;
        int baseScore = initials == letters.Count ? 330 : 150;
        return Math.Max(20, baseScore - gaps * 8 + initials * 4);
    }
}
