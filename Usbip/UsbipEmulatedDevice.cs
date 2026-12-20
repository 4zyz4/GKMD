using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace GKMD.Internal.Usbip;

/// <summary>One emulated composite USB device behind the USB/IP server
/// (issue #39). Owns the control-transfer state machine, the endpoint
/// dispatch, the pending-URB bookkeeping, and the bridges to the SDK's
/// existing per-controller shared-memory contract, so an
/// <see cref="GKMD.GKController"/> works over this backend without
/// a single change to its own code:
///
/// <list type="bullet">
/// <item>Input: a pump thread waits on Global\GKMDInputEvent&lt;N&gt;
/// (the same event <c>SubmitState</c> signals), seqlock-reads the input
/// section, and builds the wire report exactly as driver.c does: the
/// report is InputReportByteLength bytes, zero-filled, with
/// FirstInputReportId prepended on the legacy path and the extended
/// buffer passed through verbatim when ExtendedReportSize is set.</item>
/// <item>Output: interrupt-OUT transfers and SET_REPORT writes publish to
/// the Global\GKMDOutput&lt;N&gt; ring with driver.c's discipline
/// (reserve Head atomically, fill the slot, fence, publish slot.SeqNo,
/// doorbell last), so <c>GKController.OutputReceived</c> and
/// <c>OutputDecoded</c> fire as before.</item>
/// <item>Feature reads: the Sony Get_Feature table is driver.c's, byte for
/// byte (0x05/41 and 0x02/37-41 carrying the neutral calibration, 0x09/20
/// and 0x12/16 with the synthetic MAC for DS5 and DS4 respectively,
/// 0x20/64 and 0xA3/49 carrying real firmware info, 0x22/64 answering the
/// Bluetooth-patch read, VID 0x054C gated), including the HID_FEATURE_READ
/// ring notification that drives the extendedReport.armOn watcher.</item>
/// </list>
///
/// <para>PID FFB feature serving is deliberately absent here: no usbip
/// profile declares a PID block (they are Sony composite personas). A
/// future PID profile must port driver.c's PID Get/SetFeature handling
/// first.</para>
///
/// <para>Isochronous endpoints route to <see cref="UsbAudioEngine"/>;
/// completions come back on the pacing thread and are serialized onto the
/// connection by the server's send lock.</para></summary>
internal sealed class UsbipEmulatedDevice : IDisposable
{
    public UsbDescriptorSet Descriptors { get; }
    public UsbAudioEngine? Audio { get; }
    public string BusId { get; }

    /// <summary>Controller index, kept so the synthetic pairing MAC in
    /// BuildFeatureStub is stable and unique per controller (#43).</summary>
    private readonly int _index;
    public uint Devid { get; }

    private readonly HidReportBuilder? _builder;
    private readonly bool _hasHid;
    private readonly bool _switchProtocol;
    /// <summary>True for the Xbox One persona: the DATA section carries a
    /// 14-byte GIP input payload and <see cref="_gip"/> owns the wire
    /// protocol instead of the generic descriptor-driven encoder.</summary>
    private readonly bool _gipProtocol;
    /// <summary>True for the Xbox Series X|S persona (PID 0x0B12): the GIP
    /// metadata advertises the console-function-map / dynamic-latency
    /// interfaces and the shared payload is 15 bytes (14-byte body + Share).</summary>
    private readonly bool _gipSeries;
    private GipResponder? _gip;
    private readonly Queue<QueuedFrame> _gipReplies = new();     // 0x02/0x03/0x04/0x07/0x01 replies, served before stream frames
    private uint _lastGipSharedSeqNo;
    private int _gipSendErrCount;
    /// <summary>The one interrupt-IN endpoint the input pump answers (the
    /// profile's HID input pipe, or 0x81 for the Xbox 360 vendor persona).
    /// Every other interrupt-IN endpoint stalls.</summary>
    private readonly byte _inputEndpoint;
    /// <summary>Switch device type reported to the host: 1 = Joy-Con (L),
    /// 2 = Joy-Con (R), 3 = Pro Controller. Sourced from the profile PID.</summary>
    private readonly byte _switchDeviceType;
    private readonly int _rawInputSize;
    private readonly GKMD.Internal.VendorControlRequest[]? _vendorRequests;
    // The vendor table's answers, decoded once at construction: a GET on
    // them happens at every enumeration.
    private readonly byte[]?[]? _vendorResponses;
    // HID Enhanced Wheel Support: non-zero when the profile declares a
    // Resolution Multiplier feature (high-resolution mouse). The feature
    // report is report 0; GET_REPORT(Feature, 0) returns the current value
    // and SET_REPORT(Feature, 0) stores it.
    private readonly int _resolutionMultiplier;
    private byte _resolutionMultiplierValue;
    // Feature reports the profile answers itself (a precision touchpad's
    // certification report is 257 bytes), and the configuration collection's
    // Device Mode, which Windows writes when the device starts.
    private readonly Dictionary<byte, FeatureAnswerSpec>? _featureAnswers;
    private readonly TouchSpec? _touchSpec;
    private readonly IntPtr _inputView;
    private readonly IntPtr _outputView;
    private readonly AutoResetEvent _outputEvent;
    private AutoResetEvent? _inputWaitEvent;
    private readonly Thread? _inputThread;
    private volatile bool _stop;
    private int _disposed;

    /// <summary>True once Dispose has begun. The server ends the connection
    /// at the next command, and the input pump stops, so a device disposed
    /// under an open import answers nothing more.</summary>
    internal bool IsDisposed => _stop;

    // The connection's serialized sender; null until attached. Claimed
    // and released with CompareExchange so a racing second import can
    // never steal or clear another connection's ownership.
    private UsbipServer.Connection? _connection;

    private readonly object _hidLock = new();
    private readonly Queue<QueuedFrame> _frameQueue = new();     // built wire reports awaiting a read
    private readonly Stack<byte[]> _spareFrames = new();         // buffers a dropped or answered frame gives back
    private readonly Queue<uint> _pendingInterruptIn = new();    // seqnums of parked interrupt IN URBs
    // Buffer length of each parked interrupt IN read, by seqnum: an answer
    // carries at most the bytes its URB asked for. Guarded by _hidLock.
    private readonly Dictionary<uint, int> _parkedInLength = new();
    private byte[] _lastInputReport;
    private int _lastInputReportLength;
    private uint _lastSharedSeqNo;

    // The input pump's own report, so a frame it takes allocates nothing.
    private readonly int _reportCapacity;
    private readonly byte[] _pumpReport;

    // The connection reader's control reply, so a GET_REPORT or a feature
    // stub is answered from a buffer the device keeps. Control transfers
    // are answered on the connection's single reader thread.
    private readonly byte[] _controlReply;

    /// <summary>One report waiting for a read: its buffer and the bytes it
    /// uses. The buffer goes back to <see cref="_spareFrames"/> once a read
    /// is answered or the queue drops it.</summary>
    private readonly struct QueuedFrame
    {
        public readonly byte[] Buffer;
        public readonly int Length;
        public QueuedFrame(byte[] buffer, int length) { Buffer = buffer; Length = length; }
    }

    // 鈹€鈹€ Switch Pro protocol responder state (VID 057E PID 2009) 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    private readonly object _switchLock = new();
    private readonly Queue<QueuedFrame> _switchReplies = new();  // 0x81/0x21 replies, served before stream frames
    private readonly byte[] _switchBody = new byte[48];          // latest consumer-packed 0x30 body
    private volatile bool _switchImuEnabled;
    // Input report mode the host last selected through subcommand 0x03:
    // 0x30 full, 0x31 NFC/IR, 0x3F simple HID. The streamer emits exactly
    // the matching body shape: full-mode 0x30 with timer/battery, or the
    // 12-byte 0x3F simple frame with buttons first and no timer/battery.
    // Start in 0x3F: that is the descriptor's standard gamepad report, so
    // Windows HID/DirectInput has real input before any protocol host
    // arrives. SDL/eden send 0x03 0x30 during init and switch to full.
    private volatile byte _switchInputMode = 0x3F;
    // Latest frame of each shape, for GET_REPORT(Input) polling: the host
    // names the report ID in wValue, and 0x3F/0x30 now have different
    // lengths and shapes.
    private readonly byte[] _switchSimpleReport = new byte[SwitchSimpleFrameSize];
    private readonly byte[] _switchFullReport = new byte[SwitchFrameSize];
    private int _switchTimerCounter;
    private uint _lastSwitchSharedSeqNo;
    // Diagnostic sampling timestamps (SwitchLog, env-gated).
    private long _switchLastInLogMs;
    private long _switchLastBodyLogMs;
    private int _switchLastBodyLen = -1;
    private long _switchLastFrameLogMs;
    private byte _switchLastLoggedMode = 0xFF;
    private long _switchLastGetReportLogMs;
    private long _switchLastRumbleLogMs;
    private static readonly byte[] SwitchMacTemplate = { 0x98, 0xB6, 0xE9, 0x48, 0x4D, 0x30 };

    // Sony test command state machine
    private readonly SonyTestCommandHandler _testCmd = new();
    private const int ResponseBufferMaxLength = 256;
    private byte[] _testCmdResponse = new byte[ResponseBufferMaxLength];
    private int _testCmdResponseLength;
    private bool _testCmdReady;
    private int _testCmdPagesRemaining;
    private byte _testCmdTelemetryDeviceId;
    private byte _testCmdTelemetryActionId;
    private byte _testCmdStandardDeviceId;
    private byte _testCmdStandardActionId;

    // Device state.
    private volatile byte _configurationValue;

    private const int MaxFrameQueue = 8;

    public UsbipEmulatedDevice(ControllerProfile profile, int index)
    {
        _index = index;
        Descriptors = new UsbDescriptorSet(profile, index);
        BusId = $"1-{index + 1}";
        Devid = (1u << 16) | (uint)(index + 1);

        _hasHid = Descriptors.HasHidInterface;
        _inputEndpoint = Descriptors.InputEndpoint;
        // The Switch family (Pro 0x2009, Joy-Con L 0x2006, Joy-Con R 0x2007)
        // drives its own 0x30 wire format from the submitted body and never
        // uses the generic descriptor-driven encoder, so skip the (203-byte,
        // vendor-blob) report-descriptor parse entirely.
        _switchProtocol = Descriptors.VendorId == 0x057E &&
            (Descriptors.ProductId == 0x2009 || Descriptors.ProductId == 0x2006 ||
             Descriptors.ProductId == 0x2007);
        _switchDeviceType = Descriptors.ProductId == 0x2006 ? (byte)0x01
            : Descriptors.ProductId == 0x2007 ? (byte)0x02
            : (byte)0x03;
        _gipProtocol = !_switchProtocol && (profile.UsbConfiguration?.Gip ?? false);
        _gipSeries = _gipProtocol && (profile.UsbConfiguration?.GipSeries ?? false);
        _builder = (_hasHid && !_switchProtocol && !_gipProtocol) ? profile.GetOrBuildReportBuilder() : null;
        _rawInputSize = _builder != null && _builder.InputReportByteSize > 0
            ? _builder.InputReportByteSize
            : (profile.InputReportSize ?? 64);
        _vendorRequests = profile.UsbConfiguration?.VendorRequests?.ToArray();
        if (_vendorRequests != null)
        {
            _vendorResponses = new byte[_vendorRequests.Length][];
            for (int i = 0; i < _vendorRequests.Length; i++)
            {
                string? hex = _vendorRequests[i].Response;
                if (!string.IsNullOrEmpty(hex))
                    _vendorResponses[i] = Convert.FromHexString(hex.Replace(" ", "").Replace("-", ""));
            }
        }
        _resolutionMultiplier = profile.UsbConfiguration?.ResolutionMultiplier ?? 0;
        _touchSpec = profile.Touch;
        int answerMax = ResponseBufferMaxLength;
        if (profile.FeatureAnswers is { Count: > 0 } answers)
        {
            _featureAnswers = new Dictionary<byte, FeatureAnswerSpec>(answers.Count);
            foreach (var a in answers)
            {
                _featureAnswers[a.ReportId] = a;
                // The reply buffer carries the largest answer whole.
                if (a.Data.Length > answerMax) answerMax = a.Data.Length;
            }
        }
        // Enumerating as high-resolution (logical 1 = physical max 120) avoids
        // depending on a host-side SET before the first scroll. A host that
        // writes the feature overwrites this.
        _resolutionMultiplierValue = _resolutionMultiplier > 0 ? (byte)1 : (byte)0;
        _reportCapacity = Math.Max(Math.Max(_rawInputSize, 64), SharedMemoryIO.EXTENDED_DATA_CAPACITY);
        _pumpReport = new byte[_reportCapacity];
        _controlReply = new byte[Math.Max(_reportCapacity, answerMax)];
        _lastInputReport = new byte[_reportCapacity];
        _lastInputReportLength = Math.Max(1, _rawInputSize);
        if (_builder != null && _builder.InputReportId != 0) _lastInputReport[0] = _builder.InputReportId;
        if (_switchProtocol)
        {
            _lastInputReportLength = SwitchSimpleFrameSize;
            _lastInputReport[0] = 0x3F;
            _switchSimpleReport[0] = 0x3F;
            _switchFullReport[0] = 0x30;
            // Neutral 12-bit sticks: 0x800 packed little-nibble = 00 08 80.
            _switchBody[5] = 0x00; _switchBody[6] = 0x08; _switchBody[7] = 0x80;
            _switchBody[8] = 0x00; _switchBody[9] = 0x08; _switchBody[10] = 0x80;

            if (SwitchLog.Enabled)
                SwitchLog.Write($"create index={index} vid=0x{Descriptors.VendorId:X4} " +
                                $"pid=0x{Descriptors.ProductId:X4} type={_switchDeviceType} " +
                                $"log={SwitchLog.PathForDisplay}");
        }

        // Sections and events first, so both this device and the
        // GKController constructed after it see the same objects.
        _inputView = SharedMemoryIO.EnsureInputMapping(index);
        _outputView = SharedMemoryIO.EnsureOutputMapping(index);
        _outputEvent = SharedMemoryIO.EnsureOutputEvent(index);
        _inputWaitEvent = SharedMemoryIO.OpenInputEventForWait(index);

        if (_gipProtocol)
        {
            _gip = new GipResponder((src, rid, data) => PublishOutput(src, rid, data), index, _gipSeries);
            GipLog.Write($"create index={index} vid={Descriptors.VendorId:X4} pid={Descriptors.ProductId:X4} series={_gipSeries}");
        }

        var cfg = profile.UsbConfiguration;
        bool hasAudioStream = false;
        if (cfg != null)
        {
            foreach (var iface in cfg.Interfaces)
            {
                if (iface.Function == "audioStreamingOut" || iface.Function == "audioStreamingIn")
                {
                    hasAudioStream = true;
                    break;
                }
            }
        }
        Audio = hasAudioStream ? new UsbAudioEngine(profile, CompleteIsoOnWire) : null;

        // A pure-audio device has no interrupt-IN endpoint to carry input
        // reports, so it needs no shared-memory input pump at all.
        bool hasInterruptIn = false;
        foreach (var ep in Descriptors.Endpoints.Values)
        {
            if (ep.TransferType == 3 && (ep.Address & 0x80) != 0)
            {
                hasInterruptIn = true;
                break;
            }
        }
        if (hasInterruptIn)
        {
            _inputThread = new Thread(InputPumpLoop)
            {
                IsBackground = true,
                Name = $"GKUsbipInput_{index}",
                Priority = ThreadPriority.AboveNormal,
            };
            _inputThread.Start();
        }
    }

