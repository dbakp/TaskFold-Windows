using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>One piece of recognised speech from a recogniser: still being recognised (volatile) or settled (final, with its time span in seconds).</summary>
public abstract record LiveUpdate
{
    /// <summary>Words still being recognised. They never create or close a task.</summary>
    public sealed record Volatile(string Text) : LiveUpdate;
    /// <summary>Settled words with the time they were spoken, in seconds from the start of listening.</summary>
    public sealed record Final(string Text, double Start, double End) : LiveUpdate;
}

/// <summary>A recognised piece of a phrase, located in <see cref="LiveProposal.RawText"/> for underlining.</summary>
public sealed record LiveSpan(string Group, string Label, int Start, int Length);

/// <summary>One proposed task: the spoken phrase and how Quick Add reads it. Nothing is saved from here.</summary>
public sealed class LiveProposal
{
    /// <summary>Stable id within one capture.</summary>
    public int Id { get; }
    /// <summary>The phrase as text.</summary>
    public string RawText { get; private set; }
    /// <summary>Quick Add's reading of the phrase.</summary>
    public BrainDumpParsed Parsed { get; private set; }
    /// <summary>Left out by the person.</summary>
    public bool Dropped { get; set; }
    /// <summary>True when the phrase parses to a title.</summary>
    public bool IsValid => Parsed.IsValid;
    /// <summary>Included in the commit list: not dropped and it has a title.</summary>
    public bool IsIncluded => !Dropped && IsValid;
    /// <summary>Token ranges in <see cref="RawText"/>, in reading order. A token whose text cannot be located is left out.</summary>
    public IReadOnlyList<LiveSpan> Spans => LiveCapture.SpansOf(RawText, Parsed);

    internal LiveProposal(int id, string rawText, BrainDumpParsed parsed) { Id = id; RawText = rawText; Parsed = parsed; }
    internal void Reparse(string text, BrainDumpParsed parsed) { RawText = text; Parsed = parsed; }
}

/// <summary>
/// Live capture ("Talk it out"): a stream of timed transcript updates becomes a growing list of proposed tasks. Pure and
/// deterministic: no speech engine, no UI, no clock. The recogniser (or a test) feeds <see cref="Receive"/>; the sheet
/// shows <see cref="Forming"/> (the volatile tail), <see cref="Pending"/> (final words not yet closed into a phrase)
/// and <see cref="Proposals"/>. Rules, as on the Mac:
/// volatile text never creates or closes a proposal; a phrase closes when the gap between consecutive final segments is
/// at least <see cref="GapThreshold"/> (1.2 s) or at a cue word inside final text ("and also", "oh and", "next",
/// "then"), and the cue itself is dropped; each closed phrase goes through the ordinary Quick Add parser, so dates,
/// projects and priorities resolve as if the person had typed the line. "next" is not a cue when a date word follows
/// ("next week"), and "then" is not a cue inside an "if ... then" phrase.
/// </summary>
public sealed class LiveCapture
{
    /// <summary>Seconds of silence between final segments that close a phrase.</summary>
    public const double DefaultGapThreshold = 1.2;
    /// <summary>English cue phrases. Longer phrases win.</summary>
    public static readonly IReadOnlyList<string> DefaultCues = ["and also", "oh and", "next", "then"];
    /// <summary>Words after "next" that keep it part of a date.</summary>
    public static readonly IReadOnlySet<string> DateWords = new HashSet<string>
    {
        "week", "weekend", "month", "year", "quarter", "day", "morning", "afternoon", "evening", "night", "hour", "minute", "few",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"
    };
    /// <summary>Connector words trimmed from the edges of a closed phrase.</summary>
    public static readonly IReadOnlySet<string> Connectors = new HashSet<string> { "and", "also", "then", "oh", "so", "um", "uh" };

    readonly Func<string, BrainDumpParsed> _parse;
    readonly string[][] _cues;
    readonly List<LiveProposal> _proposals = [];
    double? _lastFinalEnd;
    int _nextId = 1;

