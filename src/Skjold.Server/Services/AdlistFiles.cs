namespace Skjold.Server.Services;

/// <summary>Where downloaded adlists are cached: {DataDir}/lists/{id}.txt.</summary>
public sealed class AdlistFiles
{
    private readonly string _directory;

    public AdlistFiles(string dataDir)
    {
        _directory = Path.Combine(dataDir, "lists");
        Directory.CreateDirectory(_directory);
    }

    public string PathFor(long adlistId) => Path.Combine(_directory, $"{adlistId}.txt");

    public void Delete(long adlistId)
    {
        var path = PathFor(adlistId);
        if (File.Exists(path))
            File.Delete(path);
    }
}
