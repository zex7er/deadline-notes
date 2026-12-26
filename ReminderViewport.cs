using System.Drawing.Drawing2D;

namespace DeadlineNotes;

/// <summary>Scrolls reminder cards behind a narrow, dark scrollbar without native white track chrome.</summary>
internal sealed class ReminderViewport : Panel
{
    private readonly ScrollThumb _track;
    internal FlowLayoutPanel Content { get; }
    internal int Offset { get; private set; }
    internal int ScrollRange => Math.Max(0, Content.Height - ClientSize.Height);

    internal ReminderViewport()
    {
        DoubleBuffered = true;
        Margin = Padding.Empty;
        BackColor = ReminderWindow.Surface;
        Content = new CardFlow(this) { FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
        _track = new ScrollThumb(this);
        Controls.Add(Content);
        Controls.Add(_track);
        _track.BringToFront();
    }

    internal void UpdateViewport()
    {
        var children = Content.Controls.Cast<Control>().Where(card => card.Visible || IsVisibleWhenParentShows(card)).ToArray();
        var height = Content.Padding.Vertical + children.Sum(card => card.Height + card.Margin.Vertical);
        var trackWidth = height > ClientSize.Height ? Math.Max(8, (int)Math.Round(9 * DeviceDpi / 96d)) : 0;
        var width = Math.Max(1, ClientSize.Width - trackWidth);
        Content.SuspendLayout();
        try
        {
            foreach (var card in children)
            {
                var cardWidth = Math.Max(1, width - Content.Padding.Horizontal - card.Margin.Horizontal);
                if (card.Width != cardWidth) card.Width = cardWidth;
            }
            Content.Size = new Size(width, Math.Max(height, ClientSize.Height));
        }
        finally { Content.ResumeLayout(); }
        _track.Bounds = new Rectangle(width, 0, trackWidth, ClientSize.Height);
        _track.Visible = trackWidth != 0;
        ScrollTo(Offset);
    }

    // Visible is inherited; while a window is hidden its children still need their initial layout.
    private bool IsVisibleWhenParentShows(Control child) => !Visible && (child is not ReminderViewport drawer || drawer.Height > 0);

    internal void ScrollTo(int value)
    {
        Offset = Math.Clamp(value, 0, ScrollRange);
        if (Content.Top != -Offset) Content.Top = -Offset;
        _track.Invalidate();
    }

    internal void Reveal(Control child)
    {
        var y = PointToClient(child.PointToScreen(Point.Empty)).Y + Offset;
        if (y < Offset) ScrollTo(y);
        else if (y + child.Height > Offset + ClientSize.Height) ScrollTo(y + child.Height - ClientSize.Height);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Content is not null && _track is not null) UpdateViewport();
    }

    private bool Wheel(int delta)
    {
        if (ScrollRange == 0) return false;
        ScrollTo(Offset - (int)Math.Round(delta * 0.6));
        return true;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (Wheel(e.Delta) && e is HandledMouseEventArgs handled) handled.Handled = true;
        base.OnMouseWheel(e);
    }

    private sealed class CardFlow(ReminderViewport owner) : FlowLayoutPanel
    {
        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (owner.Wheel(e.Delta) && e is HandledMouseEventArgs handled) handled.Handled = true;
            base.OnMouseWheel(e);
        }
    }

    private sealed class ScrollThumb : Control
    {
        private readonly ReminderViewport _owner;
        private int _grab;

        internal ScrollThumb(ReminderViewport owner)
        {
            _owner = owner;
            AccessibleName = "Прокрутка напоминаний";
            AccessibleRole = AccessibleRole.ScrollBar;
            SetStyle(ControlStyles.Selectable | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            TabStop = true;
        }

        private Rectangle Thumb()
        {
            var height = Math.Clamp(Height * Height / Math.Max(1, _owner.Content.Height), Math.Min(18, Height), Height);
            var y = _owner.ScrollRange > 0 ? (int)((long)(Height - height) * _owner.Offset / _owner.ScrollRange) : 0;
            return new Rectangle(2, y, Math.Max(1, Width - 3), height);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(ReminderWindow.Surface);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var thumb = Thumb();
            if (thumb.Height < 3 || thumb.Width < 2) return;
            using var shape = ReminderCard.RoundedPath(thumb.Size, thumb.Width);
            using var offset = new Matrix();
            offset.Translate(thumb.X, thumb.Y);
            shape.Transform(offset);
            using var ink = new SolidBrush(Color.FromArgb(Focused || Capture ? 160 : 112, Focused || Capture ? 160 : 112, Focused || Capture ? 160 : 112));
            e.Graphics.FillPath(ink, shape);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            Focus();
            var thumb = Thumb();
            _grab = thumb.Contains(e.Location) ? e.Y - thumb.Y : thumb.Height / 2;
            Capture = true;
            MoveTo(e.Y);
        }

        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); if (Capture) MoveTo(e.Y); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture = false; Invalidate(); }
        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
        protected override void OnMouseWheel(MouseEventArgs e) { _owner.Wheel(e.Delta); }
        protected override bool IsInputKey(Keys key) => (key & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown || base.IsInputKey(key);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            var current = _owner.Offset;
            var next = e.KeyCode switch
            {
                Keys.Up => current - 24, Keys.Down => current + 24,
                Keys.PageUp => current - Height, Keys.PageDown => current + Height,
                Keys.Home => 0, Keys.End => _owner.ScrollRange, _ => current
            };
            if (next != current) { _owner.ScrollTo(next); e.Handled = true; }
            base.OnKeyDown(e);
        }

        private void MoveTo(int y)
        {
            var room = Height - Thumb().Height;
            if (room > 0) _owner.ScrollTo((int)Math.Round((y - _grab) * (double)_owner.ScrollRange / room));
        }
    }
}
