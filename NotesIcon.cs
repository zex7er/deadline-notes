namespace DeadlineNotes;

internal static class NotesIcon
{
    internal static readonly Icon Shared = Load();

    private static Icon Load()
    {
        using var resource = typeof(NotesIcon).Assembly.GetManifestResourceStream("DeadlineNotes.Notes.ico")
            ?? throw new InvalidOperationException("The application icon is missing.");
        using var icon = new Icon(resource, SystemInformation.IconSize);
        return (Icon)icon.Clone();
    }
}
