using System.Text;
using SoftwareFactory.Core;

internal sealed record JournalTail(IEnumerable<string> Rows, bool Partial)
{
    public static async Task<JournalTail> ReadAsync(FactoryStore store, string name, int maxBytes, CancellationToken ct,
        string fileName = "events.jsonl")
    {
        var path = FactoryStore.SafePath(store.Root, $"projects/{name}/.factory/history/{fileName}");
        FileStream file;
        try { file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (FileNotFoundException) { return new([], false); }
        catch (DirectoryNotFoundException) { return new([], false); }
        await using var input = file;
        var length = input.Length;
        var offset = Math.Max(0, length - maxBytes);
        input.Position = offset;
        var bytes = new byte[(int)(length - offset)];
        var size = await input.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        // Discard a possibly partial first row and a possibly in-progress final append.
        return new(Encoding.UTF8.GetString(bytes, 0, size).Split('\n').Skip(offset > 0 ? 1 : 0).SkipLast(1), offset > 0);
    }
}