    /// <summary>Claim this device for one connection. A second import
    /// while attached is refused ST_DEV_BUSY by the server.</summary>
    public bool TryClaimConnection(UsbipServer.Connection connection)
    {
        // A device disposed after the server found it is gone.
        if (_stop) return false;
        if (Interlocked.CompareExchange(ref _connection, connection, null) != null)
            return false;
        if (_stop)
        {
            Interlocked.CompareExchange(ref _connection, null, connection);
            return false;
        }
        return true;
    }

    public void DetachConnection(UsbipServer.Connection connection)
    {
        if (_stop) return; // Dispose released the device already
        if (Interlocked.CompareExchange(ref _connection, null, connection) != connection)
            return; // a different connection owns the device
        Audio?.Clear();
        lock (_hidLock)
        {
            _pendingInterruptIn.Clear();
            _parkedInLength.Clear();
            ClearQueuesLocked();
        }
        if (_switchProtocol)
        {
            _switchImuEnabled = false;
            _switchInputMode = 0x3F;
            Interlocked.Exchange(ref _switchTimerCounter, 0);
            _lastSwitchSharedSeqNo = 0;
        }
        if (_gipProtocol)
        {
            _gip?.Reset();
            _lastGipSharedSeqNo = 0;
        }
    }

    // 鈹€鈹€ Input pump: shared section 鈫?interrupt IN 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€

    /// <summary>An interrupt IN read parked on its endpoint, with the
    /// length its URB asked for. Caller holds <see cref="_hidLock"/>.</summary>
    private void ParkInLocked(uint seqnum, int transferLength)
    {
        _pendingInterruptIn.Enqueue(seqnum);
        _parkedInLength[seqnum] = Math.Max(0, transferLength);
    }

    /// <summary>How much of a <paramref name="length"/>-byte answer the
    /// parked read <paramref name="seqnum"/> takes: no more than its URB
    /// asked for. A seqnum with no recorded length is one answered from a
    /// queued frame, which the caller caps itself. Caller holds
    /// <see cref="_hidLock"/>.</summary>
    private int TakeInLengthLocked(uint seqnum, int length) =>
        _parkedInLength.Remove(seqnum, out int want) ? Math.Min(length, want) : length;

    /// <summary>Whether an extended frame of <paramref name="length"/> bytes
    /// whose first byte is <paramref name="firstByte"/> goes out: on a
    /// device with an HID interface only at the declared length of the input
    /// report that byte names, or without report IDs of the one input
    /// report. A device with no HID interface, and the Switch and GIP
    /// responders, keep sending what their protocol says.</summary>
    private bool SendsExtendedFrame(byte firstByte, int length)
    {
        if (_builder is not { } builder) return true;
        int declared = builder.InputReportByteSize;
        if (declared <= 0) return true;
        return builder.InputReportId != 0
            ? firstByte == builder.InputReportId && length == declared
            : length == declared;
    }

    private void InputPumpLoop()
    {
        if (_gipProtocol)
        {
            GipPumpLoop();
            return;
        }
        if (_switchProtocol)
        {
            SwitchPumpLoop();
            return;
        }
        while (!_stop)
        {
            try
            {
                if (_inputWaitEvent != null)
                    _inputWaitEvent.WaitOne(500);
                else
                    Thread.Sleep(4);
                if (_stop) break;

                int length;
                if (!TryReadInputFrame(_pumpReport, out length, out bool extended)) continue;
                // The frame is this device's now; a touch submit may write
                // the next report of its hybrid frame.
                SharedMemoryIO.SignalInputRead(_index);
                var report = new ReadOnlySpan<byte>(_pumpReport, 0, length);

                // An extended frame goes out only at the declared length of
                // the input report it names. Any other frame is not sent,
                // and the last report stands for the reads and for
                // GET_REPORT(Input).
                if (extended && !SendsExtendedFrame(report[0], length)) continue;

                uint seq = 0;
                bool have = false;
                lock (_hidLock)
                {
                    report.CopyTo(_lastInputReport);
                    _lastInputReportLength = length;
                    if (_pendingInterruptIn.Count > 0)
                    {
                        seq = _pendingInterruptIn.Dequeue();
                        have = true;
                    }
                    else
                    {
                        // No read parked. The frame takes a buffer from the
                        // pool, or the buffer of the oldest frame a full
                        // queue drops.
                        byte[] buffer = TakeFrameBufferLocked();
                        report.CopyTo(buffer);
                        _frameQueue.Enqueue(new QueuedFrame(buffer, length));
                    }
                }
                if (have) SendInterruptInReply(seq, report);
            }
            catch
            {
                // Same containment contract as GKController.OutputPollLoop:
                // a transient failure must not kill the pump. The SDK's
                // per-frame SetEvent redelivers within one frame interval.
            }
        }
    }

    /// <summary>Caller holds <see cref="_hidLock"/>: a buffer for a frame
    /// the pump keeps, taking the end of a full queue or a spent one.</summary>
    private byte[] TakeFrameBufferLocked()
    {
        if (_frameQueue.Count >= MaxFrameQueue) RecycleFrameLocked(_frameQueue.Dequeue().Buffer);
        while (_spareFrames.Count > 0)
        {
            byte[] buffer = _spareFrames.Pop();
            if (buffer.Length >= _reportCapacity) return buffer;
        }
        return new byte[_reportCapacity];
    }

    /// <summary>A frame buffer the device owns, taken under the lock the
    /// queue and pool share.</summary>
    private byte[] RentFrameBuffer()
    {
        lock (_hidLock) return TakeFrameBufferLocked();
    }

    /// <summary>Caller holds <see cref="_hidLock"/>.</summary>
    private void RecycleFrameLocked(byte[] buffer)
    {
        if (buffer.Length >= _reportCapacity && _spareFrames.Count < MaxFrameQueue + 2)
            _spareFrames.Push(buffer);
    }

    /// <summary>Caller holds <see cref="_hidLock"/>: drop every queued
    /// report and keep its buffer.</summary>
    private void ClearQueuesLocked()
    {
        while (_frameQueue.Count > 0) RecycleFrameLocked(_frameQueue.Dequeue().Buffer);
        while (_switchReplies.Count > 0) RecycleFrameLocked(_switchReplies.Dequeue().Buffer);
        while (_gipReplies.Count > 0) RecycleFrameLocked(_gipReplies.Dequeue().Buffer);
    }

    /// <summary>Seqlock read of the shared input section plus the wire
    /// report build, mirroring driver.c ReadSharedInput + the report
    /// assembly in its worker (driver.c:1240-1296). The report goes into
    /// <paramref name="report"/> and nothing is allocated. Between the two
    /// reads of the sequence number only the bytes the report takes are
    /// copied: the two sizes, then the extended report or the data.</summary>
    private unsafe bool TryReadInputFrame(Span<byte> report, out int length, out bool extended)
    {
        length = 0;
        extended = false;
        IntPtr view = _inputView;
        if (view == IntPtr.Zero) return false;
        byte* v = (byte*)view;

        bool hasHid = _builder != null;
        int expectedSize = hasHid && _builder!.InputReportByteSize > 0 ? _builder.InputReportByteSize : 17;
        bool hasReportId = hasHid && _builder!.InputReportId != 0;
        int maxData = hasReportId ? Math.Max(expectedSize - 1, 16) : expectedSize;
        if (hasReportId && expectedSize > 1) maxData = expectedSize - 1;

        uint seq1, seq2;
        int retries = 4;
        do
        {
            seq1 = Volatile.Read(ref *(uint*)v);
            Thread.MemoryBarrier();
            extended = false;

            int extSize = Unsafe.ReadUnaligned<int>(v + SharedMemoryIO.EXTENDED_SIZE_OFFSET);
            if (extSize > 0 && extSize <= SharedMemoryIO.EXTENDED_DATA_CAPACITY)
            {
                new ReadOnlySpan<byte>(v + SharedMemoryIO.EXTENDED_DATA_OFFSET, extSize).CopyTo(report);
                length = extSize;
                extended = true;
            }
            else if (!hasHid)
            {
                // Vendor-class (non-HID) interfaces carry an opaque raw input
                // report with no Report ID. Transmit exactly _rawInputSize
                // bytes from the DATA section verbatim (e.g. the 20-byte
                // Xbox 360 wired report).
                int size = Math.Min(_rawInputSize, SharedMemoryIO.DATA_CAPACITY);
                new ReadOnlySpan<byte>(v + SharedMemoryIO.DATA_OFFSET, size).CopyTo(report);
                length = size;
            }
            else
            {
                int dataLen = Unsafe.ReadUnaligned<int>(v + 4);
                if (dataLen > maxData) dataLen = maxData;
                if (dataLen > SharedMemoryIO.DATA_CAPACITY) dataLen = SharedMemoryIO.DATA_CAPACITY;
                if (dataLen < 0) dataLen = 0;

                // The report is expectedSize bytes, zero past the data.
                var r = report[..expectedSize];
                r.Clear();
                var data = new ReadOnlySpan<byte>(v + SharedMemoryIO.DATA_OFFSET, dataLen);
                if (hasReportId)
                {
                    r[0] = _builder!.InputReportId;
                    data[..Math.Min(dataLen, expectedSize - 1)].CopyTo(r[1..]);
                }
                else
                {
                    data.CopyTo(r);
                }
                length = expectedSize;
            }

            Thread.MemoryBarrier();
            seq2 = Volatile.Read(ref *(uint*)v);
        } while ((seq1 != seq2 || (seq1 & 1) != 0) && --retries > 0);
        if (seq1 != seq2 || (seq1 & 1) != 0) { length = 0; return false; }
        if (seq1 == _lastSharedSeqNo) { length = 0; return false; } // no new frame
        _lastSharedSeqNo = seq1;
        return true;
    }

