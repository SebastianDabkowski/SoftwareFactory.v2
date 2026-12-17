using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SoftwareFactory.Core;

public sealed record AgentSkill(string Name, string Description, string Instructions, string[] Roles, bool Enabled)
{
    internal string Markdown => $"---\nname: {Name}\ndescription: {JsonSerializer.Serialize(Description)}\n---\n\n{Instructions.Trim()}\n";
    // The catalog points at immutable documents so a running Pi can still read its original version.
    public string Version => AgentSkills.Digest(Markdown);
    internal string FilePath(string root) => FactoryStore.SafePath(root, $".agent-skills/versions/{Version}/{Name}/SKILL.md");

    public void Validate()
    {
        if (Name is not { Length: > 0 and <= 64 } || !Regex.IsMatch(Name, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.NonBacktracking))
            throw new ArgumentException("Użyj małych liter a–z, cyfr i pojedynczych łączników. Limit nazwy to 64 znaki.");
        FactoryStore.ValidateId(Name);
        if (string.IsNullOrWhiteSpace(Description) || Description.Length > 1024 || Description.Any(char.IsControl))
            throw new ArgumentException("Podaj opis w jednym wierszu, do 1024 znaków.");
        if (string.IsNullOrWhiteSpace(Instructions) || Instructions.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
            || Encoding.UTF8.GetByteCount(Markdown) > 32768)
            throw new ArgumentException("Wpisz instrukcje. Plik SKILL.md może mieć maksymalnie 32 KiB.");
        if (Roles is null || Roles.Distinct().Count() != Roles.Length ||
            Roles.Any(id => !Enum.GetNames<AgentRole>().Any(role => role.ToLowerInvariant() == id)))
            throw new ArgumentException("Wybierz prawidłowe role bez powtórzeń.");
    }
}

public sealed record AgentSkills(string Revision, List<AgentSkill> Items)
{
    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string CatalogPath(string root) => FactoryStore.SafePath(root, ".agent-skills/catalog.json");

    public static AgentSkills Read(string root)
    {
        var path = CatalogPath(root);
        var json = File.Exists(path) ? File.ReadAllText(path) : "[]";
        return new(Digest(json), Json.Parse<List<AgentSkill>>(json));
    }

    public static AgentSkills? Save(string root, string revision, string action, string name, AgentSkill? skill)
    {
        var path = CatalogPath(root);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var gate = File.Open(FactoryStore.SafePath(root, ".agent-skills/write.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Read(root);
        if (current.Revision != revision) return null;
        var items = current.Items;
        var index = items.FindIndex(s => s.Name == name);
        if (action == "create" && index >= 0) throw new ArgumentException("Skill o tej nazwie już istnieje.");
        if (action != "create" && index < 0) throw new ArgumentException("Nie znaleziono skilla.");
        if (action == "remove") items.RemoveAt(index);
        else
        {
            if (action is not ("create" or "update") || skill is null || name != skill.Name)
                throw new ArgumentException("Nieprawidłowy zapis skilla.");
            skill.Validate();
            if (index >= 0) items[index] = skill;
            else items.Add(skill);
            if (items.Count > 128) throw new ArgumentException("Biblioteka może zawierać do 128 skilli.");
            var document = skill.FilePath(root);
            if (!File.Exists(document) || File.ReadAllText(document) != skill.Markdown)
                FactoryStore.AtomicWrite(document, skill.Markdown);
        }
        items.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        var json = Json.Serialize(items);
        FactoryStore.AtomicWrite(path, json);
        return new(Digest(json), items);
    }

    internal static IReadOnlyList<string> AddArguments(string root, AgentRole role, List<string> args)
    {
        var selected = new List<string>();
        var id = role.ToString().ToLowerInvariant();
        foreach (var item in Read(root).Items)
        {
            if (item is not { Enabled: true, Roles: not null } || !item.Roles.Contains(id)) continue;
            item.Validate();
            var path = item.FilePath(root);
            if (!File.Exists(path) || File.ReadAllText(path) != item.Markdown)
                throw new InvalidDataException($"Missing or altered skill: {item.Name}. Save the skill again.");
            args.AddRange(["--skill", path]);
            selected.Add(item.Name);
        }
        return selected;
    }
}
