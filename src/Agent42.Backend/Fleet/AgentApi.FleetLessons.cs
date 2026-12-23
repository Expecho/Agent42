using System.Globalization;
using Agent42.Agents;
using Microsoft.AspNetCore.Mvc;
using Orleans.Runtime;

namespace Agent42.Backend;

/// <summary>The Lessons dialog's settings: the nightly toggle and the model the dream runs on (null: the default).</summary>
public sealed record FleetLessonSettingsRequest(bool Enabled, string? Model);

/// <summary>"Dream now": an optional model.</summary>
public sealed record FleetDreamRequest(string? Model);

/// <summary>
/// The fleet's lessons (ADR 0124): what the nightly dream learned, where it was applied, and the controls. Every route is behind
/// Easy Auth and scoped to <c>GetUserId()</c>, never excluded (rule 4), so another user's lesson id is a 404 and their lessons are
/// never listed. The service is resolved optionally (the <c>/api/speech</c> pattern): a host without the fleet answers 503.
/// </summary>
public static partial class AgentApi
{
    private static void MapFleetLessonEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/fleet/lessons", GetFleetLessonsAsync);
        app.MapPut("/api/fleet/lessons/settings", PutFleetLessonSettingsAsync);
        app.MapPost("/api/fleet/lessons/dream", DreamFleetLessonsAsync);
        app.MapPost("/api/fleet/lessons/seen", MarkFleetLessonsSeenAsync);
        app.MapPost("/api/fleet/lessons/{id}/disable", (string id, IServiceProvider services, HttpContext http, CancellationToken ct)
            => EditFleetLessonAsync(services, http, (s, user) => s.DisableAsync(user, id, ct)));
        app.MapPost("/api/fleet/lessons/{id}/enable", (string id, IServiceProvider services, HttpContext http, CancellationToken ct)
            => EditFleetLessonAsync(services, http, (s, user) => s.EnableAsync(user, id, ct)));
        app.MapDelete("/api/fleet/lessons/{id}", (string id, IServiceProvider services, HttpContext http, CancellationToken ct)
            => EditFleetLessonAsync(services, http, (s, user) => s.DeleteAsync(user, id, ct)));
        app.MapPost("/api/fleet/lessons/proposals/{id}/approve", ApproveFleetPromptProposalAsync);
        app.MapPost("/api/fleet/lessons/proposals/{id}/dismiss", DismissFleetPromptProposalAsync);
        app.MapPost("/api/fleet/lessons/skill-proposals/{id}/approve", ApproveFleetSkillProposalAsync);
        app.MapPost("/api/fleet/lessons/skill-proposals/{id}/dismiss", DismissFleetSkillProposalAsync);
    }

    // The skill proposals (ADR 0146), in the order of the prompt proposals. A pending one carries whether it still applies: an edit
    // to the skill's current SKILL.md, a creation to a free name. With no installer (null snapshots) nothing applies.
    private static IEnumerable<object> FleetSkillProposalViews(FleetLessonsDocument document, IReadOnlyList<FleetSkillSnapshot>? installed)
    {
        var shipped = FleetSkillProposals.ShippedNames();
        return document.SkillProposals
            .OrderBy(p => p.Status == FleetPromptProposalStatus.Pending ? 0 : 1)
            .ThenByDescending(p => p.DecidedAt ?? p.CreatedAt)
            .Select(p => new
            {
                p.Id,
                name = p.SkillName,
                p.Kind,
                p.Find,
                p.Replacement,
                p.Description,
                p.Rationale,
                p.Evidence,
                p.Status,
                p.CreatedAt,
                p.DecidedAt,
                applies = p.Status == FleetPromptProposalStatus.Pending && installed is not null && SkillProposalApplies(p, installed, shipped),
            });
    }

    private static bool SkillProposalApplies(FleetSkillProposal p, IReadOnlyList<FleetSkillSnapshot> installed, IReadOnlySet<string> shipped)
    {
        var current = installed.FirstOrDefault(s => string.Equals(s.Name, p.SkillName, StringComparison.OrdinalIgnoreCase));
        return p.Kind == FleetSkillProposalKind.Create
            ? current is null && !shipped.Contains(p.SkillName) && installed.Count < SkillToolLimits.MaxInstalledSkillsPerUser
            : current is not null && !shipped.Contains(current.Name) && FleetSkillProposals.Apply(current.Markdown, p).Ok;
    }

    private static async Task<IResult> ApproveFleetSkillProposalAsync(string id, IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        var decision = await lessons.ApproveSkillProposalAsync(http.GetUserId(), id, ct);
        return decision.Outcome == FleetProposalOutcome.Done ? Results.Json(new { name = decision.SkillName }) : FleetProposalProblem(decision);
    }

    private static async Task<IResult> DismissFleetSkillProposalAsync(string id, IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        var decision = await lessons.DismissSkillProposalAsync(http.GetUserId(), id, ct);
        return decision.Outcome == FleetProposalOutcome.Done ? Results.Json(new { }) : FleetProposalProblem(decision);
    }

    // The prompt proposals (ADR 0143): pending first, newest first, then the decided ones. A pending one carries whether its edit
    // still applies to the user's current prompt, so the page can grey out a stale one.
    private static IEnumerable<object> FleetPromptProposalViews(FleetLessonsDocument document, FleetPromptSet prompts)
        => document.PromptProposals
            .OrderBy(p => p.Status == FleetPromptProposalStatus.Pending ? 0 : 1)
            .ThenByDescending(p => p.DecidedAt ?? p.CreatedAt)
            .Select(p => new
            {
                p.Id,
                key = p.PromptKey,
                title = FleetPrompts.Find(p.PromptKey)?.Title ?? p.PromptKey,
                p.Kind,
                p.Find,
                p.Replacement,
                p.Rationale,
                p.Evidence,
                p.Status,
                p.CreatedAt,
                p.DecidedAt,
                applies = p.Status == FleetPromptProposalStatus.Pending && FleetPrompts.Find(p.PromptKey) is not null
                    && FleetPromptProposals.Apply(prompts.Get(p.PromptKey), p).Ok,
            });

    private static async Task<IResult> ApproveFleetPromptProposalAsync(string id, IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        var userId = http.GetUserId();
        var decision = await lessons.ApproveProposalAsync(userId, id, ct);
        if (decision.Outcome != FleetProposalOutcome.Done)
        {
            return FleetProposalProblem(decision);
        }

        // The shape of PUT /api/fleet/prompts/{key}, so the prompt editor can take it as it is.
        var prompts = await lessons.PromptsAsync(userId, ct);
        return Results.Json(new { key = decision.PromptKey, text = prompts.Get(decision.PromptKey!), edited = prompts.IsEdited(decision.PromptKey!) });
    }

    private static async Task<IResult> DismissFleetPromptProposalAsync(string id, IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        var decision = await lessons.DismissProposalAsync(http.GetUserId(), id, ct);
        return decision.Outcome == FleetProposalOutcome.Done ? Results.Json(new { }) : FleetProposalProblem(decision);
    }

    private static IResult FleetProposalProblem(FleetProposalDecision decision)
        => Results.Json(new { error = decision.Error },
            statusCode: decision.Outcome == FleetProposalOutcome.NotFound ? StatusCodes.Status404NotFound : StatusCodes.Status409Conflict);

    private static IResult FleetLessonNotFound() => Results.Json(new { error = "No such lesson." }, statusCode: StatusCodes.Status404NotFound);

    // Best effort: the reminder is a heal, never a reason to fail the page or the save. A transient reminder-table failure is logged
    // and the next GET or PUT tries again. (RegisterOrUpdateReminder on an existing name also moves its next tick to about a minute out.)
    private static async Task TryFleetDreamScheduleAsync(IServiceProvider services, IFleetDreamGrain grain, bool schedule)
    {
        try
        {
            await (schedule ? grain.ScheduleAsync() : grain.UnscheduleAsync());
        }
        catch (Exception ex)
        {
            services.GetService<ILoggerFactory>()?.CreateLogger("FleetLessons").LogWarning(ex, "The fleet dream reminder could not be updated");
        }
    }

    private static async Task<IResult> GetFleetLessonsAsync(IServiceProvider services, IGrainFactory grains, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        var userId = http.GetUserId();
        var document = await lessons.GetAsync(userId, ct);
        // The user's own thresholds and window (ADR 0135): what the next dream really uses.
        var effective = await lessons.EffectiveOptionsAsync(userId, ct);
        if (document.Settings.Enabled && lessons.Options.DreamEnabled)
        {
            // Idempotent: heals a reminder table that was reset.
            await TryFleetDreamScheduleAsync(services, grains.GetGrain<IFleetDreamGrain>(userId), schedule: true);
        }

        return Results.Json(new
        {
            lessons = document.Lessons.OrderByDescending(l => l.LastSupportedAt),
            settings = document.Settings,
            runs = document.Runs,
            proposals = FleetPromptProposalViews(document, await lessons.PromptsAsync(userId, ct)),
            skillProposals = FleetSkillProposalViews(document,
                document.SkillProposals.Any(p => p.Status == FleetPromptProposalStatus.Pending) ? await lessons.SkillSnapshotsAsync(userId, ct) : null),
            newCount = FleetLessonService.NewCount(document),
            running = await lessons.IsRunningAsync(userId),
            dreamEnabled = lessons.Options.DreamEnabled,
            minNewTasks = Math.Max(1, effective.DreamMinNewTasks),
            minTasks = Math.Max(1, effective.DreamMinTasks),
            ttlDays = Math.Max(1, effective.LessonTtlDays),
            schedule = FleetDreamSchedule(effective),
        });
    }

    // The window as the operator configured it (UTC), and the same time in Amsterdam when the zone is known, so the page can
    // say "about 02:00 Amsterdam time". There is no per-user timezone in the codebase.
    private static object FleetDreamSchedule(FleetOptions options)
    {
        var at = TimeOnly.TryParseExact(options.DreamAtUtc, "HH:mm", null, DateTimeStyles.None, out var parsed) ? parsed : new TimeOnly(1, 0);
        string? local = null;
        try
        {
            var utc = DateTime.UtcNow.Date.Add(at.ToTimeSpan());
            local = TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam")).ToString("HH:mm", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // No tz database on this host: the page falls back to UTC.
        }

        return new { atUtc = at.ToString("HH:mm", CultureInfo.InvariantCulture), windowHours = Math.Max(1, options.DreamWindowHours), amsterdam = local };
    }

    private static async Task<IResult> PutFleetLessonSettingsAsync(
        FleetLessonSettingsRequest request, IServiceProvider services, IGrainFactory grains, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        // `auto` is a chat-picker value (ADR 0137): the dream runs on a real model.
        if (AutoModelId.IsAuto(request.Model))
        {
            return FleetBadRequest(AutoModelRefusal.Message);
        }

        var userId = http.GetUserId();
        var (settings, error) = await lessons.SetSettingsAsync(userId, request.Enabled, request.Model, ct);
        if (settings is null)
        {
            return FleetBadRequest(error ?? "Pick one of your models that supports tools.");
        }

        var grain = grains.GetGrain<IFleetDreamGrain>(userId);
        if (settings.Enabled && lessons.Options.DreamEnabled)
        {
            await TryFleetDreamScheduleAsync(services, grain, schedule: true);
        }
        else
        {
            await TryFleetDreamScheduleAsync(services, grain, schedule: false);
        }

        return Results.Json(settings);
    }

    private static async Task<IResult> DreamFleetLessonsAsync(
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] FleetDreamRequest? request, IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        if (AutoModelId.IsAuto(request?.Model))
        {
            return FleetBadRequest(AutoModelRefusal.Message);
        }

        var telemetry = RequestContext.Get(UserTelemetryContext.RequestContextKey) as UserTelemetryContext;
        var result = await lessons.RunManualAsync(http.GetUserId(), request?.Model, telemetry, ct);
        return result.Kind switch
        {
            FleetDreamResultKind.Ran => Results.Json(result.Run),
            FleetDreamResultKind.Busy => Results.Json(new { error = result.Error }, statusCode: StatusCodes.Status409Conflict),
            FleetDreamResultKind.BadModel => FleetBadRequest(result.Error ?? "Pick one of your models that supports tools."),
            _ => Results.Json(new { error = result.Error }, statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }

    private static async Task<IResult> MarkFleetLessonsSeenAsync(IServiceProvider services, HttpContext http, CancellationToken ct)
    {
        if (services.GetService<FleetLessonService>() is not { } lessons)
        {
            return FleetUnavailable();
        }

        await lessons.MarkSeenAsync(http.GetUserId(), ct);
        return Results.Json(new { });
    }

    private static async Task<IResult> EditFleetLessonAsync(IServiceProvider services, HttpContext http, Func<FleetLessonService, string, Task<bool>> edit)
        => services.GetService<FleetLessonService>() is not { } lessons ? FleetUnavailable()
            : await edit(lessons, http.GetUserId()) ? Results.Json(new { }) : FleetLessonNotFound();
}
