using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeadlineNotes;

internal sealed partial class NoteStore
{
    private const int DraftLimit = 2 * 1024 * 1024;
    private static ReadOnlySpan<byte> ChecksumPrefix => ",\"_integrity\":\""u8;
    private const int ChecksumSuffixLength = 15 + 64 + 2;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    // The checksum covers the original JSON payload, including every note and attachment reference.
    private sealed record Snapshot(NotesState State, byte[] Bytes, int PayloadLength, bool HasChecksum);
    private bool _draftUnreadable;

    /// <summary>Reads a saved draft, including the attachment IDs needed for recovery.</summary>
    internal string? ReadDraft()
    {
        if (_draftUnreadable)
            throw new InvalidDataException("Сохранённый черновик недоступен. Его файлы сохранены.");
        try
        {
            FileStream file;
            try { file = File.OpenRead(_draftPath); }
            catch (FileNotFoundException) { return null; }
            using var input = file;
            if (input.Length > DraftLimit + ChecksumSuffixLength) throw new InvalidDataException("Сохранённый черновик слишком велик.");
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            using var envelope = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 40 });
            var length = VerifiedPayloadLength(envelope.RootElement, bytes, out var sealedDraft);
            if (length > DraftLimit) throw new InvalidDataException("Сохранённый черновик слишком велик.");
            if (sealedDraft) bytes[length - 1] = (byte)'}';
            string json;
            try { json = StrictUtf8.GetString(bytes, 0, length); }
            catch (DecoderFallbackException error) { throw new InvalidDataException("Черновик повреждён.", error); }
            ValidateDraftFiles(json);
            return json;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _draftUnreadable = true;
            throw new InvalidDataException("Сохранённый черновик не удалось прочитать. Его файлы сохранены.", error);
        }
    }

    /// <summary>Atomically commits a draft or explicitly discards the saved draft.</summary>
    internal bool WriteDraft(string? json)
    {
        _ = ReadDraft();
        if (json is null)
        {
            File.Delete(_draftPath);
            return true;
        }
        if (StrictUtf8.GetByteCount(json) > DraftLimit) throw new InvalidDataException("Черновик слишком велик.");
        ValidateDraftFiles(json);
        if (!json.EndsWith('}')) throw new InvalidDataException("Неверный формат черновика.");
        WriteAtomically(_draftPath, EncodeSnapshot(StrictUtf8.GetBytes(json)));
        return true;
    }

    // Validate the editor payload and the attachment references before accepting a draft as recoverable.
    private void ValidateDraftFiles(string json)
    {
        var ids = DraftFiles(json);
        var files = State.Attachments.Where(file => ids.Contains(file.Id)).ToArray();
        if (files.Length != ids.Count || !HaveFiles(files))
            throw new InvalidDataException("Вложение черновика отсутствует.");
    }

    private static HashSet<Guid> DraftFiles(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 40 });
        var root = document.RootElement;
        if (!HasMembers(root, "noteId", "title", "groupId", "body", "priority", "day", "hour", "minute",
                "reminder", "amount", "unit", "files")
            || root.GetProperty("noteId").ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
            || root.GetProperty("reminder").ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !root.TryGetProperty("files", out var files)
            || files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 32)
            throw new InvalidDataException("Черновик повреждён.");
        foreach (var member in new[] { "title", "groupId", "body", "priority", "day", "hour", "minute", "amount", "unit" })
            if (root.GetProperty(member).ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Черновик повреждён.");
        var ids = new HashSet<Guid>();
        foreach (var item in files.EnumerateArray())
            if (item.ValueKind != JsonValueKind.String || !item.TryGetGuid(out var id)
                || id == Guid.Empty || !ids.Add(id))
                throw new InvalidDataException("Список вложений черновика повреждён.");
        return ids;
    }

    private static HashSet<Guid> ReferencedFiles(NotesState state) => state.Notes
        .Concat(state.Trash.Select(entry => entry.Note)).SelectMany(note => note.Files).ToHashSet();

    // Keep the existing JSON format so that legacy snapshots can be imported without a rewrite.
    private static byte[] EncodeSnapshot(byte[] payload)
    {
        var digest = Convert.ToHexString(SHA256.HashData(payload.AsSpan(0, payload.Length - 1)));
        var bytes = new byte[payload.Length - 1 + ChecksumSuffixLength];
        payload.AsSpan(0, payload.Length - 1).CopyTo(bytes);
        var suffix = bytes.AsSpan(payload.Length - 1);
        ChecksumPrefix.CopyTo(suffix);
        Encoding.ASCII.GetBytes(digest, suffix[ChecksumPrefix.Length..]);
        suffix[^2] = (byte)'"';
        suffix[^1] = (byte)'}';
        return bytes;
    }

    private static int VerifiedPayloadLength(JsonElement root, byte[] bytes, out bool hasChecksum)
    {
        hasChecksum = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("_integrity", out _);
        var payloadLength = bytes.Length;
        if (hasChecksum)
        {
            var prefixLength = bytes.Length - ChecksumSuffixLength;
            var checksum = root.GetProperty("_integrity");
            if (prefixLength < 1 || checksum.ValueKind != JsonValueKind.String ||
                !bytes.AsSpan(prefixLength).StartsWith(ChecksumPrefix) ||
                !bytes.AsSpan(prefixLength).EndsWith("\"}"u8) ||
                !string.Equals(checksum.GetString(), Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, prefixLength))), StringComparison.Ordinal))
                throw new InvalidDataException();
            payloadLength = prefixLength + 1;
        }
        return payloadLength;
    }

    // Read the shape before deserialization so missing fields cannot silently become defaults.
    private static Snapshot? ReadSnapshot(string path, out bool damaged, Snapshot? validated = null)
    {
        damaged = false;
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length > RecoveryLimit + ChecksumSuffixLength) throw new InvalidDataException();
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            if (validated is not null && validated.Bytes.AsSpan().SequenceEqual(bytes)) return validated;
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = Json.MaxDepth });
            var root = document.RootElement;
            var payloadLength = VerifiedPayloadLength(root, bytes, out var hasChecksum);
            if (payloadLength > RecoveryLimit) throw new InvalidDataException();
            ValidateSnapshotShape(root, hasChecksum);
            var state = root.Deserialize<NotesState>(Json) ?? throw new InvalidDataException();
            // Version 0.1 did not store groups or a recycle bin.
            state = state with { Groups = state.Groups ?? [], Trash = state.Trash ?? [] };
            ValidateState(state);
            return new Snapshot(state, bytes, payloadLength, hasChecksum);
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception error) when (error is JsonException or InvalidDataException or EndOfStreamException)
        {
            damaged = true;
            return null;
        }
    }

    // Check required persisted members and reject duplicate names before cleanup trusts the snapshot.
    private static bool HasMembers(JsonElement element, params string[] required)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return element.EnumerateObject().All(member => names.Add(member.Name)) &&
            required.All(name => element.TryGetProperty(name, out _));
    }

    // Groups and trash may be absent in legacy snapshots. Checksummed snapshots always store both.
    private static void ValidateSnapshotShape(JsonElement root, bool hasChecksum)
    {
        if (!HasMembers(root, "notes", "attachments", "split") ||
            root.GetProperty("notes").ValueKind != JsonValueKind.Array ||
            root.GetProperty("attachments").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException();
        foreach (var note in root.GetProperty("notes").EnumerateArray()) ValidateNoteShape(note);
        foreach (var file in root.GetProperty("attachments").EnumerateArray())
            if (!HasMembers(file, "id", "name", "size", "imageType")) throw new InvalidDataException();
        if (root.TryGetProperty("groups", out var groups))
        {
            if (groups.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
            foreach (var group in groups.EnumerateArray())
                if (!HasMembers(group, "id", "name", "collapsed")) throw new InvalidDataException();
        }
        else if (hasChecksum) throw new InvalidDataException();
        if (root.TryGetProperty("trash", out var trash))
        {
            if (trash.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
            foreach (var entry in trash.EnumerateArray())
            {
                if (!HasMembers(entry, "note", "deletedAt")) throw new InvalidDataException();
                ValidateNoteShape(entry.GetProperty("note"));
            }
        }
        else if (hasChecksum) throw new InvalidDataException();
    }

    // Nullable schedule values still have to appear in the serialized note.
    private static void ValidateNoteShape(JsonElement note)
    {
        if (!HasMembers(note, "id", "title", "body", "priority", "created", "deadline", "reminder", "acknowledged",
                "files", "reminderAmount", "reminderUnit"))
            throw new InvalidDataException();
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

    // Unknown references disable backup replacement and blob retirement for this store session.
    private Snapshot? ReadBackup(string path, Snapshot? validated)
    {
        try
        {
            var backup = ReadSnapshot(path, out var damaged, validated);
            _backupReferencesUnknown |= damaged;
            return backup;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A sharing violation is not evidence that the earlier generation is the newest usable one.
            if (path == _backupPath && validated?.HasChecksum != true) throw;
            _backupReferencesUnknown = true;
            return null;
        }
    }

    private bool HasBackupFiles(NotesState state)
    {
        var required = ReferencedFiles(state);
        return HaveFiles(state.Attachments.Where(file => required.Contains(file.Id)));
    }

    // Verify attachment length before relying on its index for recovery.
    private bool HaveFiles(IEnumerable<Attachment> files)
    {
        foreach (var file in files)
        {
            try
            {
                if (new FileInfo(PathFor(file.Id)).Length != file.Size) return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
        return true;
    }

    private void WriteBackup(byte[] bytes, NotesState state, bool rotate)
    {
        BackupIsCurrent = false;
        try
        {
            if (_backupReferencesUnknown || !HasBackupFiles(state)) return;
            // Keep a complete older generation when the latest backup has lost one of its blobs.
            var preserve = rotate && _backupHasFiles ? _previousBackupPath : null;
            WriteAtomically(_backupPath, bytes, preserve);
            if (preserve is not null) _previousBackupFiles = _backupFiles;
            _backupFiles = ReferencedFiles(state);
            _hasBackup = true;
            _backupHasFiles = true;
            BackupIsCurrent = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A failed replacement can leave either on-disk generation in place.
            // Re-read both generations on restart before reclaiming anything.
            _backupReferencesUnknown = true;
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
