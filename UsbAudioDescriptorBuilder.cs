using System;
using System.Collections.Generic;

namespace GKMD.Internal;

/// <summary>Builds the USB descriptors and structured routing spec for a
/// pure USB Audio Class 1.0 device (no HID function). One Audio Control
/// interface carries the topology; each configured direction adds an Audio
/// Streaming interface with alt 0 (zero bandwidth) and alt 1 (one
/// isochronous endpoint at the configured format).</summary>
internal static class UsbAudioDescriptorBuilder
{
    private const byte DescInterface = 0x04;
    private const byte DescEndpoint = 0x05;
    private const byte DescCsInterface = 0x24;
    private const byte DescCsEndpoint = 0x25;

    private const byte ClassAudio = 0x01;
    private const byte SubclassAudioControl = 0x01;
    private const byte SubclassAudioStreaming = 0x02;

    private const string EndpointClassDescriptorsHex = "07250100000000";

    /// <summary>One direction's validated, derived format and descriptor
    /// values.</summary>
    private sealed class StreamPlan
    {
        public StreamPlan(GKAudioStreamOptions options, bool isInput, byte interfaceNumber,
                          string busSpeed)
        {
            Options = options;
            IsInput = isInput;
            InterfaceNumber = interfaceNumber;
            Channels = options.ChannelCount;
            BitsPerSample = options.BitsPerSample;
            SampleRateHz = options.SampleRateHz;
            SubframeSize = BitsPerSample / 8;
            EndpointAddress = isInput ? (byte)0x82 : (byte)0x01;
            Interval = busSpeed == "full" ? (byte)1 : (byte)4;
            ControlsEnabled = options.ControlsEnabled;

            // Validate / derive roles.
            if (options.ChannelRoles != null)
            {
                if (options.ChannelRoles.Count != Channels)
                    throw new InvalidOperationException(
                        $"Audio {(isInput ? "input" : "output")} channelRoles has " +
                        $"{options.ChannelRoles.Count} entries but channels is {Channels}.");
                var roles = new string[Channels];
                for (int i = 0; i < Channels; i++) roles[i] = options.ChannelRoles[i];
                Roles = roles;
            }
            else
            {
                var roles = new string[Channels];
                if (isInput)
                {
                    for (int i = 0; i < Channels; i++) roles[i] = "microphone";
                }
                else
                {
                    for (int i = 0; i < Channels; i++)
                    {
                        roles[i] = i == 0 ? "speakerLeft"
                            : i == 1 ? "speakerRight"
                            : $"channel{i + 1}";
                    }
                }
                Roles = roles;
            }

            ChannelConfig = options.ChannelConfigOverride ?? DefaultChannelConfig(isInput, Channels);

            // One service interval holds at most ceil(rate/1000) whole
            // frames; advertise one extra frame of headroom, the convention
            // real audio endpoints use (DualSense 2ch/48k/16-bit = 196B).
            long framesPerMs = (SampleRateHz + 999) / 1000;
            long maxPacket = (framesPerMs + 1) * Channels * SubframeSize;
            if (maxPacket > 1023)
                throw new InvalidOperationException(
                    $"Audio {(isInput ? "input" : "output")} format {Channels} ch / " +
                    $"{BitsPerSample}-bit / {SampleRateHz} Hz needs {maxPacket} bytes per 1 ms " +
                    "isochronous interval, exceeding the 1023-byte USB 2.0 isochronous packet limit.");
            if (ControlsEnabled && 8 + Channels > 255)
                throw new InvalidOperationException(
                    $"Audio {(isInput ? "input" : "output")} with {Channels} channels needs a " +
                    $"{8 + Channels}-byte Feature Unit descriptor, exceeding the 255-byte descriptor limit; " +
                    "use fewer channels or disable controls.");
            MaxPacketSize = (int)maxPacket;

            MuteCur = options.MuteCur;
            VolumeMinRaw = options.VolumeMinRaw;
            VolumeMaxRaw = options.VolumeMaxRaw;
            VolumeResolutionRaw = options.VolumeResolutionRaw;
            VolumeCurrentRaw = options.VolumeCurrentRaw;
        }