    /// <summary>Seconds of silence that close a phrase.</summary>
    public double GapThreshold { get; }
    /// <summary>The proposals so far, in the order spoken.</summary>
    public IReadOnlyList<LiveProposal> Proposals => _proposals;
    /// <summary>The volatile tail: words still being recognised. Cleared whenever a final segment arrives.</summary>
    public string Forming { get; private set; } = "";
    /// <summary>Final words not yet closed into a phrase.</summary>
    public string Pending { get; private set; } = "";
    /// <summary>Phrases left out because of the task limit.</summary>
    public int Omitted { get; private set; }
    /// <summary>True after <see cref="Finish"/>; later updates are ignored.</summary>
    public bool IsFinished { get; private set; }

    /// <param name="parse">Reads one phrase the way Quick Add does (for the account, project and moment of the capture).</param>
    /// <param name="cues">Cue phrases; replace for another language.</param>
    public LiveCapture(Func<string, BrainDumpParsed> parse, double gapThreshold = DefaultGapThreshold, IEnumerable<string>? cues = null)
    {
        _parse = parse; GapThreshold = gapThreshold;
        _cues = (cues ?? DefaultCues).Select(c => Words(c).Select(w => w.Word).ToArray()).Where(c => c.Length > 0).OrderByDescending(c => c.Length).ToArray();
    }

    /// <summary>Feeds one update from the recogniser.</summary>
    public void Receive(LiveUpdate update)
    {
        if (IsFinished) return;
        switch (update)
        {
            case LiveUpdate.Volatile v: Forming = v.Text; break;
            case LiveUpdate.Final f:
                Forming = "";
                if (_lastFinalEnd is { } last && f.Start - last >= GapThreshold) ClosePending();
                _lastFinalEnd = Math.Max(_lastFinalEnd ?? f.End, f.End);
                Consume(f.Text);
                break;
        }
    }

    /// <summary>Closes the trailing phrase. Later updates are ignored.</summary>
    public void Finish()
    {
        if (IsFinished) return;
        ClosePending(); Forming = ""; IsFinished = true;
    }

    /// <summary>Proposals that would be added.</summary>
    public IReadOnlyList<LiveProposal> Committable => _proposals.Where(p => p.IsIncluded).ToList();
    /// <summary>How many tasks would be added.</summary>
    public int Count => _proposals.Count(p => p.IsIncluded);
    /// <summary>"1 task so far" or "N tasks so far".</summary>
    public string Summary => Count == 1 ? "1 task so far" : $"{Count} tasks so far";

    /// <summary>Replaces a proposal's text and reads it again with Quick Add. False for an unknown id.</summary>
    public bool Edit(int id, string text)
    {
        var p = _proposals.FirstOrDefault(x => x.Id == id);
        if (p is null) return false;
        var clean = text.Trim();
        p.Reparse(clean, _parse(clean));
        return true;
    }

    /// <summary>Leaves a proposal out.</summary>
    public bool Drop(int id) => SetDropped(id, true);
    /// <summary>Puts a left-out proposal back.</summary>
    public bool Restore(int id) => SetDropped(id, false);
    bool SetDropped(int id, bool value)
    {
        var p = _proposals.FirstOrDefault(x => x.Id == id);
        if (p is null) return false;
        p.Dropped = value; return true;
    }

    /// <summary>The words still open, cleaned: what the "forming" card shows. Empty when nothing meaningful is open.</summary>
    public string FormingPhrase => Clean(string.Join(" ", new[] { Pending, Forming }.Where(s => s.Length > 0)));

    // ---- Splitting

    void ClosePending()
    {
        var phrase = Clean(Pending);
        Pending = "";
        if (phrase.Length == 0) return;
        if (_proposals.Count >= BrainDump.MaximumTasks) { Omitted++; return; }
        var text = BrainDump.Sanitize([SpokenTimes(phrase)]).Phrases.FirstOrDefault() ?? phrase;
        _proposals.Add(new LiveProposal(_nextId++, text, _parse(text)));
    }

