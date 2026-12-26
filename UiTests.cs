using System.Diagnostics;
using System.Drawing.Imaging;
using Microsoft.Web.WebView2.Core;

namespace DeadlineNotes;

internal static class UiTests
{
    internal static int Run()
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
                var references = new List<WeakReference>();
                long baseline = 0;
                var samples = new List<long>();
                for (var index = 0; index < 14; index++)
                {
                    references.Add(await Cycle(store, directory, index == 0));
                    if (index is 3 or 8 or 13)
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
                var retained = references.Count(reference => reference.IsAlive);
                Console.WriteLine($"UI: 14 WebView2 cycles; retained editor windows: {retained}; managed bytes: {string.Join(", ", samples)}");
                if (retained > 2 || samples[^1] - baseline > 2_000_000)
                    throw new InvalidOperationException("Managed retention exceeded the smoke-test threshold.");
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

    private static async Task<WeakReference> Cycle(NoteStore store, string directory, bool write)
    {
        var imagePath = Path.Combine(directory, "test-image.png");
        var documentPath = Path.Combine(directory, "test-document.txt");
        var exportPath = Path.Combine(directory, "exported-image.png");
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
            write ? () => [imagePath, documentPath, Path.Combine(directory, "missing-file.txt")] : null,
            write ? new AttachmentUiTestHooks(path => handedToWindows = path, () => exportPath, bitmap => copiedImage = bitmap.Size) : null)
        {
            ShowInTaskbar = false, Opacity = 0,
            StartPosition = FormStartPosition.Manual, Location = new Point(-1600, 0)
        };
        editor.Show();
        var browser = await editor.Ready.WaitAsync(TimeSpan.FromSeconds(25));
        if (await browser.ExecuteScriptAsync("Boolean(document.querySelector('.tiptap[contenteditable]'))") != "true")
            throw new InvalidOperationException("Tiptap did not initialize.");
        if (write)
        {
            await browser.ExecuteScriptAsync("document.querySelector('.np-file').click()");
            await WaitForUi(browser,
                "document.querySelector('.np-thumb img')?.naturalWidth > 0 && document.querySelector('.np-images .np-attachment').offsetWidth === 112 && document.querySelector('.np-thumb img').offsetHeight === 62 && document.querySelector('.np-feedback').textContent.includes('missing-file.txt')",
                "file-picker response, partial failure and thumbnail");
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
            if (!File.ReadAllBytes(imagePath).SequenceEqual(File.ReadAllBytes(exportPath)))
                throw new InvalidOperationException("Export changed original picture bytes.");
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
                    document.querySelector(".np-note-menu summary").click();
                    document.querySelector(".np-note-menu[open] .np-menu-remove").click();
                    document.querySelector(".np-confirm form").requestSubmit();
                })();
                """);
            await WaitForUi(browser, "document.querySelectorAll('.np-note').length === 1 && document.querySelector('.np-note').textContent.includes('Проверка редактора')", "note deletion");
            Console.WriteLine("UI regressions: fixed thumbnails, isolated image zoom, split time, menu deletion and existing editor features passed.");
        }
        editor.Close();
        await Task.Delay(120);
        return new WeakReference(editor);
    }

    private static void TestReminderWindow(Note note)
    {
        var now = DateTimeOffset.UtcNow;
        var group = new NoteGroup(Guid.NewGuid(), "Проверка группы", false);
        var rows = ReminderRow.For([
            note with { Deadline = now.AddHours(1), GroupId = group.Id, Priority = "high" },
            note with { Deadline = now.AddMinutes(-1), GroupId = null, Priority = "low" }
        ], [group], now);
        using var window = new ReminderWindow(_ => { }) { ShowInTaskbar = false, Opacity = 0 };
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
        var bounds = Screen.FromControl(window).Bounds;
        if (window.Bounds != ReminderWindow.CenterIn(bounds, window.Size) ||
            window.FormBorderStyle != FormBorderStyle.None || window.Region is null ||
            window.Controls.Find("reminderHeading", true).Single().Text != "Приближается дедлайн")
            throw new InvalidOperationException("Reminder window was not centered.");
        var statuses = window.Controls.Find("deliveryStatus", true).Cast<Label>().ToArray();
        var groups = window.Controls.Find("groupName", true).Cast<Label>().ToArray();
        var priorities = window.Controls.Find("priority", true).Cast<Label>().ToArray();
        if (!statuses.Select(label => label.Text).SequenceEqual(["В срок", "Просрочено"]) ||
            !groups.Select(label => label.Text).SequenceEqual([group.Name, "Без группы"]) ||
            !priorities.Select(label => label.Text).SequenceEqual(["Высокий", "Низкий"]))
            throw new InvalidOperationException("Reminder window metadata did not match the two tasks.");
        window.Complete();
        Console.WriteLine("Native reminder: uniform header background, centered window, group, priority and status labels passed.");
    }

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