        public GKAudioStreamOptions Options { get; }
        public bool IsInput { get; }
        public byte InterfaceNumber { get; }
        public int Channels { get; }
        public int BitsPerSample { get; }
        public int SubframeSize { get; }
        public int SampleRateHz { get; }
        public string[] Roles { get; }
        public ushort ChannelConfig { get; }
        public bool ControlsEnabled { get; }
        public byte EndpointAddress { get; }
        public byte Interval { get; }
        public int MaxPacketSize { get; }
        public byte MuteCur { get; }
        public short VolumeMinRaw { get; }
        public short VolumeMaxRaw { get; }
        public short VolumeResolutionRaw { get; }
        public short VolumeCurrentRaw { get; }

        // Playback topology: Input Terminal (USB Streaming) 1 -> Feature Unit 2 -> Output Terminal (Speaker) 3.
        // Capture topology: Input Terminal (Microphone) 4 -> Feature Unit 5 -> Output Terminal (USB Streaming) 6.
        public byte InputTerminalId => IsInput ? (byte)4 : (byte)1;
        public byte FeatureUnitId => IsInput ? (byte)5 : (byte)2;
        public byte OutputTerminalId => IsInput ? (byte)6 : (byte)3;

        public string Function => IsInput ? "audioStreamingIn" : "audioStreamingOut";
    }

    internal static UsbConfigurationSpec Build(
        ushort vid, ushort pid,
        string productString, string? manufacturerString, string? serialNumberString,
        GKAudioStreamOptions? output, GKAudioStreamOptions? input,
        string? busSpeed, bool selfPowered, int maxPowerMilliamps)
    {
        if (output == null && input == null)
            throw new InvalidOperationException("An audio device needs at least an output or input stream.");

        string speed = string.IsNullOrWhiteSpace(busSpeed) ? "high" : busSpeed!.Trim().ToLowerInvariant();
        if (speed != "high" && speed != "full")
            throw new ArgumentException($"Unsupported USB bus speed '{busSpeed}' (use 'high' or 'full').", nameof(busSpeed));
        if (maxPowerMilliamps < 0 || maxPowerMilliamps > 500)
            throw new ArgumentOutOfRangeException(nameof(maxPowerMilliamps), maxPowerMilliamps,
                "USB bus power must be between 0 and 500 mA.");

        byte nextInterface = 1;
        StreamPlan? outPlan = output != null
            ? new StreamPlan(output, isInput: false, nextInterface++, speed)
            : null;
        StreamPlan? inPlan = input != null
            ? new StreamPlan(input, isInput: true, nextInterface++, speed)
            : null;

        var cfg = new UsbConfigurationSpec
        {
            ConfigurationValue = 1,
            Attributes = selfPowered ? (byte)0xC0 : (byte)0x80,
            MaxPowerMilliamps = maxPowerMilliamps,
            BusSpeed = speed,
            DeviceDescriptorHex = ToHex(BuildDeviceDescriptor(
                vid, pid,
                iManufacturer: string.IsNullOrEmpty(manufacturerString) ? (byte)0 : (byte)1,
                iProduct: string.IsNullOrEmpty(productString) ? (byte)0 : (byte)2,
                iSerial: string.IsNullOrEmpty(serialNumberString) ? (byte)0 : (byte)3)),
        };

        byte[] acDescriptors = BuildAudioControlDescriptors(outPlan, inPlan);
        var acAlt = new UsbAltSettingSpec
        {
            AltSetting = 0,
            InterfaceClass = ClassAudio,
            InterfaceSubClass = SubclassAudioControl,
            InterfaceProtocol = 0,
            ClassDescriptors = ToHex(acDescriptors),
        };
        cfg.Interfaces.Add(new UsbInterfaceSpec
        {
            InterfaceNumber = 0,
            Function = "audioControl",
            AltSettings = new List<UsbAltSettingSpec> { acAlt },
        });

        if (outPlan != null) AddStreamInterface(cfg, outPlan);
        if (inPlan != null) AddStreamInterface(cfg, inPlan);

        if (outPlan != null && outPlan.ControlsEnabled)
            AddAudioControl(cfg, outPlan, "speaker");
        if (inPlan != null && inPlan.ControlsEnabled)
            AddAudioControl(cfg, inPlan, "microphone");

        cfg.ConfigurationDescriptorHex = ToHex(SerializeConfiguration(cfg));
        return cfg;
    }

