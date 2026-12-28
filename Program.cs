namespace DeadlineNotes;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--self-test"])
        {
            try { SourceTests.Run(); Environment.ExitCode = StoreTests.Run(); }
            catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
        }
        else if (args is ["--stress-test"] or ["--soak-test"])
            Environment.ExitCode = UiTests.Run(stress: true, soak: args[0] == "--soak-test");
        else if (args is ["--ui-self-test"])
            Environment.ExitCode = UiTests.Run();
        else
        {
            using var instance = new Mutex(true, @"Local\DeadlineNotes.1", out var ownsInstance);
            if (!ownsInstance)
            {
                MessageBox.Show("Заметки уже работают. Откройте их из системного трея.", "Заметки");
                return;
            }

            ApplicationConfiguration.Initialize();
            try
            {
                var location = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeadlineNotes");
                using var context = new NotesContext(new NoteStore(location), location);
                Application.Run(context);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidDataException)
            {
                MessageBox.Show("Не удалось открыть локальное хранилище заметок. Существующие данные не заменены.", "Заметки",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
