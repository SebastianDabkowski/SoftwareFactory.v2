using System.IO.Compression;
using System.Text;

using var scope = new TemporaryDirectory();
var destination = Path.Combine(scope.Path, "unpacked");
var scenarios = 0;
void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static MemoryStream Zip(params string[] files)
{
    var stream = new MemoryStream();
    using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
    {
        foreach (var file in files)
        {
            var entry = zip.CreateEntry(file, CompressionLevel.NoCompression);
            if (file.EndsWith('/')) continue;
            using var output = entry.Open();
            output.Write("sample source"u8);
        }
    }
    stream.Position = 0;
    return stream;
}

async Task Reject(Stream archive)
{
    using (archive)
    {
        try
        {
            await ProjectCodeImport.ExtractAsync(archive, destination, default);
            throw new Exception("Invalid archive was accepted");
        }
        catch (InvalidDataException ex)
        {
            Require(ex.Message.StartsWith("Import ZIP: ", StringComparison.Ordinal), "Error leaks internal details");
        }
    }
    Require(!Directory.EnumerateFileSystemEntries(scope.Path).Any(), "Failed import left partial files");
    scenarios++;
}

using (var zip = Zip("sample-main/", "sample-main/src/Żółć.cs", "sample-main/docs/readme.md",
    "sample-main/.env.example", "sample-main/.env", "sample-main/.env.local", "sample-main/keys/dev.pem",
    "sample-main/.git/config", "sample-main/AGENTS.md", "sample-main/src/bin/Debug/code.dll",
    "sample-main/node_modules/lib/index.js", "sample-main/.factory/state.json", "sample-main/.pi/settings.json",
    "sample-main/goal.md", "sample-main/docs/GOAL.md", "sample-main/docs/tasks/custom.md",
    "sample-main/docs/business/context.md", "sample-main/docs/feedback.md", "sample-main/docs/summary-sprint1.md",
    "sample-main/docs/feedback/1.json", "sample-main/docs/architecture.md", "__MACOSX/._test"))
{
    var result = await ProjectCodeImport.ExtractAsync(new NonSeekable(zip.ToArray()), destination, default);
    Require(result is { FileCount: 3, SkippedCount: 18, Wrapper: "sample-main", ExpandedBytes: 39 }, result.ToString());
    Require(File.ReadAllText(Path.Combine(destination, "src/Żółć.cs")) == "sample source", "Source changed");
    Require(File.Exists(Path.Combine(destination, "docs/readme.md")), "Documentation missing");
    Require(File.Exists(Path.Combine(destination, ".env.example")), "Example missing");
    Require(Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length == 3, "Unexpected metadata");
    try
    {
        await ProjectCodeImport.ExtractAsync(zip, destination, default);
        throw new Exception("Existing destination reused");
    }
    catch (IOException) { }
    Require(File.Exists(Path.Combine(destination, "src/Żółć.cs")), "Existing files removed");
    Directory.Delete(destination, true);
    scenarios++;
}

using (var zip = Zip("src/main.ts"))
{
    var result = await ProjectCodeImport.ExtractAsync(zip, destination, default);
    Require(result.Wrapper == null && File.Exists(Path.Combine(destination, "src/main.ts")), "Stripped src");
    Directory.Delete(destination, true);
    scenarios++;
}

foreach (var path in new[] { "../escape", "/abs", "C:/file", "dir/../src/a", "a\\b", "a//b",
    "a/./b", "C:stream", "dir/CON.txt", "a/NUL", "a/LPT1.foo", "a/COM¹.foo", "a/dir./file",
    ".factory /state", "dir/secret\0file", "dir/name\nfile", "docs", new string('x', 256) })
    await Reject(Zip("ok.txt", path));
await Reject(Zip("a/b", "a"));
await Reject(Zip("a", "a/b"));
await Reject(Zip("lib/a", "lib/a"));
await Reject(Zip("src/ReadMe.md", "src/README.md"));
await Reject(Zip("Src/a", "src/b"));
await Reject(Zip("src/Cafe\u0301", "src/Café"));
await Reject(Zip("node_modules/foo", ".env", "goal.md"));
await Reject(Zip());
await Reject(new MemoryStream("not a zip"u8.ToArray()));

foreach (int attr in new[] { unchecked((int)0xA1FF0000), (int)FileAttributes.ReparsePoint, 0x10000000 })
{
    var stream = Zip("src/good.txt", "src/no-link");
    using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
        zip.GetEntry("src/no-link")!.ExternalAttributes = attr;
    stream.Position = 0;
    await Reject(stream);
}

using (var zip = Zip("src/good.txt", "src/bad.txt"))
{
    var bytes = zip.ToArray();
    bytes[bytes.AsSpan().LastIndexOf("sample source"u8)] ^= 1;
    await Reject(new MemoryStream(bytes));
}

foreach (var count in new[] { 1, 7 })
{
    var stream = new MemoryStream();
    using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
    {
        var buffer = new byte[1024 * 1024];
        for (int i = 0; i < count; i++)
        {
            using var output = zip.CreateEntry($"src/large{i}").Open();
            for (var j = 0; j < (count == 1 ? 33 : 30); j++) output.Write(buffer);
        }
    }
    stream.Position = 0;
    await Reject(stream);
}
await Reject(Zip(Enumerable.Range(0, 10_001).Select(i => $"file{i}").ToArray()));
await Reject(new NonSeekable(new byte[ProjectCodeImport.MaxArchiveBytes + 1]));
using (var zip = Zip("src/main.ts"))
{
    try
    {
        await ProjectCodeImport.ExtractAsync(zip, destination, new CancellationToken(canceled: true));
        throw new Exception("Import ignored cancellation");
    }
    catch (OperationCanceledException) { }
    Require(!Directory.EnumerateFileSystemEntries(scope.Path).Any(), "Cancellation left files");
    scenarios++;
}
Console.WriteLine($"Passed {scenarios} ZIP import checks.");

sealed class TemporaryDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("sf-import-check-").FullName;
    public void Dispose() => Directory.Delete(Path, true);
}

sealed class NonSeekable(byte[] bytes) : MemoryStream(bytes)
{
    public override bool CanSeek => false;
    public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
}
