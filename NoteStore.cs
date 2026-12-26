using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeadlineNotes;

internal sealed record Note(Guid Id, string Title, string Body, string Priority,
    DateTimeOffset Created, DateTimeOffset? Deadline, DateTimeOffset? Reminder, DateTimeOffset? Acknowledged, Guid[] Files,
    int ReminderAmount, string ReminderUnit, Guid? GroupId = null);
internal sealed record Attachment(Guid Id, string Name, long Size, string? ImageType);
internal sealed record NoteGroup(Guid Id, string Name, bool Collapsed, bool Pinned = false);
internal sealed record DeletedNote(Note Note, DateTimeOffset DeletedAt);
internal sealed record NotesState(Note[] Notes, Attachment[] Attachments, double Split, NoteGroup[] Groups, DeletedNote[] Trash);
internal sealed record NoteInput(Guid? Id, string Title, string Body, string Priority,
    DateTimeOffset? Deadline, DateTimeOffset? Reminder, Guid[] Files, int ReminderAmount, string ReminderUnit,
    Guid? GroupId = null);
internal sealed record GroupInput(Guid? Id, string Name);
internal sealed record GroupCollapse(Guid Id, bool Collapsed);
internal sealed record GroupPin(Guid Id, bool Pinned);
internal sealed record NoteBatch(Guid[] Ids, string Action, Guid? GroupId, string? Priority);