    private static void AddStreamInterface(UsbConfigurationSpec cfg, StreamPlan plan)
    {
        byte[] asDescriptors = BuildAudioStreamingDescriptors(plan);
        var alt0 = new UsbAltSettingSpec
        {
            AltSetting = 0,
            InterfaceClass = ClassAudio,
            InterfaceSubClass = SubclassAudioStreaming,
            InterfaceProtocol = 0,
        };
        var alt1 = new UsbAltSettingSpec
        {
            AltSetting = 1,
            InterfaceClass = ClassAudio,
            InterfaceSubClass = SubclassAudioStreaming,
            InterfaceProtocol = 0,
            ClassDescriptors = ToHex(asDescriptors),
            Endpoints = new List<UsbEndpointSpec>
            {
                new UsbEndpointSpec
                {
                    Address = plan.EndpointAddress,
                    TransferType = "isochronous",
                    SyncType = plan.IsInput ? "asynchronous" : "adaptive",
                    MaxPacketSize = plan.MaxPacketSize,
                    Interval = plan.Interval,
                    ClassDescriptors = EndpointClassDescriptorsHex,
                },
            },
            AudioStream = new UsbAudioStreamSpec
            {
                Channels = plan.Channels,
                BitsPerSample = plan.BitsPerSample,
                SampleRateHz = plan.SampleRateHz,
                ChannelConfig = plan.ChannelConfig,
                ChannelRoles = new List<string>(plan.Roles),
            },
        };
        cfg.Interfaces.Add(new UsbInterfaceSpec
        {
            InterfaceNumber = plan.InterfaceNumber,
            Function = plan.Function,
            AltSettings = new List<UsbAltSettingSpec> { alt0, alt1 },
        });
    }

    private static void AddAudioControl(UsbConfigurationSpec cfg, StreamPlan plan, string function)
    {
        cfg.AudioControls ??= new List<UsbAudioControlSpec>();
        cfg.AudioControls.Add(new UsbAudioControlSpec
        {
            UnitId = plan.FeatureUnitId,
            ControlInterface = 0,
            Function = function,
            MuteCur = plan.MuteCur,
            VolumeMinRaw = plan.VolumeMinRaw,
            VolumeMaxRaw = plan.VolumeMaxRaw,
            VolumeResRaw = plan.VolumeResolutionRaw,
            VolumeCurRaw = plan.VolumeCurrentRaw,
        });
    }

    private static byte[] BuildDeviceDescriptor(ushort vid, ushort pid,
        byte iManufacturer, byte iProduct, byte iSerial)
    {
        return new byte[]
        {
            18, 0x01,
            0x00, 0x02, // bcdUSB 2.00
            0x00, 0x00, 0x00, // class defined at interface level
            64, // bMaxPacketSize0
            (byte)(vid & 0xFF), (byte)(vid >> 8),
            (byte)(pid & 0xFF), (byte)(pid >> 8),
            0x00, 0x01, // bcdDevice 1.00
            iManufacturer, iProduct, iSerial,
            0x01, // bNumConfigurations
        };
    }

