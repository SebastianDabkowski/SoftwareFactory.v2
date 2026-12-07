using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SoftwareFactory.Core;

// Runtime storage only. The project lifecycle lock is held while provisioning and using this volume.
internal sealed record RuntimePostgresStorage(string Volume, int MajorVersion, string Owner, string Password)
{
    private const string Label = "com.softwarefactory.postgres-owner";
    private const string Prefix = "sf-pg-data-";
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode PrivateDirectory = PrivateFile | UnixFileMode.UserExecute;

    internal string Mount => $"type=volume,source={Volume},target={(MajorVersion >= 18 ? "/var/lib/postgresql" : "/var/lib/postgresql/data")}";
    public override string ToString() => $"{Volume} (PostgreSQL {MajorVersion})";

    public static async Task<RuntimePostgresStorage> GetAsync(FactoryStore store, string project, LocalPostgres spec, ICommandRunner commands, CancellationToken ct, FactoryEnvironment environment = FactoryEnvironment.Dev)
    {
        var root = store.ProjectPath(project);
        var directory = FactoryStore.SafePath(store.Root, ".secrets/postgres");
        if (environment is not (FactoryEnvironment.Dev or FactoryEnvironment.Stage)) throw new ArgumentOutOfRangeException(nameof(environment));
        var suffix = environment == FactoryEnvironment.Stage ? ".stage" : "";
        var path = FactoryStore.SafePath(store.Root, $".secrets/postgres/{project}{suffix}.bin");
        var entropy = Encoding.UTF8.GetBytes("SoftwareFactory.v2/Postgres/" + project.ToUpperInvariant() + (environment == FactoryEnvironment.Stage ? "/STAGE" : ""));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else
        {
            Directory.CreateDirectory(directory, PrivateDirectory);
            CheckPrivate(directory, PrivateDirectory);
        }

        var storage = Read(path, entropy);
        if (storage is not null)
        {
            if (storage.MajorVersion != spec.MajorVersion)
                throw new InvalidDataException($"Project data is PostgreSQL {storage.MajorVersion}, but the plan declares {spec.MajorVersion}. Back up and migrate explicitly; no new database was created.");
            await RequireOwnedVolumeAsync(storage);
            return storage;
        }

        var identity = (OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root) + (environment == FactoryEnvironment.Stage ? "/stage" : "");
        var volume = Prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..32].ToLowerInvariant();
        var previous = await InspectAsync(volume);
        if (previous.ExitCode == 0)
            throw new IOException($"PostgreSQL volume {volume} already exists, but its private factory metadata is missing. Restore the metadata from backup before launching; the volume will not be changed.");
        if (!IsMissing(previous)) throw new IOException("Cannot inspect the project's PostgreSQL volume. Check the Docker connection and permissions.");

        storage = new(volume, spec.MajorVersion, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        ct.ThrowIfCancellationRequested();
        // Finish the short provision step and persist its credentials before honoring cancellation again.
        var create = await commands.RunAsync(new("docker", ["volume", "create", "--label", Label + "=" + storage.Owner, volume], TimeoutSeconds: 15), root, CancellationToken.None);
        if (create.ExitCode != 0 || create.Output.Trim() != volume) throw new IOException("Cannot create the project's durable PostgreSQL volume.");
        await RequireOwnedVolumeAsync(storage, CancellationToken.None);
        Write(path, storage, entropy);
        ct.ThrowIfCancellationRequested();
        return storage;

        Task<CommandResult> InspectAsync(string name, CancellationToken? cancellation = null) => commands.RunAsync(new("docker",
            ["volume", "inspect", "--format", "{{index .Labels \"" + Label + "\"}}", name], TimeoutSeconds: 15), root, cancellation ?? ct);
        async Task RequireOwnedVolumeAsync(RuntimePostgresStorage saved, CancellationToken? cancellation = null)
        {
            var inspect = await InspectAsync(saved.Volume, cancellation);
            if (IsMissing(inspect)) throw new IOException($"Persistent PostgreSQL volume {saved.Volume} is missing. Restore it or check your Docker context; the factory will not silently replace it.");
            if (inspect.ExitCode != 0 || inspect.Output.Trim() != saved.Owner)
                throw new IOException($"Cannot verify ownership of persistent PostgreSQL volume {saved.Volume}. It will not be used or reset.");
        }
    }

    private static bool IsMissing(CommandResult result) => result.ExitCode != 0 && result.Output.Contains("no such volume", StringComparison.OrdinalIgnoreCase);

    private static RuntimePostgresStorage? Read(string path, byte[] entropy)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!OperatingSystem.IsWindows()) CheckPrivate(path, PrivateFile);
            if (file.Length is <= 0 or > 16 * 1024) throw new InvalidDataException();
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            var clear = OperatingSystem.IsWindows() ? ProtectedData.Unprotect(bytes, entropy, DataProtectionScope.CurrentUser) : bytes;
            try
            {
                var result = JsonSerializer.Deserialize<RuntimePostgresStorage>(clear);
                if (result is null || result.MajorVersion is < 15 or > 18 || result.Volume is not { Length: 43 }
                    || !result.Volume.StartsWith(Prefix, StringComparison.Ordinal) || !Hex(result.Volume[Prefix.Length..], 32)
                    || !Hex(result.Owner, 32) || !Hex(result.Password, 48)) throw new InvalidDataException();
                return result;
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception e) when (e is InvalidDataException or JsonException or CryptographicException)
        { throw new InvalidDataException("Cannot read the existing PostgreSQL storage metadata. Restore the original private metadata; the database was not reset."); }
    }

    private static bool Hex(string? value, int length) => value is not null && value.Length == length && value.All(char.IsAsciiHexDigit);

    private static void Write(string path, RuntimePostgresStorage storage, byte[] entropy)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var clear = JsonSerializer.SerializeToUtf8Bytes(storage);
        try
        {
            var bytes = OperatingSystem.IsWindows() ? ProtectedData.Protect(clear, entropy, DataProtectionScope.CurrentUser) : clear;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFile;
            using (var file = new FileStream(tmp, options)) { file.Write(bytes); file.Flush(flushToDisk: true); }
            File.Move(tmp, path, overwrite: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            File.Delete(tmp);
        }
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static void CheckPrivate(string path, UnixFileMode allowed)
    {
        if ((File.GetUnixFileMode(path) & ~allowed) != 0) throw new UnauthorizedAccessException("PostgreSQL metadata must be restricted to the factory operator account.");
    }
}
