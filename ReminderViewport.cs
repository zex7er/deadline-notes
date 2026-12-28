using System.Drawing.Drawing2D;

namespace DeadlineNotes;

/// <summary>Scrolls the group layout or a virtual drawer behind a narrow, dark scrollbar.</summary>
internal sealed class ReminderViewport : Panel
{
    private readonly ScrollThumb _track;
    private readonly Dictionary<int, ReminderCard> _mounted = new();
    private readonly Stack<ReminderCard> _available = new();
    private Func<ReminderCard>? _createCard;
    private Action<ReminderCard>? _resizeCard;
    private ReadOnlyMemory<ReminderRow> _rows;
    private int _cardHeight;
    private int _cardStride;
    internal Panel Content { get; }
    internal int Offset { get; private set; }
    internal int ScrollRange => Math.Max(0, ContentHeight - ClientSize.Height);
    private int ContentHeight => _createCard is null ? Content.Height : _rows.Length * _cardStride;

    internal ReminderViewport(bool virtualDrawer = false)
    {
        DoubleBuffered = true;
        Margin = Padding.Empty;
        BackColor = ReminderWindow.Surface;
        Content = virtualDrawer ? new Panel() : new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false };
        Content.Margin = Padding.Empty;
        Content.MouseWheel += (_, e) => ScrollWheel(e);
        _track = new ScrollThumb(this);
        Controls.Add(Content);
        Controls.Add(_track);
        _track.BringToFront();
    }

    // The drawer keeps the complete ordered data and creates cards only as the viewport needs them.
    internal void SetCards(ReadOnlyMemory<ReminderRow> rows, Func<ReminderCard> createCard, Action<ReminderCard> resizeCard)
    {
        _rows = rows;
        _createCard = createCard;
        _resizeCard = resizeCard;
    }

    // Preserve the same fractional row offset when the window moves between monitors.
    internal void SetCardMetrics(int height, int gap)
    {
        var stride = height + gap;
        if (_cardStride == stride && _cardHeight == height) return;
        if (_cardStride > 0) Offset = (int)Math.Round(Offset * (double)stride / _cardStride);
        _cardHeight = height;
        _cardStride = stride;
        foreach (var card in _mounted.Values.Concat(_available)) _resizeCard!(card);
    }

    internal void UpdateViewport()
    {
        if (_createCard is not null)
        {
            var virtualTrackWidth = TrackWidth(ContentHeight);
            Content.Size = new Size(Math.Max(1, ClientSize.Width - virtualTrackWidth), ClientSize.Height);
            UpdateTrack(virtualTrackWidth);
            ScrollTo(Offset);
            return;
        }

        var children = Content.Controls.Cast<Control>().Where(card => card.Visible || IsVisibleWhenParentShows(card)).ToArray();
        var height = Content.Padding.Vertical + children.Sum(card => card.Height + card.Margin.Vertical);
        var trackWidth = TrackWidth(height);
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
        UpdateTrack(trackWidth);
        ScrollTo(Offset);
    }

    private int TrackWidth(int height) =>
        ClientSize.Height > 0 && height > ClientSize.Height ? Math.Max(8, (int)Math.Round(9 * DeviceDpi / 96d)) : 0;

    private void UpdateTrack(int width)
    {
        _track.Bounds = new Rectangle(Content.Width, 0, width, ClientSize.Height);
        _track.Visible = width != 0;
    }

    // Visible is inherited; while a window is hidden its children still need their initial layout.
    private bool IsVisibleWhenParentShows(Control child) => !Visible && (child is not ReminderViewport drawer || drawer.Height > 0);

    internal void ScrollTo(int value)
    {
        Offset = Math.Clamp(value, 0, ScrollRange);
        if (_createCard is not null) LayoutCards();
        else if (Content.Top != -Offset) Content.Top = -Offset;
        _track.Invalidate();
    }

    // Recycle cards beyond the visible rows and one buffer row on either side.
    private void LayoutCards()
    {
        var first = ClientSize.Height == 0 || _cardStride == 0 ? 0 : Math.Max(0, Offset / _cardStride - 1);
        var last = ClientSize.Height == 0 || _cardStride == 0
            ? -1
            : Math.Min(_rows.Length - 1, (Offset + ClientSize.Height - 1) / _cardStride + 1);

        Content.SuspendLayout();
        try
        {
            foreach (var index in _mounted.Keys.Where(index => index < first || index > last).ToArray())
            {
                var card = _mounted[index];
                card.HideForReuse(_track);
                _available.Push(card);
                _mounted.Remove(index);
            }

            for (var index = first; index <= last; index++)
            {
                if (!_mounted.TryGetValue(index, out var card))
                {
                    if (!_available.TryPop(out card))
                    {
                        card = _createCard!();
                        card.Visible = false;
                        _resizeCard!(card);
                        Content.Controls.Add(card);
                    }
                    card.TabIndex = index;
                    card.Bind(_rows.Span[index]);
                    _mounted.Add(index, card);
                }

                var top = index * _cardStride - Offset;
                card.Bounds = new Rectangle(0, top, Content.Width, _cardHeight);
                card.SetInView(top < ClientSize.Height && top + _cardHeight > 0, _track);
                card.Visible = true;
            }
        }
        finally { Content.ResumeLayout(); }
    }

    // Continue tab order past the last materialized card by bringing its neighbor into view first.
    internal bool MoveCardFocus(ReminderCard card, bool backwards)
    {
        var next = card.TabIndex + (backwards ? -1 : 1);
        if (_createCard is null || next < 0 || next >= _rows.Length) return false;
        RevealAt(next * _cardStride, _cardHeight);
        return _mounted.TryGetValue(next, out var neighbor) && neighbor.FocusAction();
    }

    internal void Reveal(Control child)
    {
        var y = PointToClient(child.PointToScreen(Point.Empty)).Y + Offset;
        RevealAt(y, child.Height);
    }

    private void RevealAt(int y, int height)
    {
        if (y < Offset) ScrollTo(y);
        else if (y + height > Offset + ClientSize.Height) ScrollTo(y + height - ClientSize.Height);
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
        ScrollWheel(e);
        base.OnMouseWheel(e);
    }

    // A nested drawer consumes wheel movement before the containing group can scroll.
    private void ScrollWheel(MouseEventArgs e)
    {
        if (e is HandledMouseEventArgs handled)
        {
            if (!handled.Handled && Wheel(e.Delta)) handled.Handled = true;
        }
        else Wheel(e.Delta);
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
            var height = Math.Clamp((int)((long)Height * Height / Math.Max(1, _owner.ContentHeight)), Math.Min(18, Height), Height);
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
