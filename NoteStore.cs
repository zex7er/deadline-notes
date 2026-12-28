using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeadlineNotes;

internal sealed record Note(Guid Id, string Title, string Body, string Priority,
    DateTimeOffset Created, DateTimeOffset? Deadline, DateTimeOffset? Reminder, DateTimeOffset? Acknowledged, Guid[] Files,
    int ReminderAmount, string ReminderUnit, Guid? GroupId = null)
{
    // Acknowledging a custom reminder never suppresses a distinct one-hour reminder.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? HourAcknowledged { get; init; }

    internal DateTimeOffset? HourReminder => Deadline is { } deadline && deadline >= DateTimeOffset.MinValue.AddHours(1)
        ? deadline.AddHours(-1) : null;

    // Earlier versions stored an acknowledgement for a manually selected one-hour reminder here.
    internal DateTimeOffset? EffectiveHourAcknowledged =>
        HourAcknowledged ?? (HourReminder is { } hour && Reminder == hour ? Acknowledged : null);
}

internal sealed record DueReminder(Note Note, DateTimeOffset? Custom, DateTimeOffset? Hour)
{
    internal DateTimeOffset Time => Custom is { } custom && (Hour is null || custom <= Hour) ? custom : Hour!.Value;
}
internal sealed record Attachment(Guid Id, string Name, long Size, string? ImageType);
internal sealed record NoteGroup(Guid Id, string Name, bool Collapsed, bool Pinned = false);
internal sealed record DeletedNote(Note Note, DateTimeOffset DeletedAt);
internal sealed record NotesState(Note[] Notes, Attachment[] Attachments, double Split, NoteGroup[] Groups, DeletedNote[] Trash)
{
    // Only blobs explicitly retired from a known index may be removed on a later retry.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Guid[]? PendingCleanup { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool PreserveImports { get; init; }
}
internal sealed record NoteInput(Guid? Id, string Title, string Body, string Priority,
    DateTimeOffset? Deadline, DateTimeOffset? Reminder, Guid[] Files, int ReminderAmount, string ReminderUnit,
    Guid? GroupId = null);
internal sealed record GroupInput(Guid? Id, string Name);
internal sealed record GroupCollapse(Guid Id, bool Collapsed);
internal sealed record GroupPin(Guid Id, bool Pinned);
internal sealed record NoteBatch(Guid[] Ids, string Action, Guid? GroupId, string? Priority);

