using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SoftwareFactory.Core;

internal sealed record PanelAccount(string Username, bool IsAdmin, bool Enabled);
internal sealed record PanelAdminView(bool InviteAvailable, IReadOnlyList<PanelAccount> Accounts);
internal sealed record PanelBootstrap(string? AdminPassword, string? InviteCode);

internal sealed class PanelAccounts(string root)
{
    private const string DirectoryName = ".secrets";
    private const string StateFile = DirectoryName + "/panel-accounts.json";
    private const string LockFile = DirectoryName + "/panel-accounts.lock";
    private const string Admin = "admin";
    private static readonly PasswordHasher<string> Hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 }));
    private static readonly Lazy<string> DummyHash = new(() => Hasher.HashPassword("", RandomSecret(32)));
    private readonly object sessionGate = new();
    private readonly Dictionary<string, PanelSession> sessions = new(StringComparer.Ordinal);
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);
    private const string CookieName = "sf_panel_session";

    public PanelBootstrap? Initialize()
    {
        var directory = FactoryStore.SafePath(root, DirectoryName);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var guard = Lock();
        if (File.Exists(FactoryStore.SafePath(root, StateFile))) { Read(); return null; }
        var password = RandomSecret(32);
        var invite = RandomSecret(24);
        Write(new([new(Admin, Hasher.HashPassword(Admin, password), true, true, 1)], Digest(invite)));
        return new(password, invite);
    }

    public string ResetAdminPassword()
    {
        using var guard = Lock();
        var state = Read();
        var admin = state.Accounts.Single(a => a.IsAdmin);
        var password = RandomSecret(32);
        Replace(state, admin with { PasswordHash = Hasher.HashPassword(admin.Username, password), Revision = admin.Revision + 1 });
        Write(state);
        return password;
    }

    public PanelAdminView AdminView()
    {
        var state = Read();
        return new(state.InviteHash is not null, state.Accounts.Select(Public).ToArray());
    }

    public string RotateInvite()
    {
        using var guard = Lock();
        var state = Read();
        var code = RandomSecret(24);
        Write(state with { InviteHash = Digest(code) });
        return code;
    }

    public void RevokeInvite()
    {
        using var guard = Lock();
        Write(Read() with { InviteHash = null });
    }

    public bool SetAccountEnabled(string username, bool enabled)
    {
        using var guard = Lock();
        var state = Read();
        var account = state.Accounts.FirstOrDefault(a => a.Username == username && !a.IsAdmin);
        if (account is null) return false;
        if (account.Enabled != enabled)
        {
            Replace(state, account with { Enabled = enabled, Revision = account.Revision + 1 });
            Write(state);
        }
        return true;
    }

    public PanelIdentity? Login(string? username, string? password)
    {
        if (username is not { Length: >= 3 and <= 32 } || password is not { Length: >= 1 and <= 256 }) return null;
        var normalized = username.ToLowerInvariant();
        var account = Read().Accounts.FirstOrDefault(a => a.Username == normalized);
        var valid = Verify(normalized, account?.PasswordHash ?? DummyHash.Value, password);
        return valid && account is { Enabled: true } ? Identity(account) : null;
    }

    public PanelIdentity? Register(string username, string password, string? invite)
    {
        if (!ValidUsername(username) || !ValidPassword(password)) return null;
        var code = invite?.Trim().ToLowerInvariant();
        if (code is not { Length: 48 } || !code.All(Uri.IsHexDigit)) return null;
        using var guard = Lock();
        var state = Read();
        var normalized = username.ToLowerInvariant();
        if (state.InviteHash is not { } hash || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(hash), Hash(code))
            || state.Accounts.Count >= 500 || state.Accounts.Any(a => a.Username == normalized)) return null;
        var account = new StoredAccount(normalized, Hasher.HashPassword(normalized, password), false, true, 1);
        state.Accounts.Add(account);
        Write(state with { InviteHash = null }); // consume and create account in one atomic write
        return Identity(account);
    }

    public PanelIdentity? ChangePassword(PanelIdentity current, string? oldPassword, string newPassword)
    {
        if (oldPassword is not { Length: >= 1 and <= 256 } || !ValidPassword(newPassword) || oldPassword == newPassword) return null;
        using var guard = Lock();
        var state = Read();
        var account = state.Accounts.FirstOrDefault(a => a.Username == current.Account.Username && a.Enabled && a.Revision == current.Revision);
        if (account is null || !Verify(account.Username, account.PasswordHash, oldPassword)) return null;
        var updated = account with { PasswordHash = Hasher.HashPassword(account.Username, newPassword), Revision = account.Revision + 1 };
        Replace(state, updated);
        Write(state);
        return Identity(updated);
    }

    public PanelIdentity? Authenticate(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(CookieName, out var token) || token.Length != 64) return null;
        var key = Digest(token);
        PanelSession? session;
        lock (sessionGate)
        {
            if (!sessions.TryGetValue(key, out session)) return null;
            if (session.Expires <= DateTimeOffset.UtcNow) { sessions.Remove(key); return null; }
        }
        var account = Read().Accounts.FirstOrDefault(a => a.Username == session.Username && a.Revision == session.Revision && a.Enabled);
        if (account is not null) return Identity(account);
        lock (sessionGate) sessions.Remove(key);
        return null;
    }

    public void StartSession(HttpContext context, PanelIdentity account)
    {
        EndSession(context, clearCookie: false);
        var token = RandomSecret(32);
        lock (sessionGate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in sessions.Where(p => p.Value.Expires <= now).ToArray()) sessions.Remove(pair.Key);
            if (sessions.Count >= 2048) sessions.Remove(sessions.MinBy(p => p.Value.Expires).Key);
            sessions[Digest(token)] = new(account.Account.Username, account.Revision, now + Lifetime);
        }
        var options = Cookie(context);
        options.MaxAge = Lifetime;
        context.Response.Cookies.Append(CookieName, token, options);
    }

    public void EndSession(HttpContext context, bool clearCookie = true)
    {
        if (context.Request.Cookies.TryGetValue(CookieName, out var token) && token.Length == 64)
            lock (sessionGate) sessions.Remove(Digest(token));
        if (clearCookie) context.Response.Cookies.Delete(CookieName, Cookie(context));
    }

    public static bool ValidUsername(string? username) => username is { Length: >= 3 and <= 32 }
        && char.IsAsciiLetterOrDigit(username[0]) && username.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    public static bool ValidPassword(string? password) => password is { Length: >= 14 and <= 256 } && !string.IsNullOrWhiteSpace(password);

    private StoredState Read()
    {
        var path = FactoryStore.SafePath(root, StateFile);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is <= 0 or > 512 * 1024) throw new InvalidDataException("Invalid account store.");
        return JsonSerializer.Deserialize<StoredState>(input, Json.Options) is { Accounts.Count: > 0 } state
            && state.Accounts.Count(a => a.IsAdmin && a.Enabled && a.Username == Admin) == 1
            ? state : throw new InvalidDataException("Invalid account store.");
    }

    private void Write(StoredState state)
    {
        var path = FactoryStore.SafePath(root, StateFile);
        var tmp = FactoryStore.SafePath(root, $"{DirectoryName}/accounts-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(tmp, PrivateFile(FileMode.CreateNew)))
            {
                JsonSerializer.Serialize(output, state, Json.Options);
                output.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    private FileStream Lock()
    {
        var path = FactoryStore.SafePath(root, LockFile);
        for (var attempt = 0; ; attempt++)
        {
            try { return new FileStream(path, PrivateFile(FileMode.OpenOrCreate)); }
            catch (IOException) when (attempt < 40) { Thread.Sleep(50); }
        }
    }

    private static FileStreamOptions PrivateFile(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return options;
    }
    private static CookieOptions Cookie(HttpContext ctx) => new()
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = ctx.Request.IsHttps, Path = "/api", IsEssential = true
    };
    private static void Replace(StoredState state, StoredAccount account) => state.Accounts[state.Accounts.FindIndex(a => a.Username == account.Username)] = account;
    private static PanelAccount Public(StoredAccount a) => new(a.Username, a.IsAdmin, a.Enabled);
    private static PanelIdentity Identity(StoredAccount a) => new(Public(a), a.Revision);
    private static bool Verify(string username, string hash, string password) => Hasher.VerifyHashedPassword(username, hash, password) != PasswordVerificationResult.Failed;
    private static string RandomSecret(int size) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(size));
    private static byte[] Hash(string input) => SHA256.HashData(Encoding.UTF8.GetBytes(input));
    private static string Digest(string input) => Convert.ToHexStringLower(Hash(input));
    private sealed record PanelSession(string Username, long Revision, DateTimeOffset Expires);
    private sealed record StoredAccount(string Username, string PasswordHash, bool IsAdmin, bool Enabled, long Revision);
    private sealed record StoredState(List<StoredAccount> Accounts, string? InviteHash);
}

internal sealed record PanelIdentity(PanelAccount Account, long Revision);
