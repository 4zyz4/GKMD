using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace GKMD.Internal;

/// <summary>Per-controller touch and pen state for <see cref="TouchPacker"/>:
/// the contacts the last submit reported, and the scan clock. Used under the
/// controller's submit lock.</summary>
internal sealed class TouchBuffers
{
    internal readonly Dictionary<int, GKTouchContact> Down = new();
    internal GKMouseButtons Buttons;
    internal long ScanFrom;
    internal int LastScan;
    internal GKTouchContact LastPenAt;
    internal bool HasPenAt;
}

/// <summary>Packs <see cref="GKTouchContact"/> and <see cref="GKPenState"/>
/// into the reports a profile's own descriptor declares. The descriptor is
/// parsed by <see cref="HidReportBuilder"/>; the fields of the selected
/// input report are split into fingers by their usages, as a precision
/// touchpad or touchscreen declares them.
///
/// <para>A touch report needs Tip Switch, Contact Identifier, X and Y in
/// each finger, and Contact Count at report level. A pen needs Tip Switch, X
/// and Y. The fields' logical ranges are the profile's, so a caller's values
/// are clamped to them.</para></summary>
internal sealed class TouchPacker
{
    private const ushort PageGenericDesktop = 0x01, PageButton = 0x09, PageDigitizer = 0x0D;
    private const ushort TipPressure = 0x30, InRange = 0x32, Invert = 0x3C, XTilt = 0x3D,
        YTilt = 0x3E, Azimuth = 0x3F, Twist = 0x41, TipSwitch = 0x42, BarrelSwitch = 0x44,
        Eraser = 0x45, Confidence = 0x47, Width = 0x48, Height = 0x49,
        ContactIdentifier = 0x51, ContactCount = 0x54, ScanTime = 0x56, SecondaryBarrel = 0x5A;

    private static uint U(ushort page, ushort id) => ((uint)page << 16) | id;
    private static readonly uint X = U(PageGenericDesktop, 0x30), Y = U(PageGenericDesktop, 0x31);

    private sealed class Slot
    {
        private readonly Dictionary<uint, List<HidReportBuilder.InputField>> _at = new();
        private readonly Dictionary<uint, HidReportBuilder.InputField> _last = new();

        public bool Has(uint u) => _at.ContainsKey(u);
        public bool HasFromAnotherField(uint u, HidReportBuilder.InputField f) =>
            _last.TryGetValue(u, out var g) && !ReferenceEquals(g, f);

        public void Add(uint u, HidReportBuilder.InputField f)
        {
            if (!_at.TryGetValue(u, out var list)) _at[u] = list = new List<HidReportBuilder.InputField>();
            list.Add(f);
            _last[u] = f;
        }

        public HidReportBuilder.InputField? First(uint u) =>
            _at.TryGetValue(u, out var l) && l.Count > 0 ? l[0] : null;

        public void Put(byte[] frame, uint u, int value, int idOffset)
        {
            if (!_at.TryGetValue(u, out var list)) return;
            foreach (var f in list)
                HidReportBuilder.WriteBits(frame, f.BitOffset + idOffset, f.BitSize,
                    Math.Clamp(value, f.LogicalMin, f.LogicalMax));
        }
    }

    private static bool IsContactUsage(uint u) =>
        u == X || u == Y
        || (PageOf(u) == PageDigitizer && IdOf(u) is TipSwitch or InRange or Confidence
                or ContactIdentifier or Width or Height or TipPressure or Azimuth);

    private readonly HidReportBuilder _builder;
    private readonly int _idOffset;
    private readonly int _frameBytes;
    private readonly List<Slot> _fingers = new();
    private readonly Slot _touchLevel = new();
    private readonly List<(int Button, HidReportBuilder.InputField Field)> _touchButtons = new();
    private readonly Slot _pen = new();
    private readonly int _contactsPerReport;
    private readonly int _maxContacts;

    public readonly GKTouchLayout? TouchLayout;
    public readonly GKPenLayout? PenLayout;

    public bool HasTouch => TouchLayout != null;
    public bool HasPen => PenLayout != null;

