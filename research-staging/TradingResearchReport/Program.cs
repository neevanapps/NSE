// Usage: TradingResearchReport <directory with research-session-*.json> [exclusions.txt]
// exclusions.txt: one "yyyy-MM-dd<TAB>reason" per line (sessions that could not be run, with the harness message).
using System.Text.Json;
using NiftySignal.Trading.Research;

if (args.Length < 1 || !Directory.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: TradingResearchReport <directory> [exclusions.txt]");
    return 2;
}

var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, WriteIndented = true };
var sessions = Directory.GetFiles(args[0], "research-session-*.json")
    .Order(StringComparer.Ordinal)
    .Select(f => JsonSerializer.Deserialize<SessionResult>(File.ReadAllText(f), options) ?? throw new InvalidDataException(f))
    .ToList();
var exclusions = args.Length > 1 && File.Exists(args[1])
    ? File.ReadAllLines(args[1]).Where(l => l.Length > 0).Select(l => l.Split('\t', 2)).Select(p => new Exclusion(p[0], p.Length > 1 ? p[1] : "unspecified")).ToList()
    : new List<Exclusion>();
if (sessions.Count == 0)
{
    Console.Error.WriteLine("No research-session-*.json files found.");
    return 3;
}

var straddles = Directory.GetFiles(args[0], "research-straddle-*.json")
    .Order(StringComparer.Ordinal)
    .Select(f => JsonSerializer.Deserialize<StraddleStudyResult>(File.ReadAllText(f), options) ?? throw new InvalidDataException(f))
    .ToList();
var report = ResearchAggregator.Aggregate(sessions, exclusions);
File.WriteAllText(Path.Combine(args[0], "research-aggregate.json"), JsonSerializer.Serialize(report, options));
File.WriteAllText(Path.Combine(args[0], "research-results.md"), ReportWriter.Markdown(report, sessions) + Environment.NewLine + ResearchAudit.Markdown(sessions) + Environment.NewLine + StraddleStudy.Markdown(straddles));
File.WriteAllText(Path.Combine(args[0], "research-per-session.csv"), ResearchAudit.PerSessionCsv(sessions));
Console.WriteLine($"Aggregated {sessions.Count} session(s), {report.Variants.Count} variant(s); wrote research-aggregate.json and research-results.md to {args[0]}");
return 0;