internal sealed class NoteStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 40 };
    internal const int TransferLimit = 12 * 1024 * 1024;
    internal const long FileLimit = 64L * 1024 * 1024;
    private const int StateLimit = 32 * 1024 * 1024;
    private static readonly Regex UnsafeNameCharacters = new(@"[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]", RegexOptions.Compiled);
    private readonly string _statePath;
    private readonly string _fileDirectory;
    internal NotesState State { get; private set; }

    internal NoteStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _statePath = Path.Combine(directory, "notes.json");
        _fileDirectory = Path.Combine(directory, "files");
        Directory.CreateDirectory(_fileDirectory);
        if (File.Exists(_statePath))
        {
            if (new FileInfo(_statePath).Length > StateLimit) throw new InvalidDataException();
            using var input = File.OpenRead(_statePath);
            var stored = JsonSerializer.Deserialize<NotesState>(input, Json) ?? throw new InvalidDataException();
            if (stored.Notes is null || stored.Attachments is null) throw new InvalidDataException();
            // Older versions did not store groups or a recycle bin.
            State = stored with { Groups = stored.Groups ?? [], Trash = (stored.Trash ?? []).Take(5).ToArray() };
        }
        else State = new([], [], 36, [], []);
    }

    /// <summary>Persists a validated note and preserves its original publication time.</summary>
    internal Note Save(NoteInput input, DateTimeOffset now)
    {
        if (input.Title is null || input.Body is null || input.Files is null ||
            input.Title.Trim().Length is < 1 or > 120 || input.Body.Length > 250_000 ||
            input.Priority is not ("low" or "medium" or "high") || input.Files.Length > 32 ||
            input.Files.Distinct().Count() != input.Files.Length ||
            input.ReminderAmount is < 1 or > 365 || input.ReminderUnit is not ("days" or "hours") ||
            input.Reminder is { } reminder && (input.Deadline is null || reminder >= input.Deadline))
            throw new InvalidDataException("Проверьте заголовок, сроки и вложения.");
        var known = State.Attachments.Select(file => file.Id).ToHashSet();
        if (input.Files.Any(id => !known.Contains(id))) throw new InvalidDataException("Вложение отсутствует.");
        if (input.GroupId is { } groupId && !State.Groups.Any(group => group.Id == groupId))
            throw new InvalidDataException("Группа больше не существует.");
        var previous = State.Notes.SingleOrDefault(note => note.Id == input.Id);
        if (input.Id is not null && previous is null) throw new InvalidDataException("Заметка отсутствует.");
        if (previous is null && State.Notes.Length >= 4_000) throw new InvalidDataException("Достигнут предел числа заметок.");
        var sameReminder = previous?.Reminder == input.Reminder && previous?.Deadline == input.Deadline;
        var result = new Note(previous?.Id ?? Guid.NewGuid(), input.Title.Trim(), input.Body, input.Priority,
            previous?.Created ?? now, input.Deadline?.ToUniversalTime(), input.Reminder?.ToUniversalTime(),
            sameReminder ? previous?.Acknowledged : null, input.Files, input.ReminderAmount, input.ReminderUnit, input.GroupId);
        var notes = previous is null ? [result, .. State.Notes] : State.Notes.Select(note => note.Id == result.Id ? result : note).ToArray();
        Commit(State with { Notes = notes });
        return result;
    }

    internal DeletedNote[] DeleteNote(Guid id)
    {
        if (State.Notes.All(note => note.Id != id)) throw new InvalidDataException("Заметка отсутствует.");
        MoveToTrash([id]);
        return State.Trash;
    }

    private void MoveToTrash(Guid[] ids)
    {
        var index = State.Notes.ToDictionary(note => note.Id);
        var removed = ids.ToHashSet();
        var now = DateTimeOffset.UtcNow;
        var trash = ids.Reverse().Select(id => new DeletedNote(index[id], now)).Concat(State.Trash).Take(5).ToArray();
        Commit(State with { Notes = State.Notes.Where(note => !removed.Contains(note.Id)).ToArray(), Trash = trash });
    }

    internal Note RestoreNote(Guid id)
    {
        var entry = State.Trash.SingleOrDefault(item => item.Note.Id == id)
            ?? throw new InvalidDataException("Заметки больше нет в корзине.");
        if (State.Notes.Length >= 4_000) throw new InvalidDataException("Достигнут предел числа заметок.");
        var note = entry.Note;
        if (note.GroupId is { } groupId && State.Groups.All(group => group.Id != groupId)) note = note with { GroupId = null };
        Commit(State with { Notes = [note, .. State.Notes], Trash = State.Trash.Where(item => item.Note.Id != id).ToArray() });
        return note;
    }

    internal Note CopyNote(Guid id, DateTimeOffset now)
    {
        var note = State.Notes.SingleOrDefault(item => item.Id == id) ?? throw new InvalidDataException("Заметка отсутствует.");
        const string suffix = " (копия)";
        var prefix = note.Title[..Math.Min(note.Title.Length, 120 - suffix.Length)].TrimEnd();
        if (prefix.Length > 0 && char.IsHighSurrogate(prefix[^1])) prefix = prefix[..^1];
        return Save(new NoteInput(null, prefix + suffix, note.Body, note.Priority, note.Deadline, null, note.Files,
            note.ReminderAmount, note.ReminderUnit, note.GroupId), now);
    }

    /// <summary>Applies a validated list operation in a single storage write.</summary>
    internal int ChangeNotes(NoteBatch batch)
    {
        if (batch.Ids is null || batch.Ids.Length is < 1 or > 4000)
            throw new InvalidDataException("Выберите хотя бы одну заметку.");
        var ids = batch.Ids.ToHashSet();
        if (ids.Count != batch.Ids.Length || State.Notes.Count(note => ids.Contains(note.Id)) != ids.Count)
            throw new InvalidDataException("Одна из выбранных заметок больше не существует.");
        if (batch.Action == "delete")
        {
            MoveToTrash(batch.Ids);
            return ids.Count;
        }

        var notes = batch.Action switch
        {
            "move" when batch.GroupId is null || State.Groups.Any(group => group.Id == batch.GroupId) =>
                State.Notes.Select(note => ids.Contains(note.Id) ? note with { GroupId = batch.GroupId } : note).ToArray(),
            "move" => throw new InvalidDataException("Группа больше не существует."),
            "priority" when batch.Priority is "low" or "medium" or "high" =>
                State.Notes.Select(note => ids.Contains(note.Id) ? note with { Priority = batch.Priority } : note).ToArray(),
            "priority" => throw new InvalidDataException("Недопустимый приоритет."),
            _ => throw new InvalidDataException("Недопустимое действие с заметками.")
        };
        Commit(State with { Notes = notes });
        return ids.Count;
    }

    internal NoteGroup SaveGroup(GroupInput input)
    {
        var name = input.Name?.Trim();
        if (name is null || name.Length is < 1 or > 60)
            throw new InvalidDataException("Название группы должно содержать от 1 до 60 символов.");
        if (State.Groups.Any(group => group.Id != input.Id && group.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Группа с таким названием уже есть.");
        var old = State.Groups.SingleOrDefault(group => group.Id == input.Id);
        if (input.Id is not null && old is null) throw new InvalidDataException("Группа больше не существует.");
        if (old is null && State.Groups.Length >= 200) throw new InvalidDataException("Можно создать до 200 групп.");
        var updated = old is null ? new NoteGroup(Guid.NewGuid(), name, false) : old with { Name = name };
        var groups = old is null ? [.. State.Groups, updated] : State.Groups.Select(group => group.Id == updated.Id ? updated : group).ToArray();
        Commit(State with { Groups = groups });
        return updated;
    }

    internal bool DeleteGroup(Guid id)
    {
        var groups = State.Groups.Where(group => group.Id != id).ToArray();
        if (groups.Length == State.Groups.Length) return false;
        // Deleting an organizational group never deletes its notes.
        var notes = State.Notes.Select(note => note.GroupId == id ? note with { GroupId = null } : note).ToArray();
        Commit(State with { Groups = groups, Notes = notes });
        return true;
    }

    internal bool CollapseGroup(GroupCollapse input)
    {
        if (!State.Groups.Any(group => group.Id == input.Id)) throw new InvalidDataException("Группа больше не существует.");
        Commit(State with { Groups = State.Groups.Select(group => group.Id == input.Id ? group with { Collapsed = input.Collapsed } : group).ToArray() });
        return input.Collapsed;
    }

    internal bool PinGroup(GroupPin input)
    {
        if (!State.Groups.Any(group => group.Id == input.Id)) throw new InvalidDataException("Группа больше не существует.");
        Commit(State with { Groups = State.Groups.Select(group => group.Id == input.Id ? group with { Pinned = input.Pinned } : group).ToArray() });
        return input.Pinned;
    }

    /// <summary>Finds every due, unacknowledged reminder, including reminders with identical times.</summary>
    internal Note[] Due(DateTimeOffset now) => State.Notes
        .Where(note => note.Reminder is { } time && time <= now && note.Acknowledged is null)
        .OrderBy(note => note.Reminder).ThenBy(note => note.Id).ToArray();

    internal void Acknowledge(Guid id, DateTimeOffset expected, DateTimeOffset now)
    {
        var note = State.Notes.SingleOrDefault(item => item.Id == id);
        if (note?.Reminder != expected || note.Acknowledged is not null || expected > now) return;
        Commit(State with { Notes = State.Notes.Select(item => item.Id == id ? item with { Acknowledged = now } : item).ToArray() });
    }

    internal void Resize(double split)
    {
        if (!double.IsFinite(split) || split is < 1 or > 99 || Math.Abs(State.Split - split) < 0.05) return;
        Commit(State with { Split = split });
    }

    /// <summary>Stores an attachment under a generated identifier, independently of the display name.</summary>
    internal Attachment Import(string name, Stream input)
    {
        if (State.Attachments.Length >= 2_000) throw new InvalidDataException("Достигнут предел числа вложений.");
        var safeName = UnsafeNameCharacters.Replace(Path.GetFileName(name), "").Trim();
        if (safeName.Length == 0) safeName = "Вложение";
        if (safeName.Length > 150) safeName = safeName[..150];
        if (input.CanSeek && input.Length > FileLimit) throw new InvalidDataException("Файл больше 64 МБ.");
        var id = Guid.NewGuid();
        var path = PathFor(id);
        var created = false;
        try
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            created = true;
            var buffer = new byte[64 * 1024];
            long written = 0;
            int count;
            while ((count = input.Read(buffer)) > 0)
            {
                written += count;
                if (written > FileLimit) throw new InvalidDataException("Файл больше 64 МБ.");
                output.Write(buffer, 0, count);
            }
            output.Position = 0;
            Span<byte> signature = stackalloc byte[16];
            var length = output.ReadAtLeast(signature, signature.Length, false);
            var imageType = DetectImage(signature[..length]);
            output.Flush(true);
            var attachment = new Attachment(id, safeName, written, imageType);
            Commit(State with { Attachments = [.. State.Attachments, attachment] });
            return attachment;
        }
        catch
        {
            if (created) File.Delete(path);
            throw;
        }
    }

    internal void CleanupDraftFiles()
    {
        var referenced = State.Notes.Concat(State.Trash.Select(entry => entry.Note)).SelectMany(note => note.Files).ToHashSet();
        var keep = State.Attachments.Where(file => referenced.Contains(file.Id)).ToArray();
        if (keep.Length == State.Attachments.Length) return;
        var discard = State.Attachments.Where(file => !referenced.Contains(file.Id)).ToArray();
        Commit(State with { Attachments = keep });
        foreach (var file in discard)
        {
            try { File.Delete(PathFor(file.Id)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    internal string PathFor(Guid id) => Path.Combine(_fileDirectory, id.ToString("N") + ".bin");

    internal static string? DetectImage(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (prefix.StartsWith(new byte[] { 255, 216, 255 })) return "image/jpeg";
        if (prefix.StartsWith("GIF87a"u8) || prefix.StartsWith("GIF89a"u8)) return "image/gif";
        if (prefix.Length >= 12 && prefix[..4].SequenceEqual("RIFF"u8) && prefix[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    private void Commit(NotesState next)
    {
        var encoded = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        if (encoded.Length > StateLimit) throw new InvalidDataException("Достигнут предел размера заметок.");
        var temporary = _statePath + ".tmp";
        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            output.Write(encoded);
            output.Flush(true);
        }
        File.Move(temporary, _statePath, overwrite: true);
        State = next;
    }
}
