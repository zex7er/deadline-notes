namespace DeadlineNotes;

internal sealed class NotesContext : ApplicationContext
{
    private readonly NoteStore _store;
    private readonly string _directory;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 2000 };
    private EditorWindow? _editor;
    private ReminderWindow? _reminder;
    private string? _shown;

    internal NotesContext(NoteStore store, string directory)
    {
        _store = store;
        _directory = directory;
        _store.CleanupDraftFiles();
        _menu.Items.Add("Открыть заметки", null, (_, _) => OpenEditor());
        _menu.Items.Add("Выход", null, (_, _) => ExitThread());
        _tray = new NotifyIcon { Text = "Заметки", Icon = SystemIcons.Application, ContextMenuStrip = _menu, Visible = true };
        _tray.DoubleClick += (_, _) => OpenEditor();
        _timer.Tick += (_, _) => CheckReminders();
        _timer.Start();
        OpenEditor();
        CheckReminders();
    }

    private void OpenEditor()
    {
        if (_editor is { IsDisposed: false })
        {
            if (_editor.WindowState == FormWindowState.Minimized) _editor.WindowState = FormWindowState.Normal;
            _editor.Activate();
            return;
        }
        var editor = new EditorWindow(_store, _directory, CheckReminders);
        _editor = editor;
        editor.FormClosed += (_, _) =>
        {
            _editor = null;
            try { _store.CleanupDraftFiles(); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        };
        editor.Show();
    }

    /// <summary>Checks every overdue reminder and schedules the next wake-up with a bounded clock check.</summary>
    private void CheckReminders()
    {
        var now = DateTimeOffset.UtcNow;
        var due = _store.Due(now);
        var next = _store.State.Notes
            .Where(note => note.Acknowledged is null && note.Reminder > now)
            .Select(note => note.Reminder)
            .Min();
        _timer.Interval = next is { } time
            ? (int)Math.Clamp(Math.Ceiling((time - now).TotalMilliseconds), 200, 15_000)
            : 15_000;
        if (due.Length == 0)
        {
            _reminder?.Complete();
            _reminder = null;
            _shown = null;
            return;
        }
        var key = string.Join('|', due.Select(note => $"{note.Id}:{note.Reminder:O}:{note.Deadline:O}:{note.Title}"));
        if (key == _shown && _reminder is { IsDisposed: false }) return;
        _shown = key;
        if (_reminder is null || _reminder.IsDisposed) _reminder = new ReminderWindow(Acknowledge);
        _reminder.ShowNotes(due);
        if (!_reminder.Visible) _reminder.Show();
    }

    private void Acknowledge(Note note)
    {
        if (note.Reminder is not { } expected) return;
        try { _store.Acknowledge(note.Id, expected, DateTimeOffset.UtcNow); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("Подтверждение не удалось сохранить. Напоминание остаётся открытым.", "Заметки");
        }
        CheckReminders();
    }

    protected override void ExitThreadCore()
    {
        _timer.Stop();
        _tray.Visible = false;
        _editor?.Close();
        _reminder?.Complete();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _tray.Dispose();
            _menu.Dispose();
            _editor?.Dispose();
            _reminder?.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class ReminderWindow : Form
{
    private static readonly Color Surface = Color.FromArgb(38, 38, 38);
    private static readonly Color Card = Color.FromArgb(48, 48, 48);
    private readonly FlowLayoutPanel _list = new() { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
    private readonly Action<Note> _acknowledge;
    private readonly Font _windowFont = new("Segoe UI", 10);
    private bool _canClose;

    internal ReminderWindow(Action<Note> acknowledge)
    {
        _acknowledge = acknowledge;
        Text = "Заметки · Напоминания";
        Width = 410;
        Height = 228;
        TopMost = true;
        MaximizeBox = false;
        MinimizeBox = false;
        ControlBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Surface;
        ForeColor = Color.WhiteSmoke;
        Font = _windowFont;
        Controls.Add(_list);
    }

    internal void ShowNotes(Note[] due)
    {
        Height = Math.Min(460, 54 + 82 * Math.Min(due.Length, 5));
        var work = Screen.PrimaryScreen?.WorkingArea ?? Screen.FromControl(this).WorkingArea;
        Location = new Point(Math.Max(work.Left, work.Right - Width - 15), Math.Max(work.Top, work.Bottom - Height - 15));
        _list.SuspendLayout();
        try
        {
            foreach (var old in _list.Controls.Cast<Control>().ToArray()) old.Dispose();
            foreach (var note in due)
            {
                var row = new Panel { Width = 360, Height = 70, Margin = new Padding(7, 5, 0, 0), BackColor = Card };
                var summary = new Label
                {
                    Text = note.Title.Replace("&", "&&") + Environment.NewLine + $"Дедлайн · {note.Deadline?.ToLocalTime():dd.MM.yyyy HH:mm}",
                    AutoEllipsis = true, Location = new Point(9, 8), Size = new Size(239, 51)
                };
                var button = new Button
                {
                    Text = "Получено", Location = new Point(255, 18), Size = new Size(95, 32),
                    FlatStyle = FlatStyle.Flat, BackColor = Color.WhiteSmoke, ForeColor = Surface
                };
                button.Click += (_, _) => _acknowledge(note);
                row.Controls.Add(summary);
                row.Controls.Add(button);
                _list.Controls.Add(row);
            }
        }
        finally { _list.ResumeLayout(); }
    }

    internal void Complete()
    {
        _canClose = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_canClose && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _windowFont.Dispose();
    }
}
