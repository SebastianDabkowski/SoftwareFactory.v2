using SoftwareFactory.Core;

internal static class ProjectDisplayName
{
    public const int MaxLength = 100;

    public static bool IsValid(string value) =>
        value.Length is > 0 and <= MaxLength && !value.Any(char.IsControl);

    public static string Read(FactoryStore store, string project)
    {
        var path = PathFor(store, project);
        if (!File.Exists(path)) return project;
        try
        {
            var value = File.ReadAllText(path).Trim();
            return IsValid(value) ? value : project;
        }
        catch (FileNotFoundException) { return project; }
    }

    public static void Save(FactoryStore store, string project, string value) =>
        FactoryStore.AtomicWrite(PathFor(store, project), value);

    private static string PathFor(FactoryStore store, string project) =>
        FactoryStore.SafePath(store.ProjectPath(project), ".factory/display-name.txt");
}