    /// <summary>Adds a final segment word by word to the open phrase, closing it at each cue.</summary>
    void Consume(string text)
    {
        var items = Words(text);
        var kept = new List<string>();
        void Flush()
        {
            var joined = string.Join(" ", kept);
            Pending = Pending.Length == 0 ? joined : joined.Length == 0 ? Pending : Pending + " " + joined;
            kept.Clear();
        }
        var index = 0;
        while (index < items.Count)
        {
            if (CueLength(items, index) is { } length) { Flush(); ClosePending(); index += length; }
            else { kept.Add(items[index].Original); index++; }
        }
        Flush();
    }

    int? CueLength(List<(string Word, string Original)> items, int index)
    {
        foreach (var cue in _cues)
        {
            if (index + cue.Length > items.Count) continue;
            var same = true;
            for (var i = 0; i < cue.Length && same; i++) same = items[index + i].Word == cue[i];
            if (!same) continue;
            if (cue is ["next"] && index + 1 < items.Count && DateWords.Contains(items[index + 1].Word)) continue;
            if (cue is ["then"] && IfPrecedes(items, index)) continue;
            return cue.Length;
        }
        return null;
    }

    bool IfPrecedes(List<(string Word, string Original)> items, int index)
        => items.Take(index).Any(i => i.Word == "if") || Words(Pending).Any(i => i.Word == "if");

    /// <summary>Words with edge punctuation and case removed for matching, next to the original text.</summary>
    static List<(string Word, string Original)> Words(string text)
        => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(piece => (TrimEdges(piece).ToLowerInvariant(), piece)).ToList();

    static string TrimEdges(string s)
    {
        var start = 0; var end = s.Length;
        while (start < end && IsEdge(s[start])) start++;
        while (end > start && IsEdge(s[end - 1])) end--;
        return s[start..end];
    }

    static bool IsEdge(char c) => char.IsPunctuation(c) || char.IsSymbol(c);

    static readonly Dictionary<string, int> NumberWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12
    };
    static readonly Regex AtNumber = new(@"(?<![\p{L}\p{N}])(at\s+)(one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)(?![\p{L}\p{N}:])(?!\s+(?:thirty|fifteen|forty|oh|o))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Quick Add reads digits, a recogniser may write words: "at nine" becomes "at 9". Only a number word directly after
    /// "at" is changed ("at nine thirty" stays as words), so titles keep their meaning.
    /// </summary>
    public static string SpokenTimes(string text)
        => AtNumber.Replace(text, m => m.Groups[1].Value + NumberWords[m.Groups[2].Value].ToString(CultureInfo.InvariantCulture));

    /// <summary>Edge connectors and punctuation removed; empty when nothing meaningful is left.</summary>
    public static string Clean(string text)
    {
        var items = Words(text).Select(w => w.Original).ToList();
        bool IsConnector(string item) => Connectors.Contains(item.Trim().Trim(',', ';', ':', '.', '!', '?', '…').ToLowerInvariant());
        while (items.Count > 0 && IsConnector(items[0])) items.RemoveAt(0);
        while (items.Count > 0 && IsConnector(items[^1])) items.RemoveAt(items.Count - 1);
        var result = string.Join(" ", items).Trim(',', ';', ':', '.', '!', '?', ' ', '\t');
        if (result.EndsWith('…')) result = result[..^1];
        return result;
    }

    /// <summary>Where each recognised token sits in the text, in reading order; a token that cannot be located is left out.</summary>
    public static IReadOnlyList<LiveSpan> SpansOf(string text, BrainDumpParsed parsed)
    {
        var result = new List<LiveSpan>(); var from = 0;
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        foreach (var token in parsed.Tokens)
        {
            if (token.Start >= 0 && token.Length > 0 && token.Start + token.Length <= text.Length)
            {
                result.Add(new LiveSpan(token.Group, token.Label, token.Start, token.Length));
                continue;
            }
            if (token.Label.Length == 0) continue;
            var at = compare.IndexOf(text, token.Label, from, Loose);
            if (at < 0) at = compare.IndexOf(text, token.Label, 0, Loose);
            if (at < 0) continue;
            result.Add(new LiveSpan(token.Group, token.Label, at, token.Label.Length));
            if (at >= from) from = at + token.Label.Length;
        }
        return result.OrderBy(s => s.Start).ToList();
    }
}
