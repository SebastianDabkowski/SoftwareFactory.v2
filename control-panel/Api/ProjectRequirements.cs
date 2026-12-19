using System.Text;
using System.Text.RegularExpressions;
using SoftwareFactory.Core;

internal static class ProjectRequirements
{
    public sealed record Area(string Key, string? Analysis, string? Goal);

    private static readonly string[] Keys =
        ["vision", "problem", "goals", "users", "scope", "processes", "functional", "rules", "nonFunctional", "acceptance"];

    public static Area[] Build(ProjectState state)
    {
        var analysis = ReadSections(state.Business.Research?.Context, includeIntro: false);
        var goal = ReadSections(state.Goal, includeIntro: true);
        var areas = Keys.Select(key =>
        {
            var paragraphs = analysis[key];
            var owner = goal[key].Except(paragraphs, StringComparer.OrdinalIgnoreCase);
            return new Area(key, Join(paragraphs), Join(owner));
        }).ToList();
        if (!string.IsNullOrWhiteSpace(state.Design.Description))
            areas.Add(new Area("designSystem", state.Design.Description, null));
        return [.. areas];
    }

    private static string? Join(IEnumerable<string> paragraphs) =>
        string.Join("\n\n", paragraphs.Distinct(StringComparer.OrdinalIgnoreCase)) is { Length: > 0 } text ? text : null;