    // 鈹€鈹€ Xbox One GIP responder (045E:02EA) 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    //
    // The vendor-class Xbox One persona speaks Microsoft's Gaming Input
    // Protocol instead of HID. The consumer packs the 14-byte
    // gip_gamepad_pkt_input body (XboxOneGipInput layout: buttons, triggers,
    // sticks) into the shared DATA section via SubmitRawReport; this side owns
    // the GIP header/sequence framing, the announce/identify/status handshake
    // and the guide virtual-key report. The host's power/LED/rumble/identify
    // commands arrive on the interrupt OUT endpoint and are decoded by
    // GipResponder. See GipResponder / GipProtocol and xone's bus/protocol.c.

    private void GipPumpLoop()
    {
        if (_gip == null) return;

        SendGipFrame(_gip.EncodeHello(), control: true);
        GipLog.Write("gip pump: sent initial HELLO (0x02)");
        long lastAnnounce = Environment.TickCount64;
        long lastStatus = 0;
        long lastInputSend = 0;
        bool loggedActive = false;
        Span<byte> body = stackalloc byte[15];

        while (!_stop)
        {
            try
            {
                if (_inputWaitEvent != null)
                    _inputWaitEvent.WaitOne(8);
                else
                    Thread.Sleep(8);
                if (_stop) break;

                long now = Environment.TickCount64;

                // Keep announcing until the host answers; a booting host may
                // enumerate before its GIP stack is ready to read.
                if (!_gip.HostSeen && now - lastAnnounce >= 500)
                {
                    SendGipFrame(_gip.EncodeHello(), control: true);
                    lastAnnounce = now;
                }

                bool changed = false;
                if (TryReadGipPayload(body))
                    changed = _gip.UpdatePayload(body);

                if (_gip.Active && !loggedActive)
                {
                    loggedActive = true;
                    GipLog.Write("gip pump: host seen -> streaming INPUT");
                }

                if (_gip.Active)
                {
                    if (_gip.TakeGuideChange(out bool down))
                        SendGipFrame(_gip.EncodeGuide(down), control: true);

                    // Spec: input reports go out only when the payload changed,
                    // plus a slow keep-alive so a parked URB is still serviced.
                    if (changed || now - lastInputSend >= 250)
                    {
                        byte[] frame = RentFrameBuffer();
                        int length = _gip.BuildInputFrame(frame);
                        SendGipFrame(frame, length, control: false);
                        lastInputSend = now;
                    }

                    if (now - lastStatus >= 1000)
                    {
                        SendGipFrame(_gip.EncodeStatus(), control: true);
                        lastStatus = now;
                    }
                }
            }
            catch
            {
                // Same containment contract as the other pumps: a transient
                // failure must not kill the thread.
            }
        }
    }

    /// <summary>Seqlock read of the GIP input payload from the shared DATA
    /// section: 14 bytes for the Xbox One, 15 for the Series (body + Share).
    /// Keeps the last body when no new frame has arrived.</summary>
    private bool TryReadGipPayload(Span<byte> body)
    {
        IntPtr view = _inputView;
        if (view == IntPtr.Zero) return false;

        Span<byte> snap = stackalloc byte[SharedMemoryIO.SHARED_INPUT_SIZE];
        uint seq1, seq2;
        int retries = 4;
        do
        {
            seq1 = (uint)Marshal.ReadInt32(view, 0);
            Thread.MemoryBarrier();
            unsafe
            {
                fixed (byte* dst = snap)
                    Buffer.MemoryCopy((void*)view, dst, snap.Length, snap.Length);
            }
            Thread.MemoryBarrier();
            seq2 = (uint)Marshal.ReadInt32(view, 0);
        } while ((seq1 != seq2 || (seq1 & 1) != 0) && --retries > 0);
        if (seq1 != seq2 || (seq1 & 1) != 0) return false;
        if (seq1 == _lastGipSharedSeqNo) return false;
        _lastGipSharedSeqNo = seq1;

        int dataLen = BitConverter.ToInt32(snap[4..]);
        // Series adds a trailing console-function-map byte (Share) after the
        // 14-byte gamepad body.
        int cap = _gipSeries ? 15 : 14;
        if (dataLen > cap) dataLen = cap;
        if (dataLen <= 0) return false;
        snap.Slice(SharedMemoryIO.DATA_OFFSET, dataLen).CopyTo(body);
        body[dataLen..cap].Clear();
        return true;
    }

    /// <summary>Completes a parked interrupt-IN URB with <paramref name="frame"/>
    /// immediately, or queues it. Control replies (announce/identify/status/
    /// guide/ack) preempt stream frames in <see cref="_gipReplies"/>.</summary>
    private void SendGipFrame(byte[] frame, bool control)
        => SendGipFrame(frame, frame.Length, control);

    private void SendGipFrame(byte[] frame, int length, bool control)
    {
        uint seq = 0;
        bool have = false;
        lock (_hidLock)
        {
            if (_pendingInterruptIn.Count > 0)
            {
                seq = _pendingInterruptIn.Dequeue();
                have = true;
            }
            else
            {
                var q = control ? _gipReplies : _frameQueue;
                if (q.Count >= MaxFrameQueue) RecycleFrameLocked(q.Dequeue().Buffer);
                q.Enqueue(new QueuedFrame(frame, length));
            }
        }
        if (have)
        {
            SendInterruptInReply(seq, new ReadOnlySpan<byte>(frame, 0, length));
            lock (_hidLock) RecycleFrameLocked(frame);
        }
    }

    private void HandleGipOutput(ReadOnlySpan<byte> payload)
    {
        _gip?.HandleHostBuffer(payload, f => SendGipFrame(f, control: true));
    }

    // 鈹€鈹€ Switch Pro protocol responder (057E:2009) 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    //
    // Port of driver.c's SwitchHandle* family (GKMD issue #33) onto the
    // USB/IP transport. The consumer packs the 48-byte report-0x30 body
    // (SwitchProPacker layout: [0]counter [1]battery [2..4]buttons [5..10]
    // sticks [11]vibrator [12..47]IMU x3) into the shared DATA section via
    // SubmitRawReport. This side owns the wire framing, the request/reply
    // state machine and the fabricated SPI image, and streams report 0x30 at
    // the real 15 ms cadence so SDL's HIDAPI_DriverSwitch completes its USB
    // init (0x80 handshake, 0x01 subcommands) and eden sees a genuine pad.
    //
    // Exactly one input shape streams at a time, selected by the report mode
    // the host last set through subcommand 0x03:
    //   0x3F        -> 12-byte report 0x3F, the descriptor's standard HID
    //                  gamepad (buttons, hat, X/Y/Rx/Ry, no timer/battery)
    //   0x30 / 0x31 -> 64-byte Nintendo full report 0x30 (timer, battery,
    //                  buttons, sticks, vibrator, IMU)
    // Never stream both: they are different wire formats, not two views of
    // one frame. eden's own joycon driver parses report 0x3F as the
    // "input-only" digital-stick packet (byte 3 nibbles are left/right stick
    // directions), while SDL/DirectInput parse it as hat + analog sticks.
    // Interleaving 0x3F into a full-mode stream makes eden read its right
    // stick as permanently pushed, and the reverse mixes timer/battery into
    // a simple frame. The real pad switches shape the same way, so after a
    // full-mode host closes and restores 0x3F, DirectInput sees the pad
    // again on its next read.

    private const byte SwitchBatteryConn = 0x91; // full + charging, wired
    private const byte SwitchVibrator = 0xB0;
    private const int SwitchFrameSize = 64;
    private const int SwitchSimpleFrameSize = 12;

    private void SwitchPumpLoop()
    {
        while (!_stop)
        {
            try
            {
                if (_inputWaitEvent != null)
                    _inputWaitEvent.WaitOne(15);
                else
                    Thread.Sleep(15);
                if (_stop) break;

                byte mode = _switchInputMode;
                bool fullMode = mode == 0x30 || mode == 0x31;
                int frameSize = fullMode ? SwitchFrameSize : SwitchSimpleFrameSize;

                TryReadSwitchBody();

                byte[] frame;
                lock (_hidLock) frame = TakeFrameBufferLocked();
                if (fullMode) BuildSwitchFrame(frame);
                else BuildSwitchSimpleFrame(frame);

                if (SwitchLog.Enabled
                    && (mode != _switchLastLoggedMode
                        || SwitchLog.Due(ref _switchLastFrameLogMs)))
                {
                    SwitchLog.Hex($"stream rid=0x{frame[0]:X2} len={frameSize} mode=0x{mode:X2}",
                                  frame.AsSpan(0, frameSize), 24);
                    _switchLastLoggedMode = mode;
                }

                uint seq = 0;
                bool have = false;
                lock (_hidLock)
                {
                    // Subcommand 0x03 may have switched the shape between the
                    // mode read above and this lock. Never publish a frame of
                    // the old shape after that point: the host's input thread
                    // starts as soon as the 0x21 reply lands.
                    if (_switchInputMode != mode)
                    {
                        RecycleFrameLocked(frame);
                        continue;
                    }
                    _lastInputReportLength = frameSize;
                    frame.AsSpan(0, frameSize).CopyTo(_lastInputReport);
                    frame.AsSpan(0, frameSize).CopyTo(
                        fullMode ? _switchFullReport : _switchSimpleReport);
                    if (_pendingInterruptIn.Count > 0)
                    {
                        seq = _pendingInterruptIn.Dequeue();
                        have = true;
                    }
                    else
                    {
                        _frameQueue.Enqueue(new QueuedFrame(frame, frameSize));
                    }
                }
                if (have)
                {
                    SendInterruptInReply(seq, new ReadOnlySpan<byte>(frame, 0, frameSize));
                    lock (_hidLock) RecycleFrameLocked(frame);
                }
            }
            catch
            {
                // Same containment contract as the generic input pump.
            }
        }
    }

    /// <summary>Seqlock read of the 48-byte Switch body from the shared DATA
    /// section. Keeps the last body when no new frame has arrived so the
    /// streamer always has a full state to send.</summary>
    private void TryReadSwitchBody()
    {
        IntPtr view = _inputView;
        if (view == IntPtr.Zero) return;

        Span<byte> snap = stackalloc byte[SharedMemoryIO.SHARED_INPUT_SIZE];
        uint seq1, seq2;
        int retries = 4;
        do
        {
            seq1 = (uint)Marshal.ReadInt32(view, 0);
            Thread.MemoryBarrier();
            unsafe
            {
                fixed (byte* dst = snap)
                    Buffer.MemoryCopy((void*)view, dst, snap.Length, snap.Length);
            }
            Thread.MemoryBarrier();
            seq2 = (uint)Marshal.ReadInt32(view, 0);
        } while ((seq1 != seq2 || (seq1 & 1) != 0) && --retries > 0);
        if (seq1 != seq2 || (seq1 & 1) != 0) return;
        if (seq1 == _lastSwitchSharedSeqNo) return;
        _lastSwitchSharedSeqNo = seq1;

        int dataLen = BitConverter.ToInt32(snap[4..]);
        if (dataLen > _switchBody.Length) dataLen = _switchBody.Length;
        if (dataLen < 0) dataLen = 0;
        if (dataLen == 0) return;
        lock (_switchLock)
            snap.Slice(SharedMemoryIO.DATA_OFFSET, dataLen).CopyTo(_switchBody);

        if (SwitchLog.Enabled
            && (dataLen != _switchLastBodyLen || SwitchLog.Due(ref _switchLastBodyLogMs)))
        {
            SwitchLog.Hex($"submit body len={dataLen} seq={seq1}",
                          snap.Slice(SharedMemoryIO.DATA_OFFSET, dataLen), 32);
            _switchLastBodyLen = dataLen;
        }
    }

    /// <summary>Build one 64-byte report-0x30 full-mode frame from the latest
    /// body, with the timer/battery/vibrator bytes overlaid (driver.c
    /// SwitchStreamProc), into a buffer the caller owns.</summary>
    private void BuildSwitchFrame(byte[] frame)
    {
        const int size = SwitchFrameSize;
        var f = frame.AsSpan(0, size);
        f.Clear();
        f[0] = 0x30;
        f[1] = (byte)Interlocked.Increment(ref _switchTimerCounter);
        f[2] = SwitchBatteryConn;
        lock (_switchLock)
        {
            _switchBody.AsSpan(2, 9).CopyTo(f[3..12]);
            if (_switchImuEnabled) _switchBody.AsSpan(12, 36).CopyTo(f[13..49]);
        }
        f[12] = SwitchVibrator;
    }

