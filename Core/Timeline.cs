using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace MockRtsp;

/// <summary>
/// A scrollable timeline for one video: a time ruler, a bar with the skip ranges in red, and
/// the playhead. Hovering shows a preview frame of that moment above the timeline.
///   Click or drag           jump to that moment (SeekRequested, raised on release)
///   Drag a red edge         move where a skip range starts or ends (SkipRangesChanged)
///   Shift + drag            draw a new skip range
///   Right-click             delete a skip range, add one, or clear them all; label a playing part;
///                           join the parts either side of a gap, or split a joined part again
///   Double-click the labels strip (under the play strip): label that playing part
///   Drag a plate's edge in the plate band (under the labels strip): when it appears / disappears
///   (PlateMomentsChanged; only with EditPlateMoments)
///   Mouse wheel             scroll; Ctrl + wheel zooms around the mouse
/// With <see cref="EditSkips"/> off (the RTSP app, which only shows what the scanner found) the
/// skips cannot be changed here.
/// While playing, it scrolls by itself to keep the playhead in view, unless the user has
/// just scrolled.
/// </summary>
/// <summary>A plate's edge was dragged on the timeline: the vehicle as it was, and when its plate now appears and disappears.</summary>
public sealed record PlateMomentsChangedEventArgs(VehicleMark Vehicle, double Appear, double Disappear);

public sealed class Timeline : Control
{
    private static readonly double[] RulerSteps = { 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200 };
    private const int EdgeGrab = 6;             // pixels either side of an edge that grab it

    private enum DragMode { None, Seek, Edge, Create, PlateEdge }

    private const int PlateRowHeight = 11;
    private const int MaxPlateRows = 4;         // more plates at once share the last row

    private readonly HScrollBar _scroll = new();
    private readonly PreviewPopup _preview = new();
    private readonly Dictionary<int, Bitmap> _bitmaps = new();
    private readonly List<SkipRange> _skips = new();
    private readonly List<PlateMark> _plates = new();
    private readonly List<VehicleMark> _vehicles = new();
    private readonly List<double> _emptyParts = new();
    private ThumbnailStrip? _strip;
    private MotionProfile? _motion;
    private double _motionThreshold = 0.3;
    private double _motionScale = 1;            // percent of the picture changing at full graph height
    private double? _scanProgress;
    private double _duration;
    private double _position;
    private double _pixelsPerSecond;            // 0 until the first layout picks a zoom
    private double _scrollSeconds;              // time at the left edge
    private DateTime _userScrolledAt = DateTime.MinValue;
    private bool _updatingScrollBar;

    private DragMode _drag;
    private double _dragSeconds;                // seek target, or the moving end of a new range
    private double _createAnchor;
    private int _edgeRange = -1;
    private bool _edgeIsStart;
    private int _hoverX = -1;
    private Point? _lastMouse;

    /// <summary>Raised when the user picks a moment, with the time in seconds.</summary>
    public event EventHandler<double>? SeekRequested;

    /// <summary>Raised after the user adds, moves or deletes skip ranges. Read SkipRanges for the new list.</summary>
    public event EventHandler? SkipRangesChanged;

    /// <summary>Raised when the user asks to label a playing part, with a moment inside it.</summary>
    public event EventHandler<double>? LabelPartRequested;

    /// <summary>False: the skips are only shown (no edges to drag, no Shift + drag, no skip menu).</summary>
    public bool EditSkips { get; set; } = true;

    /// <summary>
    /// Shows the plate band: each labelled vehicle's plate as a bar from when it appears to when it
    /// disappears, with edges to drag, like the gaps' edges (dashed when not marked yet).
    /// </summary>
    public bool EditPlateMoments
    {
        get => _editPlateMoments;
        set
        {
            _editPlateMoments = value;
            Invalidate();
        }
    }

    private bool _editPlateMoments;

    /// <summary>Raised when a plate's edge is let go after a drag: the vehicle as it was, and its new moments.</summary>
    public event EventHandler<PlateMomentsChangedEventArgs>? PlateMomentsChanged;

    // The plate edge being dragged: the vehicle, which edge, its moments so far, and the part it stays in.
    private VehicleMark? _plateDrag;
    private bool _plateDragAppear;
    private double _plateAppear, _plateDisappear, _plateMin, _plateMax;

    /// <summary>Raised when the user asks to join the two playing parts either side of a gap, with a moment in the gap.</summary>
    public event EventHandler<double>? JoinPartsRequested;

    /// <summary>Raised when the user asks to split a joined part again, with a moment in it.</summary>
    public event EventHandler<double>? SplitPartRequested;

    /// <summary>Whether the part at a moment was joined from several (so the menu offers to split it).</summary>
    public Func<double, bool>? IsJoinedAt { get; set; }

    /// <summary>
    /// True: the playing parts checked as having no vehicles are shown as skipped (blue-grey), as the
    /// RTSP app streams them with "Skip parts with no vehicles" on.
    /// </summary>
    public bool EmptyPartsSkipped
    {
        get => _emptyPartsSkipped;
        set
        {
            if (_emptyPartsSkipped == value)
                return;
            _emptyPartsSkipped = value;
            Invalidate();
        }
    }

    private bool _emptyPartsSkipped;