    private static Dictionary<string, List<string>> ReadSections(string? markdown, bool includeIntro)
    {
        var sections = Keys.ToDictionary(key => key, _ => new List<string>());
        if (string.IsNullOrWhiteSpace(markdown)) return sections;
        var paragraph = new StringBuilder();
        string? active = null, intro = null, qualifier = null;
        bool combinedProblem = false;
        int depth = 0, excludedDepth = 0;
        string? fence = null;

        void Flush()
        {
            if (active is not null && paragraph.Length > 0)
            {
                var text = qualifier + paragraph.ToString().Trim();
                sections[active].Add(text);
                if (combinedProblem) sections["problem"].Add(text);
                qualifier = null;
            }
            paragraph.Clear();
        }

        var visible = Regex.Replace(markdown, @"<!--.*?(?:-->|\z)", "", RegexOptions.Singleline);
        foreach (var raw in visible.Replace("\r\r\n", "\n").ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("```") || line.StartsWith("~~~"))
            {
                if (fence is null) fence = line[..3];
                else if (line.StartsWith(fence, StringComparison.Ordinal)) fence = null;
                continue;
            }
            if (fence is not null) continue;
            if (line.Length == 0) { Flush(); continue; }

            var hashes = line.Length - line.TrimStart('#').Length;
            var atx = hashes is >= 1 and <= 6 && hashes < line.Length && char.IsWhiteSpace(line[hashes]);
            var level = atx ? hashes : 2;
            var heading = atx ? line[hashes..].Trim().TrimEnd('#').Trim() : line;
            var colon = heading.IndexOf(':');
            var label = (colon >= 0 ? heading[..colon] : heading).Trim(' ', '*', '_', '?', '.', ':');
            var bold = line.StartsWith("**") && line.EndsWith("**");
            var title = label.Length > 120 ? "" : Normalize(label);
            var key = KeyFor(title);
            if (atx || bold || (key is not null && (colon >= 0 || char.IsDigit(line[0]))) || line.EndsWith(':'))
            {
                if (excludedDepth > 0 && level > excludedDepth) continue;
                excludedDepth = 0;
                if (Regex.IsMatch(title, @"^(porown|publiczne porown|zrodla|ryzyka|ograniczenia analizy|badania rynku|compar|sources|risks|market research|research limitations|analysis limitations)"))
                {
                    Flush();
                    excludedDepth = level;
                    active = null;
                    includeIntro = false;
                    continue;
                }
                // Preserve genuine subheadings, e.g. individual sets of business rules.
                if (key is not null || active is null || ((atx || line.EndsWith(":**", StringComparison.Ordinal)) && level <= depth))
                {
                    Flush();
                    var goalTitle = includeIntro && level == 1 && (title is "cel projektu" or "project goal" || key is null);
                    includeIntro = goalTitle;
                    active = goalTitle ? null : key;
                    depth = level;
                    qualifier = null;
                    combinedProblem = title == "uzytkownicy, problem i wartosc";
                    if (active is not null)
                    {
                        if (combinedProblem || title.StartsWith("poza ") || title is "out of scope" || title.Contains("potwierdzenia")
                            || title.Contains("zatwierdzenia") || title.Contains("zalozenia") || title.StartsWith("proponowan")
                            || title.StartsWith("suggested "))
                            qualifier = $"**{label}**\n";
                        if (colon >= 0) paragraph.Append(heading[(colon + 1)..].TrimStart(' ', '*', '_'));
                    }
                    continue;
                }
            }

            if (includeIntro && intro is null)
            {
                var end = line.Length > 600 ? line.LastIndexOfAny(['.', '!', '?'], 599) : -1;
                intro = line.Length <= 600 ? line : end > 0 ? line[..(end + 1)] : line[..599].TrimEnd() + "…";
            }
            if (active is null) continue;
            if (paragraph.Length > 0) paragraph.Append('\n');
            paragraph.Append(raw.TrimEnd());
        }
        Flush();
        if (sections["vision"].Count == 0 && intro is not null) sections["vision"].Add(intro);
        return sections;
    }

    private static string Normalize(string caption)
    {
        var title = caption.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
        return Regex.Replace(Regex.Replace(title, @"\p{Mn}", ""), @"^\d{1,2}[.)\-:]?\s+", "").Replace('-', ' ');
    }

    // Match headings, never words in a paragraph or the section number alone. Older BA documents
    // used the same numbers for different topics, including research and competitor comparisons.
    private static string? KeyFor(string title) => title switch
    {
        "wizja projektu" or "wizja produktu" or "wizja" or "cel projektu" or "propozycja wartosci"
            or "project vision" or "vision" or "project goal" => "vision",
        "problem biznesowy" or "problem" or "potrzeba" or "potrzeba biznesowa" or "business problem"
            or "problem statement" or "problem and value proposition" => "problem",
        "cele biznesowe" or "cel biznesowy" or "miara sukcesu mvp" or "miary sukcesu" or "oczekiwany rezultat"
            or "proponowany kontrakt kpi" or "kontrakt wskaznikow do zatwierdzenia" or "proponowany cel pilotazu"
            or "business objectives" or "business goals" or "success metrics" => "goals",
        _ when title.StartsWith("suggested success metrics") => "goals",
        "uzytkownicy i role" or "uzytkownicy" or "role" or "dla kogo" or "dla kogo i po co" or "cel i uzytkownicy"
            or "cel i uzytkownik" or "uzytkownicy i wartosc" or "uzytkownicy i propozycja wartosci" or "odbiorcy, potrzeby i wartosc"
            or "uzytkownicy, problem i wartosc" or "odbiorcy i wartosc" or "uzytkownik i wartosc"
            or "users and roles" or "users & roles" or "target users" or "users" => "users",
        "zakres projektu" or "zakres" or "priorytety mvp" or "cel i granice produktu" or "poza zakresem" or "poza mvp"
            or "zakres i kolejnosc wdrozenia" or "priorytety wydania" or "project scope" or "scope" or "mvp scope" or "out of scope" => "scope",
        _ when title.StartsWith("zakres mvp") || title.StartsWith("priorytety malego mvp") || title.StartsWith("mvp priorities") => "scope",
        "procesy biznesowe" or "procesy" or "rekomendowany przebieg uzytkowania" or "sciezki uzytkownika"
            or "business processes" or "user journeys" or "user needs and jobs to be done" or "workflows" => "processes",
        "wymagania funkcjonalne" or "wymagania" or "funkcjonalnosci" or "funkcjonalnosci mvp" or "glowne funkcjonalnosci" or "funkcje"
            or "zakres funkcjonalny" or "co ma robic aplikacja" or "najwazniejsze funkcje mvp" or "functional requirements" or "features" => "functional",
        "reguly biznesowe" or "zasady biznesowe" or "reguly do potwierdzenia przed implementacja"
            or "definicje dashboardu do potwierdzenia" or "proponowane reguly biznesowe do przyjecia" or "business rules" => "rules",
        "wymagania niefunkcjonalne" or "wymagania techniczne" or "wymagania jakosciowe" or "technologia" or "technologie"
            or "wymagania ux/ui" or "interfejs uzytkownika" or "non functional requirements" or "nonfunctional requirements" => "nonFunctional",
        "kryteria akceptacji" or "kryteria odbioru" or "ograniczenia i kryteria akceptacji" or "mierzalne kryteria akceptacji"
            or "mierzalne kryteria odbioru" or "mierzalne kryteria odbioru i sukcesu" or "mierzalna akceptacja"
            or "mierzalny odbior" or "mierzalny odbior i pilotaz" or "acceptance criteria" => "acceptance",
        _ when title.StartsWith("measurable acceptance criteria") => "acceptance",
        _ => null
    };
}
