using Skjold.Server.Data;
using Skjold.Server.Services;
using Skjold.Server.Sync;

namespace Skjold.Server.Api;

/// <param name="Items">Entries, newest first. Ask for the next page with before = the last one's start (unix ms).</param>
/// <param name="Ongoing">Problems going on right now, whenever they started.</param>
/// <param name="Sources">The instances asked, and why one didn't answer.</param>
public sealed record EventsResponse(IReadOnlyList<EventItem> Items, IReadOnlyList<EventItem> Ongoing, IReadOnlyList<OverviewSource> Sources);

public static class EventEndpoints
{
    public const int DefaultLimit = 100;
    public const int MaxLimit = 500;

    public static void MapEventEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/events", async (
                string? instance, EventLevel? level, long? before, int? limit,
                EventLog events, MemberStore members, GroupFetch fetch, ConfigStore config, CancellationToken ct) =>
            {
                var minimum = level ?? EventLevel.Info;
                var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

                async Task<EventsResponse> Local() => new(
                    await events.ListAsync(minimum, before, take, ct), await events.OngoingAsync(minimum, ct),
                    [new OverviewSource(config.InstanceId, config.Local.Name, true, null)]);

                async Task<EventsResponse> Remote(Sync.Member member)
                {
                    var query = $"instance=self&level={minimum}&limit={take}{(before is { } b ? $"&before={b}" : "")}";
                    var (answer, error) = await fetch.GetAsync<EventsResponse>(member, $"api/events?{query}", "a shared log", ct);
                    return answer is not null
                        ? answer with { Sources = [new OverviewSource(member.InstanceId, member.Name, true, null)] }
                        : new EventsResponse([], [], [new OverviewSource(member.InstanceId, member.Name, false, error)]);
                }

                if (instance is null or "self" || (Guid.TryParse(instance, out var self) && self == config.InstanceId))
                    return Results.Ok(await Local());
                if (Guid.TryParse(instance, out var id) && members.Members.FirstOrDefault(m => m.InstanceId == id) is { } one)
                    return Results.Ok(await Remote(one));
                if (instance != "all")
                    return ApiExtensions.ValidationError("instance", "Use self, all, or the id of an instance in the group");

                // Everyone at once; the newest entries of all of them together.
                var parts = await Task.WhenAll(members.Members.Select(Remote).Prepend(Local()));
                return Results.Ok(new EventsResponse(
                    parts.SelectMany(p => p.Items).OrderByDescending(e => e.StartedAt).Take(take).ToList(),
                    parts.SelectMany(p => p.Ongoing).OrderByDescending(e => e.StartedAt).ToList(),
                    parts.SelectMany(p => p.Sources).ToList()));
            })
            .Produces<EventsResponse>().ProducesValidationProblem().WithTags("Event log")
            .WithSummary("What happened: starts, changes, and problems with when they began and ended. For this instance (default), " +
                         "another one by id, or all of them together. level leaves out lower levels.");
    }
}
