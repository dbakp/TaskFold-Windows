using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A web link found in free text. <see cref="Start"/>/<see cref="Length"/> are UTF-16 offsets into the searched text.</summary>
/// <param name="Start">UTF-16 start of the link text.</param>
/// <param name="Length">UTF-16 length of the link text.</param>
/// <param name="Url">Absolute http/https URL (https:// is added when the text has no scheme).</param>
public readonly record struct LinkMatch(int Start, int Length, string Url);

/// <summary>
/// Finds web links in task titles and notes (with or without a scheme). The Mac app uses
/// <c>NSDataDetector</c>; this is a documented regex approximation:
/// <list type="bullet">
/// <item><description>Matches <c>http://</c>/<c>https://</c> URLs, <c>www.</c> addresses and bare <c>domain.tld[/path]</c> where the tld is in <see cref="Tlds"/>.</description></item>
/// <item><description>A match starts at a word boundary (not after a letter, digit, <c>@</c> or <c>.</c>), so e-mail addresses are not links; trailing punctuation <c>.,;:!?'"</c> and unbalanced closing brackets are excluded.</description></item>
/// <item><description>NSDataDetector's wider tld list, IDN hosts, IPv4/IPv6 literals without a scheme, and its handling of unusual punctuation are not reproduced; scheme-less links always become <c>https://</c>.</description></item>
/// </list>
/// </summary>
public static class Linkify
{
    /// <summary>Top-level domains accepted for scheme-less bare domains.</summary>
    public static readonly IReadOnlySet<string> Tlds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "com","org","net","edu","gov","io","dev","app","ai","co","me","info","biz","eu","dk","de","uk","se","no","fi","nl","fr","es","it","pl","ch","at","be","ie","us","ca","au","nz","jp","cn","in","br","ru","tv","xyz","online","site","tech","cloud","page","link","ly","gl",
    };

    static readonly Regex Candidate = new(
        @"(?<![\p{L}\p{N}@./_-])(?:(?:https?://)[^\s<>""]+|www\.[^\s<>""]+|(?:[\p{L}\p{N}](?:[\p{L}\p{N}-]*[\p{L}\p{N}])?\.)+[\p{L}]{2,24}(?::\d{1,5})?(?:[/?#][^\s<>""]*)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>All http(s) links in <paramref name="text"/> in order.</summary>
    public static List<LinkMatch> Links(string text)
    {
        var result = new List<LinkMatch>();
        if (text.Length == 0 || !text.Contains('.')) return result;
        foreach (Match m in Candidate.Matches(text))
        {
            string value = TrimTrailing(m.Value);
            if (value.Length == 0) continue;
            bool scheme = value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (!scheme && !value.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            {
                var hostEnd = value.IndexOfAny(new[] { '/', '?', '#', ':' });
                var host = hostEnd < 0 ? value : value[..hostEnd];
                if (!Tlds.Contains(host[(host.LastIndexOf('.') + 1)..])) continue;
            }
            var url = scheme ? value : "https://" + value;
            if (NoteMarkup.SafeUrl(url) is null) continue;
            result.Add(new LinkMatch(m.Index, value.Length, url));
        }
        return result;
    }

    static string TrimTrailing(string s)
    {
        while (s.Length > 0)
        {
            char c = s[^1];
            if (".,;:!?'\"".Contains(c)) { s = s[..^1]; continue; }
            char open = c == ')' ? '(' : c == ']' ? '[' : c == '}' ? '{' : '\0';
            if (open != '\0' && s.Count(x => x == c) > s.Count(x => x == open)) { s = s[..^1]; continue; }
            break;
        }
        return s;
    }

    /// <summary>Distinct URLs in order of first appearance.</summary>
    public static List<string> Urls(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return Links(text).Select(l => l.Url).Where(seen.Add).ToList();
    }

    /// <summary>The host without <c>www.</c> (every occurrence is removed, as the Mac app does), or the whole URL when it has none.</summary>
    public static string Host(string url)
    {
        string host = Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Length > 0 ? u.Host : url;
        return host.Replace("www.", "", StringComparison.Ordinal);
    }

    /// <summary>A compact label while a page title loads: the host plus the last path piece (when 1 to 24 characters).</summary>
    public static string ShortLabel(string url)
    {
        string last = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var u))
            last = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).LastOrDefault() ?? "";
        return last.Length == 0 || System.Globalization.StringInfo.ParseCombiningCharacters(last).Length > 24
            ? Host(url)
            : Host(url) + " › " + last.Replace("-", " ", StringComparison.Ordinal).Replace("_", " ", StringComparison.Ordinal);
    }
}