    public TouchPacker(ControllerProfile profile)
    {
        _builder = profile.GetOrBuildReportBuilder()
            ?? throw new InvalidOperationException($"Profile '{profile.Id}' has a descriptor but it could not be parsed.");
        _idOffset = _builder.InputReportId != 0 ? 8 : 0;
        _frameBytes = _builder.InputReportByteSize;
        if (_frameBytes <= 0)
            throw new InvalidOperationException($"Profile '{profile.Id}' declares no input report.");

        var touch = profile.Touch;
        if (touch != null)
        {
            var fields = _builder.InputFields;
            Slot? current = null;
            foreach (var f in fields)
            {
                if (f.IsConstant) continue;
                uint u = U(f.UsagePage, f.Usage);
                if (!IsContactUsage(u)) { _touchLevel.Add(u, f); continue; }
                if (current == null || current.HasFromAnotherField(u, f))
                {
                    current = new Slot();
                    _fingers.Add(current);
                }
                current.Add(u, f);
            }
            // Every finger needs Tip Switch, Contact Identifier, X and Y.
            if (_fingers.Count == 0 || !_fingers.TrueForAll(s =>
                    s.Has(U(PageDigitizer, TipSwitch)) && s.Has(X) && s.Has(Y)
                    && s.Has(U(PageDigitizer, ContactIdentifier))))
                throw new InvalidOperationException(
                    $"Profile '{profile.Id}' declares no touchscreen or touchpad collection whose fingers carry " +
                    "Tip Switch, Contact Identifier, X and Y.");

            foreach (var f in fields)
            {
                if (f.IsConstant) continue;
                uint u = U(f.UsagePage, f.Usage);
                if (PageOf(u) == PageButton && IdOf(u) is > 0 and <= 16)
                    _touchButtons.Add((IdOf(u), f));
            }

            var first = _fingers[0];
            var idField = first.First(U(PageDigitizer, ContactIdentifier))!;
            _contactsPerReport = _fingers.Count;
            _maxContacts = Math.Max(_contactsPerReport, touch.MaxContacts > 0 ? touch.MaxContacts : _contactsPerReport);
            uint buttons = 0;
            foreach (var b in _touchButtons) buttons |= 1u << (b.Button - 1);
            TouchLayout = new GKTouchLayout
            {
                IsTouchpad = touch.IsTouchpad || _touchButtons.Count > 0,
                ContactsPerReport = _contactsPerReport,
                MaxContacts = _maxContacts,
                MaxContactId = idField.LogicalMax,
                X = Range(first.First(X))!.Value,
                Y = Range(first.First(Y))!.Value,
                Width = Range(first.First(U(PageDigitizer, Width))),
                Height = Range(first.First(U(PageDigitizer, Height))),
                Pressure = Range(first.First(U(PageDigitizer, TipPressure))),
                Azimuth = Range(first.First(U(PageDigitizer, Azimuth))),
                Buttons = (GKMouseButtons)buttons,
                HasInRange = _fingers.TrueForAll(s => s.Has(U(PageDigitizer, InRange))),
            };
        }

        if (profile.Pen != null)
        {
            foreach (var f in _builder.InputFields)
            {
                if (f.IsConstant) continue;
                uint u = U(f.UsagePage, f.Usage);
                if (!_pen.HasFromAnotherField(u, f)) _pen.Add(u, f);
            }
            if (!_pen.Has(U(PageDigitizer, TipSwitch)) || !_pen.Has(X) || !_pen.Has(Y)
                || _pen.Has(U(PageDigitizer, ContactIdentifier)))
                throw new InvalidOperationException(
                    $"Profile '{profile.Id}' declares no pen collection carrying Tip Switch, X and Y.");

            GKPenButtons buttons = GKPenButtons.None;
            if (_pen.Has(U(PageDigitizer, BarrelSwitch))) buttons |= GKPenButtons.Barrel;
            if (_pen.Has(U(PageDigitizer, Eraser))) buttons |= GKPenButtons.Eraser;
            if (_pen.Has(U(PageDigitizer, Invert))) buttons |= GKPenButtons.Invert;
            if (_pen.Has(U(PageDigitizer, SecondaryBarrel))) buttons |= GKPenButtons.SecondaryBarrel;
            PenLayout = new GKPenLayout
            {
                X = Range(_pen.First(X))!.Value,
                Y = Range(_pen.First(Y))!.Value,
                Pressure = Range(_pen.First(U(PageDigitizer, TipPressure))),
                TiltX = Range(_pen.First(U(PageDigitizer, XTilt))),
                TiltY = Range(_pen.First(U(PageDigitizer, YTilt))),
                Twist = Range(_pen.First(U(PageDigitizer, Twist))),
                Buttons = buttons,
                HasInRange = _pen.Has(U(PageDigitizer, InRange)),
            };
        }
    }

