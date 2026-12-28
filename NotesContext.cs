using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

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
        TryCleanup();
        _menu.Items.Add("Открыть заметки", null, (_, _) => OpenEditor());
        _menu.Items.Add("Выход", null, (_, _) => RequestExit());
        _tray = new NotifyIcon { Text = "Заметки", Icon = NotesIcon.Shared, ContextMenuStrip = _menu, Visible = true };
        _tray.DoubleClick += (_, _) => OpenEditor();
        _timer.Tick += (_, _) => CheckReminders();
        _timer.Start();
        OpenEditor();
        CheckReminders();
        if (_store.RecoveredFromBackup)
            _tray.ShowBalloonTip(10000, "Заметки", "Хранилище восстановлено из резервной копии. Проверьте последние изменения.", ToolTipIcon.Warning);
    }

    private void TryCleanup()
    {
        try { _store.CleanupDraftFiles(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    // Do not stop reminders until the editor confirms that its draft is safe.
    private void RequestExit()
    {
        if (_editor is null) { ExitThread(); return; }
        var editor = _editor;
        editor.FormClosed -= FinishExit;
        editor.FormClosed += FinishExit;
        editor.Close();
    }

    private void FinishExit(object? sender, FormClosedEventArgs args) => ExitThread();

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
        editor.CloseFailed += () => editor.FormClosed -= FinishExit;
        editor.FormClosed += (_, _) =>
        {
            _editor = null;
            TryCleanup();
        };
        editor.Show();
    }

    /// <summary>Checks every overdue reminder and schedules the next wake-up with a bounded clock check.</summary>
    private void CheckReminders()
    {
        var now = DateTimeOffset.UtcNow;
        var due = _store.Due(now, out var next);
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
            _reminder.PositionOnMonitor();
            return;
        }
        _shown = rows;
        if (_reminder is null || _reminder.IsDisposed) _reminder = new ReminderWindow(Acknowledge, AcknowledgeOverdue);
        _reminder.ShowNotes(rows);
        if (!_reminder.Visible) _reminder.Show();
    }

    private void Acknowledge(DueReminder reminder) =>
        ConfirmReminders(now => _store.Acknowledge(reminder, now));

    private void AcknowledgeOverdue(DueReminder[] reminders) =>
        ConfirmReminders(now => _store.AcknowledgeOverdue(reminders, now));

    // Refresh the native window after storage confirms the acknowledgement or reports a failure.
    private void ConfirmReminders(Action<DateTimeOffset> persist)
    {
        try { persist(DateTimeOffset.UtcNow); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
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

internal sealed record ReminderRow(DueReminder Reminder, string Group, bool Overdue)
{
    internal Note Note => Reminder.Note;

    internal static ReminderRow[] For(IEnumerable<DueReminder> due, NoteGroup[] groups, DateTimeOffset now)
    {
        var byId = groups.ToDictionary(group => group.Id, group => group.Name);
        return due.Select(reminder => new ReminderRow(reminder,
            reminder.Note.GroupId is { } id && byId.TryGetValue(id, out var name) ? name : "Без группы",
            reminder.Note.Deadline is { } deadline && deadline <= now)).ToArray();
    }

    internal string Status => Overdue ? "Просрочено" : "В срок";
    internal static ReminderRow[] Order(IEnumerable<ReminderRow> rows) => rows
        .OrderBy(row => row.Note.Priority switch { "high" => 0, "medium" => 1, _ => 2 })
        .ThenBy(row => row.Note.Deadline ?? DateTimeOffset.MaxValue)
        .ThenBy(row => row.Note.Id).ToArray();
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
        Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, GrowStyle = TableLayoutPanelGrowStyle.FixedSize,
        Margin = Padding.Empty
    };
    private readonly ReminderViewport _viewport = new() { Dock = DockStyle.Fill };
    private Panel _list => _viewport.Content;
    private readonly System.Windows.Forms.Timer _animation = new() { Interval = 15 };
    private readonly System.Diagnostics.Stopwatch _animationClock = new();
    private readonly TableLayoutPanel _header = new()
    {
        Name = "reminderHeader",
        Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty,
        BackColor = Surface
    };
    private readonly Action<DueReminder> _acknowledge;
    private readonly Action<DueReminder[]> _acknowledgeOverdue;
    private readonly Font _windowFont = new("Segoe UI", 10);
    private readonly Font _titleFont = new("Segoe UI", 10, FontStyle.Bold);
    private readonly Font _headlineFont = new("Segoe UI", 14, FontStyle.Bold);
    private bool _canClose;
    private const int CardHeight = 108;
    private const int ExtraHeight = CardHeight * 3 / 2;
    private ReminderRow[] _rows = [];
    private readonly Dictionary<bool, bool> _expanded = new() { [true] = false, [false] = false };
    private readonly Dictionary<bool, int> _drawerHeight = new() { [true] = 0, [false] = 0 };
    private bool _animatedGroup;
    private int _animationFrom;
    private int _animationTo;
    private Size _windowRegionSize;
    private int _windowRegionDiameter;
    private const uint KeepZOrder = 0x0004;
    private const uint NoActivate = 0x0010;
    private const uint DiscardPreviousPixels = 0x0100;
    private int _lastDpi;
    private bool _positionChosen;
    private Point? _dragStart;
    private Point _windowStart;

    internal ReminderWindow(Action<DueReminder> acknowledge, Action<DueReminder[]> acknowledgeOverdue)
    {
        _acknowledge = acknowledge;
        _acknowledgeOverdue = acknowledgeOverdue;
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
        SetStyle(ControlStyles.ResizeRedraw, true);
        _header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        _header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var product = Line("productName", "Заметки", Color.WhiteSmoke);
        product.Font = _titleFont;
        var notice = Line("reminderCaption", "Напоминание", Color.Silver);
        notice.TextAlign = ContentAlignment.MiddleRight;
        _header.Controls.Add(product, 0, 0);
        _header.Controls.Add(notice, 1, 0);
        AttachWindowDrag(_header);
        AttachWindowDrag(product);
        AttachWindowDrag(notice);
        _header.Paint += (_, args) =>
        {
            using var divider = new Pen(Color.FromArgb(57, 57, 57));
            var bottom = _header.ClientSize.Height - 1;
            args.Graphics.DrawLine(divider, 0, bottom, _header.ClientSize.Width - 1, bottom);
        };
        _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _layout.Controls.Add(_header, 0, 0);
        _layout.Controls.Add(_viewport, 0, 1);
        Controls.Add(_layout);
        _animation.Tick += (_, _) => AnimateDrawer();
        Shown += (_, _) => PositionOnMonitor();
        DpiChanged += (_, _) => BeginInvoke((Action)(() => PositionOnMonitor()));
    }

    internal static Rectangle CenterIn(Rectangle bounds, Size desired)
    {
        var width = Math.Clamp(desired.Width, 1, Math.Max(bounds.Width, 1));
        var height = Math.Clamp(desired.Height, 1, Math.Max(bounds.Height, 1));
        return new Rectangle(bounds.Left + (bounds.Width - width) / 2, bounds.Top + (bounds.Height - height) / 2, width, height);
    }

    private static Rectangle KeepOnScreen(Rectangle bounds, Rectangle window)
    {
        var size = CenterIn(bounds, window.Size).Size;
        return new Rectangle(Math.Clamp(window.X, bounds.Left, bounds.Right - size.Width),
            Math.Clamp(window.Y, bounds.Top, bounds.Bottom - size.Height), size.Width, size.Height);
    }

    internal static Size MeasuredSize(int height, int dpi) =>
        new((int)Math.Round(470 * (dpi / 96d)), (int)Math.Round(height * (dpi / 96d)));

    internal void PositionOnMonitor(Screen? destination = null)
    {
        if (IsDisposed || _dragStart is not null) return;
        var screen = destination ?? (Visible ? Screen.FromControl(this) : Screen.FromPoint(Cursor.Position));
        var height = 78;
        foreach (var group in _rows.GroupBy(row => row.Overdue))
        {
            height += 36 + CardHeight + 8;
            // Reserve the entire drawer at once. Resizing the top-level rounded HWND on every tick flickers.
            if (group.Count() > 1) height += 30 + (_expanded[group.Key] || _drawerHeight[group.Key] > 0 ? ExtraHeight : 0);
        }
        var size = MeasuredSize(height, DeviceDpi);
        var target = _positionChosen ? KeepOnScreen(screen.WorkingArea, new Rectangle(Location, size)) : CenterIn(screen.Bounds, size);
        ApplyWindowBounds(target);
        if (_lastDpi != DeviceDpi)
        {
            _lastDpi = DeviceDpi;
            ResizeRowsForDpi();
        }
    }

    private void ApplyWindowBounds(Rectangle target)
    {
        if (Bounds == target) return;
        if (Size == target.Size)
        {
            Location = target.Location;
            return;
        }

        // Copying the client surface during a resize can preserve pixels from the previous rounded frame.
        if (!IsHandleCreated || !SetWindowPos(Handle, IntPtr.Zero, target.X, target.Y, target.Width, target.Height,
                KeepZOrder | NoActivate | DiscardPreviousPixels))
            Bounds = target;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    internal void ShowNotes(ReminderRow[] due)
    {
        _animation.Stop();
        foreach (var group in _drawerHeight.Keys.ToArray()) _drawerHeight[group] = _expanded[group] ? ExtraHeight : 0;
        _rows = due;
        RenderGroups();
    }

    private void RenderGroups()
    {
        var scroll = _list.Controls.OfType<ReminderViewport>().ToDictionary(panel => panel.Name, panel => panel.Offset);
        PositionOnMonitor();
        _list.SuspendLayout();
        try
        {
            foreach (var old in _list.Controls.Cast<Control>().ToArray()) old.Dispose();
            foreach (var overdue in new[] { true, false })
            {
                var rows = ReminderRow.Order(_rows.Where(row => row.Overdue == overdue));
                if (rows.Length == 0) continue;
                var key = overdue ? "overdue" : "upcoming";
                _list.Controls.Add(CreateGroupHeader(overdue, rows));
                _list.Controls.Add(CreateCard(rows[0]));
                if (rows.Length <= 1) continue;
                var toggle = new Button
                {
                    Name = key + "Toggle", Text = _expanded[overdue] ? "▾  Свернуть" : MoreCaption(rows.Length - 1),
                    FlatStyle = FlatStyle.Flat, BackColor = Surface, ForeColor = Color.Gainsboro,
                    TextAlign = ContentAlignment.MiddleLeft, Margin = Padding.Empty
                };
                toggle.FlatAppearance.BorderSize = 0;
                var extra = new ReminderViewport(virtualDrawer: true) { Name = key + "Extra", Height = 0, Visible = false };
                extra.SetCards(rows.AsMemory(1), () => new ReminderCard(_titleFont, _acknowledge), ResizeCardForDpi);
                toggle.Click += (_, _) => ToggleDrawer(overdue, toggle, rows.Length - 1);
                _list.Controls.Add(toggle);
                _list.Controls.Add(extra);
                if (_expanded[overdue])
                {
                    extra.Height = ScaleToMonitor(ExtraHeight);
                    extra.Visible = true;
                }
            }
            // Keep initial keyboard focus on an individual action, before the bulk action in tab order.
            if (_list.Controls["overdueGroupHeader"] is { } header) header.TabIndex = _list.Controls.Count;
            ResizeRowsForDpi();
        }
        finally { _list.ResumeLayout(); }
        foreach (var extra in _list.Controls.OfType<ReminderViewport>())
            if (scroll.TryGetValue(extra.Name, out var y)) extra.ScrollTo(y);
    }

    // The overdue header captures the entire group, including cards in a closed drawer.
    private Control CreateGroupHeader(bool overdue, ReminderRow[] rows)
    {
        var title = Line("reminderHeading", overdue ? "Срок истёк" : "Приближается дедлайн", Color.WhiteSmoke);
        title.Text += $" ⋅ {rows.Length}";
        title.Font = _headlineFont;
        if (!overdue)
        {
            title.Dock = DockStyle.None;
            return title;
        }

        var header = new TableLayoutPanel
        {
            Name = "overdueGroupHeader", ColumnCount = 2, RowCount = 1, Margin = Padding.Empty
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        var button = new RoundedReminderButton
        {
            Name = "acknowledgeOverdue", Text = "Получить все", AccessibleName = "Подтвердить все просроченные напоминания",
            BackColor = Surface, Margin = Padding.Empty, Anchor = AnchorStyles.Right
        };
        button.Click += (_, _) => _acknowledgeOverdue(rows.Select(row => row.Reminder).ToArray());
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(button, 1, 0);
        return header;
    }

    private void ToggleDrawer(bool overdue, Button toggle, int count)
    {
        if (_animation.Enabled && _animatedGroup != overdue)
            SetDrawerHeight(_animatedGroup, _animationTo);
        _positionChosen = true;
        _animatedGroup = overdue;
        _expanded[overdue] = !_expanded[overdue];
        toggle.Text = _expanded[overdue] ? "▾  Свернуть" : MoreCaption(count);
        _animationFrom = _drawerHeight[overdue];
        _animationTo = _expanded[overdue] ? ExtraHeight : 0;
        PositionOnMonitor();
        _animationClock.Restart();
        _animation.Start();
    }

    private void AnimateDrawer()
    {
        var time = Math.Min(1, _animationClock.Elapsed.TotalMilliseconds / 175);
        var eased = 1 - Math.Pow(1 - time, 3);
        SetDrawerHeight(_animatedGroup, (int)Math.Round(_animationFrom + (_animationTo - _animationFrom) * eased));
        if (time >= 1)
        {
            _animation.Stop();
            PositionOnMonitor();
        }
    }

    private void SetDrawerHeight(bool overdue, int height)
    {
        if (_drawerHeight[overdue] == height) return;
        _drawerHeight[overdue] = height;
        var extra = (ReminderViewport?)_list.Controls[(overdue ? "overdue" : "upcoming") + "Extra"];
        if (extra is not null)
        {
            extra.Height = ScaleToMonitor(height);
            extra.Visible = height > 0;
        }
        _viewport.UpdateViewport();
    }

    private static string MoreCaption(int count)
    {
        var word = count % 100 is >= 11 and <= 14 ? "задач" : (count % 10) switch
        {
            1 => "задача", 2 or 3 or 4 => "задачи", _ => "задач"
        };
        return $"▸  И ещё {count} {word}";
    }

    private ReminderCard CreateCard(ReminderRow reminder)
    {
        var card = new ReminderCard(_titleFont, _acknowledge);
        card.Bind(reminder);
        return card;
    }

    private void AttachWindowDrag(Control header)
    {
        header.Cursor = Cursors.SizeAll;
        header.MouseDown += (_, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            BeginWindowDrag(header.PointToScreen(args.Location));
            header.Capture = true;
        };
        header.MouseMove += (_, args) => MoveWindowDrag(header.PointToScreen(args.Location));
        header.MouseUp += (_, args) =>
        {
            if (args.Button != MouseButtons.Left) return;
            EndWindowDrag(header.PointToScreen(args.Location));
            header.Capture = false;
        };
        header.MouseCaptureChanged += (_, _) =>
        {
            if (!header.Capture) EndWindowDrag(Cursor.Position);
        };
    }

    internal void BeginWindowDrag(Point pointer)
    {
        _dragStart = pointer;
        _windowStart = Location;
    }

    internal void MoveWindowDrag(Point pointer)
    {
        if (_dragStart is not { } start || pointer == start && !_positionChosen) return;
        var location = new Point(_windowStart.X + pointer.X - start.X, _windowStart.Y + pointer.Y - start.Y);
        if (location == Location) return;
        _positionChosen = true;
        Location = location;
    }

    internal void EndWindowDrag(Point pointer)
    {
        if (_dragStart is null) return;
        MoveWindowDrag(pointer);
        _dragStart = null;
        if (_positionChosen) PositionOnMonitor(Screen.FromPoint(pointer));
    }

    internal static Label Line(string name, string text, Color color) => new()
    {
        Name = name, Text = text, ForeColor = color, AutoEllipsis = true, UseMnemonic = false,
        TextAlign = ContentAlignment.MiddleLeft, Dock = DockStyle.Fill, Margin = Padding.Empty
    };

    private int ScaleToMonitor(int value) => (int)Math.Round(value * (DeviceDpi / 96d));

    private void ResizeRowsForDpi()
    {
        // Keep child window rectangles clear of the curved part of the border.
        Padding = new Padding(Math.Max(8, ScaleToMonitor(8)));
        _layout.RowStyles[0].Height = ScaleToMonitor(44);
        _header.Padding = new Padding(ScaleToMonitor(15), 0, ScaleToMonitor(15), 1);
        _list.Padding = new Padding(ScaleToMonitor(15), 0, ScaleToMonitor(15), ScaleToMonitor(12));
        foreach (Control control in _list.Controls)
        {
            if (control is Label) control.Height = ScaleToMonitor(36);
            if (control is TableLayoutPanel { Name: "overdueGroupHeader" } header)
            {
                header.Height = ScaleToMonitor(36);
                header.ColumnStyles[1].Width = ScaleToMonitor(115);
                header.GetControlFromPosition(1, 0)!.Size = new Size(ScaleToMonitor(115), ScaleToMonitor(30));
            }
            if (control is Button) control.Height = ScaleToMonitor(30);
            if (control is ReminderViewport drawer)
            {
                drawer.SetCardMetrics(ScaleToMonitor(CardHeight), ScaleToMonitor(8));
                control.Height = ScaleToMonitor(_drawerHeight[control.Name == "overdueExtra"]);
            }
            if (control is ReminderCard card) ResizeCardForDpi(card);
        }
        _viewport.UpdateViewport();
        foreach (var extra in _list.Controls.OfType<ReminderViewport>()) extra.UpdateViewport();
        UpdateWindowCorners();
    }

    // Apply the window's DPI to both lead cards and the reusable drawer cards.
    private void ResizeCardForDpi(ReminderCard row)
    {
        row.Height = ScaleToMonitor(CardHeight);
        row.Padding = new Padding(ScaleToMonitor(9), ScaleToMonitor(4), ScaleToMonitor(9), ScaleToMonitor(4));
        row.Margin = new Padding(0, 0, 0, ScaleToMonitor(8));
        row.ColumnStyles[1].Width = ScaleToMonitor(106);
        if (row.GetControlFromPosition(1, 0) is Button button)
            button.Size = new Size(ScaleToMonitor(99), ScaleToMonitor(34));
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateWindowCorners();
        Invalidate(invalidateChildren: true);
    }

    private void UpdateWindowCorners()
    {
        if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
        var diameter = ScaleToMonitor(29);
        if (_windowRegionSize == ClientSize && _windowRegionDiameter == diameter) return;
        _windowRegionSize = ClientSize;
        _windowRegionDiameter = diameter;
        using var shape = ReminderCard.RoundedPath(ClientSize, diameter);
        var previous = Region;
        Region = new Region(shape);
        previous?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (ClientSize.Width < 2 || ClientSize.Height < 2) return;
        var inset = ContourInset;
        var interior = new Size(ClientSize.Width - 2 * inset, ClientSize.Height - 2 * inset);
        if (interior.Width < 2 || interior.Height < 2) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var outline = ReminderCard.RoundedPath(interior, ScaleToMonitor(29) - 2 * inset);
        using var translation = new Matrix();
        translation.Translate(inset, inset);
        outline.Transform(translation);
        using var ink = new Pen(Color.FromArgb(133, 133, 133), Math.Max(1.5f, 1.5f * DeviceDpi / 96f));
        e.Graphics.DrawPath(ink, outline);
    }

    // Keep the entire stroke inside the rounded window region and outside the child panels.
    private int ContourInset => Math.Max(1, ScaleToMonitor(1));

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
            _animation.Dispose();
            _windowFont.Dispose();
            _titleFont.Dispose();
            _headlineFont.Dispose();
        }
    }
}

/// <summary>Shows one reminder and can be rebound when a drawer scrolls to another row.</summary>
internal sealed class ReminderCard : TableLayoutPanel
{
    internal static readonly Color CardSurface = Color.FromArgb(42, 42, 42);
    private readonly Label _group = ReminderWindow.Line("groupName", "", Color.Silver);
    private readonly Label _title = ReminderWindow.Line("noteTitle", "", Color.WhiteSmoke);
    private readonly Label _deadline = ReminderWindow.Line("deadline", "", Color.Silver);
    private readonly Label _priority = new()
    {
        Name = "priority", AutoSize = true, Padding = new Padding(5, 0, 5, 0), Margin = new Padding(0, 0, 8, 0)
    };
    private readonly Label _status = new() { Name = "deliveryStatus", AutoSize = true, Margin = Padding.Empty };
    private readonly RoundedReminderButton _button = new()
    {
        Text = "Получено", Width = 99, Height = 34, Anchor = AnchorStyles.Right
    };
    private ReminderRow? _row;

    internal ReminderCard(Font titleFont, Action<DueReminder> acknowledge)
    {
        BackColor = CardSurface;
        DoubleBuffered = true;
        Name = "reminderRow";
        ColumnCount = 2;
        RowCount = 1;
        Height = 108;
        Margin = new Padding(0, 0, 0, 8);
        Padding = new Padding(9, 4, 9, 4);
        ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 106));
        RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var details = new TableLayoutPanel { ColumnCount = 1, RowCount = 4, Dock = DockStyle.Fill, Margin = Padding.Empty };
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 20));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 23));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 23));
        details.Controls.Add(_group, 0, 0);
        _title.Font = titleFont;
        details.Controls.Add(_title, 0, 1);
        var tags = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        tags.Controls.Add(_priority);
        tags.Controls.Add(_status);
        details.Controls.Add(tags, 0, 2);
        details.Controls.Add(_deadline, 0, 3);
        _button.Click += (_, _) =>
        {
            if (_row is { } row) acknowledge(row.Reminder);
        };
        _button.Enter += (_, _) =>
        {
            Control subject = this;
            for (Control? parent = Parent; parent is not null; parent = parent.Parent)
            {
                if (parent is not ReminderViewport viewport) continue;
                viewport.Reveal(subject);
                subject = viewport;
            }
        };
        Controls.Add(details, 0, 0);
        Controls.Add(_button, 1, 0);
    }

    // Update every data-dependent field, including the target of the action button.
    internal void Bind(ReminderRow row)
    {
        _row = row;
        _group.Text = row.Group;
        _title.Text = row.Note.Title;
        _deadline.Text = $"Дедлайн · {row.Note.Deadline?.ToLocalTime():dd.MM.yyyy HH:mm}";
        (_priority.Text, _priority.BackColor, _priority.ForeColor) = row.Priority;
        _status.Text = row.Status;
        _status.ForeColor = row.StatusColor;
    }

    // Only visible actions join native tab order. Move focus away before a button is repurposed.
    internal void SetInView(bool inView, Control scrollbar)
    {
        _button.TabStop = inView;
        if (inView) return;
        if (_button.Capture) _button.Capture = false;
        if (_button.Focused) scrollbar.Focus();
    }

    // Retain the native controls for reuse without exposing the old record to an action.
    internal void HideForReuse(Control scrollbar)
    {
        SetInView(false, scrollbar);
        Visible = false;
        _row = null;
    }

    internal bool FocusAction() => _button.Focus();

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if ((keyData & (Keys.KeyCode | Keys.Control | Keys.Alt)) == Keys.Tab &&
            Parent?.Parent is ReminderViewport viewport &&
            viewport.MoveCardFocus(this, (keyData & Keys.Shift) != 0))
            return true;
        return base.ProcessDialogKey(keyData);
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