    private static byte[] BuildAudioControlDescriptors(StreamPlan? outPlan, StreamPlan? inPlan)
    {
        int streamCount = (outPlan != null ? 1 : 0) + (inPlan != null ? 1 : 0);
        var body = new List<byte>(streamCount * 50);

        if (outPlan != null)
        {
            // Input Terminal: USB Streaming (0x0101).
            AddInputTerminal(body, outPlan.InputTerminalId, 0x0101, outPlan);
            int source = outPlan.InputTerminalId;
            if (outPlan.ControlsEnabled)
            {
                AddFeatureUnit(body, outPlan.FeatureUnitId, outPlan.InputTerminalId, outPlan.Channels);
                source = outPlan.FeatureUnitId;
            }
            AddOutputTerminal(body, outPlan.OutputTerminalId, 0x0301, source); // Speaker
        }

        if (inPlan != null)
        {
            // Input Terminal: Microphone (0x0201).
            AddInputTerminal(body, inPlan.InputTerminalId, 0x0201, inPlan);
            int source = inPlan.InputTerminalId;
            if (inPlan.ControlsEnabled)
            {
                AddFeatureUnit(body, inPlan.FeatureUnitId, inPlan.InputTerminalId, inPlan.Channels);
                source = inPlan.FeatureUnitId;
            }
            AddOutputTerminal(body, inPlan.OutputTerminalId, 0x0101, source); // USB Streaming
        }

        // AC header: bLength = 8 + bInCollection, wTotalLength covers the
        // whole class-specific AC descriptor set (header included).
        int total = 8 + streamCount + body.Count;
        var ac = new List<byte>(total);
        ac.Add((byte)(8 + streamCount));
        ac.Add(DescCsInterface);
        ac.Add(0x01); // HEADER
        ac.Add(0x00); ac.Add(0x01); // bcdADC 1.00
        ac.Add((byte)(total & 0xFF));
        ac.Add((byte)((total >> 8) & 0xFF));
        ac.Add((byte)streamCount); // bInCollection
        if (outPlan != null) ac.Add(outPlan.InterfaceNumber);
        if (inPlan != null) ac.Add(inPlan.InterfaceNumber);
        ac.AddRange(body);
        return ac.ToArray();
    }

    private static void AddInputTerminal(List<byte> dst, byte terminalId, ushort terminalType, StreamPlan plan)
    {
        dst.Add(12);
        dst.Add(DescCsInterface);
        dst.Add(0x02); // INPUT_TERMINAL
        dst.Add(terminalId);
        dst.Add((byte)(terminalType & 0xFF));
        dst.Add((byte)(terminalType >> 8));
        dst.Add(0x00); // bAssocTerminal
        dst.Add((byte)plan.Channels);
        dst.Add((byte)(plan.ChannelConfig & 0xFF));
        dst.Add((byte)(plan.ChannelConfig >> 8));
        dst.Add(0x00); // iChannelNames
        dst.Add(0x00); // iTerminal
    }

    private static void AddFeatureUnit(List<byte> dst, byte unitId, byte sourceId, int channels)
    {
        dst.Add((byte)(8 + channels));
        dst.Add(DescCsInterface);
        dst.Add(0x06); // FEATURE_UNIT
        dst.Add(unitId);
        dst.Add(sourceId);
        dst.Add(0x01); // bControlSize
        dst.Add(0x03); // master channel: MUTE (bit 0) + VOLUME (bit 1)
        for (int i = 0; i < channels; i++) dst.Add(0x00); // per-channel controls
        dst.Add(0x00); // iFeature
    }

    private static void AddOutputTerminal(List<byte> dst, byte terminalId, ushort terminalType, int sourceId)
    {
        dst.Add(9);
        dst.Add(DescCsInterface);
        dst.Add(0x03); // OUTPUT_TERMINAL
        dst.Add(terminalId);
        dst.Add((byte)(terminalType & 0xFF));
        dst.Add((byte)(terminalType >> 8));
        dst.Add(0x00); // bAssocTerminal
        dst.Add((byte)sourceId);
        dst.Add(0x00); // iTerminal
    }