    /// <summary>Build one 12-byte report-0x3F simple HID frame: two button
    /// bytes at 1-2, the hat in the low nibble of byte 3, then X/Y/Rx/Ry as
    /// unsigned 16-bit little-endian at 4-11. This is the layout SDL's
    /// SwitchSimpleStatePacket_t and the descriptor's standard gamepad use.
    /// No timer or battery byte exists in this shape; a host that selected
    /// simple mode reads bytes 1-2 as its first buttons, so those bytes must
    /// never be the full-mode timer/battery pair. eden's own joycon driver
    /// reads 0x3F as a different, digital-stick "input-only" packet, which
    /// is why this frame is only streamed while the host is in 0x3F mode.</summary>
    private void BuildSwitchSimpleFrame(byte[] frame)
    {
        var f = frame.AsSpan(0, SwitchSimpleFrameSize);
        f.Clear();
        f[0] = 0x3F;

        Span<byte> state = stackalloc byte[9];
        lock (_switchLock)
            _switchBody.AsSpan(2, 9).CopyTo(state);

        GetSwitchSimpleState(state,
            out byte b1, out byte b2, out byte hat,
            out ushort ax, out ushort ay, out ushort arx, out ushort ary);

        f[1] = b1;
        f[2] = b2;
        f[3] = (byte)(hat & 0x0F);
        BinaryPrimitives.WriteUInt16LittleEndian(f[4..], ax);
        BinaryPrimitives.WriteUInt16LittleEndian(f[6..], ay);
        BinaryPrimitives.WriteUInt16LittleEndian(f[8..], arx);
        BinaryPrimitives.WriteUInt16LittleEndian(f[10..], ary);
    }

    /// <summary>Translate the packed Nintendo 9-byte buttons+sticks slice
    /// (state[0..2] buttons, state[3..8] two 12-bit stick pairs) into the
    /// descriptor's simple HID fields. Mirrors driver.c's
    /// SwitchBuildSimpleFrame, including the HID down-positive Y inversion
    /// and the 0x3F hat encoding (0-7 clockwise from up, 8 = null).</summary>
    private static void GetSwitchSimpleState(ReadOnlySpan<byte> state,
        out byte b1, out byte b2, out byte hat,
        out ushort ax, out ushort ay, out ushort arx, out ushort ary)
    {
        byte n0 = state[0]; // Y X B A SR SL R ZR
        byte n1 = state[1]; // Minus Plus RStick LStick Home Capture
        byte n2 = state[2]; // Down Up Right Left SR SL L ZL

        b1 = 0;
        if ((n0 & 0x04) != 0) b1 |= 0x01; // B
        if ((n0 & 0x08) != 0) b1 |= 0x02; // A
        if ((n0 & 0x01) != 0) b1 |= 0x04; // Y
        if ((n0 & 0x02) != 0) b1 |= 0x08; // X
        if ((n2 & 0x40) != 0) b1 |= 0x10; // L
        if ((n0 & 0x40) != 0) b1 |= 0x20; // R
        if ((n2 & 0x80) != 0) b1 |= 0x40; // ZL
        if ((n0 & 0x80) != 0) b1 |= 0x80; // ZR

        b2 = 0;
        if ((n1 & 0x01) != 0) b2 |= 0x01; // Minus
        if ((n1 & 0x02) != 0) b2 |= 0x02; // Plus
        if ((n1 & 0x08) != 0) b2 |= 0x04; // LStick
        if ((n1 & 0x04) != 0) b2 |= 0x08; // RStick
        if ((n1 & 0x10) != 0) b2 |= 0x10; // Home
        if ((n1 & 0x20) != 0) b2 |= 0x20; // Capture

        bool down  = (n2 & 0x01) != 0;
        bool up    = (n2 & 0x02) != 0;
        bool right = (n2 & 0x04) != 0;
        bool left  = (n2 & 0x08) != 0;
        hat = 8; // null state
        if (up && right)         hat = 1;
        else if (right && down)  hat = 3;
        else if (down && left)   hat = 5;
        else if (left && up)     hat = 7;
        else if (up)             hat = 0;
        else if (right)          hat = 2;
        else if (down)           hat = 4;
        else if (left)           hat = 6;

        ushort lx = (ushort)(state[3] | ((state[4] & 0x0F) << 8));
        ushort ly = (ushort)((state[4] >> 4) | (state[5] << 4));
        ushort rx = (ushort)(state[6] | ((state[7] & 0x0F) << 8));
        ushort ry = (ushort)((state[7] >> 4) | (state[8] << 4));

        ax  = ScaleSwitchStick(lx, invert: false);
        ay  = ScaleSwitchStick(ly, invert: true);
        arx = ScaleSwitchStick(rx, invert: false);
        ary = ScaleSwitchStick(ry, invert: true);
    }

    /// <summary>Rescale a packed 12-bit stick value (0x800 centre, 0x600
    /// range) into the descriptor's unsigned 16-bit logical range. The
    /// Nintendo body is up-positive, HID is down-positive, so Y and Ry pass
    /// invert=true.</summary>
    private static ushort ScaleSwitchStick(ushort value12, bool invert)
    {
        int defl = (int)value12 - 0x800;
        if (invert) defl = -defl;
        int scaled = 32768 + defl * 32768 / 0x600;
        return (ushort)Math.Clamp(scaled, 0, 65535);
    }

    /// <summary>Queue a synthesized reply frame (0x81/0x21). Completes a parked
    /// interrupt IN immediately when one exists; otherwise parks it ahead of
    /// the stream frames in <see cref="_switchReplies"/>. Takes ownership of
    /// <paramref name="reply"/> and returns it to the pool once sent.</summary>
    private void SwitchQueueReply(byte[] reply, int length)
    {
        uint seq = 0;
        bool have = false;
        lock (_hidLock)
        {
            if (_pendingInterruptIn.Count > 0)
            {
                seq = _pendingInterruptIn.Dequeue();
                have = true;
            }
            else
            {
                if (_switchReplies.Count >= MaxFrameQueue)
                    RecycleFrameLocked(_switchReplies.Dequeue().Buffer);
                _switchReplies.Enqueue(new QueuedFrame(reply, length));
            }
        }
        if (have)
        {
            SendInterruptInReply(seq, new ReadOnlySpan<byte>(reply, 0, length));
            lock (_hidLock) RecycleFrameLocked(reply);
        }
    }

    /// <summary>Output report 0x80 USB init commands (dekuNukem USB-HID-Notes):
    /// status, handshake, high-speed, ForceUSB. Payload here is the bytes
    /// after the report ID (payload[0] = proprietary command id).</summary>
    private void SwitchHandleProprietary(ReadOnlySpan<byte> payload)
    {
        byte cmd = payload.Length > 0 ? payload[0] : (byte)0;
        if (SwitchLog.Enabled)
            SwitchLog.Hex($"proprietary cmd=0x{cmd:X2}", payload, 40);
        switch (cmd)
        {
            case 0x01: // Status: 81 01 00 <type> <MAC reversed>
            case 0x02: // Handshake ack (load-bearing for BTrySetupUSB)
            case 0x03: // Baud-switch / high-speed ack
                break;
            default:   // ForceUSB / ClearUSB / ResetMCU have no defined reply
                return;
        }

        var reply = RentFrameBuffer();
        var r = reply.AsSpan(0, SwitchFrameSize);
        r.Clear();
        r[0] = 0x81;
        r[1] = cmd;
        if (cmd == 0x01)
        {
            r[2] = 0x00;
            r[3] = _switchDeviceType;
            for (int i = 0; i < 6; i++) r[4 + i] = SwitchMac(5 - i);
        }
        SwitchQueueReply(reply, SwitchFrameSize);
    }

    /// <summary>Output report 0x01 rumble + subcommand -> input report 0x21.
    /// Payload is the bytes after the report ID: [counter, rumble L x4,
    /// rumble R x4, subcommand, args...].</summary>
    private void SwitchHandleSubcommand(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 10) return;

        byte subcmd = payload[9];
        var args = payload[10..];

        if (SwitchLog.Enabled)
            SwitchLog.Hex($"subcommand 0x{subcmd:X2} args={args.Length}", args, 32);

        var reply = RentFrameBuffer();
        var r = reply.AsSpan(0, SwitchFrameSize);
        r.Clear();
        r[0] = 0x21;
        r[1] = (byte)Interlocked.Increment(ref _switchTimerCounter);
        r[2] = SwitchBatteryConn;
        lock (_switchLock)
        {
            _switchBody.AsSpan(2, 9).CopyTo(r[3..12]);
            if (_switchImuEnabled) _switchBody.AsSpan(12, 36).CopyTo(r[13..49]);
        }
        r[12] = SwitchVibrator;
        r[13] = 0x80; // generic ACK default
        r[14] = subcmd;

        switch (subcmd)
        {
            case 0x02: // Request device info
                r[13] = 0x82;
                r[15] = 0x03; // firmware 03.8B
                r[16] = 0x8B;
                r[17] = _switchDeviceType; // 1=L, 2=R, 3=Pro
                r[18] = 0x02;
                for (int i = 0; i < 6; i++) r[19 + i] = SwitchMac(i);
                r[25] = 0x01;
                r[26] = 0x01; // colors live in SPI
                break;

            case 0x03: // Set input report mode
                if (args.Length >= 1 &&
                    (args[0] == 0x30 || args[0] == 0x31 || args[0] == 0x3F))
                {
                    // 0x30/0x31 switch the stream to the full Nintendo frame;
                    // 0x3F switches it back to the standard simple frame.
                    // Exactly one shape streams at a time, so drop frames of
                    // the old shape already queued for the interrupt IN
                    // endpoint. A host that enables its input thread right
                    // after this subcommand would otherwise read those stale
                    // frames first (eden parses 0x3F as digital stick data).
                    // Leave _switchReplies alone: the 0x21 reply to this very
                    // subcommand is still pending.
                    if (SwitchLog.Enabled)
                        SwitchLog.Write($"SetInputReportMode 0x{_switchInputMode:X2} -> 0x{args[0]:X2}");
                    _switchInputMode = args[0];
                    lock (_hidLock)
                    {
                        while (_frameQueue.Count > 0)
                            RecycleFrameLocked(_frameQueue.Dequeue().Buffer);
                    }
                }
                else if (SwitchLog.Enabled)
                {
                    SwitchLog.Write(args.Length >= 1
                        ? $"SetInputReportMode ignored arg=0x{args[0]:X2} (mode 0x{_switchInputMode:X2})"
                        : $"SetInputReportMode ignored (no arg, mode 0x{_switchInputMode:X2})");
                }
                break;

            case 0x04: // Trigger buttons elapsed time
                r[13] = 0x83;
                break;

            case 0x10: // SPI flash read: echo address+length, serve the image
                if (args.Length < 5) break;
                uint addr = (uint)(args[0] | (args[1] << 8) | (args[2] << 16) | (args[3] << 24));
                int len = args[4];
                if (len > 0x1D) len = 0x1D;
                r[13] = 0x90;
                args.Slice(0, 5).CopyTo(r[15..]);
                for (int i = 0; i < len; i++) r[20 + i] = SwitchSpiByte(addr + (uint)i);
                break;

            case 0x21: // Set NFC/IR MCU config
                r[13] = 0xA0;
                r[15] = 0x01; r[16] = 0x00; r[17] = 0xFF;
                r[18] = 0x00; r[19] = 0x08; r[20] = 0x00;
                r[21] = 0x1B; r[22] = 0x01;
                r[48] = 0xC8;
                break;

            case 0x40: // Enable/disable IMU streaming
                if (args.Length >= 1) _switchImuEnabled = args[0] != 0;
                break;

            case 0x48: // Enable vibration
                r[13] = 0x82;
                break;

            default: // Unknown: generic ACK, never NACK
                break;
        }