internal sealed partial class NoteStore
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 40 };
    internal const int TransferLimit = 12 * 1024 * 1024;
    internal const long FileLimit = 64L * 1024 * 1024;
    private const int StateLimit = 32 * 1024 * 1024;
    // Reserve room for acknowledgements, recycle-bin metadata and attachment cleanup at the editing limit.
    private const int RecoveryLimit = StateLimit + 1024 * 1024;
    private static readonly Regex UnsafeNameCharacters = new(@"[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]", RegexOptions.Compiled);
    private readonly string _statePath;
    private readonly string _fileDirectory;
    private readonly string _backupPath;
    private readonly string _previousBackupPath;
    private readonly string _draftPath;
    private readonly HashSet<Guid> _importsInProgress = [];
    private HashSet<Guid> _backupFiles = [];
    private HashSet<Guid> _previousBackupFiles = [];
    private bool _hasBackup;
    private bool _backupHasFiles;
    private bool _backupReferencesUnknown;
    private int _stateBytes;
    internal NotesState State { get; private set; }
    internal bool BackupWarning => _backupReferencesUnknown || (_stateBytes > 0 && !BackupIsCurrent);
    internal bool RecoveredFromBackup { get; }
    internal bool BackupIsCurrent { get; private set; }

    internal NoteStore(string directory)
    {
        Directory.CreateDirectory(directory);
        _statePath = Path.Combine(directory, "notes.json");
        _backupPath = _statePath + ".bak";
        _previousBackupPath = _backupPath + ".prev";
        _draftPath = Path.Combine(directory, "draft.json");
        _fileDirectory = Path.Combine(directory, "files");
        Directory.CreateDirectory(_fileDirectory);
        var primary = ReadSnapshot(_statePath, out var damagedPrimary);
        var backup = ReadBackup(_backupPath, primary);
        var previousBackup = ReadBackup(_previousBackupPath, backup ?? primary);
        if (backup is { HasChecksum: false } && previousBackup?.HasChecksum == true)
        {
            // The newer generation cannot legitimately predate its own checksummed predecessor.
            backup = null;
            _backupReferencesUnknown = true;
        }
        _hasBackup = backup is not null;
        if (backup is not null)
        {
            _backupFiles = ReferencedFiles(backup.State);
            _backupHasFiles = HasBackupFiles(backup.State);
        }
        if (previousBackup is not null) _previousBackupFiles = ReferencedFiles(previousBackup.State);
        if (primary is { HasChecksum: false } && (backup?.HasChecksum == true || previousBackup?.HasChecksum == true))
        {
            // Once a checksummed generation exists, a current snapshot without its integrity field is suspect.
            damagedPrimary = true;
            primary = null;
        }
        if (primary is { } current)
        {
            (State, _stateBytes) = (current.State, current.PayloadLength);
            BackupIsCurrent = ReferenceEquals(backup, current) && _backupHasFiles;
            // Keep a differing backup intact at startup. The next edit can rotate it safely.
            if (!_hasBackup) WriteBackup(current.Bytes, State, rotate: false);
        }
        else if (new[] { backup, previousBackup }.FirstOrDefault(candidate =>
            candidate is not null && HasBackupFiles(candidate.State)) is { } recovery)
        {
            var preserved = damagedPrimary
                ? Path.Combine(directory, $"notes.corrupt-{Guid.NewGuid():N}.json")
                : null;
            // A stale backup may list an import made just before the lost save. Never
            // infer deletion from it. Leave unclaimed blobs on disk for manual recovery.
            var recovered = recovery.State with { PreserveImports = true, PendingCleanup = null };
            var restored = JsonSerializer.SerializeToUtf8Bytes(recovered, Json);
            if (restored.Length > RecoveryLimit) throw new InvalidDataException("Слишком большой объём восстановленных данных.");
            var sealedSnapshot = EncodeSnapshot(restored);
            WriteAtomically(_statePath, sealedSnapshot, preserved);
            (State, _stateBytes) = (recovered, restored.Length);
            RecoveredFromBackup = true;
            if (ReferenceEquals(recovery, backup) || !_hasBackup)
                WriteBackup(sealedSnapshot, recovered, rotate: false);
        }
        else
        {
            if (damagedPrimary || _backupReferencesUnknown || backup is not null || previousBackup is not null)
                throw new InvalidDataException("Нет пригодной резервной копии хранилища.");
            State = new([], [], 36, [], []);
        }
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
        var sameDeadline = previous?.Deadline == input.Deadline;
        var sameReminder = sameDeadline && previous?.Reminder == input.Reminder;
        var hourAcknowledged = sameDeadline ? previous?.EffectiveHourAcknowledged : null;
        var customAcknowledged = sameReminder ? previous?.Acknowledged
            : previous?.HourReminder is { } hour && input.Reminder == hour ? hourAcknowledged : null;
        var result = new Note(previous?.Id ?? Guid.NewGuid(), input.Title.Trim(), input.Body, input.Priority,
            previous?.Created ?? now, input.Deadline?.ToUniversalTime(), input.Reminder?.ToUniversalTime(),
            customAcknowledged, input.Files, input.ReminderAmount, input.ReminderUnit, input.GroupId)
        {
            HourAcknowledged = hourAcknowledged
        };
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
        Commit(State with { Notes = State.Notes.Where(note => !removed.Contains(note.Id)).ToArray(), Trash = trash },
            useReserve: true);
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
        Commit(State with { Groups = State.Groups.Select(group => group.Id == input.Id ? group with { Collapsed = input.Collapsed } : group).ToArray() },
            rotateBackup: false);
        return input.Collapsed;
    }

    internal bool PinGroup(GroupPin input)
    {
        if (!State.Groups.Any(group => group.Id == input.Id)) throw new InvalidDataException("Группа больше не существует.");
        Commit(State with { Groups = State.Groups.Select(group => group.Id == input.Id ? group with { Pinned = input.Pinned } : group).ToArray() },
            rotateBackup: false);
        return input.Pinned;
    }

    internal DueReminder[] Due(DateTimeOffset now) => Due(now, out _);

    /// <summary>Collects all due reminders, with at most one card per task, and locates the next pending event.</summary>
    internal DueReminder[] Due(DateTimeOffset now, out DateTimeOffset? next)
    {
        DateTimeOffset? upcoming = null;
        var due = new List<DueReminder>();
        foreach (var note in State.Notes)
        {
            var custom = Pending(note.Reminder, note.Acknowledged);
            var hour = Pending(note.HourReminder, note.EffectiveHourAcknowledged);
            if (custom is null && hour is null) continue;
            due.Add(new DueReminder(note, custom, hour));
            // An open card changes status when the deadline passes.
            if (note.Deadline > now) Pending(note.Deadline, null);
        }
        next = upcoming;
        return due.OrderBy(reminder => reminder.Time).ThenBy(reminder => reminder.Note.Id).ToArray();

        DateTimeOffset? Pending(DateTimeOffset? scheduled, DateTimeOffset? acknowledged)
        {
            if (acknowledged is not null || scheduled is not { } time) return null;
            if (time <= now) return time;
            if (upcoming is null || time < upcoming) upcoming = time;
            return null;
        }
    }

    /// <summary>Records only the due occurrences represented by the clicked card for the current deadline.</summary>
    internal void Acknowledge(DueReminder shown, DateTimeOffset now)
    {
        var note = State.Notes.SingleOrDefault(item => item.Id == shown.Note.Id);
        if (note is null || AcknowledgedNote(note, shown, now) is not { } updated) return;
        Commit(State with { Notes = State.Notes.Select(item => item.Id == note.Id ? updated : item).ToArray() },
            useReserve: true, rotateBackup: false);
    }

    /// <summary>Acknowledges the displayed overdue cards in one write and leaves future deadlines untouched.</summary>
    internal void AcknowledgeOverdue(DueReminder[] shown, DateTimeOffset now)
    {
        var requested = shown.ToDictionary(reminder => reminder.Note.Id);
        var notes = (Note[])State.Notes.Clone();
        var changed = false;
        for (var index = 0; index < notes.Length; index++)
        {
            var note = notes[index];
            if (note.Deadline is not { } deadline || deadline > now ||
                !requested.TryGetValue(note.Id, out var reminder) ||
                AcknowledgedNote(note, reminder, now) is not { } updated) continue;
            notes[index] = updated;
            changed = true;
        }
        if (changed) Commit(State with { Notes = notes }, useReserve: true, rotateBackup: false);
    }

    // Only the pending occurrences from the displayed card for the same deadline can be acknowledged.
    private static Note? AcknowledgedNote(Note note, DueReminder shown, DateTimeOffset now)
    {
        if (note.Deadline != shown.Note.Deadline) return null;
        var custom = shown.Custom is { } early && early == note.Reminder && early <= now && note.Acknowledged is null;
        var hour = shown.Hour is { } last && last == note.HourReminder && last <= now && note.EffectiveHourAcknowledged is null;
        if (!custom && !hour) return null;
        return note with
        {
            Acknowledged = custom ? now : note.Acknowledged,
            HourAcknowledged = hour ? now : note.HourAcknowledged
        };
    }

    internal void Resize(double split)
    {
        if (!double.IsFinite(split) || split is < 1 or > 99 || Math.Abs(State.Split - split) < 0.05) return;
        Commit(State with { Split = split }, rotateBackup: false);
    }

    /// <summary>Stores an attachment under a generated identifier, independently of the display name.</summary>
    internal Attachment Import(string name, Stream input)
    {
        CheckImportCapacity();
        return RegisterImport(CopyImport(Guid.NewGuid(), name, input));
    }

    /// <summary>Copies the attachment off the UI thread, then indexes it on the calling UI context.</summary>
    internal async Task<Attachment> ImportAsync(string name, Stream input)
    {
        CheckImportCapacity();
        var id = Guid.NewGuid();
        _importsInProgress.Add(id);
        try { return RegisterImport(await Task.Run(() => CopyImport(id, name, input))); }
        finally { _importsInProgress.Remove(id); }
    }

    private void CheckImportCapacity()
    {
        if (State.Attachments.Length + _importsInProgress.Count >= 2_000)
            throw new InvalidDataException("Достигнут предел числа вложений.");
    }

    private Attachment CopyImport(Guid id, string name, Stream input)
    {
        var safeName = UnsafeNameCharacters.Replace(Path.GetFileName(name), "").Trim();
        if (safeName.Length == 0) safeName = "Вложение";
        if (safeName.Length > 150) safeName = safeName[..150];
        if (input.CanSeek && input.Length > FileLimit) throw new InvalidDataException("Файл больше 64 МБ.");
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
            return new Attachment(id, safeName, written, imageType);
        }
        catch
        {
            if (created) TryDelete(path);
            throw;
        }
    }

    private Attachment RegisterImport(Attachment attachment)
    {
        try { Commit(State with { Attachments = [.. State.Attachments, attachment] }, rotateBackup: false); }
        catch
        {
            TryDelete(PathFor(attachment.Id));
            throw;
        }
        return attachment;
    }

    internal void CleanupDraftFiles()
    {
        if (_backupReferencesUnknown) return;
        var referenced = ReferencedFiles(State);
        try
        {
            if (ReadDraft() is { } draft) referenced.UnionWith(DraftFiles(draft));
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            // An unreadable draft may still own attachments. Preserve them for manual recovery.
            return;
        }
        var keep = State.Attachments.Where(file => referenced.Contains(file.Id)).ToArray();
        var retired = State.PreserveImports ? Enumerable.Empty<Guid>() : State.Attachments.Select(file => file.Id);
        var pending = (State.PendingCleanup ?? []).Concat(retired)
            .Where(id => id != Guid.Empty && !referenced.Contains(id)).ToHashSet();
        if (keep.Length != State.Attachments.Length || State.PreserveImports)
            Commit(State with { Attachments = keep, PendingCleanup = pending.Count == 0 ? null : pending.ToArray(), PreserveImports = false },
                useReserve: true, rotateBackup: false);
        if (_backupReferencesUnknown) return;
        referenced.UnionWith(_backupFiles);
        referenced.UnionWith(_previousBackupFiles);
        referenced.UnionWith(_importsInProgress);
        foreach (var id in pending.ToArray())
        {
            if (referenced.Contains(id)) continue;
            var path = PathFor(id);
            try
            {
                if (File.Exists(path)) WindowsAttachments.CleanupUnchanged(Path.GetDirectoryName(_statePath)!, id, path);
                File.Delete(path);
                pending.Remove(id);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (pending.Count != (State.PendingCleanup?.Length ?? 0))
            Commit(State with { PendingCleanup = pending.Count == 0 ? null : pending.ToArray() },
                useReserve: true, rotateBackup: false);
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

    // Refresh the current copy after maintenance and rotate the previous generation on user-data edits.
    private void Commit(NotesState next, bool useReserve = false, bool rotateBackup = true)
    {
        var encoded = JsonSerializer.SerializeToUtf8Bytes(next, Json);
        var limit = useReserve ? RecoveryLimit : Math.Max(StateLimit, _stateBytes);
        if (encoded.Length > limit) throw new InvalidDataException("Достигнут предел размера заметок.");
        var snapshot = EncodeSnapshot(encoded);
        WriteAtomically(_statePath, snapshot);
        State = next;
        _stateBytes = encoded.Length;
        if (rotateBackup || BackupIsCurrent || !_hasBackup) WriteBackup(snapshot, next, rotateBackup);
        else BackupIsCurrent = false;
    }
}
