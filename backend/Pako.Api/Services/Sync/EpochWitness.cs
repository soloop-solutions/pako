using System.Text.Json;

namespace Pako.Api.Services.Sync;

public class EpochWitness
{
    public const string FileName = "sync-epoch.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Content(Guid EpochId, long HighSeq);

    public EpochWitness(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new InvalidOperationException("A paired home needs Desktop:DataDirectory for the epoch witness.");
        }
        Path = System.IO.Path.Combine(dataDirectory, FileName);
    }

    public string Path { get; }

    public virtual (Guid EpochId, long HighSeq)? Read()
    {
        try
        {
            if (!File.Exists(Path)) return null;
            var content = JsonSerializer.Deserialize<Content>(File.ReadAllText(Path), Json);
            return content is null || content.EpochId == Guid.Empty ? null : (content.EpochId, content.HighSeq);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public virtual void Write(Guid epochId, long highSeq)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
        var temp = Path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, new Content(epochId, highSeq), Json);
            stream.Flush(true);
        }
        File.Move(temp, Path, true);
    }
}
