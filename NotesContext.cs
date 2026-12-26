using System.Drawing.Drawing2D;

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
    private ReminderRow[] _shown = [];

    internal NotesContext(NoteStore store, string directory)
    {
        _store = store;
        _directory = directory;
        _store.CleanupDraftFiles();
        _menu.Items.Add("Открыть заметки", null, (_, _) => OpenEditor());
        _menu.Items.Add("Выход", null, (_, _) => ExitThread());
        _tray = new NotifyIcon { Text = "Заметки", Icon = NotesIcon.Shared, ContextMenuStrip = _menu, Visible = true };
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
            .Concat(due.Where(note => note.Deadline > now).Select(note => note.Deadline))
            .Min();
        _timer.Interval = next is { } time
            ? (int)Math.Clamp(Math.Ceiling((time - now).TotalMilliseconds), 200, 15_000)
            : 15_000;
        if (due.Length == 0)
        {
            _reminder?.Complete();
            _reminder = null;
            _shown = [];
            return;
        }
        var rows = ReminderRow.For(due, _store.State.Groups, now);
        if (_reminder is { IsDisposed: false } && rows.SequenceEqual(_shown))
        {
            _reminder.CenterOnMonitor();
            return;
        }
        _shown = rows;
        if (_reminder is null || _reminder.IsDisposed) _reminder = new ReminderWindow(Acknowledge);
        _reminder.ShowNotes(rows);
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

internal sealed record ReminderRow(Note Note, string Group, bool Overdue)
{
    internal static ReminderRow[] For(Note[] due, NoteGroup[] groups, DateTimeOffset now)
    {
        var byId = groups.ToDictionary(group => group.Id, group => group.Name);
        return due.Select(note => new ReminderRow(note,
            note.GroupId is { } id && byId.TryGetValue(id, out var name) ? name : "Без группы",
            note.Deadline is { } deadline && deadline <= now)).ToArray();
    }

    internal string Status => Overdue ? "Просрочено" : "В срок";
    internal Color StatusColor => Overdue ? Color.FromArgb(251, 129, 139) : Color.FromArgb(155, 223, 175);
    internal (string Text, Color Background, Color Foreground) Priority => Note.Priority switch
    {
        "high" => ("Высокий", Color.FromArgb(72, 43, 51), Color.FromArgb(243, 180, 192)),
        "low" => ("Низкий", Color.FromArgb(35, 58, 48), Color.FromArgb(172, 217, 188)),
        _ => ("Средний", Color.FromArgb(65, 51, 32), Color.FromArgb(239, 208, 154))
    };
}

internal sealed class ReminderWindow : Form
{
    internal static readonly Color Surface = Color.FromArgb(37, 37, 37);
    private readonly TableLayoutPanel _layout = new()
    {
        Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, GrowStyle = TableLayoutPanelGrowStyle.FixedSize,
        Margin = Padding.Empty
    };
    private readonly FlowLayoutPanel _list = new()
    {
        Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
        WrapContents = false, AutoScroll = true, Margin = Padding.Empty
    };
    private readonly TableLayoutPanel _header = new()
    {
        Name = "reminderHeader",
        Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty,
        BackColor = Surface
    };
    private readonly Label _headline = new() { Name = "reminderHeading", Text = "Приближается дедлайн" };
    private readonly Action<Note> _acknowledge;
    private readonly Font _windowFont = new("Segoe UI", 10);
    private readonly Font _titleFont = new("Segoe UI", 10, FontStyle.Bold);
    private readonly Font _headlineFont = new("Segoe UI", 14, FontStyle.Bold);
    private bool _canClose;
    private int _rowCount = 1;
    private int _lastDpi;

    internal ReminderWindow(Action<Note> acknowledge)
    {
        _acknowledge = acknowledge;
        Text = "Заметки · Напоминания";
        Icon = NotesIcon.Shared;
        Width = 540;
        Height = 178;
        TopMost = true;
        MaximizeBox = false;
        MinimizeBox = false;
        ControlBox = false;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Surface;
        ForeColor = Color.WhiteSmoke;
        Font = _windowFont;
        DoubleBuffered = true;
        _header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var product = Line("productName", "Заметки", Color.WhiteSmoke);
        product.Font = _titleFont;
        var notice = Line("reminderCaption", "Напоминание", Color.Silver);
        notice.TextAlign = ContentAlignment.MiddleRight;
        _header.Controls.Add(product, 0, 0);
        _header.Controls.Add(notice, 1, 0);
        _header.Paint += (_, args) =>
        {
            using var divider = new Pen(Color.FromArgb(57, 57, 57));
            var bottom = _header.ClientSize.Height - 1;
            args.Graphics.DrawLine(divider, 0, bottom, _header.ClientSize.Width - 1, bottom);
        };
        _headline.Dock = DockStyle.Fill;
        _headline.Margin = Padding.Empty;
        _headline.Font = _headlineFont;
        _headline.TextAlign = ContentAlignment.MiddleLeft;
        _headline.AutoEllipsis = true;
        _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        _layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _layout.Controls.Add(_header, 0, 0);
        _layout.Controls.Add(_headline, 0, 1);
        _layout.Controls.Add(_list, 0, 2);
        Controls.Add(_layout);
        _list.ClientSizeChanged += (_, _) => FitRows();
        Shown += (_, _) => CenterOnMonitor();
        DpiChanged += (_, _) => BeginInvoke((Action)CenterOnMonitor);
    }

    internal static Rectangle CenterIn(Rectangle bounds, Size desired)
    {
        var width = Math.Clamp(desired.Width, 1, Math.Max(bounds.Width, 1));
        var height = Math.Clamp(desired.Height, 1, Math.Max(bounds.Height, 1));
        return new Rectangle(bounds.Left + (bounds.Width - width) / 2, bounds.Top + (bounds.Height - height) / 2, width, height);
    }

    internal void CenterOnMonitor()
    {
        if (IsDisposed) return;
        var screen = Visible ? Screen.FromControl(this) : Screen.FromPoint(Cursor.Position);
        var centered = CenterIn(screen.Bounds, new Size(ScaleToMonitor(470),
            ScaleToMonitor(Math.Min(540, 100 + 116 * Math.Min(_rowCount, 5)))));
        if (Bounds != centered) Bounds = centered;
        if (_lastDpi != DeviceDpi)
        {
            _lastDpi = DeviceDpi;
            ResizeRowsForDpi();
        }
    }

    internal void ShowNotes(ReminderRow[] due)
    {
        _rowCount = due.Length;
        _headline.Text = due.All(reminder => reminder.Overdue) ? "Срок истёк" : "Приближается дедлайн";
        CenterOnMonitor();
        _list.SuspendLayout();
        try
        {
            foreach (var old in _list.Controls.Cast<Control>().ToArray()) old.Dispose();
            foreach (var reminder in due)
            {
                var note = reminder.Note;
                var row = new ReminderCard
                {
                    Name = "reminderRow", ColumnCount = 2, RowCount = 1, Height = 108,
                    Margin = new Padding(0, 0, 0, 8), Padding = new Padding(9, 4, 9, 4)
                };
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 106));
                row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                var details = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill, Margin = Padding.Empty };
                details.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
                details.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
                details.RowStyles.Add(new RowStyle(SizeType.Percent, 23));
                details.RowStyles.Add(new RowStyle(SizeType.Percent, 23));
                details.Controls.Add(Line("groupName", reminder.Group, Color.Silver), 0, 0);
                var title = Line("noteTitle", note.Title, Color.WhiteSmoke);
                title.Font = _titleFont;
                details.Controls.Add(title, 0, 1);
                var tags = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
                var (priorityName, background, foreground) = reminder.Priority;
                tags.Controls.Add(new Label
                {
                    Name = "priority", Text = priorityName, ForeColor = foreground, BackColor = background,
                    AutoSize = true, Padding = new Padding(5, 0, 5, 0), Margin = new Padding(0, 0, 8, 0)
                });
                tags.Controls.Add(new Label { Name = "deliveryStatus", Text = reminder.Status, ForeColor = reminder.StatusColor, AutoSize = true, Margin = Padding.Empty });
                details.Controls.Add(tags, 0, 2);
                details.Controls.Add(Line("deadline", $"Дедлайн · {note.Deadline?.ToLocalTime():dd.MM.yyyy HH:mm}", Color.Silver), 0, 3);
                var button = new RoundedReminderButton { Text = "Получено", Width = 99, Height = 34, Anchor = AnchorStyles.Right };
                button.Click += (_, _) => _acknowledge(note);
                row.Controls.Add(details, 0, 0);
                row.Controls.Add(button, 1, 0);
                _list.Controls.Add(row);
            }
            ResizeRowsForDpi();
        }
        finally { _list.ResumeLayout(); }
    }

    private static Label Line(string name, string text, Color color) => new()
    {
        Name = name, Text = text, ForeColor = color, AutoEllipsis = true, UseMnemonic = false,
        TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill, Margin = Padding.Empty
    };

    private int ScaleToMonitor(int value) => (int)Math.Round(value * (DeviceDpi / 96d));

    private void ResizeRowsForDpi()
    {
        Padding = new Padding(1);
        _layout.RowStyles[0].Height = ScaleToMonitor(44);
        _layout.RowStyles[1].Height = ScaleToMonitor(44);
        _header.Padding = new Padding(ScaleToMonitor(15), 0, ScaleToMonitor(15), 1);
        _headline.Padding = new Padding(ScaleToMonitor(15), 0, ScaleToMonitor(15), 0);
        _list.Padding = new Padding(ScaleToMonitor(15), 0, ScaleToMonitor(15), ScaleToMonitor(12));
        foreach (var row in _list.Controls.OfType<TableLayoutPanel>())
        {
            row.Height = ScaleToMonitor(108);
            row.Padding = new Padding(ScaleToMonitor(9), ScaleToMonitor(4), ScaleToMonitor(9), ScaleToMonitor(4));
            row.Margin = new Padding(0, 0, 0, ScaleToMonitor(8));
            row.ColumnStyles[1].Width = ScaleToMonitor(106);
            if (row.GetControlFromPosition(1, 0) is Button button)
                button.Size = new Size(ScaleToMonitor(99), ScaleToMonitor(34));
        }
        FitRows();
        UpdateWindowCorners();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateWindowCorners();
    }

    private void UpdateWindowCorners()
    {
        if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
        using var shape = ReminderCard.RoundedPath(ClientSize, ScaleToMonitor(29));
        var previous = Region;
        Region = new Region(shape);
        previous?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var outline = ReminderCard.RoundedPath(ClientSize, ScaleToMonitor(29));
        using var ink = new Pen(Color.FromArgb(89, 89, 89));
        e.Graphics.DrawPath(ink, outline);
    }

    private void FitRows()
    {
        var width = Math.Max(1, _list.ClientSize.Width - _list.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
        foreach (Control row in _list.Controls)
            if (row.Width != width) row.Width = width;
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
        if (disposing)
        {
            _windowFont.Dispose();
            _titleFont.Dispose();
            _headlineFont.Dispose();
        }
    }
}

