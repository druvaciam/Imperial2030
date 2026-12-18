using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Imperial2030.LoadTester;

/// <summary>
/// Writes JSON milestone snapshots and self-contained HTML performance dashboards (pure inline SVG,
/// zero external CDN dependencies) every N completed games.
/// </summary>
public static class ReportGenerator
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static (string HtmlPath, string JsonPath) WriteMilestoneReport(MilestoneSnapshot snapshot, string reportDir)
    {
        Directory.CreateDirectory(reportDir);

        string jsonPath = Path.Combine(reportDir, $"milestone_{snapshot.MilestoneGames}.json");
        string htmlPath = Path.Combine(reportDir, $"report_milestone_{snapshot.MilestoneGames}.html");
        string latestHtmlPath = Path.Combine(reportDir, "report_latest.html");

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(snapshot, JsonOptions));
        string html = BuildHtml(snapshot);
        File.WriteAllText(htmlPath, html);
        File.WriteAllText(latestHtmlPath, html);

        return (htmlPath, jsonPath);
    }

    public static void PrintConsoleSummary(MilestoneSnapshot s, string htmlPath)
    {
        Console.WriteLine();
        Console.WriteLine($"==================== MILESTONE: {s.MilestoneGames} GAMES COMPLETED ({s.ElapsedSeconds:0.0}s) ====================");
        Console.WriteLine($"Accounts provisioned: {s.ProvisionedAccounts} | Active games now: {s.ActiveGamesNow}");
        Console.WriteLine($"HTTP: {s.TotalRequests} req ({s.OverallRps:0.00} req/s) | Errors: {s.TotalErrors} (429: {s.Total429}, 5xx/net: {s.Total5xx})");
        Console.WriteLine($"Latency (ms): p50={s.OverallP50Ms:0.0} | p95={s.OverallP95Ms:0.0} | p99={s.OverallP99Ms:0.0} | max={s.OverallMaxMs:0.0}");
        Console.WriteLine($"{s.ModelName} Performance: wins={s.LocalRlWins}/{s.LocalRlGamesPlayed} ({s.LocalRlWinRatePct:0.0}%) | avg rank={s.LocalRlAvgRank:0.00} | {s.ModelName} avg score={s.LocalRlAvgScore:0.0} vs bots={s.ServerBotAvgScore:0.0}");
        Console.WriteLine($"Game stats: avg duration={s.AvgGameDurationSeconds:0.0}s | avg turns={s.AvgTurnsPerGame:0.0}");

        if (s.Competitors.Count > 0)
        {
            Console.WriteLine("Model / Bot standings:");
            foreach (var c in s.Competitors)
            {
                Console.WriteLine($"  {c.Label,-16} seats={c.Seats,3} wins={c.Wins,3} ({c.WinRatePerSeatPct,4:0.0}%/seat) avgRank={c.AvgRank:0.00} avgScore={c.AvgScore:0.0}");
            }
        }

        if (s.ServerSamples.Count > 0)
        {
            double peakAppCpu = s.ServerSamples.Max(x => x.AppCpuPct);
            double peakAppMem = s.ServerSamples.Max(x => x.AppMemMiB);
            double peakPgCpu = s.ServerSamples.Max(x => x.PgCpuPct);
            double peakPgMem = s.ServerSamples.Max(x => x.PgMemMiB);
            double peakLoad = s.ServerSamples.Max(x => x.HostLoad1m);
            double latestHostMem = s.ServerSamples[^1].HostMemUsedMiB;
            double totalHostMem = s.ServerSamples[^1].HostMemTotalMiB;
            Console.WriteLine($"EC2 t4g.small ({s.ServerSamples.Count} samples): peak app CPU={peakAppCpu:0.0}% RAM={peakAppMem:0.0}MiB | peak pg CPU={peakPgCpu:0.0}% RAM={peakPgMem:0.0}MiB | peak load1m={peakLoad:0.00} | host RAM={latestHostMem:0.0}/{totalHostMem:0.0}MiB");
        }

        Console.WriteLine("Top endpoints by count:");
        foreach (var ep in s.Endpoints.Take(8))
        {
            Console.WriteLine($"  {ep.Endpoint,-36} n={ep.Count,5} err={ep.Errors,3} p50={ep.P50Ms,6:0.0}ms p95={ep.P95Ms,6:0.0}ms p99={ep.P99Ms,6:0.0}ms");
        }
        Console.WriteLine($"HTML chart report: {htmlPath}");
        Console.WriteLine("==============================================================================================");
        Console.WriteLine();
    }

    private static string BuildHtml(MilestoneSnapshot s)
    {
        var sb = new StringBuilder(16384);
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\"/>");
        sb.AppendLine($"<title>Imperial 2030 Load Test — {s.MilestoneGames} Games</title>");
        sb.AppendLine("<style>");
        sb.AppendLine("body{font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,sans-serif;background:#0d1117;color:#e6edf3;margin:0;padding:24px;}");
        sb.AppendLine("h1,h2{margin:0 0 12px 0;font-weight:600;} h1{font-size:22px;} h2{font-size:16px;color:#8b949e;margin-top:24px;}");
        sb.AppendLine(".sub{color:#8b949e;font-size:13px;margin-bottom:18px;}");
        sb.AppendLine(".cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(170px,1fr));gap:12px;margin-bottom:20px;}");
        sb.AppendLine(".card{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:12px 14px;}");
        sb.AppendLine(".card .k{font-size:11px;text-transform:uppercase;color:#8b949e;letter-spacing:.4px;}");
        sb.AppendLine(".card .v{font-size:22px;font-weight:700;margin-top:4px;color:#58a6ff;}");
        sb.AppendLine(".card .v.good{color:#3fb950;} .card .v.warn{color:#d29922;} .card .v.bad{color:#f85149;}");
        sb.AppendLine(".grid2{display:grid;grid-template-columns:repeat(auto-fit,minmax(460px,1fr));gap:16px;}");
        sb.AppendLine(".panel{background:#161b22;border:1px solid #30363d;border-radius:8px;padding:14px;}");
        sb.AppendLine("table{width:100%;border-collapse:collapse;font-size:12px;margin-top:8px;}");
        sb.AppendLine("th,td{text-align:left;padding:6px 8px;border-bottom:1px solid #21262d;} th{color:#8b949e;font-weight:600;}");
        sb.AppendLine(".num{text-align:right;font-variant-numeric:tabular-nums;}");
        sb.AppendLine(".legend{display:flex;gap:14px;font-size:11px;color:#8b949e;margin-top:6px;flex-wrap:wrap;}");
        sb.AppendLine(".dot{display:inline-block;width:9px;height:9px;border-radius:50%;margin-right:5px;vertical-align:middle;}");
        sb.AppendLine("</style></head><body>");

        sb.AppendLine($"<h1>Imperial 2030 Live Load Test — Milestone {s.MilestoneGames} Games</h1>");
        sb.AppendLine($"<div class=\"sub\">Captured {s.CapturedAtUtc:yyyy-MM-dd HH:mm:ss} UTC · Elapsed {s.ElapsedSeconds:0.0}s · Accounts provisioned: {s.ProvisionedAccounts}</div>");

        string errClass = s.Total5xx > 0 ? "bad" : s.TotalErrors > 0 ? "warn" : "good";
        sb.AppendLine("<div class=\"cards\">");
        AppendCard(sb, "Completed Games", $"{s.MilestoneGames}", "good");
        AppendCard(sb, "Total HTTP Reqs", $"{s.TotalRequests:N0} ({s.OverallRps:0.0}/s)", "");
        AppendCard(sb, "Latency p50 / p95", $"{s.OverallP50Ms:0} / {s.OverallP95Ms:0} ms", s.OverallP95Ms > 1000 ? "warn" : "good");
        AppendCard(sb, "Latency p99 / max", $"{s.OverallP99Ms:0} / {s.OverallMaxMs:0} ms", s.OverallP99Ms > 2000 ? "warn" : "");
        AppendCard(sb, "HTTP Errors (5xx)", $"{s.TotalErrors} ({s.Total5xx})", errClass);
        AppendCard(sb, $"{s.ModelName} Win Rate", $"{s.LocalRlWins}/{s.LocalRlGamesPlayed} ({s.LocalRlWinRatePct:0.0}%)", "good");
        AppendCard(sb, $"{s.ModelName} Avg Rank", $"{s.LocalRlAvgRank:0.00}", "");
        AppendCard(sb, $"Avg Score ({s.ModelName} vs Bots)", $"{s.LocalRlAvgScore:0.0} vs {s.ServerBotAvgScore:0.0}", "");
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"grid2\">");
        sb.AppendLine("<div class=\"panel\"><h2>HTTP Latency Over Time (ms)</h2>");
        sb.AppendLine(BuildMultiLineSvg(
            s.TimeSeries.Select(t => t.ElapsedSeconds).ToList(),
            new[]
            {
                ("p50", "#3fb950", s.TimeSeries.Select(t => t.P50Ms).ToList()),
                ("p95", "#d29922", s.TimeSeries.Select(t => t.P95Ms).ToList()),
                ("p99", "#f85149", s.TimeSeries.Select(t => t.P99Ms).ToList())
            },
            "ms"));
        sb.AppendLine("</div>");

        sb.AppendLine("<div class=\"panel\"><h2>Throughput (req/s) &amp; Active Games</h2>");
        sb.AppendLine(BuildMultiLineSvg(
            s.TimeSeries.Select(t => t.ElapsedSeconds).ToList(),
            new[]
            {
                ("req/s", "#58a6ff", s.TimeSeries.Select(t => t.RequestsPerSecond).ToList()),
                ("active games", "#a371f7", s.TimeSeries.Select(t => (double)t.ActiveGames).ToList()),
                ("errors/10s", "#f85149", s.TimeSeries.Select(t => (double)t.ErrorCount).ToList())
            },
            ""));
        sb.AppendLine("</div>");

        if (s.ServerSamples.Count > 0)
        {
            var t0 = s.ServerSamples[0].TimestampUtc;
            var xs = s.ServerSamples.Select(x => (x.TimestampUtc - t0).TotalSeconds).ToList();

            sb.AppendLine("<div class=\"panel\"><h2>EC2 Container CPU (%)</h2>");
            sb.AppendLine(BuildMultiLineSvg(
                xs,
                new[]
                {
                    ("app %", "#58a6ff", s.ServerSamples.Select(x => x.AppCpuPct).ToList()),
                    ("postgres %", "#d29922", s.ServerSamples.Select(x => x.PgCpuPct).ToList()),
                    ("nginx %", "#3fb950", s.ServerSamples.Select(x => x.NginxCpuPct).ToList())
                },
                "%"));
            sb.AppendLine("</div>");

            sb.AppendLine("<div class=\"panel\"><h2>EC2 Memory Usage (MiB)</h2>");
            sb.AppendLine(BuildMultiLineSvg(
                xs,
                new[]
                {
                    ("host used MiB", "#a371f7", s.ServerSamples.Select(x => x.HostMemUsedMiB).ToList()),
                    ("app MiB", "#58a6ff", s.ServerSamples.Select(x => x.AppMemMiB).ToList()),
                    ("postgres MiB", "#d29922", s.ServerSamples.Select(x => x.PgMemMiB).ToList())
                },
                "MiB"));
            sb.AppendLine("</div>");
        }
        sb.AppendLine("</div>");

        if (s.Competitors.Count > 0)
        {
            sb.AppendLine("<div class=\"panel\" style=\"margin-top:16px;\"><h2>Model / Bot Standings</h2>");
            sb.AppendLine("<table><thead><tr><th>Model / Bot</th><th class=\"num\">Seats</th><th class=\"num\">Wins</th><th class=\"num\">Win% / Seat</th><th class=\"num\">Avg Rank</th><th class=\"num\">Avg Score</th></tr></thead><tbody>");
            foreach (var c in s.Competitors)
            {
                sb.AppendLine($"<tr><td>{WebUtility.HtmlEncode(c.Label)}</td><td class=\"num\">{c.Seats}</td><td class=\"num\">{c.Wins}</td><td class=\"num\">{c.WinRatePerSeatPct:0.0}%</td><td class=\"num\">{c.AvgRank:0.00}</td><td class=\"num\">{c.AvgScore:0.0}</td></tr>");
            }
            sb.AppendLine("</tbody></table></div>");
        }

        sb.AppendLine("<div class=\"panel\" style=\"margin-top:16px;\"><h2>Endpoint Latency Breakdown</h2>");
        sb.AppendLine("<table><thead><tr><th>Endpoint</th><th class=\"num\">Count</th><th class=\"num\">Errors</th><th class=\"num\">Mean</th><th class=\"num\">p50</th><th class=\"num\">p95</th><th class=\"num\">p99</th><th class=\"num\">Max</th></tr></thead><tbody>");
        foreach (var ep in s.Endpoints)
        {
            sb.AppendLine($"<tr><td>{WebUtility.HtmlEncode(ep.Endpoint)}</td><td class=\"num\">{ep.Count:N0}</td><td class=\"num\">{ep.Errors}</td><td class=\"num\">{ep.MeanMs:0.0} ms</td><td class=\"num\">{ep.P50Ms:0.0} ms</td><td class=\"num\">{ep.P95Ms:0.0} ms</td><td class=\"num\">{ep.P99Ms:0.0} ms</td><td class=\"num\">{ep.MaxMs:0.0} ms</td></tr>");
        }
        sb.AppendLine("</tbody></table></div>");

        sb.AppendLine("<div class=\"panel\" style=\"margin-top:16px;\"><h2>Completed Games</h2>");
        sb.AppendLine($"<table><thead><tr><th>#</th><th>Game</th><th class=\"num\">Duration</th><th class=\"num\">Turns</th><th class=\"num\">Players ({WebUtility.HtmlEncode(s.ModelName)})</th><th>Winner</th><th>Top Scores</th></tr></thead><tbody>");
        for (int i = 0; i < s.Games.Count; i++)
        {
            var g = s.Games[i];
            var top = string.Join(", ", g.Players.Take(3).Select(p => $"{p.Name}:{p.FinalScore}"));
            sb.AppendLine($"<tr><td class=\"num\">{i + 1}</td><td>{WebUtility.HtmlEncode(g.GameName)}</td><td class=\"num\">{g.DurationSeconds:0.0}s</td><td class=\"num\">{g.TurnCount}</td><td class=\"num\">{g.PlayerCount} ({g.LocalRlCount})</td><td>{WebUtility.HtmlEncode(g.WinnerName)}</td><td>{WebUtility.HtmlEncode(top)}</td></tr>");
        }
        sb.AppendLine("</tbody></table></div>");

        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static void AppendCard(StringBuilder sb, string label, string value, string cssClass)
    {
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">{WebUtility.HtmlEncode(label)}</div><div class=\"v {cssClass}\">{WebUtility.HtmlEncode(value)}</div></div>");
    }

    private static string BuildMultiLineSvg(
        List<double> xs,
        (string Name, string Color, List<double> Ys)[] series,
        string unit)
    {
        const int w = 520;
        const int h = 210;
        const int padL = 48;
        const int padR = 14;
        const int padT = 12;
        const int padB = 26;

        if (xs.Count == 0)
        {
            return "<div style=\"color:#8b949e;padding:24px;\">No samples yet.</div>";
        }

        double minX = xs.Min();
        double maxX = Math.Max(minX + 1, xs.Max());
        double maxY = Math.Max(1.0, series.SelectMany(s => s.Ys).DefaultIfEmpty(1.0).Max() * 1.1);

        var sb = new StringBuilder();
        sb.AppendLine($"<svg viewBox=\"0 0 {w} {h}\" width=\"100%\" height=\"{h}\" xmlns=\"http://www.w3.org/2000/svg\">");

        // Horizontal grid lines
        for (int i = 0; i <= 4; i++)
        {
            double frac = i / 4.0;
            double y = padT + (h - padT - padB) * (1 - frac);
            double val = maxY * frac;
            sb.AppendLine(FormattableString.Invariant($"<line x1=\"{padL}\" y1=\"{y:0.0}\" x2=\"{w - padR}\" y2=\"{y:0.0}\" stroke=\"#21262d\" stroke-width=\"1\"/>"));
            sb.AppendLine(FormattableString.Invariant($"<text x=\"{padL - 6}\" y=\"{y + 3:0.0}\" fill=\"#8b949e\" font-size=\"10\" text-anchor=\"end\">{val:0}{WebUtility.HtmlEncode(unit)}</text>"));
        }

        // X axis labels
        for (int i = 0; i <= 4; i++)
        {
            double frac = i / 4.0;
            double x = padL + (w - padL - padR) * frac;
            double sec = minX + (maxX - minX) * frac;
            sb.AppendLine(FormattableString.Invariant($"<text x=\"{x:0.0}\" y=\"{h - 6}\" fill=\"#8b949e\" font-size=\"10\" text-anchor=\"middle\">{sec:0}s</text>"));
        }

        foreach (var (_, color, ys) in series)
        {
            if (ys.Count == 0) continue;
            var pts = new StringBuilder();
            for (int i = 0; i < Math.Min(xs.Count, ys.Count); i++)
            {
                double px = padL + (xs[i] - minX) / (maxX - minX) * (w - padL - padR);
                double py = padT + (1.0 - Math.Clamp(ys[i] / maxY, 0, 1)) * (h - padT - padB);
                if (i > 0) pts.Append(' ');
                pts.Append(px.ToString("0.0", CultureInfo.InvariantCulture));
                pts.Append(',');
                pts.Append(py.ToString("0.0", CultureInfo.InvariantCulture));
            }
            sb.AppendLine($"<polyline fill=\"none\" stroke=\"{color}\" stroke-width=\"2\" points=\"{pts}\"/>");
        }

        sb.AppendLine("</svg>");
        sb.Append("<div class=\"legend\">");
        foreach (var (name, color, _) in series)
        {
            sb.Append($"<span><span class=\"dot\" style=\"background:{color}\"></span>{WebUtility.HtmlEncode(name)}</span>");
        }
        sb.Append("</div>");
        return sb.ToString();
    }
}
