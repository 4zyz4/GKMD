using System;
using System.Collections.Generic;

namespace GKMD;

/// <summary>Format and control options for one direction of a pure-audio
/// USB device built with <see cref="GKProfileBuilder.AudioOutput(Action{GKAudioStreamOptions})"/>
/// or <see cref="GKProfileBuilder.AudioInput(Action{GKAudioStreamOptions})"/>.
///
/// <para>The options generate a UAC1 Audio Streaming interface with one
/// discrete sample rate, a PCM Type I format descriptor and (unless
/// <see cref="Controls(bool)"/> is disabled) a Feature Unit carrying mute
/// and volume controls.</para></summary>
public sealed class GKAudioStreamOptions
{
    internal GKAudioStreamOptions(bool isInput)
    {
        IsInput = isInput;
        ChannelCount = isInput ? 1 : 2;
        SampleRateHz = 48000;
        BitsPerSample = 16;
        ControlsEnabled = true;
        if (isInput)
        {
            VolumeMinRaw = 0;
            VolumeMaxRaw = 12288;
            VolumeResolutionRaw = 122;
            VolumeCurrentRaw = 3809;
        }
        else
        {
            VolumeMinRaw = -25600;
            VolumeMaxRaw = 0;
            VolumeResolutionRaw = 256;
            VolumeCurrentRaw = 0;
        }
    }

    /// <summary>True for the capture (microphone) direction; false for
    /// playback.</summary>
    public bool IsInput { get; }

    /// <summary>Number of interleaved channels (1-255). Defaults to 2 for
    /// playback and 1 for capture.</summary>
    public int ChannelCount { get; private set; }

    /// <summary>Sample rate in Hz (1-16777215). Defaults to 48000.</summary>
    public int SampleRateHz { get; private set; }

    /// <summary>Bits per sample: 8, 16, 24 or 32. Defaults to 16.</summary>
    public int BitsPerSample { get; private set; }

    /// <summary>wChannelConfig written to the terminal descriptor. When
    /// null a value is chosen from the direction and channel count.</summary>
    public ushort? ChannelConfigOverride { get; private set; }

    /// <summary>Semantic roles for the interleaved channels, in order.
    /// When null a default is chosen from the direction and channel
    /// count.</summary>
    public IReadOnlyList<string>? ChannelRoles { get; private set; }

    /// <summary>Whether the stream has a UAC1 Feature Unit with mute and
    /// volume controls. Defaults to true.</summary>
    public bool ControlsEnabled { get; private set; }

    /// <summary>Boot-state Mute CUR (0 = unmuted, 1 = muted).</summary>
    public byte MuteCur { get; private set; }

    public short VolumeMinRaw { get; private set; }
    public short VolumeMaxRaw { get; private set; }
    public short VolumeResolutionRaw { get; private set; }
    public short VolumeCurrentRaw { get; private set; }

    /// <summary>Set the channel count (1-255).</summary>
    public GKAudioStreamOptions Channels(int channels)
    {
        if (channels < 1 || channels > 255)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, "Channels must be between 1 and 255.");
        ChannelCount = channels;
        return this;
    }

    /// <summary>Set the sample rate in Hz (1-16777215). Rates that are not
    /// a whole number of samples per millisecond are paced with an exact
    /// fractional accumulator on the capture side.</summary>
    public GKAudioStreamOptions SampleRate(int sampleRateHz)
    {
        if (sampleRateHz < 1 || sampleRateHz > 0xFFFFFF)
            throw new ArgumentOutOfRangeException(nameof(sampleRateHz), sampleRateHz, "Sample rate must be between 1 and 16777215 Hz.");
        SampleRateHz = sampleRateHz;
        return this;
    }

    /// <summary>Set the bits per sample (8, 16, 24 or 32).</summary>
    public GKAudioStreamOptions Bits(int bitsPerSample)
    {
        if (bitsPerSample != 8 && bitsPerSample != 16 && bitsPerSample != 24 && bitsPerSample != 32)
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), bitsPerSample, "Bits per sample must be 8, 16, 24 or 32.");
        BitsPerSample = bitsPerSample;
        return this;
    }

    /// <summary>Set wChannelConfig explicitly instead of deriving it from
    /// the channel count.</summary>
    public GKAudioStreamOptions ChannelConfig(ushort channelConfig)
    {
        ChannelConfigOverride = channelConfig;
        return this;
    }

    /// <summary>Set the semantic role of each interleaved channel, in
    /// order. The count must match <see cref="Channels(int)"/> when the
    /// profile is built. Common roles are <c>"speakerLeft"</c>,
    /// <c>"speakerRight"</c>, <c>"hapticLeft"</c>, <c>"hapticRight"</c> and
    /// <c>"microphone"</c>.</summary>
    public GKAudioStreamOptions Roles(params string[] roles)
    {
        if (roles == null) throw new ArgumentNullException(nameof(roles));
        if (roles.Length == 0)
            throw new ArgumentException("At least one channel role is required.", nameof(roles));
        var copy = new string[roles.Length];
        for (int i = 0; i < roles.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(roles[i]))
                throw new ArgumentException("Channel roles must be non-empty.", nameof(roles));
            copy[i] = roles[i];
        }
        ChannelRoles = copy;
        return this;
    }

    /// <summary>Enable or disable the UAC1 Feature Unit (mute and volume
    /// controls) for this stream. Enabled by default.</summary>
    public GKAudioStreamOptions Controls(bool enabled)
    {
        ControlsEnabled = enabled;
        return this;
    }

    /// <summary>Set the boot-state mute flag for the Feature Unit.</summary>
    public GKAudioStreamOptions Mute(bool muted)
    {
        MuteCur = muted ? (byte)1 : (byte)0;
        return this;
    }

    /// <summary>Set the raw UAC1 s16 Volume range (min, max, resolution)
    /// and optional initial value. Raw units are 1/256 dB.</summary>
    public GKAudioStreamOptions Volume(short minRaw, short maxRaw, short resolutionRaw, short? currentRaw = null)
    {
        if (resolutionRaw <= 0)
            throw new ArgumentOutOfRangeException(nameof(resolutionRaw), resolutionRaw, "Volume resolution must be positive.");
        if (minRaw > maxRaw)
            throw new ArgumentOutOfRangeException(nameof(minRaw), minRaw, "Volume minimum must not exceed the maximum.");
        short current = currentRaw ?? VolumeCurrentRaw;
        if (current < minRaw || current > maxRaw)
            throw new ArgumentOutOfRangeException(nameof(currentRaw), currentRaw, "Volume current value must be within [min, max].");
        VolumeMinRaw = minRaw;
        VolumeMaxRaw = maxRaw;
        VolumeResolutionRaw = resolutionRaw;
        VolumeCurrentRaw = current;
        return this;
    }
}