    private static GKRange? Range(HidReportBuilder.InputField? f) =>
        f == null ? null : new GKRange(f.LogicalMin, f.LogicalMax);

    private static ushort PageOf(uint u) => (ushort)(u >> 16);
    private static ushort IdOf(uint u) => (ushort)u;

    private byte[] NewFrame()
    {
        var frame = new byte[_frameBytes];
        if (_builder.InputReportId != 0) frame[0] = _builder.InputReportId;
        return frame;
    }

    // ── Touch ────────────────────────────────────────────────────────────

    /// <summary>The reports one touch submit becomes, in send order. A
    /// contact the last submit reported and this one does not is lifted
    /// where it was. A touchpad button with no contact down takes one
    /// report with none. Callers write the frames in order, waiting for the
    /// device to take each from the section before the next.</summary>
    public List<byte[]> PackTouch(ReadOnlySpan<GKTouchContact> contacts, GKMouseButtons buttons, TouchBuffers s)
    {
        if (TouchLayout == null)
            throw new InvalidOperationException(
                "This profile's descriptor declares no touchscreen or touchpad collection.");
        var layout = TouchLayout;
        if (contacts.Length > layout.MaxContacts)
            throw new ArgumentException(
                $"{contacts.Length} contacts is more than this descriptor carries, {layout.MaxContacts}.",
                nameof(contacts));

        var seen = new HashSet<int>();
        foreach (var c in contacts)
        {
            if ((uint)c.Id > (uint)layout.MaxContactId)
                throw new ArgumentOutOfRangeException(nameof(contacts),
                    $"Contact {c.Id} is outside this descriptor's Contact Identifier range, 0 to {layout.MaxContactId}.");
            if (!seen.Add(c.Id))
                throw new ArgumentException($"Contact {c.Id} appears twice in one submit.", nameof(contacts));
        }

        if (s.ScanFrom == 0) s.ScanFrom = Stopwatch.GetTimestamp();
        var frames = new List<byte[]>();
        var items = new List<(GKTouchContact C, bool Lift)>();
        int lifts = 0;
        foreach (var (id, _) in s.Down)
            if (!seen.Contains(id)) lifts++;

        if (lifts > 0 && contacts.Length + lifts > layout.ContactsPerReport)
        {
            // The lifts first, beside the contacts that stay as they were.
            foreach (var (id, last) in s.Down) items.Add((last, !seen.Contains(id)));
            EmitFrame(items, buttons, s, frames);
            items.Clear();
            lifts = 0;
        }
        foreach (var c in contacts) items.Add((c, false));
        if (lifts > 0)
            foreach (var (id, last) in s.Down)
                if (!seen.Contains(id)) items.Add((last, true));
        EmitFrame(items, buttons, s, frames);

        s.Down.Clear();
        foreach (var c in contacts) s.Down[c.Id] = c;
        s.Buttons = buttons;
        return frames;
    }

    private void EmitFrame(List<(GKTouchContact C, bool Lift)> items, GKMouseButtons buttons,
        TouchBuffers s, List<byte[]> frames)
    {
        int per = _fingers.Count;
        int reports = Math.Max(1, (items.Count + per - 1) / per);
        int scan = NextScan(s);
        for (int n = 0; n < reports; n++)
        {
            var frame = NewFrame();
            for (int k = 0; k < per; k++)
            {
                int i = n * per + k;
                if (i >= items.Count) break;
                PutContact(frame, _fingers[k], items[i].C, items[i].Lift);
            }
            _touchLevel.Put(frame, U(PageDigitizer, ContactCount), n == 0 ? items.Count : 0, _idOffset);
            _touchLevel.Put(frame, U(PageDigitizer, ScanTime), scan, _idOffset);
            foreach (var (button, f) in _touchButtons)
                HidReportBuilder.WriteBits(frame, f.BitOffset + _idOffset, f.BitSize,
                    (int)(((uint)buttons >> (button - 1)) & 1u));
            frames.Add(frame);
        }
    }

    private void PutContact(byte[] frame, Slot finger, in GKTouchContact c, bool lift)
    {
        finger.Put(frame, U(PageDigitizer, TipSwitch), lift || c.Hover ? 0 : 1, _idOffset);
        finger.Put(frame, U(PageDigitizer, InRange), lift ? 0 : 1, _idOffset);
        finger.Put(frame, U(PageDigitizer, Confidence), c.Palm ? 0 : 1, _idOffset);
        finger.Put(frame, U(PageDigitizer, ContactIdentifier), c.Id, _idOffset);
        finger.Put(frame, X, c.X, _idOffset);
        finger.Put(frame, Y, c.Y, _idOffset);
        finger.Put(frame, U(PageDigitizer, Width), c.Width, _idOffset);
        finger.Put(frame, U(PageDigitizer, Height), c.Height, _idOffset);
        finger.Put(frame, U(PageDigitizer, TipPressure), lift || c.Hover ? 0 : c.Pressure, _idOffset);
        finger.Put(frame, U(PageDigitizer, Azimuth), c.Azimuth, _idOffset);
    }

