using System.Diagnostics;
using System.Drawing.Imaging;
using Microsoft.Web.WebView2.Core;

namespace DeadlineNotes;

internal static class UiTests
{
    internal static int Run(bool stress = false, bool soak = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), "deadline-notes-ui-" + Guid.NewGuid().ToString("N"));
        var result = 1;
        ApplicationConfiguration.Initialize();
        using var main = new Form { ShowInTaskbar = false, Opacity = 0, Size = new Size(1, 1) };
        main.Shown += async (_, _) =>
        {
            try
            {
                var store = new NoteStore(directory);
                var cycles = stress ? 100 : 14;
                var references = new List<WeakReference>();
                long baseline = 0;
                var samples = new List<long>();
                for (var index = 0; index < cycles; index++)
                {
                    references.Add(await Cycle(store, directory, index == 0, index == 1, index == 2, stress && index == 0));
                    if (index == 1) { store.CleanupDraftFiles(); store = new NoteStore(directory); }
                    if (index == 2 && store.ReadDraft() != null) throw new InvalidOperationException("Stale draft after save.");
                    if (index is 3 or 8 or 13 || index == cycles - 1)
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                        if (index == 3) baseline = GC.GetTotalMemory(forceFullCollection: true);
                        samples.Add(GC.GetTotalMemory(forceFullCollection: true));
                    }
                }
                if (store.State.Notes is not [{ Title: "Проверка редактора" }])
                    throw new InvalidOperationException("The saved test note did not persist.");
                TestReminderWindow(store.State.Notes[0]);
                TestHourlyReminderWindow(directory);
                TestAcknowledgeOverdue(directory);
                await TestGroupedReminders(store.State.Notes[0]);
                await TestReminderVirtualization(store.State.Notes[0]);
                var retained = references.Count(reference => reference.IsAlive);
                Console.WriteLine($"UI: {cycles} WebView2 cycles; retained editor windows: {retained}; managed bytes: {string.Join(", ", samples)}");
                if (retained > 2 || samples[^1] - baseline > 2_000_000)
                    throw new InvalidOperationException("Managed retention exceeded the smoke-test threshold.");
                if (stress) await RunLoad(store, directory, soak);
                result = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { main.Close(); }
        };
        Application.Run(main);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (directory.StartsWith(temp, StringComparison.OrdinalIgnoreCase) && Directory.Exists(directory))
        {
            try { Directory.Delete(directory, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return result;
    }

    private static async Task<WeakReference> Cycle(NoteStore store, string directory, bool write, bool draft, bool restore, bool stress)
    {
        var imagePath = Path.Combine(directory, "test-image.png");
        var documentPath = Path.Combine(directory, "test-document.txt");
        var exportPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".png");
        string? handedToWindows = null;
        Size? copiedImage = null;
        if (write)
        {
            using var image = new Bitmap(160, 90);
            using var graphics = Graphics.FromImage(image);
            graphics.Clear(Color.ForestGreen);
            image.Save(imagePath, ImageFormat.Png);
            File.WriteAllText(documentPath, "Контрольное вложение");
        }
        using var editor = new EditorWindow(store, directory, () => { },
            write ? () => [imagePath, Path.Combine(directory, "missing-file.txt"), @"\\deadline-notes-test.invalid\share\remote.txt"] : null,
            write ? new AttachmentUiTestHooks(path => handedToWindows = path, () => exportPath, bitmap => copiedImage = bitmap.Size) : null)
        {
            ShowInTaskbar = false, Opacity = 0,
            StartPosition = FormStartPosition.Manual, Location = new Point(-1600, 0)
        };
        editor.Show();
        var browser = await editor.Ready.WaitAsync(TimeSpan.FromSeconds(25));
        if (await browser.ExecuteScriptAsync("Boolean(document.querySelector('.tiptap[contenteditable]'))") != "true")
            throw new InvalidOperationException("Tiptap did not initialize.");
        await WaitForUi(browser, "!document.querySelector('.np-editor').inert", "draft initialization");
        if (write)
            await WaitForUi(browser, "document.querySelector('.np-hour-hint')?.textContent.includes('за час')", "one-hour reminder hint");
        if (write)
        {
            // The test editor is invisible. Keep browser confirmation dialogs from blocking automated input.
            await browser.ExecuteScriptAsync("window.confirm = () => true;");
            await browser.ExecuteScriptAsync("document.querySelector('.np-file').click()");
            await WaitForUi(browser,
                """
                document.querySelector('.np-thumb img')?.naturalWidth > 0 &&
                document.querySelector('.np-images .np-attachment').offsetWidth === 112 &&
                document.querySelector('.np-thumb img').offsetHeight === 62 &&
                document.querySelector('.np-feedback').textContent.includes('missing-file.txt') &&
                document.querySelector('.np-feedback').textContent.includes('remote.txt · Выберите локальный файл') &&
                document.querySelectorAll('.np-attachment').length === 1
                """,
                "file-picker response, partial failure and thumbnail");
            await TestLocalDrop(browser, documentPath);
            await browser.ExecuteScriptAsync("document.querySelector('.np-thumb').click()");
            await WaitForUi(browser, "document.querySelector('.np-viewer').open && document.querySelector('.np-viewer img').naturalWidth > 0",
                "internal picture viewer");
            if (browser.Settings.IsZoomControlEnabled)
                throw new InvalidOperationException("WebView browser zoom remains enabled.");
            await WaitForUi(browser, "Boolean(document.querySelector('.np-viewer img').style.width)", "initial fitted picture size");
            var zoomOnlyImage = await browser.ExecuteScriptAsync("""
                (() => {
                    const viewer = document.querySelector(".np-viewer");
                    const image = viewer.querySelector("img");
                    const header = document.querySelector(".np-top");
                    const before = [image.offsetWidth, header.offsetWidth, window.devicePixelRatio];
                    const wheel = new WheelEvent("wheel", {bubbles:true,cancelable:true,ctrlKey:true,deltaY:-100});
                    viewer.querySelector(".np-view-stage").dispatchEvent(wheel);
                    return wheel.defaultPrevented && image.offsetWidth > before[0] &&
                        header.offsetWidth === before[1] && window.devicePixelRatio === before[2];
                })();
                """);
            if (zoomOnlyImage != "true") throw new InvalidOperationException("Ctrl+wheel failed to zoom only the picture.");
            await browser.ExecuteScriptAsync("document.querySelector('.np-view-export').click()");
            await WaitForUi(browser, "document.querySelector('.np-view-status').textContent === 'Файл сохранён'", "picture export");
            try
            {
                if (!File.ReadAllBytes(imagePath).SequenceEqual(File.ReadAllBytes(exportPath)))
                    throw new InvalidOperationException("Export changed original picture bytes.");
                if (new DriveInfo(Path.GetPathRoot(exportPath)!).DriveFormat == "NTFS" &&
                    !File.ReadAllText(exportPath + ":Zone.Identifier").Contains("ZoneId=3"))
                    throw new InvalidOperationException("Missing origin metadata.");
            }
            finally { File.Delete(exportPath); }
            await browser.ExecuteScriptAsync("document.querySelector('.np-view-copy').click()");
            await WaitForUi(browser, "document.querySelector('.np-view-status').textContent === 'Изображение скопировано'", "copy image as bitmap");
            if (copiedImage != new Size(160, 90)) throw new InvalidOperationException("Unexpected clipboard bitmap.");
            await browser.ExecuteScriptAsync("document.querySelector('.np-view-close').click()");
            await browser.ExecuteScriptAsync("document.querySelector('.np-files .np-file').click()");
            var openTimer = Stopwatch.StartNew();
            while (handedToWindows is null && openTimer.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(35);
            if (handedToWindows is null || Path.GetFileName(handedToWindows) != "test-document.txt" ||
                File.ReadAllText(handedToWindows) != File.ReadAllText(documentPath))
                throw new InvalidOperationException("The file click did not supply the original type and content to Windows.");
            await browser.ExecuteScriptAsync("""
                (() => {
                    document.querySelector(".np-group-add").click();
                    const form = document.querySelector(".np-group-editor form");
                    form.elements.groupName.value = "Проверка группы";
                    form.requestSubmit();
                })();
                """);
            await WaitForUi(browser, "document.querySelector('.np-group-toggle')?.textContent.includes('Проверка группы')", "group creation");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const area = document.querySelector(".tiptap");
                    area.focus();
                    const type = document.querySelector(".np-list-kind select");
                    type.value = "dash";
                    type.dispatchEvent(new Event("change"));
                })();
                """);
            await WaitForUi(browser, "Boolean(document.querySelector('.tiptap ul[data-marker=dash] li'))", "dash list");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const area = document.querySelector(".tiptap");
                    area.focus();
                    document.execCommand("insertText", false, "Первый");
                    area.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", shiftKey: true, bubbles: true, cancelable: true }));
                })();
                """);
            await WaitForUi(browser, "document.querySelectorAll('.tiptap ul li').length === 2", "Shift+Enter continues list");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const area = document.querySelector(".tiptap");
                    document.execCommand("insertText", false, "Второй");
                    area.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", bubbles: true, cancelable: true }));
                })();
                """);
            await WaitForUi(browser, "document.querySelectorAll('.tiptap ul li').length === 2 && document.querySelector('.tiptap').lastElementChild.tagName === 'P'",
                "Enter exits list");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const type = document.querySelector(".np-list-kind select");
                    type.value = "ordered";
                    type.dispatchEvent(new Event("change"));
                })();
                """);
            await WaitForUi(browser, "Boolean(document.querySelector('.tiptap ol li'))", "numbered list");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const type = document.querySelector(".np-list-kind select");
                    type.value = "bullet";
                    type.dispatchEvent(new Event("change"));
                })();
                """);
            await WaitForUi(browser, "Boolean(document.querySelector('.tiptap ul:not([data-marker]) li'))", "bullet list");
            await WaitForUi(browser, "getComputedStyle(document.querySelector('.np-top')).position === 'sticky'", "sticky toolbar");
            var timeEntry = await browser.ExecuteScriptAsync("""
                (() => {
                    const fields = document.querySelector(".np-editor").elements;
                    fields.deadline.value = "2028-03-20";
                    fields.dueHour.focus();
                    fields.dueHour.value = "1";
                    fields.dueHour.dispatchEvent(new Event("input", {bubbles:true}));
                    if (document.activeElement !== fields.dueHour) return false;
                    fields.dueHour.value = "16";
                    fields.dueHour.dispatchEvent(new Event("input", {bubbles:true}));
                    if (document.activeElement !== fields.dueMinute) return false;
                    fields.dueMinute.value = "3a07";
                    fields.dueMinute.dispatchEvent(new Event("input", {bubbles:true}));
                    return fields.dueMinute.value === "30";
                })();
                """);
            if (timeEntry != "true") throw new InvalidOperationException("Two-part time entry did not sanitize or advance focus.");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const form = document.querySelector("form");
                    form.elements.title.value = "Проверка редактора";
                    form.elements.group.selectedIndex = 1;
                    form.elements.title.dispatchEvent(new Event("input", { bubbles: true }));
                    form.requestSubmit();
                })();
                """);
            var timeout = Stopwatch.StartNew();
            while (store.State.Notes.Length == 0 && timeout.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(25);
            if (store.State.Notes is not [{ GroupId: not null, Files.Length: 2, Deadline: { } due }] ||
                due.LocalDateTime.TimeOfDay != new TimeSpan(16, 30, 0))
                throw new InvalidOperationException("Saved note, group or thumbnail attachment are missing.");
            await WaitForUi(browser, "Boolean(document.querySelector('.np-group-items .np-note'))", "group contains the saved note");
            await browser.ExecuteScriptAsync("document.querySelector('.np-group-toggle').click()");
            await WaitForUi(browser, "document.querySelector('.np-group-toggle').getAttribute('aria-expanded') === 'false'", "collapsed group");
            await browser.ExecuteScriptAsync("""
                (() => {
                    document.querySelector(".np-group-remove").click();
                    document.querySelector(".np-confirm form").requestSubmit();
                })();
                """);
            await WaitForUi(browser, "!document.querySelector('.np-group') && Boolean(document.querySelector('.np-note'))", "deleting a group preserves its note");
            await browser.ExecuteScriptAsync("""
                (() => {
                    document.querySelector(".np-add").click();
                    const form = document.querySelector(".np-editor");
                    form.elements.title.value = "Удалить в тесте";
                    form.requestSubmit();
                })();
                """);
            await WaitForUi(browser, "document.querySelectorAll('.np-note').length === 2", "second note saved");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const row = Array.from(document.querySelectorAll(".np-note-row"))
                        .find(item => item.querySelector(".np-note-head strong").textContent === "Удалить в тесте");
                    row.querySelector(".np-note-menu summary").click();
                    row.querySelector(".np-note-menu[open] .np-menu-remove").click();
                    document.querySelector(".np-confirm form").requestSubmit();
                })();
                """);
            await WaitForUi(browser, "document.querySelectorAll('.np-note').length === 1 && document.querySelector('.np-note').textContent.includes('Проверка редактора')", "note deletion");
            Console.WriteLine("Single-note editor checks passed; exercising list operations.");
            await CheckListOperations(browser);
            await CheckNotesOrganization(browser);
            Console.WriteLine("UI regressions: fixed thumbnails, isolated image zoom, split time, menu deletion and existing editor features passed.");
        }
        if (draft)
        {
            await browser.ExecuteScriptAsync("""
                (() => {
                    const title = document.querySelector('.np-editor').elements.title;
                    title.value = 'Во время записи';
                    title.dispatchEvent(new Event('input',{bubbles:true}));
                    title.form.requestSubmit();
                    title.value = 'Черновик после записи';
                    title.dispatchEvent(new Event('input',{bubbles:true}));
                })();
                """);
            await WaitForUi(browser, "!document.querySelector('.np-editor').inert && document.querySelector('.np-editor').elements.title.value === 'Черновик после записи'", "late edit preserved");
            await Task.Delay(750);
            if (store.ReadDraft() == null) throw new InvalidOperationException("Draft not persisted.");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const title = document.querySelector('.np-editor').elements.title;
                    title.value = 'Последняя правка';
                    title.dispatchEvent(new Event('input',{bubbles:true}));
                    const area = document.querySelector('.tiptap');
                    area.focus();
                    document.execCommand('insertText', false, 'Срочный текст');
                })();
                """);
        }
        if (restore)
        {
            await WaitForUi(browser, "document.querySelector('.np-editor').elements.title.value === 'Последняя правка' && document.querySelector('.tiptap').textContent.includes('Срочный текст') && document.querySelector('.np-thumb img')?.naturalWidth > 0", "restored draft fields and image");
            await browser.ExecuteScriptAsync("""
                (() => {
                    const title = document.querySelector('.np-editor').elements.title;
                    title.value = 'Проверка редактора';
                    title.dispatchEvent(new Event('input',{bubbles:true}));
                    title.form.requestSubmit();
                })();
                """);
            await WaitForUi(browser, "document.querySelector('.np-feedback').textContent === 'Сохранено'", "saving recovered draft");
            Console.WriteLine("Draft: edit during save, autosave, immediate close, reopen and attachment passed.");
        }
        if (stress)
        {
            for (int i = 0; i < 200; i++)
            {
                await browser.ExecuteScriptAsync("document.querySelector('.np-thumb').click()");
                await WaitForUi(browser, "document.querySelector('.np-viewer img').naturalWidth > 0", "image stress");
                await browser.ExecuteScriptAsync("document.querySelector('.np-view-close').click()");
            }
            Console.WriteLine("200 picture cycles passed.");
        }
        editor.Close();
        for (int wait = 0; wait < 200 && !editor.IsDisposed; wait++) await Task.Delay(30);
        if (!editor.IsDisposed) throw new InvalidOperationException("Editor did not finish draft flush.");
        await Task.Delay(120);
        return new WeakReference(editor);
    }

    private static async Task CheckListOperations(CoreWebView2 browser)
    {
        await browser.ExecuteScriptAsync("""
            (() => {
                document.querySelector(".np-group-add").click();
                const form = document.querySelector(".np-group-editor form");
                form.elements.groupName.value = "Приёмка";
                form.requestSubmit();
            })();
            """);
        await WaitForUi(browser, "Boolean(document.querySelector('.np-group'))", "destination group");
        await CreateListNote(browser, "Срочная проверка", "high", "2030-04-04");
        await CreateListNote(browser, "Обычная проверка", "low", "2030-04-01");
        await WaitForUi(browser, "document.querySelector('.np-note-count').textContent.trim() === '⋅ 3' && document.querySelector('.np-note').textContent.includes('Срочная проверка')",
            "overall count and priority sorting");
        var dragAccepted = await browser.ExecuteScriptAsync("""
            (() => {
                const card = document.querySelector(".np-note");
                const group = document.querySelector(".np-group");
                const data = new DataTransfer();
                card.dispatchEvent(new DragEvent("dragstart", {bubbles:true,cancelable:true,dataTransfer:data}));
                const hover = new DragEvent("dragover", {bubbles:true,cancelable:true,dataTransfer:data});
                group.dispatchEvent(hover);
                const highlighted = group.classList.contains("np-group-drop");
                group.dispatchEvent(new DragEvent("drop", {bubbles:true,cancelable:true,dataTransfer:data}));
                return hover.defaultPrevented && highlighted;
            })();
            """);
        if (dragAccepted != "true") throw new InvalidOperationException("Note drag did not activate its destination.");
        await WaitForUi(browser, "document.querySelector('.np-group .np-note')?.textContent.includes('Срочная проверка')",
            "dragged note persisted in group");
        await browser.ExecuteScriptAsync("""
            (() => {
                document.querySelector(".np-select-mode").click();
                for (const note of document.querySelectorAll(".np-note")) {
                    if (note.textContent.includes("ая проверка")) note.click();
                }
                const destination = document.querySelector(".np-batch-group");
                destination.selectedIndex = 2;
                destination.dispatchEvent(new Event("change"));
                document.querySelector(".np-batch-apply").click();
            })();
            """);
        await WaitForUi(browser, "document.querySelectorAll('.np-group .np-note').length === 2 && !document.querySelector('.np-list-feedback').textContent", "batch move without a persistent message");
        await browser.ExecuteScriptAsync("""
            (() => {
                const kind = document.querySelector(".np-batch-kind");
                kind.value = "priority";
                kind.dispatchEvent(new Event("change"));
                document.querySelector(".np-batch-priority").value = "low";
                document.querySelector(".np-batch-apply").click();
            })();
            """);
        await WaitForUi(browser, "document.querySelectorAll('.np-group .np-tag.low').length === 2", "batch priority");
        await browser.ExecuteScriptAsync("""
            (() => {
                const filter = document.querySelector(".np-priority-filter");
                filter.value = "low";
                filter.dispatchEvent(new Event("change"));
            })();
            """);
        await WaitForUi(browser, "document.querySelectorAll('.np-note').length === 2 && document.querySelector('.np-note-count').textContent.trim() === '⋅ 3'",
            "filtered results retain total count");
        await browser.ExecuteScriptAsync("""
            (() => {
                document.querySelector(".np-batch-delete").click();
                document.querySelector(".np-confirm form").requestSubmit();
            })();
            """);
        await WaitForUi(browser, "document.querySelectorAll('.np-note').length === 0 && document.querySelector('.np-note-count').textContent.trim() === '⋅ 1'",
            "batch deletion and live count");
        Console.WriteLine("Notes list: drag between groups, batch move/priority/delete, sorting, filter and count passed.");
    }

    private static async Task CheckNotesOrganization(CoreWebView2 browser)
    {
        await browser.ExecuteScriptAsync("""
            (() => {
                document.querySelector(".np-select-mode").click();
                const filter = document.querySelector(".np-priority-filter");
                filter.value = "";
                filter.dispatchEvent(new Event("change"));
                document.querySelector(".np-group-pin").click();
            })();
            """);
        await WaitForUi(browser, "Boolean(document.querySelector('.np-overdue-drawer + .np-pinned-group')) && document.querySelector('.np-top .np-trash-open').offsetHeight === document.querySelector('.np-top .np-add').offsetHeight", "pin directly below overdue drawer and equal header button heights");
        await browser.ExecuteScriptAsync("""
            (() => {
                document.querySelector(".np-add").click();
                const form = document.querySelector(".np-editor");
                const fields = form.elements;
                fields.title.value = "Истёкший тест";
                fields.deadline.value = "2020-03-20";
                fields.dueHour.value = "16";
                fields.dueMinute.value = "30";
                form.requestSubmit();
            })();
            """);
        await WaitForUi(browser, "document.querySelector('.np-note-count').textContent.trim() === '⋅ 2' && document.querySelectorAll('.np-note').length === 1 && document.querySelector('.np-overdue-drawer summary').textContent === 'Просроченные ⋅ 1'", "overdue note counted at the top");
        await browser.ExecuteScriptAsync("document.querySelector('.np-overdue-drawer summary').click()");
        await WaitForUi(browser, "document.querySelector('.np-overdue-items .np-note')?.textContent.includes('Истёкший тест')", "overdue drawer");
        await browser.ExecuteScriptAsync("""
            (() => {
                const row = document.querySelector(".np-overdue-items .np-note-row");
                row.querySelector("summary").click();
                row.querySelector(".np-menu-copy").click();
            })();
            """);
        await WaitForUi(browser, "document.querySelectorAll('.np-overdue-items .np-note').length === 2 && document.querySelector('.np-overdue-items').textContent.includes('Истёкший тест (копия)')", "copy from menu");
        await browser.ExecuteScriptAsync("""
            (() => {
                const row = Array.from(document.querySelectorAll(".np-note-row"))
                    .find(item => item.querySelector(".np-note-head strong").textContent === "Истёкший тест");
                row.querySelector("summary").click();
                row.querySelector(".np-menu-remove").click();
                document.querySelector(".np-confirm form").requestSubmit();
            })();
            """);
        await WaitForUi(browser, "document.querySelectorAll('.np-overdue-items .np-note').length === 1", "note moved to trash");
        await browser.ExecuteScriptAsync("document.querySelector('.np-trash-open').click()");
        await WaitForUi(browser, "document.querySelector('.np-trash').open && document.querySelector('.np-trash-body').textContent.includes('Истёкший тест')", "trash dialog");
        await browser.ExecuteScriptAsync("""
            Array.from(document.querySelectorAll(".np-trash-row")).find(row =>
                row.querySelector("span").textContent === "Истёкший тест").querySelector("button").click()
            """);
        await WaitForUi(browser, "document.querySelectorAll('.np-overdue-items .np-note').length === 2 && !Array.from(document.querySelectorAll('.np-trash-row span')).some(label => label.textContent === 'Истёкший тест')", "restoring into the overdue drawer");
        await browser.ExecuteScriptAsync("""
            (() => {
                document.querySelector(".np-trash-close").click();
                document.querySelector(".np-select-mode").click();
                document.querySelectorAll(".np-overdue-items .np-note").forEach(card => card.click());
                document.querySelector(".np-batch-delete").click();
                document.querySelector(".np-confirm form").requestSubmit();
            })();
            """);
        await WaitForUi(browser, "document.querySelector('.np-note-count').textContent.trim() === '⋅ 1'", "cleanup of overdue fixtures");
        Console.WriteLine("Notes organization: overdue drawer and count, icon pin and trash, copy and restore passed.");
    }

    private static async Task CreateListNote(CoreWebView2 browser, string title, string priority, string deadline)
    {
        var arguments = System.Text.Json.JsonSerializer.Serialize(new { title, priority, deadline }, NoteStore.Json);
        await browser.ExecuteScriptAsync($$"""
            (data => {
                document.querySelector(".np-add").click();
                const form = document.querySelector(".np-editor");
                form.elements.title.value = data.title;
                form.elements.priority.value = data.priority;
                form.elements.deadline.value = data.deadline;
                form.elements.dueHour.value = "16";
                form.elements.dueMinute.value = "00";
                form.requestSubmit();
            })({{arguments}});
            """);
        var encoded = System.Text.Json.JsonSerializer.Serialize(title);
        await WaitForUi(browser,
            $"Array.from(document.querySelectorAll('.np-note')).some(card => card.querySelector('strong').textContent === {encoded})",
            title + " saved");
    }

    // A real acknowledgement button must confirm only the occurrences represented by its card.
    private static void TestHourlyReminderWindow(string parent)
    {
        var store = new NoteStore(Path.Combine(parent, "hourly-window"));
        var now = DateTimeOffset.UtcNow;
        var hour = now.AddHours(2);
        store.Save(new NoteInput(null, "Проверка уведомления", "", "medium", hour.AddHours(1), now, [], 3, "hours"), now);
        var clock = now;
        using var window = new ReminderWindow(pending => store.Acknowledge(pending, clock), pending => store.AcknowledgeOverdue(pending, clock))
        {
            ShowInTaskbar = false, Opacity = 0
        };

        void ConfirmShownReminder()
        {
            window.ShowNotes(ReminderRow.For(store.Due(clock), [], clock));
            if (!window.Visible) window.Show();
            var card = window.Controls.Find("reminderRow", true).OfType<TableLayoutPanel>().Single();
            ((Button)card.GetControlFromPosition(1, 0)!).PerformClick();
        }

        ConfirmShownReminder();
        if (store.Due(now).Length != 0 || store.Due(hour).Single().Custom is not null)
            throw new InvalidOperationException("The earlier card did not acknowledge independently.");
        clock = hour;
        ConfirmShownReminder();
        if (store.Due(hour.AddDays(1)).Length != 0)
            throw new InvalidOperationException("The one-hour card did not acknowledge.");
        window.Complete();
        Console.WriteLine("One-hour reminder window: independent early and automatic acknowledgements passed.");
    }

    // Confirm collapsed overdue cards together and reload the saved state to check the scope.
    private static void TestAcknowledgeOverdue(string parent)
    {
        var now = DateTimeOffset.UtcNow;
        var folder = Path.Combine(parent, "overdue-window");
        Directory.CreateDirectory(folder);
        var notes = Enumerable.Range(0, 202).Select(index => new Note(
            Guid.NewGuid(), $"Тест {index}", "", "medium", now.AddDays(-2),
            index < 200 ? now.AddMinutes(-20) : now.AddMinutes(20), now.AddDays(-1), null, [], 1, "days")).ToArray();
        var statePath = Path.Combine(folder, "notes.json");
        File.WriteAllBytes(statePath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new NotesState(notes, [], 36, [], []), NoteStore.Json));
        var store = new NoteStore(folder);
        var all = store.Due(now);
        store.AcknowledgeOverdue(all.Where(item => item.Note.Deadline > now).ToArray(), now);
        if (all.Length != 202 || store.Due(now).Length != 202)
            throw new InvalidOperationException("The bulk command accepted upcoming tasks.");

        ReminderWindow? active = null;
        using var window = new ReminderWindow(_ => throw new InvalidOperationException("Unexpected individual confirmation."), batch =>
        {
            if (batch.Length != 200) throw new InvalidOperationException("The bulk action missed collapsed cards.");
            store.AcknowledgeOverdue(batch, now);
            active!.ShowNotes(ReminderRow.For(store.Due(now), [], now));
        }) { ShowInTaskbar = false, Opacity = 0 };
        active = window;
        window.ShowNotes(ReminderRow.For(all, [], now));
        window.Show();
        var button = (Button)window.Controls.Find("acknowledgeOverdue", true).Single();
        if (button.Text != "Получить все" || window.Controls.Find("overdueExtra", true).Single().Visible)
            throw new InvalidOperationException("Invalid bulk button or collapsed drawer.");
        button.PerformClick();

        var reloaded = new NoteStore(folder);
        var upcoming = notes.Skip(200).Select(note => note.Id).ToHashSet();
        if (reloaded.State.Notes.Count(note => note.Acknowledged == now && note.HourAcknowledged == now) != 200 ||
            !upcoming.SetEquals(reloaded.Due(now).Select(item => item.Note.Id)) ||
            window.Controls.Find("acknowledgeOverdue", true).Length != 0 ||
            !window.Controls.Find("upcomingToggle", true).Single().Visible)
            throw new InvalidOperationException("The bulk confirmation failed to persist or altered the upcoming group.");
        window.Complete();
        Console.WriteLine("Bulk acknowledgement: 200 overdue cards confirmed, 2 upcoming reminders preserved.");
    }

    private static void TestReminderWindow(Note note)
    {
        var now = DateTimeOffset.UtcNow;
        var group = new NoteGroup(Guid.NewGuid(), "Проверка группы", false);
        var rows = ReminderRow.For([
            new(note with { Deadline = now.AddHours(1), GroupId = group.Id, Priority = "high" }, null, now),
            new(note with { Deadline = now.AddMinutes(-1), GroupId = null, Priority = "low" }, null, now.AddHours(-1))
        ], [group], now);
        using var window = new ReminderWindow(_ => { }, _ => { }) { ShowInTaskbar = false, Opacity = 0 };
        window.ShowNotes(rows);
        window.Show();
        var header = window.Controls.Find("reminderHeader", true).Single();
        using (var pixels = new Bitmap(header.Width, header.Height))
        {
            header.DrawToBitmap(pixels, new Rectangle(Point.Empty, pixels.Size));
            var expected = ReminderWindow.Surface.ToArgb();
            if (pixels.GetPixel(3, header.Height / 2).ToArgb() != expected ||
                pixels.GetPixel(header.Width - 4, header.Height / 2).ToArgb() != expected ||
                pixels.GetPixel(header.Width / 2, 4).ToArgb() != expected)
                throw new InvalidOperationException("The notification header has uneven background colors.");
        }
        using (var outline = new Bitmap(window.Width, window.Height))
        {
            window.DrawToBitmap(outline, new Rectangle(Point.Empty, outline.Size));
            var x = outline.Width / 2;
            var y = outline.Height / 2;
            bool HasStroke(IEnumerable<Point> points) => points.Any(point => outline.GetPixel(point.X, point.Y).R >= 80);
            var offset = Enumerable.Range(0, window.Padding.Left);
            if (!HasStroke(offset.Select(distance => new Point(distance, y))) ||
                !HasStroke(offset.Select(distance => new Point(outline.Width - 1 - distance, y))) ||
                !HasStroke(offset.Select(distance => new Point(x, distance))) ||
                !HasStroke(offset.Select(distance => new Point(x, outline.Height - 1 - distance))))
                throw new InvalidOperationException("Part of the notification perimeter is missing.");
            var cornerDepth = Math.Max(5, (int)Math.Round(9d * window.DeviceDpi / 96d));
            var diagonal = Enumerable.Range(1, cornerDepth);
            if (!HasStroke(diagonal.Select(i => new Point(i, i))) ||
                !HasStroke(diagonal.Select(i => new Point(outline.Width - 1 - i, i))) ||
                !HasStroke(diagonal.Select(i => new Point(i, outline.Height - 1 - i))) ||
                !HasStroke(diagonal.Select(i => new Point(outline.Width - 1 - i, outline.Height - 1 - i))))
                throw new InvalidOperationException("The rounded notification contour is missing a corner.");
        }
        var bounds = Screen.FromControl(window).Bounds;
        if (window.Bounds != ReminderWindow.CenterIn(bounds, window.Size) ||
            window.FormBorderStyle != FormBorderStyle.None || window.Region is null || !window.TopMost ||
            window.Controls.Find("reminderHeading", true).Length != 2)
            throw new InvalidOperationException("Reminder window was not centered.");
        var statuses = window.Controls.Find("deliveryStatus", true).Cast<Label>().ToArray();
        var groups = window.Controls.Find("groupName", true).Cast<Label>().ToArray();
        var priorities = window.Controls.Find("priority", true).Cast<Label>().ToArray();
        if (!statuses.Select(label => label.Text).SequenceEqual(["Просрочено", "В срок"]) ||
            !groups.Select(label => label.Text).SequenceEqual(["Без группы", group.Name]) ||
            !priorities.Select(label => label.Text).SequenceEqual(["Низкий", "Высокий"]))
            throw new InvalidOperationException("Reminder window metadata did not match the two tasks.");
        var screen = Screen.FromControl(window);
        var area = screen.WorkingArea;
        if (area.Width - window.Width > 60 && area.Height - window.Height > 60)
        {
            var original = window.Location;
            var start = new Point(original.X + 26, original.Y + 12);
            var moved = new Point(start.X + 30, start.Y + 20);
            window.BeginWindowDrag(start);
            window.MoveWindowDrag(moved);
            window.EndWindowDrag(moved);
            var destination = window.Location;
            window.ShowNotes(rows);
            window.PositionOnMonitor();
            if (destination == original || window.Location != destination || !window.TopMost)
                throw new InvalidOperationException("A moved notification re-centered or lost topmost state.");
        }
        window.Complete();
        Console.WriteLine("Native reminder: continuous perimeter, centered startup, movable topmost window and reminder labels passed.");
    }

    private static async Task TestGroupedReminders(Note template)
    {
        var now = DateTimeOffset.UtcNow;
        var priorities = new[] { "medium", "high", "low", "high", "medium" };
        var minutes = new[] { 70, 90, 15, 25, 30 };
        var notes = (from overdue in new[] { true, false }
                     from index in Enumerable.Range(0, 5)
                     select template with
                     {
                         Id = Guid.NewGuid(), Title = $"{(overdue ? "Поздно" : "В срок")} {index}",
                         Priority = priorities[index], Deadline = now.AddMinutes(minutes[index] * (overdue ? -1 : 1))
                     }).ToArray();
        ReminderWindow? active = null;
        using var window = new ReminderWindow(note =>
        {
            notes = notes.Where(item => item.Id != note.Note.Id).ToArray();
            active!.ShowNotes(ReminderRow.For(notes.Select(item => new DueReminder(item, now, null)), [], now));
        }, _ => throw new InvalidOperationException("Unexpected bulk confirmation.")) { ShowInTaskbar = false, Opacity = 0 };
        active = window;
        window.ShowNotes(ReminderRow.For(notes.Select(item => new DueReminder(item, now, null)), [], now));
        window.Show();
        Control Find(string name) => window.Controls.Find(name, true).Single();
        if (!window.Controls.Find("noteTitle", true).Select(label => label.Text).SequenceEqual(["Поздно 1", "В срок 3"]) ||
            !Find("upcomingToggle").Text.Contains("И ещё 4 задачи") || !Find("overdueToggle").Text.Contains("И ещё 4 задачи"))
            throw new InvalidOperationException("The 5+5 groups did not initially show one sorted lead each.");
        var collapsedHeight = window.Height;
        var lead = window.Controls.Find("reminderRow", true).First();
        int outerResizes = 0;
        int fullRedraws = 0;
        window.SizeChanged += (_, _) => outerResizes++;
        window.Invalidated += (_, args) =>
        {
            if (args.InvalidRect.Contains(window.ClientRectangle)) fullRedraws++;
        };
        ((Button)Find("upcomingToggle")).PerformClick();
        var afterClick = outerResizes;
        await Task.Delay(260);
        if (outerResizes != afterClick || afterClick > 1)
            throw new InvalidOperationException("The outer window was resized during the drawer animation.");
        if (afterClick > 0 && fullRedraws == 0)
            throw new InvalidOperationException("The original frame was not invalidated after opening a drawer.");
        var expandedHeight = window.Height;
        var extra = (ReminderViewport)Find("upcomingExtra");
        var card = extra.Content.Controls[0];
        if (extra.Content.Controls.Count != 3 || extra.ScrollRange <= 0 ||
            Math.Abs(extra.Height - card.Height * 1.5) > 2 || expandedHeight - collapsedHeight > extra.Height + 2 ||
            !extra.Content.Controls.Cast<ReminderCard>().OrderBy(row => row.Top)
                .Select(row => row.Controls.Find("noteTitle", true).Single().Text).SequenceEqual(["В срок 1", "В срок 4", "В срок 0"]) ||
            !ReferenceEquals(lead, window.Controls.Find("reminderRow", true).First()))
            throw new InvalidOperationException("The upcoming drawer is not sorted and bounded to 1.5 cards.");
        extra.ScrollTo(card.Height);
        if (extra.Offset <= 0 || card.Top != -extra.Offset || extra.Content.Height != extra.Height)
            throw new InvalidOperationException("Drawer failed to scroll inside its fixed-size content panel.");
        ((Button)Find("overdueToggle")).PerformClick();
        await Task.Delay(260);
        if (((ReminderViewport)Find("overdueExtra")).Content.Controls.Count != 3 || !window.TopMost)
            throw new InvalidOperationException("The two drawers are not independent.");
        var firstUpcoming = window.Controls.Find("reminderRow", true).Cast<TableLayoutPanel>()
            .First(row => row.Controls.Find("noteTitle", true).Single().Text == "В срок 3");
        ((Button)firstUpcoming.GetControlFromPosition(1, 0)!).PerformClick();
        if (notes.Length != 9 || window.Controls.Find("noteTitle", true).Any(label => label.Text == "В срок 3") ||
            ((ReminderViewport)Find("upcomingExtra")).Content.Controls.Count != 3)
            throw new InvalidOperationException("Acknowledgement did not promote the next upcoming task.");
        var redrawsBeforeClosing = fullRedraws;
        var resizesBeforeClosing = outerResizes;
        ((Button)Find("upcomingToggle")).PerformClick();
        await Task.Delay(260);
        if (((ReminderViewport)Find("upcomingExtra")).Visible ||
            outerResizes - resizesBeforeClosing > 1 ||
            (outerResizes > resizesBeforeClosing && fullRedraws == redrawsBeforeClosing))
            throw new InvalidOperationException("Closing a drawer left an invalid native frame.");
        window.Complete();
        Console.WriteLine("Grouped reminders: 5+5, priority and due-date order, independent scrolling drawers, and acknowledgement passed.");
    }

    // Exercise the 3,999-row drawer through large scroll jumps and verify reused buttons confirm the current row.
    private static async Task TestReminderVirtualization(Note template)
    {
        const int count = 4000;
        var now = DateTimeOffset.UtcNow;
        var rows = ReminderRow.For(Enumerable.Range(0, count).Select(index => new DueReminder(template with
        {
            Id = Guid.NewGuid(), Title = $"Тест {index}", Priority = "medium", Deadline = now.AddMinutes(index - count)
        }, now, null)), [], now);
        DueReminder? confirmed = null;
        int bulkCount = 0;
        using var window = new ReminderWindow(reminder => confirmed = reminder, batch => bulkCount = batch.Length)
        {
            ShowInTaskbar = false, Opacity = 0
        };
        window.ShowNotes(rows);
        window.Show();
        ReminderViewport Drawer() => (ReminderViewport)window.Controls.Find("overdueExtra", true).Single();
        Button Toggle() => (Button)window.Controls.Find("overdueToggle", true).Single();
        if (Drawer().Content.Controls.Count != 0)
            throw new InvalidOperationException("A collapsed drawer materialized cards.");

        Toggle().PerformClick();
        await Task.Delay(260);
        var drawer = Drawer();
        var first = (ReminderCard)drawer.Content.Controls[0];
        var stride = first.Height + first.Margin.Bottom;
        if (drawer.ScrollRange + drawer.Height != (count - 1) * stride || drawer.Content.Height != drawer.Height)
            throw new InvalidOperationException("The virtual scroll extent does not cover the full reminder group.");

        var cards = drawer.Content.Controls.OfType<ReminderCard>().ToHashSet();
        foreach (var offset in new[] { stride / 2, 1500 * stride, 2900 * stride + stride / 2, drawer.ScrollRange })
        {
            drawer.ScrollTo(offset);
            cards.UnionWith(drawer.Content.Controls.OfType<ReminderCard>());
            if (drawer.Offset != offset || cards.Count > 5)
                throw new InvalidOperationException("Scrolling exceeded the visible card and buffer bound.");
        }

        window.ShowNotes(rows);
        drawer = Drawer();
        if (drawer.Offset != drawer.ScrollRange || drawer.Content.Controls.Count > 5)
            throw new InvalidOperationException("Refreshing an open drawer lost the scroll position or exceeded the card bound.");
        drawer.ScrollTo(0);
        drawer.ScrollTo(drawer.ScrollRange);
        var last = drawer.Content.Controls.OfType<ReminderCard>().Single(card => card.Visible && card.TabIndex == count - 2);
        if (last.Controls.Find("noteTitle", true).Single().Text != $"Тест {count - 1}")
            throw new InvalidOperationException("The end of the drawer did not show the last sorted reminder.");
        ((Button)last.GetControlFromPosition(1, 0)!).PerformClick();
        ((Button)window.Controls.Find("acknowledgeOverdue", true).Single()).PerformClick();
        if (confirmed?.Note.Id != rows[^1].Note.Id || bulkCount != count)
            throw new InvalidOperationException("A recycled button confirmed the wrong reminder or the bulk action omitted virtual rows.");

        Toggle().PerformClick();
        await Task.Delay(260);
        Toggle().PerformClick();
        await Task.Delay(260);
        if (drawer.Offset != drawer.ScrollRange || drawer.Content.Controls.Count > 5)
            throw new InvalidOperationException("Reopening the drawer lost the scroll position or exceeded the card bound.");
        window.Complete();
        Console.WriteLine("Virtual reminders: 3,999 drawer rows, at most 5 native cards, restored scroll and confirmation passed.");
    }

    // Use a real path-backed DOM File without touching the user's desktop or clipboard.
    private static async Task TestLocalDrop(CoreWebView2 browser, string path)
    {
        await browser.ExecuteScriptAsync("window.testFile = document.createElement('input'); testFile.type='file'; testFile.hidden=true; document.body.append(testFile);");
        var node = await browser.CallDevToolsProtocolMethodAsync("Runtime.evaluate", """{"expression":"window.testFile"}""");
        using var result = System.Text.Json.JsonDocument.Parse(node);
        var objectId = result.RootElement.GetProperty("result").GetProperty("objectId").GetString();
        await browser.CallDevToolsProtocolMethodAsync("DOM.setFileInputFiles",
            System.Text.Json.JsonSerializer.Serialize(new { objectId, files = new[] { path } }));
        await browser.ExecuteScriptAsync("""
            (() => {
              const data = new DataTransfer();
              data.items.add(testFile.files[0]);
              document.querySelector('.np-rich-wrap').dispatchEvent(new DragEvent('drop', {bubbles:true,cancelable:true,dataTransfer:data}));
              testFile.remove();
              delete window.testFile;
            })()
            """);
        await WaitForUi(browser, "document.querySelector('.np-files .np-file')?.textContent === 'test-document.txt'", "path-backed file drop");
        Console.WriteLine("WebView2: path-backed local document drop passed.");
    }

    // All long-running measurements use only the synthetic profile, never the active user directory.
    private static async Task RunLoad(NoteStore store, string directory, bool soak)
    {
        var now = DateTimeOffset.UtcNow;
        using var reminders = new ReminderWindow(_ => { }, _ => { }) { ShowInTaskbar = false, Opacity = 0 };
        var rows = ReminderRow.For(Enumerable.Range(0, 100).Select(i => store.State.Notes[0] with
        {
            Id = Guid.NewGuid(), Title = $"Тест {i}", Deadline = now.AddMinutes(i - 50), Reminder = now.AddHours(-2)
        }).Select(note => new DueReminder(note, now, null)), [], now);
        var elapsed = Stopwatch.StartNew();
        reminders.ShowNotes(rows);
        reminders.Show();
        foreach (var name in new[] { "upcomingToggle", "overdueToggle" })
            ((Button)reminders.Controls.Find(name, true).Single()).PerformClick();
        await Task.Delay(500);
        var activeCards = reminders.Controls.Find("reminderRow", true).Length;
        if (activeCards is < 4 or > 12) throw new InvalidOperationException("Unexpected materialized reminder card count.");
        Console.WriteLine($"100 reminders expanded with {activeCards} cards in {elapsed.ElapsedMilliseconds}ms including 500ms animation wait; DPI {reminders.DeviceDpi}.");
        reminders.Complete();
        using var editor = new EditorWindow(store, directory, () => {}) { ShowInTaskbar = false, Opacity = 0 };
        editor.Show();
        var browser = await editor.Ready.WaitAsync(TimeSpan.FromSeconds(25));
        await WaitForUi(browser, "document.querySelector('.np-thumb img')?.naturalWidth > 0", "load monitor");
        Console.WriteLine($"Runtime {browser.Environment.BrowserVersionString}");
        var duration = soak ? TimeSpan.FromHours(24) : TimeSpan.FromSeconds(12);
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < duration)
        {
            var processes = browser.Environment.GetProcessInfos().Select(info => (int)info.ProcessId).Append(Environment.ProcessId).Distinct().ToArray();
            long memory = 0, cpu = 0, privateBytes = 0;
            var details = new List<string>();
            int handles = 0, gdi = 0;
            foreach (var id in processes)
            {
                try
                {
                    using var process = Process.GetProcessById(id);
                    memory += process.WorkingSet64;
                    var committed = process.PrivateMemorySize64;
                    privateBytes += committed;
                    details.Add($"{id}:{committed}");
                    cpu += (long)process.TotalProcessorTime.TotalMilliseconds;
                    handles += process.HandleCount;
                    gdi += GetGuiResources(process.Handle, 0);
                }
                catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {}
            }
            var disk = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(path =>
            {
                try { return new FileInfo(path).Length; } catch (IOException) { return 0L; }
            });
            Console.WriteLine($"t={clock.Elapsed.TotalSeconds:F0}s processes={processes.Length} ws={memory} handles={handles} gdi={gdi} cpu_ms={cpu} disk={disk} private={privateBytes} pid_private={string.Join(",", details)}");
            await Task.Delay(soak ? 60000 : 3000);
        }
        editor.Close();
        for (int wait = 0; wait < 200 && !editor.IsDisposed; wait++) await Task.Delay(30);
        if (!editor.IsDisposed) throw new InvalidOperationException("Monitor editor close failed.");
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetGuiResources(IntPtr process, int flag);

    private static async Task WaitForUi(CoreWebView2 browser, string predicate, string subject)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (await browser.ExecuteScriptAsync(predicate) == "true") return;
            await Task.Delay(35);
        }
        throw new InvalidOperationException("UI regression: " + subject);
    }
}
