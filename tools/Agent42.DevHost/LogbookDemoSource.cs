using Agent42.Agents;

namespace Agent42.DevHost;

/// <summary>A few logbook entries for <c>local-dev</c> (ADR 0185), written through the real writer. Registered with the office demo feed only.</summary>
public sealed class LogbookDemoSource(ILogbookWriter logbook, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var now = time.GetUtcNow();
        LogbookWork Work(string kind, string author, string title, string summary, string outcome, double hoursAgo) =>
            new(kind, "demo:" + title, author.ToLowerInvariant(), author, title, summary, outcome)
            {
                StartedAt = now.AddHours(-hoursAgo).AddMinutes(-12),
                FinishedAt = now.AddHours(-hoursAgo),
            };

        LogbookWork[] entries =
        [
            Work(LogbookKinds.Fleet, "Fleet", "Compare three static site generators", "**Hugo** builds fastest.\n\n- Hugo: 0.4 s\n- Eleventy: 1.9 s\n- Astro: 3.1 s", LogbookOutcomes.Done, 0.2) with
            {
                Links = [new LogbookLink("Fleet task", "/fleet/?task=demo")],
            },
            Work(LogbookKinds.Agent, "Plotter", "Refactor the importer", "Split the parser. <b>Two tests</b> still fail on Windows.", LogbookOutcomes.Partial, 1) with
            {
                Actor = "reviewer",
                Project = "website",
                Links = [new LogbookLink("Pull request", "https://example.com/pr/12")],
            },
            Work(LogbookKinds.Reminder, "Reminder", "Check the backup report", "All nine backups ran.", LogbookOutcomes.Done, 26),
            Work(LogbookKinds.Background, "Background run", "Summarise the release notes", "The run failed.", LogbookOutcomes.Failed, 50),
        ];
        foreach (var entry in entries)
        {
            await logbook.WriteAsync("local-dev", entry);
        }
    }
}
