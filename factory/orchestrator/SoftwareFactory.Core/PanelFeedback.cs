using System.Text.Json;

namespace SoftwareFactory.Core;

public sealed record PanelSubmission(string Id, string Kind, string Title, string Description, DateTimeOffset CreatedAt, string? ImageMimeType)
{
    public string? ReplyTo { get; init; }
    public string? ReplyContext { get; init; }
}
public sealed record FeedbackImageReference(string SubmissionId, string Path, string MimeType);

/// <summary>Panel entries are ordinary feedback notes. Image bytes live only in private project data.</summary>
public static class PanelFeedback
{
    public const int MaxImageBytes = 2 * 1024 * 1024;
    private const string Prefix = "- [Panel] ";

    public static PanelSubmission Create(string? kind, string? title, string? description, string? mimeType, byte[]? image)
    {
        title = title?.Trim();
        description = description?.Trim();
        if (kind == "need")
        {
            if (string.IsNullOrWhiteSpace(description) || description.Length > 3000 || mimeType is not null || image is not null)
                throw new ArgumentException("Opisz potrzebę w maksymalnie 3000 znakach, bez załączników.");
            return new(Guid.NewGuid().ToString("N"), kind, "Potrzeba projektowa", description.ReplaceLineEndings("\n"), DateTimeOffset.UtcNow, null);
        }
        if (kind is not ("task" or "bug") || string.IsNullOrWhiteSpace(title) || title.Length > 140 || title.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(description) || description.Length > 3000)
            throw new ArgumentException("Wybierz typ, podaj tytuł do 140 znaków i opis do 3000 znaków.");
        if (image is not null && !ValidImage(mimeType, image) || image is null && mimeType is not null)
            throw new ArgumentException("Dołącz obraz PNG lub JPEG o rozmiarze do 2 MiB.");
        return new(Guid.NewGuid().ToString("N"), kind, title, description, DateTimeOffset.UtcNow, mimeType);
    }

    internal static string Format(PanelSubmission submission) => Prefix + JsonSerializer.Serialize(submission, Json.OptionsWithoutIndent);

    internal static PanelSubmission? Parse(string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var item = JsonSerializer.Deserialize<PanelSubmission>(line[Prefix.Length..], Json.Options);
            if (item is not { Title.Length: > 0 and <= 140, Description.Length: > 0 and <= 3000 }
                || !Guid.TryParseExact(item.Id, "N", out _)) return null;
            return item switch
            {
                { Kind: "task" or "bug", ImageMimeType: null or "image/png" or "image/jpeg" } => item,
                { Kind: "need", ImageMimeType: null, ReplyTo: null, ReplyContext: null } when !string.IsNullOrWhiteSpace(item.Description) => item,
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }

    internal static string Text(PanelSubmission item)
    {
        if (item.Kind == "need") return $"Potrzeba projektowa [zgłoszenie {item.Id}]\n{item.Description}";
        return (item.ReplyTo is null
            ? $"{(item.Kind == "bug" ? "Błąd" : "Nowe zadanie")} [zgłoszenie {item.Id}]: {item.Title}\n{item.Description}"
            : $"Komentarz właściciela do {item.ReplyTo}: {item.Title}\nKontekst: {item.ReplyContext}\nOdpowiedź: {item.Description}")
            + (item.ImageMimeType is null ? "" : "\nZgłoszenie zawiera zrzut ekranu.");
    }

    internal static string ImagePath(FactoryStore store, string project, string id, string mimeType)
    {
        if (!Guid.TryParseExact(id, "N", out var guid) || mimeType is not ("image/png" or "image/jpeg"))
            throw new ArgumentException("Invalid screenshot reference.");
        return FactoryStore.SafePath(store.ProjectPath(project), $".factory/feedback-images/{guid:N}.{(mimeType == "image/png" ? "png" : "jpg")}");
    }

    internal static List<FeedbackNote> LinkedNotes(ProjectState state, string taskId) => state.Feedback.Receipts
        .SelectMany(r => r.Decisions.Where(d => d.Outcome == FeedbackOutcome.Accepted && d.TaskIds.Contains(taskId))
            .Select(d => r.Notes.Single(n => n.Id == d.NoteId))).ToList();

    internal static IReadOnlyList<FeedbackImageReference> ImagesFor(FactoryStore store, string project, IEnumerable<FeedbackNote> notes) => notes
        .Select(n => n.Submission).OfType<PanelSubmission>().Where(n => n.ImageMimeType is not null).DistinctBy(n => n.Id)
        .Select(n => new FeedbackImageReference(n.Id, ImagePath(store, project, n.Id, n.ImageMimeType!), n.ImageMimeType!)).ToArray();

    internal static async Task<byte[]> ReadImageAsync(FeedbackImageReference image, CancellationToken ct)
    {
        using var stream = File.OpenRead(image.Path);
        if (stream.Length is <= 0 or > MaxImageBytes) throw new InvalidDataException("Feedback screenshot exceeds the size limit.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes, ct);
        if (!ValidImage(image.MimeType, bytes)) throw new InvalidDataException("Invalid feedback screenshot content.");
        return bytes;
    }

    private static bool ValidImage(string? mimeType, ReadOnlySpan<byte> image) => image.Length <= MaxImageBytes && (mimeType switch
    {
        "image/png" => image.Length >= 24 && image.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && image[12..16].SequenceEqual("IHDR"u8),
        "image/jpeg" => image.Length >= 8 && image.StartsWith(new byte[] { 255, 216, 255 }) && image.EndsWith(new byte[] { 255, 217 }),
        _ => false
    });
}
