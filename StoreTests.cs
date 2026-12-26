namespace DeadlineNotes;

internal static class StoreTests
{
    internal static int Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"deadline-notes-selftest-{Guid.NewGuid():N}");
        try
        {
            SnapshotProtection.SelfTest();
            var now = DateTimeOffset.Parse("2027-03-18T16:00:00Z");
            var store = new NoteStore(folder);
            var input = new NoteInput(null, "Контрольная заметка", "Текст", "medium", now.AddHours(1), now, [], 1, "hours");
            var first = store.Save(input, now.AddMinutes(-60));
            var second = store.Save(input with { Title = "Вторая" }, now.AddMinutes(-35));
            Ensure(store.Due(now.AddSeconds(-1)).Length == 0, "no early alerts");
            Ensure(store.Due(now).Length == 2, "both simultaneous alerts");
            store.Acknowledge(first.Id, now.AddSeconds(-1), now);
            Ensure(store.Due(now).Length == 2, "stale acknowledgement ignored");
            store.Acknowledge(first.Id, now, now);
            store = new NoteStore(folder);
            Ensure(store.Due(now.AddHours(8)).Single().Id == second.Id, "missed reminder restored; acknowledgement persisted");
            var changed = store.Save(input with { Id = first.Id, Title = "Новый заголовок" }, now);
            Ensure(changed.Created == first.Created && changed.Acknowledged is not null, "creation and acknowledgement preserved on edit");
            changed = store.Save(input with { Id = first.Id, Reminder = now.AddMinutes(10) }, now);
            Ensure(changed.Acknowledged is null && store.Due(now.AddMinutes(11)).Length == 2, "reschedule resets acknowledgement");
            store.Resize(42.25);
            var png = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 };
            using var image = new MemoryStream(png);
            var attachment = store.Import("../test.png", image);
            Ensure(attachment.Name == "test.png" && attachment.ImageType == "image/png", "safe attachment name and raster signature");
            using var document = new MemoryStream("<svg/>"u8.ToArray());
            var svg = store.Import("image.svg", document);
            Ensure(svg.ImageType is null, "SVG never served as active content");
            store.Save(input with { Id = first.Id, Files = [attachment.Id] }, now);
            store = new NoteStore(folder);
            store.CleanupDraftFiles();
            Ensure(store.State.Split == 42.25 && store.State.Attachments.Single().Id == attachment.Id, "width and attachment restored; orphan removed");
            Ensure(File.ReadAllBytes(store.PathFor(attachment.Id)).SequenceEqual(png), "attachment content restored");
            for (var index = 0; index < 120; index++)
            {
                using var draft = new MemoryStream(png);
                var file = store.Import("draft.png", draft);
                store.CleanupDraftFiles();
                Ensure(!File.Exists(store.PathFor(file.Id)), "draft attachment released");
            }
            Ensure(store.State.Attachments.Length == 1, "draft attachment metadata does not accumulate");
            var group = store.SaveGroup(new(null, "Мои задачи"));
            store.Save(input with { Id = first.Id, GroupId = group.Id, Files = [attachment.Id] }, now);
            store.SaveGroup(new(group.Id, "Черновики"));
            store.CollapseGroup(new(group.Id, true));
            store = new NoteStore(folder);
            Ensure(store.State.Groups.Single() == new NoteGroup(group.Id, "Черновики", true), "group rename and collapse persisted");
            Ensure(store.State.Notes.Single(note => note.Id == first.Id).GroupId == group.Id, "note group persisted");
            store.DeleteGroup(group.Id);
            Ensure(store.State.Groups.Length == 0 && store.State.Notes.All(note => note.GroupId is null), "group removal preserves notes");
            Ensure(store.DeleteNote(second.Id).First().Note.Id == second.Id &&
                store.Due(now).All(note => note.Id != second.Id), "trash removes pending reminders");
            var oldDirectory = Path.Combine(folder, "from-0.1");
            Directory.CreateDirectory(oldDirectory);
            Directory.CreateDirectory(Path.Combine(oldDirectory, "files"));
            File.Copy(store.PathFor(attachment.Id), Path.Combine(oldDirectory, "files", $"{attachment.Id:N}.bin"));
            var oldJson = System.Text.Json.JsonSerializer.SerializeToNode(store.State, NoteStore.Json)!.AsObject();
            oldJson.Remove("groups");
            foreach (var oldNote in oldJson["notes"]!.AsArray()) oldNote!.AsObject().Remove("groupId");
            File.WriteAllText(Path.Combine(oldDirectory, "notes.json"), oldJson.ToJsonString());
            var migrated = new NoteStore(oldDirectory);
            Ensure(migrated.State.Notes.Single().Id == first.Id && migrated.State.Groups.Length == 0 &&
                migrated.State.Notes[0].GroupId is null && migrated.State.Split == 42.25, "version 0.1 notes and layout retained");
            foreach (var bounds in new[] { new Rectangle(0, 0, 1920, 1080), new Rectangle(-2560, -180, 2560, 1440),
                         new Rectangle(1920, 0, 3840, 2160), new Rectangle(-320, 0, 320, 480) })
            {
                var placed = ReminderWindow.CenterIn(bounds, new Size(540, 520));
                Ensure(bounds.Contains(placed), "reminder remains inside monitor");
                Ensure(Math.Abs(2 * (placed.X - bounds.X) + placed.Width - bounds.Width) <= 1 &&
                    Math.Abs(2 * (placed.Y - bounds.Y) + placed.Height - bounds.Height) <= 1, "reminder centered on monitor");
            }
            var before = ReminderRow.For([first with { GroupId = group.Id, Priority = "high" }],
                [group], now).Single();
            var after = ReminderRow.For([first with { GroupId = group.Id, Priority = "high" }],
                [], now.AddHours(2)).Single();
            Ensure(before.Group == group.Name && before.Status == "В срок" && before.Priority.Text == "Высокий" &&
                after.Group == "Без группы" && after.Status == "Просрочено" &&
                before.StatusColor.G > before.StatusColor.R && after.StatusColor.R > after.StatusColor.G, "group, priority and deadline status display");
            var shellSource = Path.Combine(folder, "test-source.bin");
            File.WriteAllText(shellSource, "Исходное вложение");
            var shellFile = new Attachment(Guid.NewGuid(), "План.txt", new FileInfo(shellSource).Length, null);
            var shellCopy = WindowsAttachments.PrepareCopy(shellSource, folder, shellFile);
            Ensure(Path.GetFileName(shellCopy) == "План.txt" && File.ReadAllText(shellCopy) == File.ReadAllText(shellSource),
                "Windows receives a local copy with the original extension");
            bool launched = false, pickedDefault = false;
            Ensure(WindowsAttachments.Open(shellCopy, IntPtr.Zero,
                path => launched = path == shellCopy, (_, _) => throw new InvalidOperationException("default app existed")),
                "default app launch");
            Ensure(launched, "default handler receives the copied file");
            Ensure(WindowsAttachments.Open(shellCopy, IntPtr.Zero,
                _ => throw new System.ComponentModel.Win32Exception(1155),
                (path, _) => pickedDefault = path == shellCopy) && pickedDefault, "no association opens Windows chooser");
            try
            {
                WindowsAttachments.PrepareCopy(shellSource, folder, shellFile with { Name = "Документ.lnk" });
                throw new InvalidOperationException("A shortcut reached the shell.");
            }
            catch (InvalidDataException) { }
            foreach (var name in new[] { "macro.docm", "unknown.zzz", "app.exe", "script.js", "test.url" })
            {
                try
                {
                    WindowsAttachments.PrepareCopy(shellSource, folder, shellFile with { Name = name });
                    throw new InvalidOperationException("Non-viewable file reached Windows.");
                }
                catch (InvalidDataException) { }
            }
            foreach (var path in new[] { @"\\server.invalid\share\file", @"\\?\UNC\server.invalid\share\file", @"C:\file:stream", "relative.txt" })
            {
                try { WindowsAttachments.CheckLocal(path); throw new InvalidOperationException("Nonlocal path allowed."); }
                catch (InvalidDataException) { }
            }
            File.AppendAllText(shellCopy, "Правка");
            WindowsAttachments.CleanupUnchanged(folder, shellFile.Id, shellSource);
            Ensure(File.Exists(shellCopy), "user edits retained");
            File.Copy(shellSource, shellCopy, true);
            WindowsAttachments.CleanupUnchanged(folder, shellFile.Id, shellSource);
            Ensure(!File.Exists(shellCopy), "orphan identical working copy removed");
            foreach (var dpi in new[] { 96, 120, 144, 168, 192 })
            {
                var size = ReminderWindow.MeasuredSize(780, dpi);
                foreach (var bounds in new[] { new Rectangle(0,0,1920,1080), new Rectangle(-2560,-90,2560,1440) })
                {
                    var rect = ReminderWindow.CenterIn(bounds, size);
                    Ensure(bounds.Contains(rect) && rect.Width == Math.Round(470 * dpi / 96d) &&
                        rect.Height == Math.Min(bounds.Height, (int)Math.Round(780 * dpi / 96d)), "DPI placement");
                }
            }
            var pair = new[] { first.Id, store.Save(input with { Title = "Пакетный тест" }, now).Id };
            var target = store.SaveGroup(new(null, "Пакетная группа"));
            var sourceNote = store.State.Notes.Single(note => note.Id == first.Id);
            Ensure(store.ChangeNotes(new(pair, "move", target.Id, null)) == 2, "batch moves both notes");
            Ensure(store.ChangeNotes(new(pair, "priority", null, "high")) == 2, "batch changes both priorities");
            store = new NoteStore(folder);
            Ensure(store.State.Notes.All(note => note.GroupId == target.Id && note.Priority == "high"),
                "batch changes persist across reopening");
            var kept = store.State.Notes.Single(note => note.Id == first.Id);
            Ensure(kept.Created == sourceNote.Created && kept.Reminder == sourceNote.Reminder &&
                kept.Files.SequenceEqual(sourceNote.Files), "move and priority preserve note data");
            try
            {
                store.ChangeNotes(new([first.Id, Guid.NewGuid()], "delete", null, null));
                throw new InvalidOperationException("Batch with a nonexistent note succeeded.");
            }
            catch (InvalidDataException) { }
            Ensure(store.State.Notes.Length == 2, "invalid batch leaves all notes untouched");
            Ensure(store.ChangeNotes(new(pair, "delete", null, null)) == 2 &&
                store.Due(now.AddDays(1)).Length == 0, "bulk delete clears both reminders");
            store.PinGroup(new(target.Id, true));
            store = new NoteStore(folder);
            Ensure(store.State.Groups.Single(group => group.Id == target.Id).Pinned, "group pin survives reopening");
            store.CleanupDraftFiles();
            Ensure(File.Exists(store.PathFor(attachment.Id)), "trashed attachments retained");
            var restored = store.RestoreNote(first.Id);
            Ensure(restored.GroupId == target.Id && restored.Created == first.Created &&
                restored.Files.SequenceEqual([attachment.Id]), "restore retains note identity and attachments");
            var duplicate = store.CopyNote(first.Id, now.AddMinutes(1));
            Ensure(duplicate.Id != first.Id && duplicate.Title.EndsWith(" (копия)") && duplicate.Reminder is null &&
                duplicate.Deadline == restored.Deadline && duplicate.Files.SequenceEqual(restored.Files), "copy avoids duplicate reminders");
            var temporaryIds = Enumerable.Range(0, 7).Select(index =>
                store.Save(input with { Title = $"Корзина {index}" }, now).Id).ToArray();
            store.ChangeNotes(new(temporaryIds, "delete", null, null));
            store = new NoteStore(folder);
            Ensure(store.State.Trash.Select(entry => entry.Note.Id).SequenceEqual(temporaryIds.Reverse().Take(5)),
                "trash stores only the most recent five notes, across restart");
            VerifyStaleImport(Path.Combine(folder, "stale-import"), input, now);
            VerifyDraftAndRecovery(Path.Combine(folder, "recovery"), input, now);
            VerifyAcknowledgementAtLimit(Path.Combine(folder, "limit"), now);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            var root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (folder.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
    }

    private static void VerifyStaleImport(string folder, NoteInput input, DateTimeOffset now)
    {
        var store = new NoteStore(folder);
        using var source = new MemoryStream("preserve this attachment"u8.ToArray());
        var file = store.Import("protected.txt", source);
        var primary = Path.Combine(folder, "notes.json");
        using (File.Open(primary + ".bak", FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.Save(input with { Files = [file.Id] }, now);
            Ensure(!store.BackupIsCurrent, "stale import fixture");
        }
        File.WriteAllText(primary, "{broken");
        store = new NoteStore(folder);
        store.CleanupDraftFiles();
        new NoteStore(folder).CleanupDraftFiles();
        Ensure(store.RecoveredFromBackup && File.Exists(store.PathFor(file.Id)), "preserve imports from a stale backup");
    }

    private static void VerifyDraftAndRecovery(string folder, NoteInput input, DateTimeOffset now)
    {
        var store = new NoteStore(folder);
        using var source = new MemoryStream("Test attachment"u8.ToArray());
        var attachment = store.ImportAsync("draft.txt", source).GetAwaiter().GetResult();
        var draft = System.Text.Json.JsonSerializer.Serialize(new { title = "Черновик", files = new[] { attachment.Id } });
        store.WriteDraft(draft);
        store = new NoteStore(folder);
        store.CleanupDraftFiles();
        using (File.Open(Path.Combine(folder, "draft.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.CleanupDraftFiles();
            Ensure(File.Exists(store.PathFor(attachment.Id)), "busy draft must not prevent startup or remove files");
        }
        Ensure(store.ReadDraft() == draft && File.Exists(store.PathFor(attachment.Id)), "draft and its blob survive restart and cleanup");

        var saved = store.Save(input with { Files = [attachment.Id] }, now);
        store.WriteDraft(null);
        var primary = Path.Combine(folder, "notes.json");
        using (File.Open(primary + ".bak", FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.Save(input with { Id = saved.Id }, now);
            store.CleanupDraftFiles();
            Ensure(!store.BackupIsCurrent && File.Exists(store.PathFor(attachment.Id)),
                "failed backup refresh retains the last backup and its blob");
        }

        var unknown = store.PathFor(Guid.NewGuid());
        File.WriteAllText(unknown, "synthetic unindexed attachment");
        File.WriteAllText(primary, "{broken");
        store = new NoteStore(folder);
        Ensure(store.RecoveredFromBackup && store.BackupIsCurrent && store.ReadDraft() is null &&
            store.State.Notes.Single().Files.SequenceEqual([attachment.Id]) && File.Exists(store.PathFor(attachment.Id)),
            "recovery restores the last valid backup and its blob");
        Ensure(File.ReadAllText(Directory.GetFiles(folder, "notes.corrupt-*.json").Single()) == "{broken",
            "recovery keeps the damaged original");

        store.CleanupDraftFiles();
        store.Save(input with { Id = saved.Id }, now);
        var path = store.PathFor(attachment.Id);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            store.CleanupDraftFiles();
            Ensure(File.Exists(path), "cleanup leaves the locked orphan alone");
        }
        store.CleanupDraftFiles();
        Ensure(!File.Exists(path), "cleanup retries a previously locked orphan");
        Ensure(File.Exists(unknown), "an older backup must not retire unindexed attachments");

        File.Delete(primary);
        store = new NoteStore(folder);
        Ensure(store.RecoveredFromBackup && store.State.Notes.Single().Id == saved.Id,
            "missing primary is restored from backup");
        File.WriteAllText(primary, "{broken primary");
        File.WriteAllText(primary + ".bak", "{broken backup");
        try
        {
            _ = new NoteStore(folder);
            throw new InvalidOperationException("The corrupt snapshots were accepted.");
        }
        catch (InvalidDataException) { }
        Ensure(File.ReadAllText(primary) == "{broken primary" &&
            File.ReadAllText(primary + ".bak") == "{broken backup", "unrecoverable snapshots remain untouched");
    }

    private static void VerifyAcknowledgementAtLimit(string folder, DateTimeOffset now)
    {
        Directory.CreateDirectory(folder);
        const int stateLimit = 32 * 1024 * 1024;
        var text = new string('x', 250_000);
        var notes = Enumerable.Range(0, 135).Select(_ => new Note(Guid.NewGuid(), "Тест лимита",
            text, "medium", now, now.AddHours(1), now, null, [], 1, "hours")).ToArray();
        var state = new NotesState(notes, [], 36, [], []);
        var initialLength = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state, NoteStore.Json).Length;
        // Keep every note within its normal per-note limit while making the snapshot exactly 32 MiB.
        var excess = initialLength - stateLimit;
        for (var index = notes.Length - 1; excess > 0; index--)
        {
            var removed = Math.Min(excess, text.Length);
            notes[index] = notes[index] with { Body = text[..(text.Length - removed)] };
            excess -= removed;
        }
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state, NoteStore.Json);
        Ensure(bytes.Length == stateLimit, "fixture reaches the nominal storage limit");
        File.WriteAllBytes(Path.Combine(folder, "notes.json"), bytes);
        var store = new NoteStore(folder);
        store.Acknowledge(notes[0].Id, now, now);
        store = new NoteStore(folder);
        Ensure(store.State.Notes[0].Acknowledged == now && store.Due(now).Length == notes.Length - 1,
            "acknowledgement uses reserved space and persists across restart");
    }

    private static void Ensure(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
