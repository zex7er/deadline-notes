using System.Diagnostics;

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
        using var editor = new EditorWindow(store, directory, () => { })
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
            await browser.ExecuteScriptAsync("""
                (() => {
                    const form = document.querySelector("form");
                    form.elements.title.value = "Проверка редактора";
                    form.elements.title.dispatchEvent(new Event("input", { bubbles: true }));
                    form.requestSubmit();
                })();
                """);
            var timeout = Stopwatch.StartNew();
            while (store.State.Notes.Length == 0 && timeout.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(25);
            if (store.State.Notes.Length == 0) throw new InvalidOperationException("No saved note from the editor.");
        }
        editor.Close();
        await Task.Delay(120);
        return new WeakReference(editor);
    }
}