internal sealed class ReminderCard : TableLayoutPanel
{
    internal static readonly Color CardSurface = Color.FromArgb(42, 42, 42);

    internal ReminderCard()
    {
        BackColor = CardSurface;
        DoubleBuffered = true;
    }

    internal static GraphicsPath RoundedPath(Size size, int diameter)
    {
        var path = new GraphicsPath();
        diameter = Math.Min(diameter, Math.Min(size.Width, size.Height) - 1);
        if (diameter < 2)
        {
            path.AddRectangle(new Rectangle(Point.Empty, size));
            return path;
        }
        var right = size.Width - diameter - 1;
        var bottom = size.Height - diameter - 1;
        path.AddArc(0, 0, diameter, diameter, 180, 90);
        path.AddArc(right, 0, diameter, diameter, 270, 90);
        path.AddArc(right, bottom, diameter, diameter, 0, 90);
        path.AddArc(0, bottom, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        e.Graphics.Clear(ReminderWindow.Surface);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var contour = RoundedPath(ClientSize, (int)Math.Round(16 * (DeviceDpi / 96d)));
        using var fill = new SolidBrush(CardSurface);
        using var border = new Pen(Color.FromArgb(65, 65, 65));
        e.Graphics.FillPath(fill, contour);
        e.Graphics.DrawPath(border, contour);
    }
}

internal sealed class RoundedReminderButton : Button
{
    internal RoundedReminderButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        ForeColor = Color.FromArgb(32, 32, 32);
        BackColor = ReminderCard.CardSurface;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
        using var shape = ReminderCard.RoundedPath(ClientSize, (int)Math.Round(18 * (DeviceDpi / 96d)));
        e.Graphics.FillPath(ClientRectangle.Contains(PointToClient(Cursor.Position)) ? Brushes.White : Brushes.WhiteSmoke, shape);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -5, -5), ForeColor, Color.WhiteSmoke);
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }
}
