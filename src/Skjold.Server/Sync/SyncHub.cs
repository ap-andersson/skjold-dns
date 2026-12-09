using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Skjold.Server.Auth;
using Skjold.Server.Data;

namespace Skjold.Server.Sync;

/// <summary>What the primary knows about a member's syncing (in memory, since this instance started).</summary>
public sealed record MemberSeen(
    string? RemoteAddress, long? AppliedVersion, DateTimeOffset LastSeen, bool Connected, double? ClockOffsetMs);

public enum PropagationState
{
    /// <summary>Runs the new config.</summary>
    Applied = 0,
    /// <summary>Connected, but didn't confirm within the wait.</summary>
    Pending = 1,
    /// <summary>Not connected; it catches up when it comes back.</summary>
    Offline = 2,
}

public sealed record InstancePropagation(Guid InstanceId, string Name, PropagationState State, bool Self = false);

/// <summary>Which instances run a change, returned in the <see cref="SyncHub.PropagationHeader"/> header.</summary>
public sealed record PropagationResult(long Version, IReadOnlyList<InstancePropagation> Instances);

/// <summary>
/// On the primary: the members' live event streams. Every config change is pushed to all of them at once,
/// and members confirm what they applied, so a change can wait until the whole group runs it.
/// </summary>
public sealed class SyncHub
{
    public const string PropagationHeader = "X-Skjold-Propagation";
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan PropagationWait = TimeSpan.FromSeconds(2);

    private readonly ConfigStore _config;
    private readonly AuthStore _auth;
    private readonly MemberStore _members;
    private readonly TimeProvider _time;
    private readonly JsonSerializerOptions _json;
    private readonly ConcurrentDictionary<Guid, MemberSeen> _seen = new();
    private readonly ConcurrentDictionary<Guid, Connection> _connections = new();
    private readonly Lock _signalLock = new();
    private TaskCompletionSource _signal = NewSignal();
    private long _lastBroadcast;

    public SyncHub(ConfigStore config, AuthStore auth, MemberStore members, TimeProvider time,
        IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json)
    {
        _config = config;
        _auth = auth;
        _members = members;
        _time = time;
        _json = json.Value.SerializerOptions;
        _config.Changed += _ => Broadcast();
    }

    public ConfigSnapshot Snapshot() =>
        _config.Snapshot() with { Auth = _auth.Export(), Group = new GroupInfo(_config.Term, _members.Export()) };

    public string SnapshotJson(out string etag, out long version)
    {
        var snapshot = Snapshot();
        etag = snapshot.ETag;
        version = snapshot.Version;
        return JsonSerializer.Serialize(snapshot, _json);
    }

    public MemberSeen? Get(Guid id) => _seen.GetValueOrDefault(id);

    /// <summary>A member opened its event stream. Replaces an older stream of the same member.</summary>
    public Connection Connect(Guid id, string? remoteAddress, double? clockOffsetMs)
    {
        var connection = new Connection(id);
        if (_connections.TryGetValue(id, out var old))
            old.Close();
        _connections[id] = connection;
        Update(id, s => s with { RemoteAddress = remoteAddress ?? s.RemoteAddress, Connected = true, ClockOffsetMs = clockOffsetMs ?? s.ClockOffsetMs });
        return connection;
    }

    public void Disconnect(Connection connection)
    {
        if (_connections.TryRemove(new KeyValuePair<Guid, Connection>(connection.InstanceId, connection)))
            Update(connection.InstanceId, s => s with { Connected = false });
    }

    /// <summary>A member confirmed the version it runs (after a push, or a poll).</summary>
    public void Applied(Guid id, long version, string? remoteAddress = null, double? clockOffsetMs = null)
    {
        Update(id, s => s with
        {
            AppliedVersion = Math.Max(version, s.AppliedVersion ?? 0),
            RemoteAddress = remoteAddress ?? s.RemoteAddress,
            ClockOffsetMs = clockOffsetMs ?? s.ClockOffsetMs,
        });
        Signal();
    }

    /// <summary>A removed member: end its stream (it gets 401 on reconnect) and forget it.</summary>
    public void Forget(Guid id)
    {
        if (_connections.TryRemove(id, out var connection))
            connection.Close();
        _seen.TryRemove(id, out _);
        Signal();
    }

    /// <summary>Waits (up to <paramref name="timeout"/>) until every connected member runs <paramref name="version"/>.</summary>
    public async Task<PropagationResult> WaitForAsync(long version, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = _time.GetUtcNow() + timeout;
        while (true)
        {
            Task signal;
            lock (_signalLock)
                signal = _signal.Task;

            var result = Current(version);
            var remaining = deadline - _time.GetUtcNow();
            if (result.Instances.All(i => i.State != PropagationState.Pending) || remaining <= TimeSpan.Zero)
                return result;
            await Task.WhenAny(signal, Task.Delay(remaining, _time, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private PropagationResult Current(long version)
    {
        var instances = new List<InstancePropagation> { new(_config.InstanceId, _config.Local.Name, PropagationState.Applied, Self: true) };
        foreach (var member in _members.Members)
        {
            var seen = Get(member.InstanceId);
            var state = seen?.AppliedVersion >= version ? PropagationState.Applied
                : seen?.Connected == true ? PropagationState.Pending
                : PropagationState.Offline;
            instances.Add(new InstancePropagation(member.InstanceId, member.Name, state));
        }

        return new PropagationResult(version, instances);
    }

    private void Broadcast()
    {
        if (_config.Local.Role != InstanceRole.Primary || _connections.IsEmpty)
            return;
        var version = _config.Version;
        if (Interlocked.Exchange(ref _lastBroadcast, version) == version)
            return;
        var json = SnapshotJson(out var etag, out _);
        foreach (var connection in _connections.Values)
            connection.Push(new SyncEvent(etag, json));
    }

    private void Update(Guid id, Func<MemberSeen, MemberSeen> update) =>
        _seen.AddOrUpdate(id,
            _ => update(new MemberSeen(null, null, _time.GetUtcNow(), false, null)) with { LastSeen = _time.GetUtcNow() },
            (_, existing) => update(existing) with { LastSeen = _time.GetUtcNow() });

    /// <summary>Marks the member as seen now (heartbeats keep "last seen" fresh).</summary>
    public void Touch(Guid id) => Update(id, s => s);

    private void Signal()
    {
        TaskCompletionSource old;
        lock (_signalLock)
        {
            old = _signal;
            _signal = NewSignal();
        }

        old.TrySetResult();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public sealed record SyncEvent(string ETag, string SnapshotJson);

    /// <summary>One open stream. Only the newest config matters, so older unsent ones are dropped.</summary>
    public sealed class Connection(Guid instanceId)
    {
        private readonly Channel<SyncEvent> _events = Channel.CreateBounded<SyncEvent>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

        public Guid InstanceId { get; } = instanceId;
        public ChannelReader<SyncEvent> Events => _events.Reader;
        public void Push(SyncEvent e) => _events.Writer.TryWrite(e);
        public void Close() => _events.Writer.TryComplete();
    }
}
