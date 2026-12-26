namespace DeadlineNotes;

internal static class StoreTests
{
    internal static int Run()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"deadline-notes-selftest-{Guid.NewGuid():N}");
        try
        {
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
            Ensure(store.DeleteNote(second.Id) && store.Due(now).All(note => note.Id != second.Id), "delete removes pending reminders");
            var oldDirectory = Path.Combine(folder, "from-0.1");
            Directory.CreateDirectory(oldDirectory);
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

    private static void Ensure(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }
}