    private static byte[] BuildAudioStreamingDescriptors(StreamPlan plan)
    {
        var dst = new List<byte>(18);
        // AS General: links the AS interface to the topology terminal
        // (playback Input Terminal 1 or capture Output Terminal 6).
        dst.Add(7);
        dst.Add(DescCsInterface);
        dst.Add(0x01); // AS_GENERAL
        dst.Add(plan.IsInput ? plan.OutputTerminalId : plan.InputTerminalId);
        dst.Add(0x01); // bDelay
        dst.Add(0x01); dst.Add(0x00); // wFormatTag = PCM (0x0001)

        // Type I format type: one discrete sample rate.
        dst.Add(11);
        dst.Add(DescCsInterface);
        dst.Add(0x02); // FORMAT_TYPE
        dst.Add(0x01); // bFormatType = TYPE_I
        dst.Add((byte)plan.Channels);
        dst.Add((byte)plan.SubframeSize);
        dst.Add((byte)plan.BitsPerSample);
        dst.Add(0x01); // bSamFreqType = one discrete rate
        dst.Add((byte)(plan.SampleRateHz & 0xFF));
        dst.Add((byte)((plan.SampleRateHz >> 8) & 0xFF));
        dst.Add((byte)((plan.SampleRateHz >> 16) & 0xFF));
        return dst.ToArray();
    }

    private static byte[] SerializeConfiguration(UsbConfigurationSpec cfg)
    {
        var body = new List<byte>();
        foreach (var iface in cfg.Interfaces)
        {
            foreach (var alt in iface.AltSettings)
            {
                body.Add(9);
                body.Add(DescInterface);
                body.Add(iface.InterfaceNumber);
                body.Add(alt.AltSetting);
                body.Add((byte)alt.Endpoints.Count);
                body.Add(alt.InterfaceClass);
                body.Add(alt.InterfaceSubClass);
                body.Add(alt.InterfaceProtocol);
                body.Add(0x00); // iInterface
                if (!string.IsNullOrEmpty(alt.ClassDescriptors))
                    body.AddRange(Convert.FromHexString(alt.ClassDescriptors!));

                foreach (var ep in alt.Endpoints)
                {
                    body.Add(9);
                    body.Add(DescEndpoint);
                    body.Add(ep.Address);
                    body.Add(EndpointAttributes(ep));
                    body.Add((byte)(ep.MaxPacketSize & 0xFF));
                    body.Add((byte)((ep.MaxPacketSize >> 8) & 0xFF));
                    body.Add(ep.Interval);
                    body.Add(0x00); // bRefresh
                    body.Add(0x00); // bSynchAddress
                    if (!string.IsNullOrEmpty(ep.ClassDescriptors))
                        body.AddRange(Convert.FromHexString(ep.ClassDescriptors!));
                }
            }
        }

        int total = 9 + body.Count;
        var full = new List<byte>(total);
        full.Add(9);
        full.Add(0x02); // CONFIGURATION
        full.Add((byte)(total & 0xFF));
        full.Add((byte)((total >> 8) & 0xFF));
        full.Add((byte)cfg.Interfaces.Count);
        full.Add(cfg.ConfigurationValue);
        full.Add(0x00); // iConfiguration
        full.Add(cfg.Attributes);
        full.Add((byte)Math.Min(250, (cfg.MaxPowerMilliamps + 1) / 2));
        full.AddRange(body);
        return full.ToArray();
    }

    private static byte EndpointAttributes(UsbEndpointSpec ep)
    {
        if (ep.TransferType != "isochronous")
        {
            return ep.TransferType switch
            {
                "interrupt" => (byte)0x03,
                "bulk" => (byte)0x02,
                _ => throw new InvalidOperationException($"Unsupported audio endpoint transfer type '{ep.TransferType}'."),
            };
        }
        byte sync = (ep.SyncType ?? "adaptive").ToLowerInvariant() switch
        {
            "none" => 0x00,
            "asynchronous" => 0x01 << 2,
            "adaptive" => 0x02 << 2,
            "synchronous" => 0x03 << 2,
            _ => throw new InvalidOperationException($"Unsupported isochronous sync type '{ep.SyncType}'."),
        };
        return (byte)(0x01 | sync);
    }

    private static ushort DefaultChannelConfig(bool isInput, int channels)
    {
        if (isInput)
        {
            if (channels == 2) return 0x0003; // Left Front + Right Front
            return 0x0000;
        }
        return channels switch
        {
            1 => 0x0004, // Center Front
            2 => 0x0003, // Left Front + Right Front
            4 => 0x0033, // L/R Front + L/R Surround
            6 => 0x003F, // 5.1 layout
            _ => 0x0000,
        };
    }

    private static string ToHex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
