using System.Text;
using System.Text.Json;

namespace DeadlineNotes;

internal sealed partial class NoteStore
{
    private const int DraftLimit = 2 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private sealed record Snapshot(NotesState State, byte[] Bytes);

    /// <summary>Reads a saved draft, including the attachment IDs needed for recovery.</summary>
    internal string? ReadDraft()
    {
        try
        {
            using var input = File.OpenRead(_draftPath);
            if (input.Length > DraftLimit) throw new InvalidDataException("Сохранённый черновик слишком велик.");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            string json;
            try { json = StrictUtf8.GetString(bytes); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("Черновик повреждён.", error); }
            _ = DraftFiles(json);
            return json;
        }
        catch (FileNotFoundException) { return null; }
    }

    /// <summary>Atomically commits a draft or explicitly discards the saved draft.</summary>
    internal bool WriteDraft(string? json)
    {
        if (json is null)
        {
            File.Delete(_draftPath);
            return true;
        }
        if (StrictUtf8.GetByteCount(json) > DraftLimit) throw new InvalidDataException("Черновик слишком велик.");
        var known = State.Attachments.Select(file => file.Id).ToHashSet();
        if (DraftFiles(json).Any(id => !known.Contains(id)))
            throw new InvalidDataException("Вложение черновика отсутствует.");
        WriteAtomically(_draftPath, StrictUtf8.GetBytes(json));
        return true;
    }

    private static HashSet<Guid> DraftFiles(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 40 });
        if (document.RootElement.ValueKind != JsonValueKind.Object
            || !document.RootElement.TryGetProperty("files", out var files)
            || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 32)
            throw new InvalidDataException("Список вложений черновика повреждён.");
        var ids = new HashSet<Guid>();
        foreach (var item in files.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id)
                || id == Guid.Empty || !ids.Add(id))
                throw new InvalidDataException("Список вложений черновика повреждён.");
        return ids;
    }

    private static HashSet<Guid> ReferencedFiles(NotesState state) => state.Notes
        .Concat(state.Trash.Select(entry => entry.Note)).SelectMany(note => note.Files).ToHashSet();

    private static Snapshot? ReadSnapshot(string path, out bool damaged, Snapshot? validated = null)
    {
        damaged = false;
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > RecoveryLimit) throw new InvalidDataException();
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (validated is not null && validated.Bytes.AsSpan().SequenceEqual(bytes)) return validated;
            var state = JsonSerializer.Deserialize<NotesState>(bytes, Json) ?? throw new InvalidDataException();
            // Version 0.1 did not store groups or a recycle bin.
            state = state with { Groups = state.Groups ?? [], Trash = state.Trash ?? [] };
            ValidateState(state);
            return new Snapshot(state, bytes);
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception error) when (error is JsonException or InvalidDataException or EndOfStreamException)
        {
            damaged = true;
            return null;
        }
    }

    private static void ValidateState(NotesState state)
    {
        if (state.Notes is null || state.Attachments is null
            || !double.IsFinite(state.Split) || state.Split is < 1 or > 99
            || state.Groups.Any(group => group is null || group.Id == Guid.Empty || string.IsNullOrWhiteSpace(group.Name))
            || state.Groups.Select(group => group.Id).Distinct().Count() != state.Groups.Length
            || state.Trash.Length > 5 || state.Trash.Any(entry => entry is null || entry.Note is null))
            throw new InvalidDataException();
        var attachments = new HashSet<Guid>();
        foreach (var file in state.Attachments)
            if (file is null || file.Id == Guid.Empty || !attachments.Add(file.Id)
                || string.IsNullOrWhiteSpace(file.Name) || file.Size is < 0 or > FileLimit)
                throw new InvalidDataException();
        var notes = new HashSet<Guid>();
        foreach (var note in state.Notes.Concat(state.Trash.Select(entry => entry.Note)))
            if (note is null || note.Id == Guid.Empty || !notes.Add(note.Id) || string.IsNullOrWhiteSpace(note.Title)
                || note.Body is null || note.Files is null || note.Files.Any(id => !attachments.Contains(id))
                || note.Priority is not ("low" or "medium" or "high"))
                throw new InvalidDataException();
    }

    private bool HasBackupFiles(NotesState state)
    {
        var required = ReferencedFiles(state);
        foreach (var file in state.Attachments)
        {
            if (!required.Contains(file.Id)) continue;
            var blob = new FileInfo(PathFor(file.Id));
            if (!blob.Exists || blob.Length != file.Size) return false;
        }
        return true;
    }

    private void WriteBackup(byte[] bytes, NotesState state)
    {
        BackupIsCurrent = false;
        try
        {
            if (!HasBackupFiles(state)) return;
            WriteAtomically(_backupPath, bytes);
            _backupFiles = ReferencedFiles(state);
            _backupReferencesUnknown = false;
            BackupIsCurrent = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The primary commit already succeeded. Keep the last readable backup and its blobs.
        }
    }

    private static void WriteAtomically(string path, byte[] bytes, string? preserve = null)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        var created = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                output.Write(bytes);
                output.Flush(true);
            }
            if (preserve is not null) File.Replace(temporary, path, preserve);
            else File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (created) TryDelete(temporary);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
