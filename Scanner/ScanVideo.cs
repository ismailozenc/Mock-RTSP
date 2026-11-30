namespace MockRtsp;

/// <summary>What changed in a <see cref="ScanVideo"/>.</summary>
[Flags]
public enum VideoChange
{
    None = 0,
    Gaps = 1,           // skips, so the playing parts
    Motion = 2,         // motion data (also while a motion scan is running) or its settings
    Labels = 4,         // vehicles, parts checked empty, parts to check
    Plates = 8,         // ground-truth plates
    Area = 16,          // detection area, road perspective
    Reading = 32,       // the plates read (a part was read, a new reading started)
    All = 63
}

/// <summary>
/// One video open in the scanner, and everything the scanner keeps about it: the gaps (skips) with
/// the motion data and the settings that picked them, the ground-truth plates, the vehicle labels,
/// where plates are read (all in "&lt;video&gt;.mockrtsp.json", see VideoSidecar), and the plate
/// reading ("&lt;video&gt;.mockrtsp.plates.json", see PlateScanFile). Every change is saved at once,
/// so the RTSP app shows it straight away. While a scan runs its results arrive here part by part
/// (<see cref="AddReadPart"/>) and the user can keep editing. Used from the UI thread only.
/// </summary>
internal sealed class ScanVideo : IDisposable
{
    private List<SkipRange> _skips = new();
    private List<PlateMark> _plates = new();
    private List<VehicleMark> _vehicles = new();
    private List<double> _emptyParts = new();
    private List<PartJoin> _joins = new();               // parts joined into one, to split again
    private readonly List<double> _toCheck = new();     // moments in parts prefilled and not looked at yet
    private MotionProfile? _liveMotion;                 // measured so far by a running motion scan

    private ScanVideo(string path, VideoInfo info)
    {
        Path = path;
        Info = info;
    }

    public string Path { get; }

    public string Name => System.IO.Path.GetFileName(Path);

    public VideoInfo Info { get; }

    public double Duration => Info.DurationSeconds;

    /// <summary>Why the files next to the video cannot be read; nothing is saved (or scanned) until they can.</summary>
    public string? LoadError { get; private set; }

    public bool CanEdit => LoadError is null;

    public IReadOnlyList<SkipRange> Skips => _skips;

    /// <summary>The motion data: the saved one, or what a running scan measured so far.</summary>
    public MotionProfile? Motion => _liveMotion ?? SavedMotion;

    public MotionProfile? SavedMotion { get; private set; }

    /// <summary>The settings the gaps were picked with; null when never scanned.</summary>
    public MotionSettings? MotionSettings { get; private set; }

    public IReadOnlyList<PlateMark> Plates => _plates;

    public IReadOnlyList<VehicleMark> Vehicles => _vehicles;

    public IReadOnlyList<double> EmptyParts => _emptyParts;

    /// <summary>Parts joined into one (oldest first), each with what it removed, so it can be split again.</summary>
    public IReadOnlyList<PartJoin> Joins => _joins;

    public ReadArea ReadArea { get; private set; } = ReadArea.WholePicture;

    /// <summary>The plates read (complete, or growing while a reading runs); null when never read.</summary>
    public PlateScan? Reading { get; private set; }

    /// <summary>Preview frames for the timeline's hover picture.</summary>
    public ThumbnailStrip? Previews { get; private set; }

    public List<PlayingPart> Parts => VehicleLabels.PlayingParts(_skips, Duration);

    public LabelSummary Summary => VehicleLabels.Summarize(_skips, _vehicles, _emptyParts, Duration);

    public bool Scanned => SavedMotion is not null;

    /// <summary>True when the gaps are exactly what the motion data gives with its settings (none changed by hand).</summary>
    public bool GapsFromMotion =>
        SavedMotion is null ? _skips.Count == 0
        : MotionSettings is not null && SameRanges(_skips, MotionSettings.StillParts(SavedMotion, Duration));

    public event EventHandler<VideoChange>? Changed;

    /// <summary>A line for the log.</summary>
    public event EventHandler<string>? Message;

    // ===================================================================== open

    /// <summary>Opens a video (FFmpeg reads its details) and reads its files. Throws InvalidOperationException if it is not a playable video.</summary>
    public static ScanVideo Open(string ffmpegPath, string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        var video = new ScanVideo(full, VideoInfo.Probe(ffmpegPath, full));
        video.Load();
        video.Previews = ThumbnailStrip.Start(ffmpegPath, full, video.Info);
        return video;
    }

