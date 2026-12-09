using System.Net;
using Skjold.Dns.Local;
using Skjold.Server.Data;

namespace Skjold.Server.Services;

/// <summary>Keeps the DNS core's local records in step with the stored ones. Rebuilding is cheap, so it's immediate.</summary>
public sealed class LocalRecordService
{
    private readonly ConfigStore _config;
    private readonly LocalRecordEngine _engine;

    public LocalRecordService(ConfigStore config, LocalRecordEngine engine)
    {
        _config = config;
        _engine = engine;
        _config.Changed += change =>
        {
            if ((change & ConfigChange.LocalRecords) != 0)
                Rebuild();
        };
    }

    public void Rebuild() => _engine.Swap(new LocalRecordSet(
        _config.LocalRecords
            .Where(r => r.Enabled && IPAddress.TryParse(r.Address, out _))
            .Select(r => new LocalRecord(r.Id, r.Name, IPAddress.Parse(r.Address)))));
}