        SwitchQueueReply(reply, SwitchFrameSize);
    }

    private byte SwitchMac(int i)
        => i == 5 ? (byte)(SwitchMacTemplate[5] + _index) : SwitchMacTemplate[i];

    /// <summary>Fabricated SPI flash image, served byte-wise so any
    /// (address, length) read gets a consistent answer. Mirrors the image
    /// driver.c serves: IMU factory calibration @0x6020 (zero origins,
    /// coefficients that reduce SDL's LoadIMUCalibration to its default
    /// scales), stick factory calibration @0x603D (center 0x800, range
    /// 0x600), colors @0x6050, and the six-axis/stick params blocks. Also
    /// serves a serial number @0x6000 and device type @0x6012 (1=L, 2=R,
    /// 3=Pro) that driver.c leaves 0xFF, which eden's joycon driver reads on
    /// init.</summary>
    private byte SwitchSpiByte(uint a)
    {
        ReadOnlySpan<byte> imuCal = stackalloc byte[24]
        {
            0x00,0x00, 0x00,0x00, 0x00,0x00,
            0x00,0x40, 0x00,0x40, 0x00,0x40,
            0x00,0x00, 0x00,0x00, 0x00,0x00,
            0x3B,0x34, 0x3B,0x34, 0x3B,0x34,
        };
        ReadOnlySpan<byte> stickCal = stackalloc byte[18]
        {
            0x00,0x06,0x60, 0x00,0x08,0x80, 0x00,0x06,0x60,
            0x00,0x08,0x80, 0x00,0x06,0x60, 0x00,0x06,0x60,
        };
        ReadOnlySpan<byte> colors = stackalloc byte[12]
        {
            0x32,0x32,0x32, 0xFF,0xFF,0xFF, 0xFF,0xFF,0xFF, 0xFF,0xFF,0xFF,
        };
        ReadOnlySpan<byte> sixAxisParams = stackalloc byte[6] { 0x50,0xFD,0x00,0x00,0xC6,0x0F };
        ReadOnlySpan<byte> stickParams = stackalloc byte[18]
        {
            0x0F,0x30,0x61, 0x00,0x30,0xF3, 0xD4,0x14,0x54,
            0x41,0x15,0x54, 0xC7,0x79,0x9C, 0x33,0x36,0x63,
        };
        // Serial number @0x6000 (16 bytes). dekuNukem: byte 0 is a leading
        // 0x00, then 15 ASCII characters; eden copies from buffer+1. Real
        // Switch serials are 14 chars + NUL, so the tail past "XAW1..." is
        // zero-padded.
        ReadOnlySpan<byte> serial = stackalloc byte[16]
        {
            0x00,
            0x58,0x41,0x57,0x31,0x30,0x30,0x30,0x30,
            0x30,0x30,0x30,0x30,0x30,0x30,0x00,
        };

        if (a >= 0x6000 && a < 0x6000 + 16) return serial[(int)(a - 0x6000)];
        if (a == 0x6012) return _switchDeviceType; // 1=L, 2=R, 3=Pro
        if (a >= 0x6020 && a < 0x6020 + 24) return imuCal[(int)(a - 0x6020)];
        if (a >= 0x603D && a < 0x603D + 18) return stickCal[(int)(a - 0x603D)];
        if (a >= 0x6050 && a < 0x6050 + 12) return colors[(int)(a - 0x6050)];
        if (a >= 0x6080 && a < 0x6080 + 6)  return sixAxisParams[(int)(a - 0x6080)];
        if (a >= 0x6086 && a < 0x6086 + 18) return stickParams[(int)(a - 0x6086)];
        if (a >= 0x6098 && a < 0x6098 + 18) return stickParams[(int)(a - 0x6098)];
        return 0xFF;
    }

    /// <summary>Intercept a Switch output report. 0x80 is pure protocol and
    /// never published; 0x01 (rumble+subcommand) and 0x10 (rumble only) are
    /// published raw so GamepadSession can decode HD rumble into LRA audio.</summary>
    private void HandleSwitchOutput(byte reportId, ReadOnlySpan<byte> data)
    {
        if (SwitchLog.Enabled
            && (reportId != 0x10 || SwitchLog.Due(ref _switchLastRumbleLogMs)))
        {
            SwitchLog.Hex($"switch output rid=0x{reportId:X2}", data, 40);
        }
        if (reportId == 0x80)
        {
            SwitchHandleProprietary(data);
            return;
        }
        if (reportId == 0x01) SwitchHandleSubcommand(data);
        PublishOutput(SourceHidOutput, reportId, data);
    }

    // 鈹€鈹€ Output ring publish (driver.c PublishOutput discipline) 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€

    public const byte SourceHidOutput = 0;       // driver.h GKMD_OUTPUT_SOURCE_*
    public const byte SourceHidFeature = 1;
    public const byte SourceHidFeatureRead = 3;

    private readonly object _publishLock = new();

    private void PublishOutput(byte source, byte reportId, ReadOnlySpan<byte> data)
    {
        IntPtr view = _outputView;
        if (view == IntPtr.Zero) return;
        int size = Math.Min(data.Length, SharedMemoryIO.DATA_CAPACITY);
        lock (_publishLock)
        {
            unsafe
            {
                byte* v = (byte*)view;
                uint newSeq = (uint)Interlocked.Increment(ref *(int*)v);
                int slotIdx = (int)((newSeq - 1) % SharedMemoryIO.OUTPUT_RING_SLOTS);
                int slotBase = SharedMemoryIO.OUTPUT_HEADER_SIZE + slotIdx * SharedMemoryIO.OUTPUT_SLOT_SIZE;
                // A reader OUTPUT_RING_SLOTS packets behind reads the very
                // slot this packet refills, checking its SeqNo before and
                // after the copy (SharedMemoryIO.TryReadOutputFrame). Left in
                // place through the refill, the old SeqNo passes both checks
                // for a copy mixed from two packets. Zero, the never-written
                // value, goes in first.
                Volatile.Write(ref *(int*)(v + slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SEQNO), 0);
                Volatile.WriteBarrier();
                v[slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SOURCE] = source;
                v[slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_REPORT_ID] = reportId;
                Unsafe.WriteUnaligned(v + slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SIZE, (ushort)size);
                if (size > 0)
                    data[..size].CopyTo(new Span<byte>(v + slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_DATA, size));
                // A release store: the fields are visible before the number.
                Volatile.Write(ref *(int*)(v + slotBase + SharedMemoryIO.OUTPUT_SLOT_OFFSET_SEQNO), (int)newSeq);
            }
        }
        _outputEvent.Set();
    }

    // 鈹€鈹€ URB dispatch (called on the connection reader thread) 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€

    public void HandleSubmit(in UsbipProtocol.CommandHeader cmd, ReadOnlySpan<byte> outPayload,
                             ReadOnlySpan<(uint Offset, uint Length)> isoPackets)
    {
        if (cmd.Ep == 0)
        {
            HandleControl(cmd, outPayload);
            return;
        }

        byte epAddr = (byte)(cmd.Ep | (cmd.IsIn ? 0x80u : 0u));
        if (!Descriptors.Endpoints.TryGetValue(epAddr, out var ep))
        {
            SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
            return;
        }

        if (ep.TransferType == 1) // isochronous 鈫?audio engine
        {
            if (Audio == null)
            {
                SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                return;
            }
            // The URB and its arrays come from the engine's pool, and the
            // transfer's packets and OUT data are copied into them now: the
            // reader's buffers are reused by the next command.
            var urb = Audio.RentUrb(isoPackets.Length, outPayload.Length);
            urb.Seqnum = cmd.Seqnum;
            urb.IsIn = cmd.IsIn;
            urb.TransferBufferLength = cmd.TransferBufferLength;
            isoPackets.CopyTo(urb.Packets);
            outPayload.CopyTo(urb.OutPayload);
            urb.InterfaceNumber = ep.InterfaceNumber;
            urb.AltSetting = ep.AltSetting;
            Audio.SubmitIso(urb);
            return;
        }

        if (ep.TransferType == 3) // interrupt
        {
            if (cmd.IsIn)
            {
                // Only the profile's designated input endpoint carries the
                // input stream. Auxiliary interrupt-IN endpoints (the Xbox
                // 360 headset's 0x84, the controller's 0x82/0x83) must stall:
                // answering them with gamepad bytes makes xusb22 believe a
                // headset is attached and synthesize a phantom USB Audio
                // function (mono, 8 kHz) that then binds usbaudio.
                if (epAddr != _inputEndpoint)
                {
                    SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                    return;
                }

                QueuedFrame frame = default;
                bool have = false;
                lock (_hidLock)
                {
                    // Protocol replies (GIP 0x02/0x03/0x04/0x07, Switch
                    // 0x81/0x21) preempt stream frames.
                    if (_gipProtocol && _gipReplies.Count > 0) { frame = _gipReplies.Dequeue(); have = true; }
                    else if (_switchProtocol && _switchReplies.Count > 0) { frame = _switchReplies.Dequeue(); have = true; }
                    else if (_frameQueue.Count > 0) { frame = _frameQueue.Dequeue(); have = true; }
                    else
                    {
                        ParkInLocked(cmd.Seqnum, cmd.TransferBufferLength);
                    }
                }
                if (have)
                {
                    // The read takes no more of the queued frame than its
                    // URB asked for.
                    int send = Math.Min(frame.Length, Math.Max(0, cmd.TransferBufferLength));
                    SendInterruptInReply(cmd.Seqnum, new ReadOnlySpan<byte>(frame.Buffer, 0, send));
                    lock (_hidLock) RecycleFrameLocked(frame.Buffer!);
                }
                if (_switchProtocol && SwitchLog.Enabled && SwitchLog.Due(ref _switchLastInLogMs))
                {
                    SwitchLog.Write(have
                        ? $"IN ep=0x{epAddr:X2} frame id=0x{frame.Buffer![0]:X2} len={frame.Length} mode=0x{_switchInputMode:X2}"
                        : $"IN ep=0x{epAddr:X2} parked (no frame) mode=0x{_switchInputMode:X2}");
                }
                return;
            }

            // Interrupt OUT: a full output report, Report ID first when the
            // descriptor declares IDs. Same split as driver.c WRITE_REPORT.
            // A descriptor with no report IDs gets ID 0 and the data whole,
            // which is what the UMDF2 driver publishes.
            bool ids = _builder is { UsesReportIds: true };
            byte rid = ids && outPayload.Length > 0 ? outPayload[0] : (byte)0;
            var outData = !ids ? outPayload : outPayload.Length > 0 ? outPayload[1..] : ReadOnlySpan<byte>.Empty;
            if (_switchProtocol && SwitchLog.Enabled
                && (rid != 0x10 || SwitchLog.Due(ref _switchLastRumbleLogMs)))
            {
                SwitchLog.Hex($"EPOUT ep=0x{epAddr:X2} rid=0x{rid:X2}", outPayload, 40);
            }
            if (_gipProtocol)
                HandleGipOutput(outPayload); // GIP frames are not report-ID prefixed
            else if (_switchProtocol && (rid == 0x80 || rid == 0x01 || rid == 0x10))
                HandleSwitchOutput(rid, outData);
            else
                PublishOutput(SourceHidOutput, rid, outData);
            SendRetSubmit(cmd.Seqnum, 0, outPayload.Length, null);
            return;
        }

        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
    }

    public void HandleUnlink(uint seqnum, uint victimSeqnum)
    {
        bool removed = false;
        if (Audio != null)
            removed = Audio.TryUnlink(victimSeqnum);
        if (!removed)
        {
            lock (_hidLock)
            {
                // Queue<T> has no random removal; rotate it once, dropping
                // the victim and keeping the rest in order.
                int count = _pendingInterruptIn.Count;
                for (int i = 0; i < count; i++)
                {
                    uint s = _pendingInterruptIn.Dequeue();
                    if (s != victimSeqnum) _pendingInterruptIn.Enqueue(s);
                    else
                    {
                        _parkedInLength.Remove(s);
                        removed = true;
                    }
                }
            }
        }
        // Protocol rule (usbip-win2 wsk_receive.cpp cites usbip_protocol.rst):
        // -ECONNRESET when the URB was still queued, 0 when already answered.
        var conn = _connection;
        if (conn == null) return;
        try { conn.SendRetUnlink(seqnum, removed ? -UsbipProtocol.EConnReset : 0); } catch { }
    }

    // 鈹€鈹€ Control transfers 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€

    private void HandleControl(in UsbipProtocol.CommandHeader cmd, ReadOnlySpan<byte> outPayload)
    {
        Span<byte> setup = stackalloc byte[8];
        BitConverter.TryWriteBytes(setup, cmd.Setup);
        byte bmRequestType = setup[0];
        byte bRequest = setup[1];
        ushort wValue = (ushort)(setup[2] | (setup[3] << 8));
        ushort wIndex = (ushort)(setup[4] | (setup[5] << 8));
        ushort wLength = (ushort)(setup[6] | (setup[7] << 8));

        byte type = (byte)((bmRequestType >> 5) & 0x03);      // 0 standard, 1 class, 2 vendor
        byte recipient = (byte)(bmRequestType & 0x1F);        // 0 device, 1 interface, 2 endpoint, 3 other
        bool deviceToHost = (bmRequestType & 0x80) != 0;

        if (_gipProtocol)
            GipLog.Write($"CTRL rt=0x{bmRequestType:X2} req=0x{bRequest:X2} " +
                         $"val=0x{wValue:X4} idx=0x{wIndex:X4} len={wLength} type={type} rcp={recipient} in={deviceToHost}");
        if (_switchProtocol && SwitchLog.Enabled && !(bRequest == 0x01 && deviceToHost))
            SwitchLog.Write($"CTRL rt=0x{bmRequestType:X2} req=0x{bRequest:X2} " +
                            $"val=0x{wValue:X4} idx=0x{wIndex:X4} len={wLength} " +
                            $"type={type} rcp={recipient} in={deviceToHost}");

        // Hub port reset arrives as USB_RT_PORT SET_FEATURE(PORT_RESET)
        // (usbip-win2 device_ioctl.cpp make_reset_port: "meaningless for a
        // server which ignores it"). Reset to the unconfigured state.
        if (bmRequestType == 0x23 && bRequest == 0x03)
        {
            ResetDeviceState();
            SendRetSubmit(cmd.Seqnum, 0, 0, null);
            return;
        }

        if (type == 0) // standard
        {
            switch (bRequest)
            {
                case 0x06: // GET_DESCRIPTOR
                {
                    byte descType = (byte)(wValue >> 8);
                    byte descIndex = (byte)(wValue & 0xFF);
                    byte[]? d;
                    if (recipient == 1)
                    {
                        // Class descriptor on an interface: 0x22 is the HID
                        // report descriptor (HID interface only); 0x21 is the
                        // HID class descriptor or a vendor 0x21 blob, keyed by
                        // the interface number.
                        d = descType == 0x22 && Descriptors.HasHidInterface
                            ? Descriptors.ReportDescriptor
                            : Descriptors.GetClassDescriptor((byte)(wIndex & 0xFF));
                    }
                    else
                    {
                        d = Descriptors.GetDescriptor(descType, descIndex, wIndex);
                    }
                    if (d == null) { SendError(cmd.Seqnum, -UsbipProtocol.EPipe); return; }
                    int n = Math.Min(d.Length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d.AsSpan(0, n));
                    return;
                }
                case 0x00: // GET_STATUS
                {
                    if (!deviceToHost) break;
                    // Device: self-powered bit from bmAttributes 0xC0. Interface/endpoint: zero.
                    ushort status = recipient == 0 ? (ushort)0x0001 : (ushort)0x0000;
                    Span<byte> d = stackalloc byte[2];
                    d[0] = (byte)(status & 0xFF);
                    d[1] = (byte)(status >> 8);
                    int n = Math.Min(d.Length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                    return;
                }
                case 0x09: // SET_CONFIGURATION
                    _configurationValue = (byte)(wValue & 0xFF);
                    ResetAltSettings();
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x08: // GET_CONFIGURATION
                {
                    Span<byte> d = stackalloc byte[1];
                    d[0] = _configurationValue;
                    int n = Math.Min(1, (int)wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                    return;
                }
                case 0x0B: // SET_INTERFACE
                    Audio?.SetAltSetting((byte)(wIndex & 0xFF), (byte)(wValue & 0xFF));
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x0A: // GET_INTERFACE
                {
                    Span<byte> d = stackalloc byte[1];
                    d[0] = Audio?.GetAltSetting((byte)(wIndex & 0xFF)) ?? (byte)0;
                    int n = Math.Min(1, (int)wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                    return;
                }
                case 0x01: // CLEAR_FEATURE (ENDPOINT_HALT arrives via ude clear_endpoint_stall)
                case 0x03: // SET_FEATURE
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
                case 0x05: // SET_ADDRESS (UDE normally handles this itself)
                    SendRetSubmit(cmd.Seqnum, 0, 0, null);
                    return;
            }
            SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
            return;
        }

        if (type == 1 && recipient == 1) // class, interface recipient
        {
            byte ifaceNum = (byte)(wIndex & 0xFF);
            if (ifaceNum == Descriptors.HidInterfaceNumber)
            {
                HandleHidClassRequest(cmd, bRequest, wValue, wLength, deviceToHost, outPayload);
                return;
            }

            // UAC1 feature-unit request: wIndex high byte is the entity.
            byte unitId = (byte)(wIndex >> 8);
            byte selector = (byte)(wValue >> 8);
            byte channel = (byte)(wValue & 0xFF);
            if (Audio != null)
            {
                if (deviceToHost)
                {
                    Span<byte> d = stackalloc byte[2];
                    int size = Audio.HandleUacGet(bRequest, unitId, selector, channel, wLength, d);
                    if (size < 0) { SendError(cmd.Seqnum, -UsbipProtocol.EPipe); return; }
                    int n = Math.Min(size, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                }
                else
                {
                    bool ok = bRequest == 0x01 // SET_CUR
                        && Audio.HandleUacSet(unitId, selector, channel, outPayload);
                    if (ok) SendRetSubmit(cmd.Seqnum, 0, outPayload.Length, null);
                    else SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                }
                return;
            }
            return;
        }

        if (type == 1 && recipient == 2) // class, endpoint recipient: UAC sampling frequency
        {
            // The high-speed blob advertises no endpoint controls
            // (AS iso endpoint bmAttributes 0x00), so usbaudio does not
            // send these on the operating speed. Accept SET_CUR / answer
            // GET_CUR for SAMPLING_FREQ anyway: the device has exactly one
            // discrete rate and refusing a redundant set would fail a host
            // that sends it regardless.
            byte selector = (byte)(wValue >> 8);
            if (selector == 0x01)
            {
                if (deviceToHost)
                {
                    int rate = 48000;
                    if (Audio != null && Audio.TryGetEndpointSampleRate((byte)(wIndex & 0xFF), out int configured))
                        rate = configured;
                    Span<byte> freq = stackalloc byte[3]
                    {
                        (byte)(rate & 0xFF),
                        (byte)((rate >> 8) & 0xFF),
                        (byte)((rate >> 16) & 0xFF),
                    }; // 3-byte UAC1 little-endian rate
                    int n = Math.Min(freq.Length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, freq[..n]);
                }
                else
                {
                    SendRetSubmit(cmd.Seqnum, 0, outPayload.Length, null);
                }
                return;
            }
            SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
            return;
        }

        // Vendor-class (type 2) requests to an interface: serve the
        // profile's vendorRequests table. This is the extensibility seam
        // for non-HID controllers (Xbox 360 capability report, etc.).
        if (type == 2 && recipient == 1 && _vendorRequests != null)
        {
            for (int i = 0; i < _vendorRequests.Length; i++)
            {
                var r = _vendorRequests[i];
                if (r.RequestType != bmRequestType || r.Request != bRequest
                    || r.Value != wValue || r.Index != wIndex)
                    continue;
                if (deviceToHost)
                {
                    var bytes = _vendorResponses?[i];
                    if (bytes == null) break;
                    int n = Math.Min(bytes.Length, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, bytes.AsSpan(0, n));
                }
                else
                {
                    PublishOutput(SourceHidFeature, 0, outPayload);
                    SendRetSubmit(cmd.Seqnum, 0, outPayload.Length, null);
                }
                return;
            }
        }

        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
    }

    private void HandleHidClassRequest(in UsbipProtocol.CommandHeader cmd, byte bRequest,
        ushort wValue, ushort wLength, bool deviceToHost, ReadOnlySpan<byte> outPayload)
    {
        byte reportType = (byte)(wValue >> 8); // 1 input, 2 output, 3 feature
        byte reportId = (byte)(wValue & 0xFF);

        switch (bRequest)
        {
            case 0x01 when deviceToHost: // GET_REPORT
            {
                // High-resolution wheel handshake: the Resolution Multiplier
                // feature lives in report 0 (the mouse descriptor uses no
                // report IDs).
                if (_resolutionMultiplier > 0 && reportType == 0x03 && reportId == 0)
                {
                    Span<byte> d = stackalloc byte[1];
                    d[0] = _resolutionMultiplierValue;
                    int n = Math.Min(1, (int)wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                    return;
                }
                if (reportType == 0x01)
                {
                    // A report ID the descriptor does not declare is a value
                    // the request cannot take, which USB 2.0 9.2.7 answers
                    // with a STALL. Every GKMD HID persona declares one
                    // input report.
                    if (_builder != null)
                    {
                        byte declaredId = _builder.InputReportId;
                        bool declared = declaredId == 0 ? reportId == 0 : reportId == declaredId;
                        if (!declared)
                        {
                            SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
                            return;
                        }
                    }
                    byte[] source = _lastInputReport;
                    int sourceLen = _lastInputReportLength;
                    if (_switchProtocol && reportId == 0x3F)
                    {
                        source = _switchSimpleReport;
                        sourceLen = SwitchSimpleFrameSize;
                    }
                    else if (_switchProtocol && reportId == 0x30)
                    {
                        source = _switchFullReport;
                        sourceLen = SwitchFrameSize;
                    }
                    int n;
                    lock (_hidLock)
                    {
                        n = Math.Min(Math.Min(sourceLen, source.Length), wLength);
                        source.AsSpan(0, n).CopyTo(_controlReply);
                    }
                    if (_switchProtocol && SwitchLog.Enabled
                        && SwitchLog.Due(ref _switchLastGetReportLogMs))
                    {
                        SwitchLog.Write($"GET_REPORT(Input) id=0x{reportId:X2} " +
                                        $"wLength={wLength} -> len={n} mode=0x{_switchInputMode:X2}");
                    }
                    SendRetSubmitSpan(cmd.Seqnum, 0, n, _controlReply.AsSpan(0, n));
                    return;
                }
                if (reportType == 0x03)
                {
                    // Sony DualSense test command response (Report ID 0x81)
                    if (_testCmdReady)
                    {
                        ReadOnlySpan<byte> response;
                        int responseLen;

                        if (_testCmdPagesRemaining >= 0)
                        {
                            // Telemetry multi-page response (injects 0x81 header dynamically)
                            if (_testCmdResponseLength < 0)
                            {
                                // _testCmdResponseLength = -(totalPages), _testCmdPagesRemaining = remaining pages including current
                                int totalPages = -_testCmdResponseLength;
                                int currentPage = totalPages - _testCmdPagesRemaining; // 0-based
                                int offset = currentPage * 56;
                                if (offset + 56 <= _testCmdResponse.Length)
                                {
                                    var telemetryPage = _controlReply.AsSpan(0, 60);
                                    telemetryPage[0] = 0x81;
                                    telemetryPage[1] = _testCmdTelemetryDeviceId;
                                    telemetryPage[2] = _testCmdTelemetryActionId;
                                    telemetryPage[3] = _testCmdPagesRemaining > 1 ? (byte)0x03 : (byte)0x02;
                                    _testCmdResponse.AsSpan(offset, 56).CopyTo(telemetryPage[4..]);
                                    response = telemetryPage;
                                    responseLen = 60;
                                    _testCmdPagesRemaining--;
                                    if (_testCmdPagesRemaining == 0)
                                    {
                                        _testCmdReady = false;
                                    }
                                    int telemN = Math.Min(responseLen, wLength);
                                    SendRetSubmitSpan(cmd.Seqnum, 0, telemN, response[..telemN]);
                                    return;
                                }
                            }

                            // Normal multi-page or single-page response
                            if (_testCmdPagesRemaining == 0)
                            {
                                // Last page
                                response = _testCmdResponse;
                                responseLen = _testCmdResponseLength;
                                _testCmdReady = false;
                            }
                            else
                            {
                                // Intermediate page
                                response = _testCmdResponse;
                                responseLen = 56;
                                _testCmdPagesRemaining--;
                            }
                        }
                        else
                        {
                            // Single-page response 鈥?check if it's a "standard" handler response
                            // that needs [0x81, deviceId, actionId, status, data...] header injected.
                            // Standard handlers (HandleBtMac, HandleBatteryVoltage, etc.) return
                            // raw data without any header. HandleTestCommand already prepends 0x81.
                            // We distinguish them by checking if _testCmdStandardDeviceId is set:
                            // HandleTestCommand sets device_id=1 and stores actionResponses that
                            // already start with [0x81, 0x01, ...]. Other handlers don't set the
                            // _testCmdStandardDeviceId field in their SET_REPORT path.
                            if (_testCmdStandardDeviceId != 0 && _testCmdResponseLength > 0)
                            {
                                // Standard handler response 鈥?needs full header injection
                                int dataLen = _testCmdResponseLength;
                                int maxResponseLen = Math.Min(4 + dataLen, 256);
                                if (maxResponseLen > wLength)
                                {
                                    maxResponseLen = wLength;
                                }
                                int headeredLength = Math.Min(4 + dataLen, ResponseBufferMaxLength);
                                var headeredResponse = _controlReply.AsSpan(0, headeredLength);
                                headeredResponse[0] = 0x81;
                                headeredResponse[1] = _testCmdStandardDeviceId;
                                headeredResponse[2] = _testCmdStandardActionId;
                                headeredResponse[3] = 0x02; // COMPLETE
                                _testCmdResponse.AsSpan(0, dataLen).CopyTo(headeredResponse[4..]);
                                response = headeredResponse;
                                responseLen = Math.Min(4 + dataLen, wLength);
                                _testCmdStandardDeviceId = 0;
                                _testCmdStandardActionId = 0;
                                _testCmdReady = false;
                            }
                            else
                            {
                                // HandleTestCommand response 鈥?already has [0x81, deviceId, actionId, status, data...]
                                response = _testCmdResponse;
                                responseLen = _testCmdResponseLength;
                                _testCmdReady = false;
                            }
                        }

                        int n = Math.Min(responseLen, wLength);
                        SendRetSubmitSpan(cmd.Seqnum, 0, n, response[..n]);
                        return;
                    }

                    // The profile's own answers, such as a precision
                    // touchpad's 257-byte certification report. They come
                    // before the Sony stub table because a profile declares
                    // its own IDs.
                    if (_featureAnswers != null && _featureAnswers.TryGetValue(reportId, out var answer))
                    {
                        int n = Math.Min(answer.Data.Length, wLength);
                        answer.Data.AsSpan(0, n).CopyTo(_controlReply);
                        PublishOutput(SourceHidFeatureRead, reportId, ReadOnlySpan<byte>.Empty);
                        SendRetSubmitSpan(cmd.Seqnum, 0, n, _controlReply.AsSpan(0, n));
                        return;
                    }

                    int stubLen = BuildFeatureStub(reportId, wLength, _controlReply);
                    if (stubLen < 0) { SendError(cmd.Seqnum, -UsbipProtocol.EPipe); return; }
                    PublishOutput(SourceHidFeatureRead, reportId, ReadOnlySpan<byte>.Empty);
                    int stubN = Math.Min(stubLen, wLength);
                    SendRetSubmitSpan(cmd.Seqnum, 0, stubN, _controlReply.AsSpan(0, stubN));
                    return;
                }
                break;
            }
            case 0x09 when !deviceToHost: // SET_REPORT
            {
                var payload = outPayload;
                // Resolution Multiplier feature (report 0, no report-ID byte in
                // the payload): store the host's value and ack.
                if (_resolutionMultiplier > 0 && reportType == 0x03 && reportId == 0)
                {
                    if (payload.Length >= 1) _resolutionMultiplierValue = payload[0];
                    SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
                    return;
                }
                // A touchscreen's or touchpad's configuration collection: the
                // Device Mode Windows writes once it takes the device.
                if (_touchSpec is { DeviceModeReportId: > 0 } touch
                    && reportType == 0x03 && reportId == touch.DeviceModeReportId)
                {
                    int shift = payload.Length > 1 && payload[0] == reportId ? 1 : 0;
                    int at = shift + touch.DeviceModeOffset;
                    if ((uint)at < (uint)payload.Length)
                        SharedMemoryIO.SetTouchDeviceMode(_index, payload[at]);
                    SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
                    return;
                }
                // Switch Pro: keyboard-style SetReport routing of the 0x80/0x01/
                // 0x10 output reports (some HID stacks send these via the control
                // pipe when no interrupt OUT transfer is pending). The report ID
                // is in wValue; whether the data stage repeats it depends on the
                // stack, so accept both forms. The declared output payload is 63
                // bytes, so a 64-byte stage is the ID-prefixed form.
                if (_switchProtocol && reportType != 0x03)
                {
                    byte srid = reportId;
                    ReadOnlySpan<byte> sdata = payload;
                    bool idInData = false;

                    if (SwitchLog.Enabled)
                    {
                        SwitchLog.Write($"SET_REPORT type=0x{reportType:X2} " +
                                        $"reportId=0x{reportId:X2} payloadLen={payload.Length} " +
                                        $"first=0x{(payload.Length > 0 ? payload[0] : 0):X2}");
                    }

                    if (srid != 0x80 && srid != 0x01 && srid != 0x10)
                    {
                        // Some stacks leave wValue's report ID at 0 and put
                        // the report ID first in the data stage instead.
                        if (payload.Length > 0 &&
                            (payload[0] == 0x80 || payload[0] == 0x01 || payload[0] == 0x10))
                        {
                            srid = payload[0];
                            sdata = payload[1..];
                            idInData = true;
                        }
                    }
                    else if (payload.Length > 0 && payload[0] == srid
                             && payload.Length != 63)
                    {
                        sdata = payload[1..];
                        idInData = true;
                    }

                    if (srid == 0x80 || srid == 0x01 || srid == 0x10)
                    {
                        if (SwitchLog.Enabled)
                        {
                            SwitchLog.Write($"  switch route srid=0x{srid:X2} " +
                                            $"idInData={idInData} dataLen={sdata.Length}");
                        }
                        HandleSwitchOutput(srid, sdata);
                        SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
                        return;
                    }
                }

                bool reportIds = _builder is { UsesReportIds: true };
                byte rid = reportIds && payload.Length > 0 ? payload[0] : reportId;
                var data = !reportIds ? payload : payload.Length > 0 ? payload[1..] : ReadOnlySpan<byte>.Empty;

                // DS4 authentication protocol:
                // SET_FEATURE 0x80 with [0x03, 0x03] -> next GET_FEATURE 0x81 returns challenge response
                // SET_FEATURE 0x80 with [0x03, 0x01] -> next GET_FEATURE 0x20 returns serial (already in Ds4FeatureReport20)
                if (reportType == 0x03 && rid == 0x80 && data.Length >= 2 && data[0] == 0x03)
                {
                    // DS4 authentication: [0x03, 0x03] = challenge, [0x03, 0x01] = serial
                    // state tracking is unused; the reports are already served correctly
                }

                // Sony DualSense test command: SET_FEATURE 0x80 with [device_id, action_id, ...]
                if (reportType == 0x03 && rid == 0x80 && data.Length >= 2)
                {
                    byte deviceId = data[0];
                    byte actionId = data[1];

                    if (deviceId == 0x01 && actionId < _testCmd._actionResponses.Length)
                    {
                        // Standard test command (device_id=1)
                        var respSpan = _testCmdResponse.AsSpan(0);
                        int len = _testCmd.HandleTestCommand(data, respSpan);
                        if (len > 0)
                        {
                            _testCmdResponseLength = len;
                            _testCmdReady = true;
                            _testCmdPagesRemaining = 0; // single-page response
                        }
                    }
                    else if (deviceId == 0x01 && actionId == 0x70)
                    {
                        // Telemetry query (device_id=0x01, action_id=0x70)
                        // Store telemetry params for GET_REPORT header injection
                        _testCmdTelemetryDeviceId = 0x70; // DEVICE_TELEMETRY
                        _testCmdTelemetryActionId = 0x01; // GET_INFO
                        // Write 4 pages 脳 56 bytes into response buffer
                        int pages = _testCmd.HandleTelemetry(_testCmdResponse, 4);
                        if (pages < 0)
                        {
                            // Multi-page response: 4 pages, _testCmdResponseLength < 0 marks telemetry page count
                            _testCmdResponseLength = -(4); // negative = -totalPages
                            _testCmdReady = true;
                            _testCmdPagesRemaining = 4; // 4 remaining pages including current
                        }
                        else if (pages > 0)
                        {
                            _testCmdResponseLength = pages;
                            _testCmdReady = true;
                            _testCmdPagesRemaining = 0;
                        }
                    }
                    else if (deviceId == 0x07 && actionId == 0x25)
                    {
                        // Action 37: Type 2 tracability (adaptive trigger info)
                        _testCmdStandardDeviceId = 0x07;
                        _testCmdStandardActionId = 0x25;
                        // data[2] = 1 for left, 2 for right
                        byte param = data.Length > 2 ? data[2] : (byte)0;
                        var respSpan = _testCmdResponse.AsSpan(0);
                        int len = _testCmd.HandleType2Tracability(param, respSpan);
                        if (len > 0)
                        {
                            _testCmdResponseLength = len;
                            _testCmdReady = true;
                            _testCmdPagesRemaining = 0;
                        }
                    }
                    else if (deviceId == 0x09 && actionId == 0x02)
                    {
                        // BT MAC address
                        _testCmdStandardDeviceId = 0x09;
                        _testCmdStandardActionId = 0x02;
                        var respSpan = _testCmdResponse.AsSpan(0);
                        int len = _testCmd.HandleBtMac(respSpan);
                        if (len > 0)
                        {
                            _testCmdResponseLength = len;
                            _testCmdReady = true;
                            _testCmdPagesRemaining = 0;
                        }
                    }
                    else if (deviceId == 0x04 && actionId == 0x03)
                    {
                        // Battery voltage
                        _testCmdStandardDeviceId = 0x04;
                        _testCmdStandardActionId = 0x03;
                        var respSpan = _testCmdResponse.AsSpan(0);
                        int len = _testCmd.HandleBatteryVoltage(respSpan);
                        if (len > 0)
                        {
                            _testCmdResponseLength = len;
                            _testCmdReady = true;
                            _testCmdPagesRemaining = 0;
                        }
                    }
                    else if (deviceId == 0x09 && actionId == 0x0A)
                    {
                        // BT patch info
                        _testCmdStandardDeviceId = 0x09;
                        _testCmdStandardActionId = 0x0A;
                        var respSpan = _testCmdResponse.AsSpan(0);
                        int len = _testCmd.HandleBtPatchInfo(respSpan);
                        if (len > 0)
                        {
                            _testCmdResponseLength = len;
                            _testCmdReady = true;
                            _testCmdPagesRemaining = 0;
                        }
                    }
                }

                PublishOutput(reportType == 0x03 ? SourceHidFeature : SourceHidOutput, rid, data);
                SendRetSubmit(cmd.Seqnum, 0, payload.Length, null);
                return;
            }
            case 0x0A when !deviceToHost: // SET_IDLE
                SendRetSubmit(cmd.Seqnum, 0, 0, null);
                return;
            case 0x02 when deviceToHost: // GET_IDLE
            {
                Span<byte> d = stackalloc byte[1];
                d[0] = 0;
                int n = Math.Min(1, (int)wLength);
                SendRetSubmitSpan(cmd.Seqnum, 0, n, d[..n]);
                return;
            }
        }
        // GET/SET_PROTOCOL and anything else: the pad is not a boot device;
        // a real one stalls these.
        SendError(cmd.Seqnum, -UsbipProtocol.EPipe);
    }

    /// <summary>driver.c's Sony Get_Feature stub table, sized against
    /// wLength the way the driver sizes its feature reads. The answer is
    /// written into <paramref name="reply"/>, and its length returned, or
    /// -1 to stall.</summary>
    private int BuildFeatureStub(byte reportId, ushort wLength, Span<byte> reply)
    {
        if (Descriptors.VendorId != 0x054C) return -1;
        switch (reportId)
        {
            case 0x05:
                if (wLength < 41) return -1;
                {
                    // A DS4 orders this report's gyro pairs differently from
                    // the DualSense, exactly as driver.c serves it. Every
                    // composite persona is USB, so no Bluetooth CRC.
                    ushort pid = Descriptors.ProductId;
                    bool ds4 = pid == 0x05C4 || pid == 0x09CC || pid == 0x0BA0;
                    reply[..41].Clear();
                    reply[0] = reportId;
                    (ds4 ? SonyCalibrationDs4Bt : SonyCalibration).CopyTo(reply[1..]);
                    return 41;
                }
            case 0x09:
                if (wLength < 20) return -1;
                {
                    reply[..20].Clear();
                    reply[0] = reportId;
                    reply[1] = 0x02; reply[2] = 0x48; reply[3] = 0x4D; // locally administered, 'H' 'M'
                    reply[4] = 0x00; reply[5] = 0x00; reply[6] = (byte)_index;
                    return 20;
                }
            case 0x20:
                // DS4 feature report 0x20: 64-byte structure with serial at offset 12-20.
                // DualSense uses Ds5FirmwareInfo; DS4 uses Ds4FeatureReport20.
                if (wLength < 64) return -1;
                {
                    if (Descriptors.ProductId == 0x09CC || Descriptors.ProductId == 0x05C4)
                    {
                        // DS4 (CUH-ZCT1/2)
                        Ds4FeatureReport20.CopyTo(reply);
                        return Ds4FeatureReport20.Length;
                    }
                    Ds5FirmwareInfo.CopyTo(reply);
                    if (Descriptors.ProductId == 0x0DF2)
                    {
                        reply[22] = 0x44; reply[23] = 0x00;
                        reply[44] = 0x17; reply[45] = 0x02;
                    }
                    return Ds5FirmwareInfo.Length;
                }
            case 0x81:
                // DS4 authentication challenge response (after SET_FEATURE 0x80 subcommand 0x03).
                // Returns 50528769 (0x03030301) big-endian at offset 1.
                if (wLength < 64) return -1;
                Ds4FeatureReport81.CopyTo(reply);
                return Ds4FeatureReport81.Length;
            case 0x12:
                // DS4 pairing info over USB. The DS4's equivalent of 0x09,
                // and the one Sony read whose absence is fatal rather than
                // cosmetic: hid-playstation's caller aborts device creation
                // when it fails. MAC at bytes 1..6, non-zero, locally
                // administered, matching the 0x09 path exactly.
                if (wLength < 16) return -1;
                {
                    reply[..16].Clear();
                    reply[0] = reportId;
                    reply[1] = 0x02; reply[2] = 0x48; reply[3] = 0x4D; // locally administered, 'H' 'M'
                    reply[4] = 0x00; reply[5] = 0x00; reply[6] = (byte)_index;
                    return 16;
                }
            case 0x22:
                // Bluetooth patch info. Zero past the report ID is the real
                // answer for a pad carrying no patch, and dualsense-tester
                // skips the row on a falsy value. It only has to exist
                // because the real 0x20 above opens the traceability branch
                // that reads it; see driver.c for the full reasoning.
                if (wLength < 64) return -1;
                reply[..64].Clear();
                reply[0] = reportId;
                return 64;
            case 0x02:
                if (wLength >= 41)
                {
                    reply[..41].Clear();
                    reply[0] = reportId;
                    SonyCalibration.CopyTo(reply[1..]);
                    return 41;
                }
                if (wLength >= 37)
                {
                    reply[..37].Clear();
                    reply[0] = reportId;
                    SonyCalibration.CopyTo(reply[1..]);
                    return 37;
                }
                return -1;
            case 0xA3:
                if (wLength < 49) return -1;
                Ds4FirmwareInfo.CopyTo(reply);
                return Ds4FirmwareInfo.Length;
            default:
                return -1;
        }
    }

    /// <summary>Sony motion calibration, byte-for-byte the same payload
    /// driver.c serves (g_SonyCalibration, issues #43 and #64). Written at
    /// offset 1, after the report id. It is the identity calibration for
    /// the pad's nominal units, 8192 per g and 16 per degree/second. A
    /// consumer reading calibration from a composite persona has to see
    /// exactly what the real pad reports, so these bytes must not diverge
    /// from driver.c's.</summary>
    private static readonly byte[] SonyCalibration =
    {
        0x00, 0x00,  // gyro_pitch_bias
        0x00, 0x00,  // gyro_yaw_bias
        0x00, 0x00,  // gyro_roll_bias
        0x40, 0x1F,  // gyro_pitch_plus    +8000
        0xC0, 0xE0,  // gyro_pitch_minus   -8000
        0x40, 0x1F,  // gyro_yaw_plus      +8000
        0xC0, 0xE0,  // gyro_yaw_minus     -8000
        0x40, 0x1F,  // gyro_roll_plus     +8000
        0xC0, 0xE0,  // gyro_roll_minus    -8000
        0xF4, 0x01,  // gyro_speed_plus     +500
        0xF4, 0x01,  // gyro_speed_minus    +500
        0x00, 0x20,  // acc_x_plus         +8192
        0x00, 0xE0,  // acc_x_minus        -8192
        0x00, 0x20,  // acc_y_plus         +8192
        0x00, 0xE0,  // acc_y_minus        -8192
        0x00, 0x20,  // acc_z_plus         +8192
        0x00, 0xE0,  // acc_z_minus        -8192
    };

    /// <summary>The same calibration in a DualShock 4's report 0x05 order,
    /// pitch+ yaw+ roll+ then pitch- yaw- roll-, byte-for-byte driver.c's
    /// g_SonyCalibrationDs4Bt (issue #64).</summary>
    private static readonly byte[] SonyCalibrationDs4Bt =
    {
        0x00, 0x00,  // gyro_pitch_bias
        0x00, 0x00,  // gyro_yaw_bias
        0x00, 0x00,  // gyro_roll_bias
        0x40, 0x1F,  // gyro_pitch_plus    +8000
        0x40, 0x1F,  // gyro_yaw_plus      +8000
        0x40, 0x1F,  // gyro_roll_plus     +8000
        0xC0, 0xE0,  // gyro_pitch_minus   -8000
        0xC0, 0xE0,  // gyro_yaw_minus     -8000
        0xC0, 0xE0,  // gyro_roll_minus    -8000
        0xF4, 0x01,  // gyro_speed_plus     +500
        0xF4, 0x01,  // gyro_speed_minus    +500
        0x00, 0x20,  // acc_x_plus         +8192
        0x00, 0xE0,  // acc_x_minus        -8192
        0x00, 0x20,  // acc_y_plus         +8192
        0x00, 0xE0,  // acc_y_minus        -8192
        0x00, 0x20,  // acc_z_plus         +8192
        0x00, 0xE0,  // acc_z_minus        -8192
    };

    /// <summary>DS5 firmware info, byte-for-byte the same payload driver.c
    /// serves (ds5FirmwareInfo, issue #43). Captured from a real wired
    /// DualSense during an F1 22 startup trace. ASCII build date
    /// "Jul  4 2025" and time "10:10:32", then fwType 3, hwInfo 0x1310 and
    /// the firmware versions.
    ///
    /// <para>Served verbatim. F1 22 validates this blob and abandons the
    /// device on the zeros it used to get, and which field it validates is
    /// not known, so no byte here is synthesised. See driver.c for the
    /// offset agreement between hid-playstation.c and dualsense-tester, and
    /// for why WinUHid's own default is not used.</para></summary>
    private static readonly byte[] Ds5FirmwareInfo =
    {
        0x20, 0x4A, 0x75, 0x6C, 0x20, 0x20, 0x34, 0x20,
        0x32, 0x30, 0x32, 0x35, 0x31, 0x30, 0x3A, 0x33,
        0x38, 0x00, 0x00, 0x00, 0x02, 0x00, 0x0B, 0x00,
        0x07, 0x11, 0x00, 0x00, 0x2A, 0x00, 0x10, 0x01,
        0x01, 0xC8, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x30, 0x06, 0x00, 0x00,
        0x3C, 0x00, 0x01, 0x00, 0x0A, 0x00, 0x02, 0x00,
        0x06, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };

    /// <summary>Get DS5 firmware info for external access (testing, etc.).</summary>
    public static byte[] GetDs5FirmwareInfo() => (byte[])Ds5FirmwareInfo.Clone();

    /// <summary>DS4 firmware / hardware info, verbatim from WinUHid's
    /// WinUHidPS4.cpp. ASCII build date "Aug  3 2013" and time "07:01:12"
    /// followed by the hardware and firmware words. Byte 28 (0-indexed) high
    /// byte = 0xA4 (164) encodes motherboard model JDM-050 per the test-tool
    /// mapping: e >> 8 == 164 鈫?"JDM-050".</summary>
    private static readonly byte[] Ds4FirmwareInfo =
    {
        0xA3, 0x41, 0x75, 0x67, 0x20, 0x20, 0x33, 0x20,
        0x32, 0x30, 0x31, 0x33, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x30, 0x37, 0x3A, 0x30, 0x31, 0x3A, 0x31,
        0x32, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x01, 0x00, 0xA4, 0x03, 0x00, 0x00,
        0x00, 0x49, 0x00, 0x05, 0x00, 0x00, 0x80, 0x03,
        0x00
    };

    /// <summary>DS4 feature report 0x20 (32) 鈥?64-byte structure used by
    /// hid-playstation's authentication (checkReportStructure, getSerialNumber).
    /// Byte 0 = report ID (0x20). Bytes 12-27 = UTF-16LE serial number "JDM-050".</summary>
    private static readonly byte[] Ds4FeatureReport20 =
    {
        0x20, // report ID
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // 1-8
        0x00, 0x00, 0x00, 0x00,                            // 9-12
        // Serial "JDM-050" as UTF-16LE at offset 12 (13th byte):
        0x4A, 0x00, // 'J'
        0x44, 0x00, // 'D'
        0x4D, 0x00, // 'M'
        0x2D, 0x00, // '-'
        0x30, 0x00, // '0'
        0x35, 0x00, // '5'
        0x30, 0x00, // '0'
        0x00, 0x00, // null terminator
        // rest zeroed
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    /// <summary>DS4 feature report 0x81 (129) 鈥?authentication challenge response.
    /// Returned after host sends SET_FEATURE 0x80 with subcommand 0x03.
    /// Value 50528769 (0x03030301) or 50528768 (0x03030300) at offset 1 (big-endian).</summary>
    private static readonly byte[] Ds4FeatureReport81 =
    {
        0x81, // report ID
        0x03, 0x03, 0x03, 0x01, // 50528769 big-endian at offset 1
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
    };

    private void ResetDeviceState()
    {
        _configurationValue = 0;
        ResetAltSettings();
        Audio?.Clear();
        lock (_hidLock)
        {
            _pendingInterruptIn.Clear();
            _parkedInLength.Clear();
            ClearQueuesLocked();
        }
        _switchImuEnabled = false;
        _switchInputMode = 0x3F;
        Interlocked.Exchange(ref _switchTimerCounter, 0);
        _lastSwitchSharedSeqNo = 0;
        _gip?.Reset();
        _lastGipSharedSeqNo = 0;
    }

    private void ResetAltSettings()
    {
        if (Audio == null) return;
        foreach (var kv in Descriptors.Endpoints)
        {
            if (kv.Value.TransferType == 1)
                Audio.ResetAltSetting(kv.Value.InterfaceNumber);
        }
    }

    // 鈹€鈹€ Reply plumbing 鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€鈹€
    //
    // Sends are guarded: the pacing pump and the input pump complete URBs
    // from their own threads, and a socket being torn down mid-completion
    // must not take a background thread (and with it the process) down.
    // The connection's own reader thread notices the closed socket and
    // runs the detach path.

    private void SendInterruptInReply(uint seqnum, byte[] frame)
        => SendInterruptInReply(seqnum, frame.AsSpan());

    private void SendInterruptInReply(uint seqnum, ReadOnlySpan<byte> frame)
    {
        // A parked read takes no more than its URB asked for. A read
        // answered from a queued frame was capped by its caller.
        int length;
        lock (_hidLock) length = TakeInLengthLocked(seqnum, frame.Length);
        if (length < 0) length = 0;
        SendRetSubmitSpan(seqnum, 0, length, frame[..length]);
    }

    private void SendError(uint seqnum, int status)
        => SendRetSubmitSpan(seqnum, status, 0, ReadOnlySpan<byte>.Empty);

    private void SendRetSubmit(uint seqnum, int status, int actualLength, byte[]? inPayload)
        => SendRetSubmitSpan(seqnum, status, actualLength, inPayload);

    private void SendRetSubmitSpan(uint seqnum, int status, int actualLength, ReadOnlySpan<byte> inPayload)
    {
        var c = _connection;
        if (c == null) return;
        try { c.SendRetSubmitNonIso(seqnum, status, actualLength, inPayload); }
        catch (Exception ex)
        {
            if (Interlocked.Increment(ref _gipSendErrCount) <= 5)
                GipLog.Write($"SEND FAIL seq={seqnum} status={status} len={actualLength}: {ex.Message}");
        }
    }

    /// <summary>Completion callback from the audio engine's pacing thread.
    /// Builds the isochronous RET_SUBMIT per the 0.9.8.0 receive rules.</summary>
    private void CompleteIsoOnWire(UsbAudioEngine.PendingIso p, ReadOnlySpan<byte> inCompacted, ReadOnlySpan<int> perPacketActuals)
    {
        var c = _connection;
        if (c == null) return;
        try { c.SendRetSubmitIso(p, inCompacted, perPacketActuals); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop = true;
        _connection = null;
        // The input pump waits up to 500 ms for a frame and sees _stop only
        // when it wakes. Wake it now, so Dispose does not wait out its
        // timeout. A second Dispose returns above, and a dispose racing the
        // host's detach releases the device first.
        _inputWaitEvent?.Set();
        Audio?.Dispose();
        if (_inputThread != null) try { _inputThread.Join(600); } catch { }
        // The event itself belongs to SharedMemoryIO's channel and is
        // disposed by DestroyController after this device is gone.
        _inputWaitEvent = null;
    }
}