    private void Load()
    {
        try
        {
            var saved = VideoSidecar.Load(Path, Duration);
            _skips = saved.Skips;
            SavedMotion = saved.Motion;
            MotionSettings = saved.MotionSettings;
            _plates = saved.Plates;
            _vehicles = saved.Vehicles;
            _emptyParts = saved.EmptyParts;
            _joins = saved.Joins;
            ReadArea = saved.ReadArea;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            LoadError = ex.Message;
            return;
        }

        try
        {
            Reading = PlateScanFile.Load(Path);
            _toCheck.AddRange(Reading?.ToCheck ?? Array.Empty<double>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Say($"{Name}: the plates read earlier cannot be shown ({ex.Message}). Reading them again replaces the file.");
        }
    }

    // ===================================================================== gaps

    /// <summary>Replaces the gaps (edited on the timeline) and saves them.</summary>
    public void SetSkips(IEnumerable<SkipRange> ranges)
    {
        _skips = SkipRanges.Normalize(ranges, Duration);
        if (!SkipRanges.LeavesSomethingToPlay(_skips, Duration))
            Say($"{Name}: every part is marked as a gap, so the RTSP app ignores the gaps until some are removed.");
        Save(VideoChange.Gaps);
    }

    // ===================================================================== joining parts

    /// <summary>The joins inside a part (it was made by joining parts), latest last.</summary>
    public List<PartJoin> JoinsIn(PlayingPart part) =>
        _joins.Where(j => j.Start >= part.Start - 0.001 && j.End <= part.End + 0.001).ToList();

    /// <summary>
    /// Joins a playing part with the next one: the gap between them is removed, so they play and
    /// are labelled as one part. Its vehicles stay. "No vehicles" marks are taken away unless both
    /// parts had none (the joined part then gets one mark), so a part still to label is never
    /// hidden in a part marked as empty. All of it is kept with the join for <see cref="Split"/>.
    /// Returns a line for the log.
    /// </summary>
    public string JoinWithNext(PlayingPart part)
    {
        var parts = Parts;
        int index = parts.FindIndex(p => Math.Abs(p.Start - part.Start) < 0.001);
        if (index < 0 || index + 1 >= parts.Count)
            throw new InvalidOperationException(Loc.T("Part {0} is the last part: there is no next part to join it with.", part.Number));

        var next = parts[index + 1];
        var gaps = _skips.Where(g => g.Start >= part.End - 0.001 && g.End <= next.Start + 0.001).ToList();
        if (gaps.Count == 0)
            throw new InvalidOperationException(Loc.T("There is no gap between part {0} and part {1}.", part.Number, next.Number));

        var groups = VehicleLabels.Group(new[] { part, next }, _vehicles, _emptyParts, Duration);
        bool bothEmpty = groups.All(g => g.MarkedEmpty && g.Vehicles.Count == 0);
        var removed = _emptyParts.Where(t => part.Contains(t, Duration) || next.Contains(t, Duration)).ToList();
        double? added = bothEmpty ? Math.Round((part.Start + next.End) / 2, 3) : null;

        _skips = SkipRanges.Normalize(_skips.Except(gaps), Duration);
        _emptyParts = VehicleLabels.NormalizeEmpty(_emptyParts.Except(removed).Concat(added is double a ? new[] { a } : Array.Empty<double>()), Duration);
        _joins.Add(new PartJoin(gaps, removed, added));
        Save(VideoChange.Gaps | VideoChange.Labels);

        return Loc.T("Parts {0} and {1} joined into one ({2} to {3}); Split again undoes it.", part.Number, next.Number,
            PlateMarks.FormatTime(part.Start), PlateMarks.FormatTime(next.End));
    }

    /// <summary>
    /// Undoes the latest join inside a part: its gaps come back, and the "no vehicles" marks as they
    /// were. Vehicles labelled meanwhile in what is a gap again are kept (Delete labels in gaps
    /// removes them). Returns a line for the log.
    /// </summary>
    public string Split(PlayingPart part)
    {
        var join = JoinsIn(part).LastOrDefault()
                   ?? throw new InvalidOperationException(Loc.T("Part {0} was not joined from other parts, so there is nothing to split.", part.Number));

        _skips = SkipRanges.Normalize(_skips.Concat(join.Gaps), Duration);
        var empty = _emptyParts.ToList();
        if (join.AddedEmpty is double a)
            empty.RemoveAll(t => Math.Abs(t - a) < 0.0005);
        _emptyParts = VehicleLabels.NormalizeEmpty(empty.Concat(join.RemovedEmpty), Duration);
        _joins.Remove(join);
        Save(VideoChange.Gaps | VideoChange.Labels);

        int outside = VehicleLabels.CountOutside(Parts, _vehicles, _emptyParts, Duration);
        return Loc.T("Part {0} split again at its {1} gap(s).", part.Number, join.Gaps.Count)
               + (outside > 0 ? " " + Loc.T("{0} label(s) are now in gaps (Delete labels in gaps removes them).", outside) : string.Empty);
    }

    /// <summary>Gaps picked again from the motion data replace every gap: the joins no longer apply.</summary>
    private void ForgetJoins()
    {
        if (_joins.Count == 0)
            return;
        Say($"{Name}: the gaps were picked again, so the {_joins.Count} join(s) of parts were replaced too.");
        _joins.Clear();
    }

    /// <summary>What a running motion scan measured so far (shown, not saved).</summary>
    public void ShowLiveMotion(MotionProfile? soFar)
    {
        _liveMotion = soFar;
        Changed?.Invoke(this, VideoChange.Motion);
    }

    /// <summary>
    /// A finished motion scan: keeps the data and picks the gaps with <paramref name="settings"/>.
    /// Gaps changed by hand are kept (the user can pick them again from the motion data).
    /// </summary>
    public void SetMotion(MotionProfile motion, MotionSettings settings)
    {
        bool replace = GapsFromMotion;
        _liveMotion = null;
        SavedMotion = motion;

        if (replace)
        {
            ForgetJoins();
            MotionSettings = settings;
            _skips = settings.StillParts(motion, Duration);
            double cut = _skips.Sum(r => r.Length);
            Say(_skips.Count == 0
                ? $"{Name}: gaps found: none (movement throughout, or none over {settings.ThresholdPercent:0.0} %), so it plays in full."
                : $"{Name}: gaps found: {_skips.Count}, {Time(cut)} of {Time(Duration)} cut; {Parts.Count} playing part(s).");
        }
        else
        {
            MotionSettings ??= settings;
            Say($"{Name}: motion measured again; the gaps you changed by hand are kept (Pick gaps again replaces them).");
        }

        Save(VideoChange.Gaps | VideoChange.Motion);
    }

    /// <summary>Stops showing a cancelled motion scan's partial data.</summary>
    public void ClearLiveMotion()
    {
        if (_liveMotion is null)
            return;
        _liveMotion = null;
        Changed?.Invoke(this, VideoChange.Motion);
    }

    /// <summary>Picks the gaps again from the saved motion data with these settings. Instant: no rescan.</summary>
    public void PickGaps(MotionSettings settings)
    {
        if (SavedMotion is null)
            throw new InvalidOperationException($"{Name} has no motion data yet: scan it first.");

        ForgetJoins();
        MotionSettings = settings;
        _skips = settings.StillParts(SavedMotion, Duration);
        Say($"{Name}: gaps picked again ({settings.Describe()}): {_skips.Count} gap(s), {Parts.Count} playing part(s).");
        Save(VideoChange.Gaps | VideoChange.Motion);
    }

    // ===================================================================== labels

    /// <summary>Replaces the vehicles of one playing part (and whether it is checked as having none), and saves.</summary>
    public void SetPartLabels(PlayingPart part, IReadOnlyList<VehicleMark> vehicles, bool markedEmpty)
    {
        var keep = _vehicles.Where(v => !part.Contains(v.Time, Duration)).Concat(vehicles).ToList();
        var empty = _emptyParts.Where(t => !part.Contains(t, Duration)).ToList();
        if (vehicles.Count == 0 && markedEmpty)
            empty.Add(Math.Round(part.Middle, 3));

        var newVehicles = VehicleLabels.Normalize(keep, Duration);
        var newEmpty = VehicleLabels.NormalizeEmpty(empty, Duration);
        if (newVehicles.SequenceEqual(_vehicles) && newEmpty.SequenceEqual(_emptyParts))
            return;

        _vehicles = newVehicles;
        _emptyParts = newEmpty;
        Save(VideoChange.Labels);
    }

    /// <summary>
    /// Sets when a vehicle's plate appears and disappears (dragged on the timeline), kept inside its
    /// part, and saves. False when the vehicle is not there any more.
    /// </summary>
    public bool SetVehicleMoments(VehicleMark vehicle, double appear, double disappear)
    {
        int index = _vehicles.FindIndex(v => v == vehicle);
        if (index < 0)
            index = _vehicles.FindIndex(v => Math.Abs(v.Time - vehicle.Time) < 0.0005 && v.Plate == vehicle.Plate);
        if (index < 0)
            return false;

        var part = Parts.FirstOrDefault(p => p.Contains(vehicle.Time, Duration));
        double Inside(double t) => part is null ? t : Math.Max(part.Start, Math.Min(part.End, t));
        var list = _vehicles.ToList();
        list[index] = list[index] with { Appear = Inside(appear), Disappear = Inside(disappear) };
        _vehicles = VehicleLabels.Normalize(list, Duration);
        Save(VideoChange.Labels);
        return true;
    }

    /// <summary>Deletes the labels that lie in gaps now (never streamed).</summary>
    public int DeleteLabelsInGaps()
    {
        int count = VehicleLabels.CountOutside(Parts, _vehicles, _emptyParts, Duration);
        if (count == 0)
            return 0;

        var parts = Parts;
        _vehicles = _vehicles.Where(v => parts.Any(p => p.Contains(v.Time, Duration))).ToList();
        _emptyParts = _emptyParts.Where(t => parts.Any(p => p.Contains(t, Duration))).ToList();
        Save(VideoChange.Labels);
        return count;
    }

    public void SetPlates(IEnumerable<PlateMark> plates)
    {
        _plates = PlateMarks.Normalize(plates, Duration);
        Save(VideoChange.Plates);
    }

    public void SetReadArea(ReadArea area)
    {
        if (area.SameAs(ReadArea.DetectionText, ReadArea.PerspectiveText))
            return;
        ReadArea = area;
        Save(VideoChange.Area);
    }

    // ===================================================================== parts to check

    /// <summary>True when the part was prefilled from the plates and not looked at yet.</summary>
    public bool IsToCheck(PlayingPart part) =>
        _toCheck.Any(t => part.Contains(t, Duration)) && _vehicles.Any(v => part.Contains(v.Time, Duration));

    public int ToCheckCount => Parts.Count(IsToCheck);

    /// <summary>The part has been looked at: its prefilled labels count as checked.</summary>
    public void MarkChecked(PlayingPart part)
    {
        if (_toCheck.RemoveAll(t => part.Contains(t, Duration)) > 0)
            SaveReading(VideoChange.Labels);
    }

    // ===================================================================== reading plates

    /// <summary>A new reading starts: the old one is replaced as soon as the first part is read.</summary>
    public void BeginReading(PlateScan empty)
    {
        Reading = empty with { ToCheck = null };
        SaveReading(VideoChange.Reading);
    }

    /// <summary>
    /// One part read: its cars are added to the reading and, when the part has no labels yet, it
    /// is prefilled with them (see <see cref="Prefill"/>). Returns the prefill's note, or null.
    /// </summary>
    public string? AddReadPart(ScannedPart part, IReadOnlyList<PlateCar> cars)
    {
        if (Reading is not { } reading)
            return null;

        Reading = reading with
        {
            Parts = reading.Parts.Append(part).ToList(),
            Cars = reading.Cars.Concat(cars).OrderBy(c => c.Time).ToList()
        };

        var playing = Parts.FirstOrDefault(p => p.Contains((part.Start + part.End) / 2, Duration));
        string? note = playing is null ? null : PrefillPart(playing, out _);
        SaveReading(VideoChange.Reading | VideoChange.Labels);
        if (note is null)
            return null;

        Save(VideoChange.Labels);
        return note;
    }

    /// <summary>Prefills every unlabelled part from the plates read (for a reading made earlier).</summary>
    public string Prefill()
    {
        if (Reading is null)
            return Loc.T("No plates read yet.");

        int parts = 0, vehicles = 0, unknown = 0;
        foreach (var part in Parts)
        {
            string? note = PrefillPart(part, out int added);
            if (note is null)
                continue;
            if (added > 0)
            {
                parts++;
                vehicles += added;
            }
            else
            {
                unknown++;
            }
        }

        if (parts > 0)
        {
            Save(VideoChange.Labels);
            SaveReading(VideoChange.Labels);
        }

        string done = parts == 0
            ? Loc.T("No part without labels could be prefilled.")
            : Loc.T("Prefilled {0} part(s) with {1} vehicle(s) (most likely plate and direction): check them (blue in the list).", parts, vehicles);
        return unknown == 0 ? done : done + " " + Loc.T("{0} part(s) left to label: nothing tells a car's direction there.", unknown);
    }

    /// <summary>
    /// Fills one part that has no labels yet (no vehicles, not checked as empty: parts labelled by hand
    /// are never touched) with the cars read in it: each car whose plate was read at least once, at
    /// the moment it was first read, with its most read text, its most likely direction, and its
    /// plate appearing and disappearing at its first and last read. A car whose direction nothing
    /// tells is left out (the part stays to check); when none is left the part stays to label. A
    /// prefilled part is marked to check.
    /// Returns a note when the part had cars to prefill (added = 0: left to label), else null.
    /// </summary>
    private string? PrefillPart(PlayingPart part, out int added)
    {
        added = 0;
        if (Reading is null || _vehicles.Any(v => part.Contains(v.Time, Duration)) || _emptyParts.Any(t => part.Contains(t, Duration)))
            return null;

        var read = Reading.CarsIn(part, Duration).Where(c => c.Plate.Length > 0).ToList();
        if (read.Count == 0)
            return null;
        var cars = read.Where(c => c.MostLikelyDirection is not null).ToList();
        if (cars.Count == 0)
            return Loc.T("part {0}: nothing tells a car's direction, left to label", part.Number);

        foreach (var car in cars)
            _vehicles.Add(new VehicleMark(Math.Round(car.Time, 3), car.MostLikelyDirection!.Value, car.Plate,
                Math.Max(part.Start, Math.Min(car.Start, car.Time)), Math.Min(part.End, Math.Max(car.End, car.Time))));
        _vehicles = VehicleLabels.Normalize(_vehicles, Duration);
        _toCheck.Add(Math.Round(part.Middle, 3));
        added = cars.Count;
        return read.Count > cars.Count
            ? Loc.T("part {0} prefilled with {1} vehicle(s); {2} left out (nothing tells their direction): add them from the cars list", part.Number, cars.Count, read.Count - cars.Count)
            : Loc.T("part {0} prefilled with {1} vehicle(s)", part.Number, cars.Count);
    }

    /// <summary>A reading that ended (finished or stopped): saved as it is.</summary>
    public void EndReading() => SaveReading(VideoChange.Reading);

    // ===================================================================== saving

    private void Save(VideoChange change)
    {
        if (LoadError is not null)
            throw new InvalidOperationException($"{Name}: its file cannot be read ({LoadError}), so nothing is saved. Fix or delete the file first.");

        try
        {
            VideoSidecar.SaveScan(Path, new ScanData(_skips, SavedMotion, MotionSettings, _plates, _vehicles, _emptyParts, ReadArea, _joins));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ErrorReporter.Report(ex, $"Saving {Path}");
            Say($"ERROR: {Name}: the change is shown but could not be saved next to the video ({ex.Message}).");
        }

        Changed?.Invoke(this, change);
    }

    private void SaveReading(VideoChange change)
    {
        if (Reading is { } reading)
        {
            var moments = _toCheck.Distinct().OrderBy(t => t).ToList();
            Reading = reading with { ToCheck = moments.Count == 0 ? null : moments };
            try
            {
                PlateScanFile.Save(Path, Reading);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorReporter.Report(ex, $"Saving the plates read in {Path}");
                Say($"ERROR: {Name}: the plates read could not be saved next to the video ({ex.Message}).");
            }
        }

        Changed?.Invoke(this, change);
    }

    private void Say(string message) => Message?.Invoke(this, message);

    private static bool SameRanges(IReadOnlyList<SkipRange> a, IReadOnlyList<SkipRange> b) =>
        a.Count == b.Count
        && a.Zip(b, (x, y) => Math.Abs(x.Start - y.Start) < 0.002 && Math.Abs(x.End - y.End) < 0.002).All(same => same);

    private static string Time(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds, 1)));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss\.f") : time.ToString(@"mm\:ss\.f");
    }

    public void Dispose() => Previews?.Dispose();
}