    private int NextScan(TouchBuffers s)
    {
        var f = _touchLevel.First(U(PageDigitizer, ScanTime));
        if (f == null) return 0;
        long modulus = (long)f.LogicalMax - f.LogicalMin + 1;
        if (modulus <= 1) return f.LogicalMin;
        long ticks = (Stopwatch.GetTimestamp() - s.ScanFrom) * 10_000 / Stopwatch.Frequency;
        if (ticks <= s.LastScan) ticks = s.LastScan + 1;
        s.LastScan = (int)ticks;
        return (int)(f.LogicalMin + ticks % modulus);
    }

    /// <summary>The frames that lift every contact the last touch submit
    /// left down, each where it was, and let go of every button. Empty when
    /// nothing is down.</summary>
    public List<byte[]> LiftFrames(TouchBuffers s)
    {
        var frames = new List<byte[]>();
        if (TouchLayout == null || (s.Down.Count == 0 && s.Buttons == GKMouseButtons.None)) return frames;
        var down = new List<GKTouchContact>(s.Down.Values);
        int per = _fingers.Count;
        int reports = Math.Max(1, (down.Count + per - 1) / per);
        int scan = 0;
        if (_touchLevel.First(U(PageDigitizer, ScanTime)) is { } sf)
        {
            long modulus = (long)sf.LogicalMax - sf.LogicalMin + 1;
            scan = modulus > 1 ? (int)(sf.LogicalMin + (s.LastScan + 1) % modulus) : sf.LogicalMin;
        }
        for (int n = 0; n < reports; n++)
        {
            var frame = NewFrame();
            for (int k = 0; k < per && n * per + k < down.Count; k++)
                PutContact(frame, _fingers[k], down[n * per + k], lift: true);
            _touchLevel.Put(frame, U(PageDigitizer, ContactCount), n == 0 ? down.Count : 0, _idOffset);
            _touchLevel.Put(frame, U(PageDigitizer, ScanTime), scan, _idOffset);
            frames.Add(frame);
        }
        s.Down.Clear();
        s.Buttons = GKMouseButtons.None;
        return frames;
    }

    // ── Pen ──────────────────────────────────────────────────────────────

    /// <summary>One pen report. Out of range, every switch is off and the
    /// pressure zero, at the last position in range.</summary>
    public byte[] PackPen(in GKPenState p, TouchBuffers s)
    {
        if (PenLayout == null)
            throw new InvalidOperationException("This profile's descriptor declares no pen collection.");
        var frame = NewFrame();
        bool inRange = p.InRange || p.Tip;
        if (inRange) { s.LastPenAt = new GKTouchContact { X = p.X, Y = p.Y }; s.HasPenAt = true; }
        int x = s.HasPenAt ? s.LastPenAt.X : p.X;
        int y = s.HasPenAt ? s.LastPenAt.Y : p.Y;
        _pen.Put(frame, U(PageDigitizer, TipSwitch), inRange && p.Tip ? 1 : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, InRange), inRange ? 1 : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, BarrelSwitch), inRange && (p.Buttons & GKPenButtons.Barrel) != 0 ? 1 : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, Eraser), inRange && (p.Buttons & GKPenButtons.Eraser) != 0 ? 1 : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, Invert), inRange && (p.Buttons & GKPenButtons.Invert) != 0 ? 1 : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, SecondaryBarrel), inRange && (p.Buttons & GKPenButtons.SecondaryBarrel) != 0 ? 1 : 0, _idOffset);
        _pen.Put(frame, X, x, _idOffset);
        _pen.Put(frame, Y, y, _idOffset);
        _pen.Put(frame, U(PageDigitizer, TipPressure), inRange && p.Tip ? p.Pressure : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, XTilt), inRange ? p.TiltX : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, YTilt), inRange ? p.TiltY : 0, _idOffset);
        _pen.Put(frame, U(PageDigitizer, Twist), inRange ? p.Twist : 0, _idOffset);
        return frame;
    }
}
