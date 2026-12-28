using System.Text;

namespace SoftwareFactory.Core;

/// <summary>The user owns feedback.md. Host acknowledges an exact prefix only after a durable plan update.</summary>
public sealed class FeedbackInbox(FactoryStore store)
{
    public const string Template = "# Feedback do kolejnych sprintow\n\nDopisuj nowe uwagi na koncu pliku, pod ostatnim znacznikiem ____. Jedna uwaga na linie.\nNie zmieniaj wczesniej przetworzonego tekstu. Znacznik oznacza analize, nie zakonczenie implementacji.\n\n";
    public string PathFor(string project) => FactoryStore.SafePath(store.ProjectPath(project), "docs/feedback.md");

    public void EnsureFile(string project)
    {
        var path = PathFor(project);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (File.Exists(path)) return;
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            file.Write(Encoding.UTF8.GetBytes(Template));
        }
        catch (IOException) when (File.Exists(path)) { } // concurrent creation never overwrites user content
    }

    private const int FileLimit = 512000;
    private const int NoteBudget = 32000;
    private const int NoteLimit = 100;

    private string ReadFile(string project)
    {
        EnsureFile(project);
        using var file = Open(PathFor(project), FileAccess.Read);
        return ReadText(file);
    }

    private static FileStream Open(string path, FileAccess access)
    {
        for (var attempt = 0; ; attempt++)
            try { return new FileStream(path, FileMode.Open, access, access == FileAccess.Read ? FileShare.Read : FileShare.None); }
            catch (IOException) when (attempt < 5 && File.Exists(path)) { Thread.Sleep(20); }
    }

    private static string ReadText(FileStream file)
    {
        if (file.Length > FileLimit) throw new InvalidDataException("feedback.md exceeds 512 KB; archive acknowledged notes explicitly.");
        using var reader = new StreamReader(file, Encoding.UTF8, true, leaveOpen: true);
        return Normalize(reader.ReadToEnd());
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    // Older sprint processes understand only tasks and bugs. Keep new needs private until
    // a compatible planner can consume them. The feedback.md lease serializes both files.
    private string NeedsPath(string project) => FactoryStore.SafePath(store.ProjectPath(project), ".factory/pending-needs.json");

    private List<PanelSubmission> PendingNeeds(string project)
    {
        var path = NeedsPath(project);
        if (!File.Exists(path)) return [];
        var items = Json.Parse<List<PanelSubmission>>(File.ReadAllText(path));
        if (items.Count > NoteLimit || items.Any(n => n is not { Kind: "need", ImageMimeType: null, ReplyTo: null,
            ReplyContext: null, Description.Length: > 0 and <= 3000 } || !Guid.TryParseExact(n.Id, "N", out _)))
            throw new InvalidDataException("Invalid pending project needs.");
        return items;
    }

    private string CaptureSource(ProjectState state)
    {
        var project = state.Name;
        if (!File.Exists(NeedsPath(project))) return ReadFile(project);
        using var file = Open(PathFor(project), FileAccess.ReadWrite);
        var text = ReadText(file);
        if (!text.StartsWith(AcknowledgedPrefix(state, text), StringComparison.Ordinal))
            throw new IOException("Zmieniono przeanalizowaną część docs/feedback.md. Zachowano oczekujące potrzeby.");
        // A crash after flush but before deleting the private queue must not duplicate notes.
        var seen = text.Split('\n').Select(PanelFeedback.Parse).OfType<PanelSubmission>().Select(n => n.Id).ToHashSet();
        var tail = string.Concat(PendingNeeds(project).Where(n => seen.Add(n.Id)).Select(n => "\n" + PanelFeedback.Format(n) + "\n"));
        if (tail.Length > 0)
        {
            var bytes = Encoding.UTF8.GetBytes(tail);
            if (file.Length + bytes.Length + 1024 > FileLimit) throw new IOException("Skrzynka feedbacku jest pełna.");
            file.Seek(0, SeekOrigin.End);
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
        File.Delete(NeedsPath(project));
        return text + tail;
    }

    public PanelSubmission Submit(string project, string? kind, string? title, string? description, string? mimeType, byte[]? image,
        string? replyTo = null, string? replyContext = null)
    {
        var item = PanelFeedback.Create(kind, title, description, mimeType, image);
        if (replyTo is not null)
        {
            if (item.Kind == "need") throw new ArgumentException("Potrzebę dodaj jako osobne zgłoszenie.");
            FactoryStore.ValidateId(replyTo);
            if (replyContext is { Length: > 6000 }) throw new ArgumentException("Kontekst komentarza jest zbyt długi.");
            item = item with { ReplyTo = replyTo, ReplyContext = replyContext };
        }
        using var guard = store.HoldProjectPath(project);
        var state = store.Load(project);
        EnsureFile(project);
        using var file = Open(PathFor(project), FileAccess.ReadWrite);
        var text = ReadText(file);
        var tail = "\n" + PanelFeedback.Format(item) + "\n";
        var bytes = Encoding.UTF8.GetBytes(tail);
        var prefix = AcknowledgedPrefix(state, text);
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
            throw new IOException("Zmieniono przeczytaną część docs/feedback.md. Przywróć ją przed dodaniem zgłoszenia.");
        var staged = PendingNeeds(project);
        if (item.Kind == "need")
        {
            // Check under the same exclusive file lease as the append. A retry of a pending
            // request gets its original ID, but the owner may ask again after analysis.
            var pending = text[prefix.Length..].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(PanelFeedback.Parse).Concat(staged).FirstOrDefault(n => n is { Kind: "need" } && n.Description == item.Description);
            if (pending is not null) return pending;
        }
        var reserved = string.Concat(staged.Select(n => "\n" + PanelFeedback.Format(n) + "\n"));
        var unread = (text[prefix.Length..] + reserved + tail).Trim();
        const int markerAllowance = 1024;
        if (file.Length + Encoding.UTF8.GetByteCount(reserved) + bytes.Length + markerAllowance > FileLimit || unread.Length > NoteBudget
            || unread.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length > NoteLimit)
            throw new IOException("Skrzynka feedbacku jest pełna. Przetwórz oczekujące zgłoszenia lub sprawdź limit pliku docs/feedback.md.");
        if (item.Kind == "need")
        {
            staged.Add(item);
            FactoryStore.AtomicWrite(NeedsPath(project), Json.Serialize(staged));
            return item;
        }
        if (image is not null)
        {
            var imagePath = PanelFeedback.ImagePath(store, project, item.Id, item.ImageMimeType!);
            Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
            using var attachment = new FileStream(imagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            attachment.Write(image);
            attachment.Flush(flushToDisk: true);
        }
        file.Seek(0, SeekOrigin.End);
        file.Write(bytes);
        file.Flush(flushToDisk: true);
        return item;
    }

    public IReadOnlyList<PanelSubmission> Submissions(ProjectState state)
    {
        var saved = state.Feedback.Receipts.SelectMany(r => r.Notes).Select(n => n.Submission).OfType<PanelSubmission>();
        var file = PathFor(state.Name);
        // A concurrent deletion must not be undone by a project detail read.
        using var input = File.Exists(file) ? Open(file, FileAccess.Read) : null;
        var current = input is not null ? ReadText(input).Split('\n').Select(PanelFeedback.Parse).OfType<PanelSubmission>() : [];
        return saved.Concat(current).Concat(PendingNeeds(state.Name)).DistinctBy(n => n.Id).OrderByDescending(n => n.CreatedAt).ToArray();
    }

    private static string AcknowledgedPrefix(ProjectState state, string text) => state.Feedback.ConsumedPrefix.Length == 0
        && text.StartsWith(Template, StringComparison.Ordinal) ? Template : state.Feedback.ConsumedPrefix;

    public FeedbackReceipt? Capture(ProjectState state)
    {
        Recover(state);
        var text = CaptureSource(state);
        var prefix = AcknowledgedPrefix(state, text);
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
            throw new IOException("feedback.md changed above the acknowledged marker. Restore the acknowledged prefix from .factory/state.json, and append corrections below the last marker; no notes were discarded.");
        var unread = text[prefix.Length..].Trim();
        if (unread.Length == 0) return null;
        if (unread.Length > NoteBudget) throw new InvalidDataException("New feedback exceeds 32000 characters; submit smaller batches.");
        var number = state.Feedback.Receipts.Count + 1;
        var receipt = new FeedbackReceipt { Id = $"feedback-{number:D4}", PendingSource = text };
        receipt.Notes = unread.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select((line, index) =>
            {
                var submission = PanelFeedback.Parse(line);
                return new FeedbackNote($"note-{index + 1:D3}", submission is null ? line : PanelFeedback.Text(submission)) { Submission = submission };
            }).ToList();
        if (receipt.Notes.Count > NoteLimit) throw new InvalidDataException("At most 100 feedback lines per analysis.");
        receipt.Marker = $"\n\n____\n<!-- factory-feedback:{receipt.Id} -->\nPrzeczytano i przeanalizowano {receipt.ReadAt:O}. Analiza: [{receipt.Id}](feedback/{receipt.Id}.md).\nTo nie oznacza wykonania wszystkich uwag. Dopisuj nowe uwagi ponizej.\n\n";
        return receipt;
    }

    public bool HasUnread(ProjectState state)
    {
        if (File.Exists(NeedsPath(state.Name))) return true;
        var text = ReadFile(state.Name);
        var prefix = AcknowledgedPrefix(state, text);
        return !text.StartsWith(prefix, StringComparison.Ordinal) || !string.IsNullOrWhiteSpace(text[prefix.Length..]);
    }

    public void AssertUnchangedPrefix(ProjectState state, FeedbackReceipt receipt)
    {
        if (!ReadFile(state.Name).StartsWith(receipt.PendingSource!, StringComparison.Ordinal))
            throw new IOException("Feedback was edited during Architect analysis. No plan/acknowledgement was committed; start again to analyze the current notes.");
    }

    public void Recover(ProjectState state)
    {
        foreach (var receipt in state.Feedback.Receipts.Where(r => !r.MarkerWritten))
        {
            var source = receipt.PendingSource ?? throw new InvalidDataException("Missing pending feedback source.");
            var path = PathFor(state.Name);
            // Brief exclusive writer lock. Never hold it across a model invocation. Preserve any
            // append that happened during analysis, placing the marker BEFORE the unread suffix.
            using (var file = Open(path, FileAccess.ReadWrite))
            {
                var current = ReadText(file);
                if (!current.StartsWith(source + receipt.Marker, StringComparison.Ordinal))
                {
                    if (!current.StartsWith(source, StringComparison.Ordinal))
                        throw new IOException($"Cannot acknowledge {receipt.Id}: reviewed text was edited or acknowledgement was interrupted. No further write was made. Backups: .factory/feedback/{receipt.Id}.source.md and .before-ack.md.");
                    var backup = FactoryStore.SafePath(store.ProjectPath(state.Name), $".factory/feedback/{receipt.Id}.before-ack.md");
                    if (File.Exists(backup))
                    {
                        var before = Normalize(File.ReadAllText(backup));
                        var possiblePartialMarker = before == source && current[source.Length..].TrimStart().StartsWith("____", StringComparison.Ordinal);
                        if (!current.StartsWith(before, StringComparison.Ordinal) || possiblePartialMarker)
                            throw new IOException($"Possibly interrupted feedback acknowledgement for {receipt.Id}. Inspect/restore .factory/feedback/{receipt.Id}.before-ack.md; the current file was left untouched.");
                    }
                    FactoryStore.AtomicWrite(backup, current);
                    var updated = source + receipt.Marker + current[source.Length..];
                    file.Position = 0;
                    file.Write(Encoding.UTF8.GetBytes(updated));
                    file.SetLength(file.Position);
                    file.Flush(flushToDisk: true);
                }
            }
            receipt.MarkerWritten = true;
            state.Feedback.ConsumedPrefix = source + receipt.Marker;
            receipt.PendingSource = null;
            store.Save(state);
        }
    }
}