    public Timeline()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw | ControlStyles.UserPaint | ControlStyles.Selectable, true);

        BackColor = Color.FromArgb(32, 32, 36);
        ForeColor = Color.Gainsboro;

        _scroll.Dock = DockStyle.Bottom;
        _scroll.Scroll += OnScrollBarScroll;
        Controls.Add(_scroll);
    }

    // ===================================================================== what to show

    /// <summary>Shows a video: its length, and the preview frames used on hover. Null when no camera is selected.</summary>
    public void SetSource(ThumbnailStrip? strip, double durationSeconds)
    {
        if (ReferenceEquals(strip, _strip) && Math.Abs(durationSeconds - _duration) < 0.001)
            return;

        ClearBitmaps();
        _strip = strip;
        _duration = Math.Max(0, durationSeconds);
        _pixelsPerSecond = 0;                   // pick a fresh zoom for this video
        _scrollSeconds = 0;
        _drag = DragMode.None;
        _skips.Clear();
        PendingStart = null;
        HidePreview();
        UpdateScrollBar();
        Invalidate();
    }

    /// <summary>The motion scan, drawn as a green activity graph along the bar. Null for none.</summary>
    public void SetMotion(MotionProfile? motion, double thresholdPercent)
    {
        if (ReferenceEquals(motion, _motion) && Math.Abs(thresholdPercent - _motionThreshold) < 0.001)
            return;

        _motion = motion;
        _motionThreshold = thresholdPercent;

        // Full height is the busiest moment of the video (at least 3x the threshold), so quiet
        // footage still gives a readable graph.
        double peak = 0;
        if (motion is not null)
        {
            for (int i = 0; i < motion.Levels.Length; i++)
                peak = Math.Max(peak, motion.PercentAt(i));
        }

        _motionScale = Math.Max(peak, thresholdPercent * 3);
        Invalidate();
    }

    /// <summary>Progress of a motion scan of this video, 0 to 1, or null when none is running.</summary>
    public double? ScanProgress
    {
        get => _scanProgress;
        set
        {
            if (value == _scanProgress)
                return;

            _scanProgress = value;
            Invalidate();
        }
    }

    /// <summary>The skip ranges shown. Changes from outside are ignored while the user is editing one.</summary>
    public IReadOnlyList<SkipRange> SkipRanges => _skips;

    public void SetSkipRanges(IReadOnlyList<SkipRange> ranges)
    {
        if (_drag is DragMode.Edge or DragMode.Create)
            return;

        if (_skips.SequenceEqual(ranges))
            return;

        _skips.Clear();
        _skips.AddRange(ranges);
        Invalidate();
    }

    /// <summary>Ground-truth plates, shown as yellow markers (grey in skipped parts, which are never streamed).</summary>
    public void SetPlates(IReadOnlyList<PlateMark> plates)
    {
        if (_plates.SequenceEqual(plates))
            return;

        _plates.Clear();
        _plates.AddRange(plates);
        Invalidate();
    }

    /// <summary>
    /// Vehicle labels, shown in the labels strip under the play strip: per playing part, a chip per
    /// vehicle (green coming, orange going) with its plate, "none" for a part checked as having no
    /// vehicles, and an orange hatch with "?" for a part still to label.
    /// </summary>
    public void SetLabels(IReadOnlyList<VehicleMark> vehicles, IReadOnlyList<double> emptyParts)
    {
        if (_drag == DragMode.PlateEdge)
            return;                                 // not while a plate's edge is held
        if (_vehicles.SequenceEqual(vehicles) && _emptyParts.SequenceEqual(emptyParts))
            return;

        _vehicles.Clear();
        _vehicles.AddRange(vehicles);
        _emptyParts.Clear();
        _emptyParts.AddRange(emptyParts);
        Invalidate();
    }

    /// <summary>Where a skip range started with "Skip start" begins, shown as an orange line. Null for none.</summary>
    public double? PendingStart
    {
        get => _pendingStart;
        set
        {
            _pendingStart = value;
            Invalidate();
        }
    }

    private double? _pendingStart;

    /// <summary>The playhead, in seconds.</summary>
    public double Position
    {
        get => _position;
        set
        {
            if (Math.Abs(value - _position) < 0.001)
                return;

            _position = Math.Max(0, value);
            FollowPlayhead();
            Invalidate();
        }
    }

    // ===================================================================== zoom

    public void ZoomIn() => ZoomAround(TimeToX(_position), 1.5);

    public void ZoomOut() => ZoomAround(TimeToX(_position), 1 / 1.5);

    /// <summary>Shows the whole video.</summary>
    public void ZoomToFit()
    {
        _pixelsPerSecond = MinPixelsPerSecond;
        _scrollSeconds = 0;
        UpdateScrollBar();
        Invalidate();
    }

    private double MinPixelsPerSecond => _duration > 0 ? Math.Max(0.01, ViewWidth / _duration) : 1;

    private static double MaxPixelsPerSecond => 400;

    private void ZoomAround(int x, double factor)
    {
        EnsureZoom();
        double anchor = XToTime(x);
        _pixelsPerSecond = Clamp(_pixelsPerSecond * factor, MinPixelsPerSecond, Math.Max(MinPixelsPerSecond, MaxPixelsPerSecond));
        _scrollSeconds = anchor - x / _pixelsPerSecond;
        ClampScroll();
        UpdateScrollBar();
        Invalidate();
    }

    /// <summary>First view of a video: the whole of it, up to 2 minutes; longer ones scroll.</summary>
    private void EnsureZoom()
    {
        if (_pixelsPerSecond > 0 || ViewWidth <= 0 || _duration <= 0)
            return;

        _pixelsPerSecond = Clamp(ViewWidth / Math.Min(_duration, 120), MinPixelsPerSecond, MaxPixelsPerSecond);

        // Open on the playhead, not on the start of the video.
        _scrollSeconds = _position - ViewWidth * 0.1 / _pixelsPerSecond;
        ClampScroll();
    }

    // ===================================================================== geometry

    private int ViewWidth => Math.Max(1, ClientSize.Width);

    private int RulerHeight => Font.Height + 6;

    /// <summary>Height of the green/red strip along the bottom: what plays and what is skipped.</summary>
    private const int PlayStripHeight = 9;

    /// <summary>Height of the labels strip under the play strip: one block per playing part.</summary>
    private int LabelStripHeight => Font.Height + 6;

    /// <summary>The bar with the skip blocks and the motion graph, above the play strip.</summary>
    private Rectangle BarArea =>
        new(0, RulerHeight, ViewWidth, Math.Max(1, ClientSize.Height - RulerHeight - _scroll.Height - PlayStripHeight - LabelStripHeight - PlateBandHeight));

    /// <summary>The plate band under the labels strip: one row per plate at a time, up to MaxPlateRows.</summary>
    private Rectangle PlateBandArea =>
        new(0, RulerHeight + BarArea.Height + PlayStripHeight + LabelStripHeight, ViewWidth, PlateBandHeight);

    private int PlateBandHeight => _editPlateMoments && _vehicles.Count > 0 ? PlateRows().Rows * PlateRowHeight + 3 : 0;

    /// <summary>
    /// Each vehicle in a playing part with its bar (its moments, or a second either side of its time
    /// when not marked), the part it must stay in, and its row: plates at the same time get rows of their own.
    /// </summary>
    private (List<(VehicleMark Vehicle, double Appear, double Disappear, bool Marked, PlayingPart Part, int Row)> Plates, int Rows) PlateRows()
    {
        var plates = new List<(VehicleMark, double, double, bool, PlayingPart, int)>();
        var rowEnds = new List<double>();
        var parts = VehicleLabels.PlayingParts(_skips, _duration);
        var spans = new List<(VehicleMark V, double A, double D, PlayingPart Part)>();
        foreach (var v in _vehicles)
        {
            var part = parts.FirstOrDefault(p => p.Contains(v.Time, _duration));
            if (part is null)
                continue;
            bool held = _drag == DragMode.PlateEdge && ReferenceEquals(v, _plateDrag);
            spans.Add((v,
                held ? _plateAppear : v.Appear ?? Math.Max(part.Start, v.Time - 1),
                held ? _plateDisappear : v.Disappear ?? Math.Min(part.End, v.Time + 1),
                part));
        }

        // In order of appearing, each in the first row free by then.
        foreach (var (v, a, d, part) in spans.OrderBy(s => s.A).ThenBy(s => s.V.Time))
        {
            bool held = _drag == DragMode.PlateEdge && ReferenceEquals(v, _plateDrag);
            int row = rowEnds.FindIndex(end => end < a);
            if (row < 0)
            {
                row = rowEnds.Count < MaxPlateRows ? rowEnds.Count : MaxPlateRows - 1;
                if (row == rowEnds.Count)
                    rowEnds.Add(d);
            }
            rowEnds[row] = Math.Max(rowEnds[row], d);
            plates.Add((v, a, d, held || v.HasSpan, part, row));
        }

        return (plates, Math.Max(1, rowEnds.Count));
    }

    /// <summary>The plate edge under the mouse: the vehicle and whether it is its appear edge; null when none.</summary>
    private (VehicleMark Vehicle, bool Appear, double A, double D, PlayingPart Part)? PlateEdgeAt(Point at)
    {
        if (!_editPlateMoments || !EditSkips || !PlateBandArea.Contains(at))
            return null;

        int row = (at.Y - PlateBandArea.Top - 1) / PlateRowHeight;
        (VehicleMark Vehicle, bool Appear, double A, double D, PlayingPart Part)? best = null;
        int bestDistance = EdgeGrab + 1;
        foreach (var p in PlateRows().Plates.Where(p => p.Row == row))
        {
            int da = Math.Abs(TimeToX(p.Appear) - at.X), dd = Math.Abs(TimeToX(p.Disappear) - at.X);
            if (da < bestDistance) { best = (p.Vehicle, true, p.Appear, p.Disappear, p.Part); bestDistance = da; }
            if (dd < bestDistance) { best = (p.Vehicle, false, p.Appear, p.Disappear, p.Part); bestDistance = dd; }
        }
        return best;
    }

    private Rectangle PlayStripArea =>
        new(0, RulerHeight + BarArea.Height, ViewWidth, PlayStripHeight);

    private Rectangle LabelStripArea =>
        new(0, RulerHeight + BarArea.Height + PlayStripHeight, ViewWidth, LabelStripHeight);

    /// <summary>The playing parts now, with their labels.</summary>
    private List<PartLabels> LabelGroups() =>
        VehicleLabels.Group(VehicleLabels.PlayingParts(_skips, _duration), _vehicles, _emptyParts, _duration);

    /// <summary>The parts with no vehicles shown as skipped (none unless <see cref="EmptyPartsSkipped"/>).</summary>
    private List<SkipRange> EmptySkips()
    {
        if (!_emptyPartsSkipped || _emptyParts.Count == 0)
            return new List<SkipRange>();
        // None when skipping them would leave nothing to play (the camera then plays them).
        var gaps = MockRtsp.SkipRanges.Normalize(_skips, _duration);
        return VehicleLabels.StreamedSkips(gaps, _vehicles, _emptyParts, _duration, true).SequenceEqual(gaps)
            ? new List<SkipRange>()
            : VehicleLabels.EmptyPartRanges(gaps, _vehicles, _emptyParts, _duration);
    }

    /// <summary>True when a moment is not streamed: in a gap, or in a part with no vehicles shown as skipped.</summary>
    private bool IsSkipped(double seconds, bool skipsApply, List<SkipRange> emptySkips) =>
        (skipsApply && RangeAt(seconds) >= 0) || emptySkips.Any(r => r.Contains(seconds));

    private int TimeToX(double seconds) => (int)Math.Round((seconds - _scrollSeconds) * _pixelsPerSecond);

    private double XToTime(int x) => Clamp(_scrollSeconds + x / Math.Max(_pixelsPerSecond, 0.0001), 0, _duration);

    private void ClampScroll()
    {
        double visible = ViewWidth / Math.Max(_pixelsPerSecond, 0.0001);
        _scrollSeconds = Clamp(_scrollSeconds, 0, Math.Max(0, _duration - visible));
    }

    private void FollowPlayhead()
    {
        // Not while the mouse is over the timeline: the view would move under it (a click would
        // land somewhere else than aimed at, a preview being looked at would change).
        if (_drag != DragMode.None || _hoverX >= 0 || _pixelsPerSecond <= 0 || DateTime.UtcNow - _userScrolledAt < TimeSpan.FromSeconds(4))
            return;

        int x = TimeToX(_position);
        if (x < 0 || x > ViewWidth - 24)
        {
            _scrollSeconds = _position - ViewWidth * 0.1 / _pixelsPerSecond;
            ClampScroll();
            UpdateScrollBar();
        }
    }

    private void UpdateScrollBar()
    {
        _updatingScrollBar = true;
        try
        {
            EnsureZoom();
            int total = (int)Math.Ceiling(_duration * Math.Max(_pixelsPerSecond, 0));
            _scroll.Enabled = total > ViewWidth;
            _scroll.Minimum = 0;
            _scroll.Maximum = Math.Max(total, 1);
            _scroll.LargeChange = Math.Max(1, ViewWidth);
            _scroll.SmallChange = Math.Max(1, ViewWidth / 10);
            _scroll.Value = Clamp((int)(_scrollSeconds * _pixelsPerSecond), 0, Math.Max(0, _scroll.Maximum - _scroll.LargeChange + 1));
        }
        finally
        {
            _updatingScrollBar = false;
        }
    }

    /// <summary>The skip range edge under x, nearest first, or (-1, false).</summary>
    private (int Range, bool IsStart) EdgeAt(int x)
    {
        int best = -1;
        bool bestIsStart = false;
        int bestDistance = EdgeGrab + 1;

        for (int i = 0; i < _skips.Count; i++)
        {
            int ds = Math.Abs(TimeToX(_skips[i].Start) - x);
            int de = Math.Abs(TimeToX(_skips[i].End) - x);

            if (ds < bestDistance) { best = i; bestIsStart = true; bestDistance = ds; }
            if (de < bestDistance) { best = i; bestIsStart = false; bestDistance = de; }
        }

        return (best, bestIsStart);
    }

    private int RangeAt(double seconds) => _skips.FindIndex(r => r.Contains(seconds));

    // ===================================================================== painting

    protected override void OnPaint(PaintEventArgs e)
    {
        try
        {
            EnsureZoom();
            var g = e.Graphics;
            g.Clear(BackColor);

            if (_duration <= 0)
            {
                TextRenderer.DrawText(g, Loc.T("Select a camera to see its timeline."), Font, ClientRectangle, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                return;
            }

            DrawBar(g);
            DrawSkipAreas(g);
            DrawMotion(g, BarArea, Clamp(TimeToX(_duration), 0, ViewWidth));
            if (EditSkips)
                DrawSkipEdges(g);
            DrawPlates(g);
            DrawPlayStrip(g);
            DrawLabels(g);
            DrawPlateBand(g);
            DrawRuler(g);
            DrawStatus(g);

            if (_pendingStart is double pending)
                DrawMarker(g, TimeToX(pending), Color.Orange, Loc.T("skip from {0}", FormatPrecise(pending)), true);

            if (_hoverX >= 0 && _drag == DragMode.None)
                DrawMarker(g, _hoverX, Color.FromArgb(150, 255, 255, 255), null, false);

            if (_drag == DragMode.Seek)
                DrawMarker(g, TimeToX(_dragSeconds), Color.Gold, FormatTime(_dragSeconds), true);

            DrawMarker(g, TimeToX(_position), Color.FromArgb(235, 64, 52), null, true);
        }
        catch (Exception ex)
        {
            ErrorReporter.Report(ex, "Drawing the timeline");
        }
    }

    private void DrawBar(Graphics g)
    {
        var bar = BarArea;
        int endX = Clamp(TimeToX(_duration), 0, ViewWidth);

        using (var track = new SolidBrush(Color.FromArgb(58, 64, 74)))
            g.FillRectangle(track, 0, bar.Top + 4, endX, bar.Height - 8);

        using (var past = new SolidBrush(Color.FromArgb(20, 20, 22)))
            g.FillRectangle(past, endX, bar.Top, ViewWidth - endX, bar.Height);
    }

    /// <summary>
    /// Movement over time as a graph rising from the bottom of the bar. Where the video plays:
    /// faint green below the threshold, solid green above it. Where it is skipped: a red hatched
    /// grid, so the movement that is cut is still visible. Full height is the video's busiest
    /// moment; a dashed line marks the threshold.
    /// </summary>
    private void DrawMotion(Graphics g, Rectangle bar, int endX)
    {
        if (_motion is null || _motion.Levels.Length == 0)
            return;

        int height = bar.Height - 8;
        int bottom = bar.Bottom - 4;
        bool skipsApply = MockRtsp.SkipRanges.LeavesSomethingToPlay(_skips, _duration);
        var emptySkips = EmptySkips();

        using var quiet = new SolidBrush(Color.FromArgb(110, 120, 200, 120));
        using var moving = new SolidBrush(Color.FromArgb(70, 200, 80));
        using var cut = new HatchBrush(HatchStyle.Cross, Color.FromArgb(255, 110, 110), Color.FromArgb(150, 35, 35));

        // The hatch lines up across columns because the pattern is anchored to the control, not the column.
        for (int x = Math.Max(0, TimeToX(0)); x < endX; x++)
        {
            // The busiest sample under this pixel column.
            double from = XToTime(x);
            int first = (int)(from / _motion.IntervalSeconds);
            int last = Math.Max(first, (int)(XToTime(x + 1) / _motion.IntervalSeconds));
            double percent = 0;
            for (int i = first; i <= last && i < _motion.Levels.Length; i++)
                percent = Math.Max(percent, _motion.PercentAt(i));

            if (percent <= 0)
                continue;

            int h = Math.Max(2, (int)Math.Round(Math.Min(1, percent / _motionScale) * height));
            bool skipped = IsSkipped(from + 0.5 / Math.Max(_pixelsPerSecond, 0.0001), skipsApply, emptySkips);

            Brush brush = skipped ? cut : percent >= _motionThreshold ? moving : quiet;
            g.FillRectangle(brush, x, bottom - h, 1, h);
        }

        int y = bottom - (int)Math.Round(Math.Min(1, _motionThreshold / _motionScale) * height);
        using var line = new Pen(Color.FromArgb(150, 230, 230, 160)) { DashStyle = DashStyle.Dash };
        g.DrawLine(line, Math.Max(0, TimeToX(0)), y, endX, y);
    }

    /// <summary>
    /// Under the motion graph: green where the video plays, red where it is skipped. When the
    /// skips would leave nothing to play they are ignored by the camera, so all of it is green.
    /// </summary>
    private void DrawPlayStrip(Graphics g)
    {
        var strip = PlayStripArea;
        int startX = Clamp(TimeToX(0), 0, ViewWidth);
        int endX = Clamp(TimeToX(_duration), 0, ViewWidth);
        var rect = new Rectangle(startX, strip.Top + 1, Math.Max(0, endX - startX), strip.Height - 2);

        using (var back = new SolidBrush(Color.FromArgb(20, 20, 22)))
            g.FillRectangle(back, 0, strip.Top, ViewWidth, strip.Height);

        using (var plays = new SolidBrush(Color.FromArgb(46, 160, 67)))
            g.FillRectangle(plays, rect);

        // Parts with no vehicles, skipped by the RTSP app: blue-grey, so they are told apart from gaps.
        using (var empty = new SolidBrush(Color.FromArgb(95, 115, 160)))
        {
            foreach (var range in EmptySkips())
            {
                int x1 = Clamp(TimeToX(range.Start), 0, ViewWidth);
                int x2 = Clamp(TimeToX(range.End), 0, ViewWidth);
                if (x2 >= x1 && x1 < ViewWidth)
                    g.FillRectangle(empty, x1, rect.Top, Math.Max(1, x2 - x1), rect.Height);
            }
        }

        if (!MockRtsp.SkipRanges.LeavesSomethingToPlay(_skips, _duration))
            return;

        using var skipped = new SolidBrush(Color.FromArgb(205, 45, 45));
        foreach (var range in _skips)
        {
            int x1 = Clamp(TimeToX(range.Start), 0, ViewWidth);
            int x2 = Clamp(TimeToX(range.End), 0, ViewWidth);
            if (x2 > x1)
                g.FillRectangle(skipped, x1, rect.Top, x2 - x1, rect.Height);
            else if (x2 == x1 && x1 < ViewWidth)
                g.FillRectangle(skipped, x1, rect.Top, 1, rect.Height);      // too short for a pixel at this zoom, still shown
        }
    }

    /// <summary>
    /// Under the play strip: a block per playing part with its labels. A chip per vehicle, green
    /// for coming and orange for going, with the plate (or the direction when there is none);
    /// counts when the chips do not fit; "none" for a part checked as having no vehicles; and an
    /// orange hatch with "?" for a part still to label.
    /// </summary>
    private void DrawLabels(Graphics g)
    {
        var strip = LabelStripArea;
        using (var back = new SolidBrush(Color.FromArgb(24, 24, 27)))
            g.FillRectangle(back, 0, strip.Top, ViewWidth, strip.Height);

        using var small = new Font(Font.FontFamily, (float)Math.Max(6.5, Font.Size - 1.5));
        using var labelled = new SolidBrush(Color.FromArgb(44, 54, 72));
        using var empty = new SolidBrush(Color.FromArgb(52, 52, 56));
        using var todo = new HatchBrush(HatchStyle.BackwardDiagonal, Color.FromArgb(150, 230, 140, 0), Color.FromArgb(58, 44, 22));
        using var coming = new SolidBrush(Color.FromArgb(46, 160, 67));
        using var going = new SolidBrush(Color.FromArgb(230, 126, 20));
        using var edge = new Pen(Color.FromArgb(90, 90, 98));

        foreach (var group in LabelGroups())
        {
            int x1 = TimeToX(group.Part.Start);
            int x2 = TimeToX(group.Part.End);
            if (x2 < 0 || x1 > ViewWidth)
                continue;

            var rect = new Rectangle(x1 + 1, strip.Top + 1, Math.Max(1, x2 - x1 - 1), strip.Height - 2);
            g.FillRectangle(group.Vehicles.Count > 0 ? labelled : group.MarkedEmpty ? empty : todo, rect);
            g.DrawLine(edge, x1, strip.Top, x1, strip.Bottom - 1);

            var inner = Rectangle.Intersect(rect, new Rectangle(0, rect.Top, ViewWidth, rect.Height));
            if (inner.Width < 8)
                continue;

            if (!group.IsLabelled || (group.MarkedEmpty && group.Vehicles.Count == 0))
            {
                string text = group.IsLabelled ? Loc.T("none") : $"#{group.Part.Number} ?";
                if (TextRenderer.MeasureText(text, small).Width + 4 > inner.Width)
                    text = group.IsLabelled ? string.Empty : "?";
                TextRenderer.DrawText(g, text, small, inner, group.IsLabelled ? Color.Gray : Color.Gold,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                continue;
            }

            // A chip per vehicle while they fit; otherwise the counts; otherwise a dot per vehicle.
            var chips = group.Vehicles.Select(v => (Vehicle: v, Text: v.Plate.Length > 0 ? v.Plate : v.DirectionText)).ToList();
            int needed = chips.Sum(c => TextRenderer.MeasureText(c.Text, small).Width + 8) + 2;
            if (needed <= inner.Width)
            {
                int x = inner.Left + 2;
                foreach (var (vehicle, text) in chips)
                {
                    int w = TextRenderer.MeasureText(text, small).Width + 6;
                    var chip = new Rectangle(x, inner.Top + 2, w, inner.Height - 4);
                    g.FillRectangle(vehicle.Direction == VehicleDirection.Coming ? coming : going, chip);
                    TextRenderer.DrawText(g, text, small, chip, Color.Black,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    x += w + 2;
                }

                continue;
            }

            int nComing = group.Vehicles.Count(v => v.Direction == VehicleDirection.Coming);
            int nGoing = group.Vehicles.Count - nComing;
            string counts = Loc.T("{0} coming, {1} going", nComing, nGoing);
            if (TextRenderer.MeasureText(counts, small).Width + 4 <= inner.Width)
            {
                TextRenderer.DrawText(g, counts, small, inner, Color.Gainsboro,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                continue;
            }

            int dot = Math.Min(6, inner.Height - 6);
            int dx = inner.Left + 2;
            foreach (var vehicle in group.Vehicles)
            {
                if (dx + dot > inner.Right)
                    break;
                g.FillRectangle(vehicle.Direction == VehicleDirection.Coming ? coming : going, dx, inner.Top + (inner.Height - dot) / 2, dot, dot);
                dx += dot + 2;
            }
        }
    }

    /// <summary>
    /// The plate band: a bar per labelled plate from when it appears to when it disappears (green
    /// coming, orange going; dashed when not marked yet), white edges to drag, a tick at the
    /// vehicle's time and the plate where it fits.
    /// </summary>
    private void DrawPlateBand(Graphics g)
    {
        if (PlateBandHeight == 0)
            return;

        var band = PlateBandArea;
        using (var back = new SolidBrush(Color.FromArgb(20, 20, 23)))
            g.FillRectangle(back, 0, band.Top, ViewWidth, band.Height);
        using var small = new Font(Font.FontFamily, 6.5f);
        using var edge = new SolidBrush(Color.FromArgb(235, 235, 235));
        using var activeEdge = new SolidBrush(Color.Gold);
        var hover = _hoverX >= 0 && _drag == DragMode.None && _lastMouse is Point m ? PlateEdgeAt(m) : null;

        foreach (var p in PlateRows().Plates)
        {
            int x1 = TimeToX(p.Appear), x2 = Math.Max(TimeToX(p.Disappear), x1 + 1);
            if (x2 < 0 || x1 > ViewWidth)
                continue;

            var rect = new Rectangle(x1, band.Top + 1 + p.Row * PlateRowHeight + 1, x2 - x1, PlateRowHeight - 2);
            var color = p.Vehicle.Direction == VehicleDirection.Coming ? Color.FromArgb(46, 160, 67) : Color.FromArgb(230, 126, 20);
            if (p.Marked)
            {
                using var fill = new SolidBrush(Color.FromArgb(170, color));
                g.FillRectangle(fill, rect);
            }
            else
            {
                using var dashed = new Pen(Color.FromArgb(170, color)) { DashStyle = DashStyle.Dash };
                g.DrawRectangle(dashed, rect.X, rect.Y, Math.Max(1, rect.Width - 1), rect.Height - 1);
            }

            int xt = TimeToX(p.Vehicle.Time);
            using (var tick = new Pen(Color.FromArgb(200, 255, 255, 255)))
                g.DrawLine(tick, xt, rect.Top, xt, rect.Bottom - 1);

            if (EditSkips)
            {
                bool heldHere = _drag == DragMode.PlateEdge && ReferenceEquals(p.Vehicle, _plateDrag);
                bool aActive = (heldHere && _plateDragAppear) || (hover is { } h && ReferenceEquals(h.Vehicle, p.Vehicle) && h.Appear);
                bool dActive = (heldHere && !_plateDragAppear) || (hover is { } h2 && ReferenceEquals(h2.Vehicle, p.Vehicle) && !h2.Appear);
                g.FillRectangle(aActive ? activeEdge : edge, x1 - 1, rect.Top, 3, rect.Height);
                g.FillRectangle(dActive ? activeEdge : edge, x2 - 1, rect.Top, 3, rect.Height);
            }

            string text = p.Vehicle.Plate.Length > 0 ? p.Vehicle.Plate : Loc.T(p.Vehicle.DirectionText);
            var size = TextRenderer.MeasureText(text, small);
            if (size.Width + 8 < rect.Width)
                TextRenderer.DrawText(g, text, small, new Rectangle(rect.Left + 4, rect.Top - 1, rect.Width - 6, rect.Height + 2), Color.White,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>The skipped parts: a dark red background, under the motion graph, with their length.</summary>
    private void DrawSkipAreas(Graphics g)
    {
        var bar = BarArea;
        using (var emptyFill = new SolidBrush(Color.FromArgb(52, 60, 80)))
        {
            foreach (var range in EmptySkips())
            {
                int x1 = TimeToX(range.Start);
                int x2 = TimeToX(range.End);
                if (x2 < 0 || x1 > ViewWidth)
                    continue;

                var rect = new Rectangle(x1, bar.Top + 2, Math.Max(1, x2 - x1), bar.Height - 4);
                g.FillRectangle(emptyFill, rect);
                if (rect.Width > 90)
                    TextRenderer.DrawText(g, Loc.T("no vehicles: skipped"), Font, new Rectangle(rect.Left + 6, rect.Top + 1, rect.Width - 10, Font.Height + 2),
                        Color.FromArgb(160, 180, 230), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
            }
        }

        using var fill = new SolidBrush(Color.FromArgb(70, 50, 52));

        foreach (var range in _skips)
        {
            int x1 = TimeToX(range.Start);
            int x2 = TimeToX(range.End);
            if (x2 < 0 || x1 > ViewWidth)
                continue;

            var rect = new Rectangle(x1, bar.Top + 2, Math.Max(1, x2 - x1), bar.Height - 4);
            g.FillRectangle(fill, rect);

            if (rect.Width > 56)
                TextRenderer.DrawText(g, Loc.T("skip {0} s", range.Length.ToString("0.0")), Font, new Rectangle(rect.Left + 6, rect.Top + 1, rect.Width - 10, Font.Height + 2),
                    Color.FromArgb(255, 150, 150), TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.EndEllipsis);
        }
    }

    /// <summary>
    /// A marker per ground-truth plate: a thin line with a small flag and the plate text where it
    /// fits. Yellow when it will be streamed, grey inside a skipped part.
    /// </summary>
    private void DrawPlates(Graphics g)
    {
        if (_plates.Count == 0)
            return;

        var bar = BarArea;
        bool skipsApply = MockRtsp.SkipRanges.LeavesSomethingToPlay(_skips, _duration);
        var emptySkips = EmptySkips();
        using var small = new Font(Font.FontFamily, (float)Math.Max(6.5, Font.Size - 1.5));
        int nextFreeX = int.MinValue;

        foreach (var plate in _plates)
        {
            int x = TimeToX(plate.Time);
            if (x < -1 || x > ViewWidth + 1)
                continue;

            bool skipped = IsSkipped(plate.Time, skipsApply, emptySkips);
            var color = skipped ? Color.FromArgb(150, 150, 150) : Color.Gold;

            using (var pen = new Pen(Color.FromArgb(170, color)))
                g.DrawLine(pen, x, bar.Top + 2, x, bar.Bottom - 2);

            using (var brush = new SolidBrush(color))
                g.FillPolygon(brush, new[] { new Point(x, bar.Top + 2), new Point(x + 7, bar.Top + 5), new Point(x, bar.Top + 8) });

            var size = TextRenderer.MeasureText(plate.Plate, small);
            if (x + 9 >= nextFreeX && x + 9 + size.Width < ViewWidth)
            {
                var box = new Rectangle(x + 9, bar.Top + 2, size.Width, size.Height);
                using (var back = new SolidBrush(Color.FromArgb(170, 0, 0, 0)))
                    g.FillRectangle(back, box);
                TextRenderer.DrawText(g, plate.Plate, small, box, color, TextFormatFlags.NoPadding);
                nextFreeX = box.Right + 4;
            }
        }
    }

    /// <summary>The handles on each skipped part, and a part being drawn with Shift + drag.</summary>
    private void DrawSkipEdges(Graphics g)
    {
        var bar = BarArea;
        using var edge = new SolidBrush(Color.FromArgb(235, 235, 235));
        using var activeEdge = new SolidBrush(Color.Gold);

        var (hoverRange, hoverIsStart) = _hoverX >= 0 && _drag == DragMode.None ? EdgeAt(_hoverX) : (-1, false);

        for (int i = 0; i < _skips.Count; i++)
        {
            int x1 = TimeToX(_skips[i].Start);
            int x2 = TimeToX(_skips[i].End);
            if (x2 < 0 || x1 > ViewWidth)
                continue;

            var rect = new Rectangle(x1, bar.Top + 2, Math.Max(1, x2 - x1), bar.Height - 4);
            bool startActive = (_drag == DragMode.Edge && _edgeRange == i && _edgeIsStart) || (hoverRange == i && hoverIsStart);
            bool endActive = (_drag == DragMode.Edge && _edgeRange == i && !_edgeIsStart) || (hoverRange == i && !hoverIsStart);
            DrawEdge(g, x1, rect, startActive ? activeEdge : edge);
            DrawEdge(g, x2, rect, endActive ? activeEdge : edge);
        }

        if (_drag == DragMode.Create)
        {
            int x1 = TimeToX(Math.Min(_createAnchor, _dragSeconds));
            int x2 = TimeToX(Math.Max(_createAnchor, _dragSeconds));
            using var creating = new SolidBrush(Color.FromArgb(120, 255, 140, 0));
            g.FillRectangle(creating, x1, bar.Top + 2, Math.Max(1, x2 - x1), bar.Height - 4);
        }
    }

    /// <summary>A grab handle: a light bar with two grip lines.</summary>
    private static void DrawEdge(Graphics g, int x, Rectangle range, Brush brush)
    {
        g.FillRectangle(brush, x - 2, range.Top, 4, range.Height);
        using var grip = new Pen(Color.FromArgb(90, 0, 0, 0));
        int mid = range.Top + range.Height / 2;
        g.DrawLine(grip, x - 1, mid - 5, x - 1, mid + 5);
        g.DrawLine(grip, x + 1, mid - 5, x + 1, mid + 5);
    }

    private void DrawRuler(Graphics g)
    {
        int height = RulerHeight;

        using (var back = new SolidBrush(Color.FromArgb(24, 24, 27)))
            g.FillRectangle(back, 0, 0, ViewWidth, height);

        // Labelled ticks at least ~80 px apart, with 5 small ticks between them.
        double step = RulerSteps[RulerSteps.Length - 1];
        foreach (double candidate in RulerSteps)
        {
            if (candidate * _pixelsPerSecond >= 80)
            {
                step = candidate;
                break;
            }
        }

        double minor = step / 5;
        double first = Math.Floor(_scrollSeconds / minor) * minor;

        using var tickPen = new Pen(Color.FromArgb(120, 120, 128));
        for (double t = first; t <= _duration + 0.0001; t += minor)
        {
            int x = TimeToX(t);
            if (x > ViewWidth)
                break;

            bool major = Math.Abs(t / step - Math.Round(t / step)) < 0.0001;
            g.DrawLine(tickPen, x, height - (major ? 8 : 4), x, height);

            if (major)
                TextRenderer.DrawText(g, FormatTime(t), Font, new Point(x + 3, 2), ForeColor);
        }
    }

    private void DrawStatus(Graphics g)
    {
        string? text = _scanProgress is double progress
            ? Loc.T("Scanning motion {0}%", (progress * 100).ToString("0"))
            : _strip is { IsComplete: false, Error: null }
                ? Loc.T("Making previews {0}%", 100 * _strip.Count / Math.Max(1, _strip.ExpectedCount))
                : null;
        var color = Color.Khaki;

        // Otherwise: how many playing parts there are and how many are labelled.
        if (text is null)
        {
            var summary = VehicleLabels.Summarize(_skips, _vehicles, _emptyParts, _duration);
            text = Loc.T(summary.Parts == 1 ? "{0} part, {1} labelled" : "{0} parts, {1} labelled", summary.Parts, summary.Labelled)
                   + (summary.Vehicles > 0 ? Loc.T(summary.Vehicles == 1 ? ", {0} vehicle" : ", {0} vehicles", summary.Vehicles) : string.Empty);
            color = summary.ToLabel > 0 ? Color.FromArgb(240, 170, 60) : Color.FromArgb(120, 210, 120);
        }

        var size = TextRenderer.MeasureText(text, Font);
        var box = new Rectangle(ViewWidth - size.Width - 10, 1, size.Width + 8, RulerHeight - 2);
        using (var back = new SolidBrush(Color.FromArgb(200, 24, 24, 27)))
            g.FillRectangle(back, box);
        TextRenderer.DrawText(g, text, Font, box, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    /// <summary>A vertical line through the timeline, with an optional time label.</summary>
    private void DrawMarker(Graphics g, int x, Color color, string? label, bool strong)
    {
        if (x < -1 || x > ViewWidth + 1)
            return;

        int bottom = ClientSize.Height - _scroll.Height;
        using (var pen = new Pen(color, strong ? 2 : 1))
            g.DrawLine(pen, x, 0, x, bottom);

        if (strong)
        {
            using var brush = new SolidBrush(color);
            g.FillPolygon(brush, new[] { new Point(x - 6, 0), new Point(x + 6, 0), new Point(x, 7) });
        }

        if (label is null)
            return;

        var size = TextRenderer.MeasureText(label, Font);
        int left = Clamp(x + 4, 0, Math.Max(0, ViewWidth - size.Width - 6));
        var box = new Rectangle(left, 1, size.Width + 4, RulerHeight - 2);
        using (var back = new SolidBrush(Color.FromArgb(220, 0, 0, 0)))
            g.FillRectangle(back, box);
        TextRenderer.DrawText(g, label, Font, box, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
    }

    // ===================================================================== hover preview

    /// <summary>Shows the frame at a moment in the floating preview, above x.</summary>
    private void ShowPreview(int x, double seconds)
    {
        if (_duration <= 0)
            return;

        int index = _skips.FindIndex(r => r.Contains(seconds));
        bool emptySkipped = index < 0 && EmptySkips().Any(r => r.Contains(seconds));
        string caption = FormatPrecise(seconds) + (index >= 0 ? Loc.T("  (skipped)") : emptySkipped ? Loc.T("  (no vehicles: skipped)") : string.Empty);

        // Plates within a few pixels of the mouse.
        double near = Math.Max(0.3, 6 / Math.Max(_pixelsPerSecond, 0.0001));
        var plates = _plates.Where(p => Math.Abs(p.Time - seconds) <= near).Select(p => p.Plate).ToList();
        if (plates.Count > 0)
            caption += Loc.T("  plate {0}", string.Join(", ", plates));

        if (index < 0 && LabelGroups().FirstOrDefault(gr => gr.Part.Contains(seconds, _duration)) is { } group)
            caption += Loc.T("  part {0}: {1}", group.Part.Number, VehicleLabels.Describe(group));

        Bitmap? image = BitmapFor(seconds);
        string? note = image is not null ? null
            : _strip is null ? Loc.T("No preview")
            : _strip.Error is not null ? Loc.T("No preview: {0}", _strip.Error)
            : Loc.T("Making previews {0}%", 100 * _strip.Count / Math.Max(1, _strip.ExpectedCount));

        var imageSize = _strip is null ? new Size(192, 108) : new Size(_strip.Width, _strip.Height);
        _preview.SetContent(image, imageSize, caption, note, index >= 0 || emptySkipped);

        // Centred over the mouse, just above the timeline, kept on the screen.
        var screen = Screen.FromControl(this).WorkingArea;
        var origin = PointToScreen(new Point(x, 0));
        int left = Clamp(origin.X - _preview.Width / 2, screen.Left, screen.Right - _preview.Width);
        int top = origin.Y - _preview.Height - 6;
        if (top < screen.Top)
            top = PointToScreen(new Point(0, ClientSize.Height)).Y + 6;

        _preview.Location = new Point(left, top);
        if (!_preview.Visible)
            _preview.Show(FindForm());
    }

    private void HidePreview()
    {
        if (_preview.Visible)
            _preview.Hide();
    }

    /// <summary>The preview frame for a moment, decoded from its JPEG the first time it is needed.</summary>
    private Bitmap? BitmapFor(double seconds)
    {
        if (_strip is null)
            return null;

        int index = (int)Math.Floor(seconds / _strip.IntervalSeconds + 0.0001);
        if (_bitmaps.TryGetValue(index, out var cached))
            return cached;

        var jpeg = _strip.GetJpeg(index);
        if (jpeg is null)
            return null;

        // Keep memory in check on long videos: decoding again is quick.
        if (_bitmaps.Count >= MaxCachedBitmaps)
            ClearBitmaps();

        var bitmap = Decode(jpeg);
        if (bitmap is not null)
            _bitmaps[index] = bitmap;
        return bitmap;
    }

    private const int MaxCachedBitmaps = 150;

    private static Bitmap? Decode(byte[] jpeg)
    {
        try
        {
            // GDI+ needs the stream for as long as an image made from it lives, so copy it out.
            using var stream = new MemoryStream(jpeg, writable: false);
            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        }
        catch (ArgumentException)
        {
            return null;                        // a damaged picture: no preview for that moment
        }
    }

    private void ClearBitmaps()
    {
        foreach (var bitmap in _bitmaps.Values)
            bitmap.Dispose();
        _bitmaps.Clear();
    }

    // ===================================================================== mouse

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();

        if (e.Button != MouseButtons.Left || _duration <= 0 || !Enabled || e.Y >= ClientSize.Height - _scroll.Height)
            return;

        if (PlateEdgeAt(e.Location) is { } plate)
        {
            _drag = DragMode.PlateEdge;
            _plateDrag = plate.Vehicle;
            _plateDragAppear = plate.Appear;
            (_plateAppear, _plateDisappear) = (plate.A, plate.D);
            (_plateMin, _plateMax) = (plate.Part.Start, plate.Part.End);
            Capture = true;
            OnMouseMove(e);
            return;
        }

        // Gap edges are grabbed above the plate band (there the plates' edges are).
        var (range, isStart) = EditSkips && !PlateBandArea.Contains(e.Location) ? EdgeAt(e.X) : (-1, false);

        if (range >= 0)
        {
            _drag = DragMode.Edge;
            _edgeRange = range;
            _edgeIsStart = isStart;
        }
        else if (EditSkips && (ModifierKeys & Keys.Shift) != 0)
        {
            _drag = DragMode.Create;
            _createAnchor = _dragSeconds = XToTime(e.X);
        }
        else
        {
            _drag = DragMode.Seek;
            _dragSeconds = XToTime(e.X);
        }

        Capture = true;
        OnMouseMove(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_drag != DragMode.None && (e.X < 0 || e.X > ViewWidth))
        {
            // Dragging past an edge scrolls the timeline.
            _scrollSeconds += (e.X < 0 ? e.X : e.X - ViewWidth) / Math.Max(_pixelsPerSecond, 0.0001) / 4;
            ClampScroll();
            UpdateScrollBar();
        }

        int x = Clamp(e.X, 0, ViewWidth);
        double seconds = XToTime(x);
        _lastMouse = e.Location;

        switch (_drag)
        {
            case DragMode.Edge:
                seconds = MoveEdge(seconds);
                break;

            case DragMode.PlateEdge:
                seconds = Math.Round(Clamp(seconds, _plateMin, _plateMax), 3);
                if (_plateDragAppear)
                    seconds = _plateAppear = Math.Min(seconds, _plateDisappear);
                else
                    seconds = _plateDisappear = Math.Max(seconds, _plateAppear);
                break;

            case DragMode.Create:
            case DragMode.Seek:
                _dragSeconds = seconds;
                break;

            default:
                bool overBar = e.Y < ClientSize.Height - _scroll.Height;
                _hoverX = overBar ? e.X : -1;
                Cursor = overBar && EditSkips && (PlateBandArea.Contains(e.Location) ? PlateEdgeAt(e.Location) is not null : EdgeAt(e.X).Range >= 0)
                    ? Cursors.SizeWE : Cursors.Default;
                if (!overBar)
                {
                    HidePreview();
                    Invalidate();
                    return;
                }
                break;
        }

        // While editing an edge the preview shows the exact frame at that edge.
        ShowPreview(_drag is DragMode.Edge or DragMode.PlateEdge ? TimeToX(seconds) : x, seconds);
        Invalidate();
    }

    /// <summary>Moves the dragged edge, never past its neighbours and never shorter than the minimum.</summary>
    private double MoveEdge(double seconds)
    {
        var range = _skips[_edgeRange];
        double previousEnd = _edgeRange > 0 ? _skips[_edgeRange - 1].End : 0;
        double nextStart = _edgeRange < _skips.Count - 1 ? _skips[_edgeRange + 1].Start : _duration;

        if (_edgeIsStart)
        {
            seconds = Clamp(seconds, previousEnd, range.End - MockRtsp.SkipRanges.MinLength);
            _skips[_edgeRange] = range with { Start = seconds };
        }
        else
        {
            seconds = Clamp(seconds, range.Start + MockRtsp.SkipRanges.MinLength, nextStart);
            _skips[_edgeRange] = range with { End = seconds };
        }

        return seconds;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (e.Button == MouseButtons.Right && _drag == DragMode.None && _duration > 0 && (EditSkips || LabelPartRequested is not null))
        {
            ShowMenu(e.Location);
            return;
        }

        // A plate's edge goes where it is let go (also without a move reported before).
        if (_drag == DragMode.PlateEdge)
            OnMouseMove(e);

        var drag = _drag;
        _drag = DragMode.None;
        Capture = false;

        switch (drag)
        {
            case DragMode.Seek:
                // The owner moves the playhead (Position) to where it really goes: a moment in a gap
                // plays from the gap's end, the scanner refuses one in a gap. Setting it here first
                // made the playhead jump there and back.
                SeekRequested?.Invoke(this, _dragSeconds);
                break;

            case DragMode.Edge:
                ReplaceSkips(_skips.ToList());
                break;

            case DragMode.PlateEdge when _plateDrag is { } vehicle:
            {
                // Shown at once where it was let go; the owner saves it and sends the labels back.
                int index = _vehicles.FindIndex(v => ReferenceEquals(v, vehicle));
                if (index >= 0)
                    _vehicles[index] = vehicle with { Appear = _plateAppear, Disappear = _plateDisappear };
                _plateDrag = null;
                PlateMomentsChanged?.Invoke(this, new PlateMomentsChangedEventArgs(vehicle, _plateAppear, _plateDisappear));
                break;
            }

            case DragMode.Create:
                if (Math.Abs(_dragSeconds - _createAnchor) >= MockRtsp.SkipRanges.MinLength)
                    ReplaceSkips(_skips.Append(new SkipRange(Math.Min(_createAnchor, _dragSeconds), Math.Max(_createAnchor, _dragSeconds))).ToList());
                break;
        }

        Invalidate();
    }

    private void ShowMenu(Point location)
    {
        HidePreview();
        double seconds = XToTime(location.X);
        int index = RangeAt(seconds);
        var menu = new ContextMenuStrip();

        if (LabelPartRequested is not null && LabelGroups().FirstOrDefault(gr => gr.Part.Contains(seconds, _duration)) is { } group)
        {
            menu.Items.Add(Loc.T("Label part {0} ({1})...", group.Part.Number, VehicleLabels.Describe(group)), null,
                (_, _) => LabelPartRequested?.Invoke(this, seconds));
            if (EditSkips)
                menu.Items.Add(new ToolStripSeparator());
        }

        if (!EditSkips)
        {
            // Only showing: no skip items.
        }
        else if (index >= 0)
        {
            var range = _skips[index];
            menu.Items.Add(Loc.T("Delete skip {0} - {1}", FormatPrecise(range.Start), FormatPrecise(range.End)), null,
                (_, _) => ReplaceSkips(_skips.Where((_, i) => i != index).ToList()));

            // A gap between two playing parts: join them into one (kept, so it can be split again).
            if (JoinPartsRequested is not null && range.Start > 0.05 && range.End < _duration - 0.05)
                menu.Items.Add(Loc.T("Join the parts either side of this gap into one"), null, (_, _) => JoinPartsRequested?.Invoke(this, seconds));
        }
        else
        {
            menu.Items.Add(Loc.T("Add a 5 s skip at {0}", FormatPrecise(seconds)), null,
                (_, _) => ReplaceSkips(_skips.Append(new SkipRange(seconds, Math.Min(_duration, seconds + 5))).ToList()));
        }

        if (EditSkips && index < 0 && SplitPartRequested is not null && IsJoinedAt?.Invoke(seconds) == true)
            menu.Items.Add(Loc.T("Split this joined part again"), null, (_, _) => SplitPartRequested?.Invoke(this, seconds));

        if (EditSkips)
        {
            var clear = menu.Items.Add(Loc.T("Clear all skips"), null, (_, _) => ReplaceSkips(new List<SkipRange>()));
            clear.Enabled = _skips.Count > 0;
        }

        menu.Closed += (_, _) => BeginInvoke(new Action(menu.Dispose));
        menu.Show(this, location);
    }

    private void ReplaceSkips(List<SkipRange> ranges)
    {
        var normalized = MockRtsp.SkipRanges.Normalize(ranges, _duration);
        _skips.Clear();
        _skips.AddRange(normalized);
        Invalidate();
        SkipRangesChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);

        if (e.Button == MouseButtons.Left && _duration > 0 && LabelStripArea.Contains(e.Location))
        {
            double seconds = XToTime(e.X);
            if (LabelGroups().Any(gr => gr.Part.Contains(seconds, _duration)))
                LabelPartRequested?.Invoke(this, seconds);
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hoverX = -1;
        if (_drag == DragMode.None)
            HidePreview();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);

        if (_duration <= 0)
            return;

        if ((ModifierKeys & Keys.Control) != 0)
        {
            ZoomAround(e.X, Math.Pow(1.25, e.Delta / 120.0));
        }
        else
        {
            _scrollSeconds -= e.Delta / 120.0 * ViewWidth * 0.15 / Math.Max(_pixelsPerSecond, 0.0001);
            ClampScroll();
            UpdateScrollBar();
            Invalidate();
        }

        _userScrolledAt = DateTime.UtcNow;
    }

    private void OnScrollBarScroll(object? sender, ScrollEventArgs e)
    {
        if (_updatingScrollBar || _pixelsPerSecond <= 0)
            return;

        _scrollSeconds = e.NewValue / _pixelsPerSecond;
        ClampScroll();
        _userScrolledAt = DateTime.UtcNow;
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_pixelsPerSecond > 0)
            _pixelsPerSecond = Math.Max(_pixelsPerSecond, MinPixelsPerSecond);
        ClampScroll();
        UpdateScrollBar();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ClearBitmaps();
            _preview.Dispose();
        }

        base.Dispose(disposing);
    }

    // ===================================================================== helpers

    private static double Clamp(double value, double min, double max) => value < min ? min : value > max ? max : value;

    private static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

    /// <summary>With tenths of a second, for skip edges, e.g. "01:23.4".</summary>
    private static string FormatPrecise(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds, 1)));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss\.f") : time.ToString(@"mm\:ss\.f");
    }

    private static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"mm\:ss");
    }

    /// <summary>
    /// The floating preview: a borderless window that never takes focus, showing one frame
    /// and its time.
    /// </summary>
    private sealed class PreviewPopup : Form
    {
        private Bitmap? _image;
        private string _caption = string.Empty;
        private string? _note;
        private bool _skipped;
        private Size _imageSize = new(192, 108);

        public PreviewPopup()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.Black;
            DoubleBuffered = true;
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOOLWINDOW = 0x80;
                const int WS_EX_NOACTIVATE = 0x08000000;
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        public void SetContent(Bitmap? image, Size imageSize, string caption, string? note, bool skipped)
        {
            _image = image;
            _imageSize = imageSize;
            _caption = caption;
            _note = note;
            _skipped = skipped;

            int captionHeight = Font.Height + 6;
            var size = new Size(_imageSize.Width + 4, _imageSize.Height + captionHeight + 4);
            if (Size != size)
                Size = size;

            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var imageRect = new Rectangle(2, 2, _imageSize.Width, _imageSize.Height);

            if (_image is not null)
            {
                g.DrawImage(_image, imageRect);
            }
            else
            {
                using var empty = new SolidBrush(Color.FromArgb(40, 40, 44));
                g.FillRectangle(empty, imageRect);
                TextRenderer.DrawText(g, _note ?? string.Empty, Font, imageRect, Color.Gray,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            }

            if (_skipped)
            {
                using var tint = new SolidBrush(Color.FromArgb(90, 200, 30, 30));
                g.FillRectangle(tint, imageRect);
            }

            var captionRect = new Rectangle(2, imageRect.Bottom, _imageSize.Width, ClientSize.Height - imageRect.Bottom - 2);
            TextRenderer.DrawText(g, _caption, Font, captionRect, _skipped ? Color.LightCoral : Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            using var border = new Pen(Color.FromArgb(110, 110, 120));
            g.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }
    }
}
