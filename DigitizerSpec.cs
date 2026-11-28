using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace GKMD.Internal;

/// <summary>Where a profile's touchscreen or touchpad lives and how many
/// contacts one report carries. GKMD's built-in digitizer profiles set it
/// through <see cref="GKProfileBuilder.FromDescriptorBuilder"/>.</summary>
public sealed class TouchSpec
{
    [JsonPropertyName("isTouchpad")]
    public bool IsTouchpad { get; set; }

    /// <summary>The contacts one input report carries.</summary>
    [JsonPropertyName("contactsPerReport")]
    public int ContactsPerReport { get; set; }

    /// <summary>The most contacts one submit can carry.</summary>
    [JsonPropertyName("maxContacts")]
    public int MaxContacts { get; set; }

    /// <summary>The feature report Windows writes the Device Mode through,
    /// or 0 when the descriptor has no configuration collection.</summary>
    [JsonPropertyName("deviceModeReportId")]
    public byte DeviceModeReportId { get; set; }

    /// <summary>The Device Mode byte's offset in that feature report's data,
    /// without the report ID.</summary>
    [JsonPropertyName("deviceModeOffset")]
    public int DeviceModeOffset { get; set; }
}

/// <summary>Marks a profile's pen collection.</summary>
public sealed class PenSpec
{
    [JsonPropertyName("reportId")]
    public byte ReportId { get; set; }
}

/// <summary>One feature report the SDK answers itself, report ID first in
/// <see cref="Data"/>. A precision touchpad's certification answer is 257
/// bytes, past the UMDF2 driver's old 64-byte limit; GKMD serves it on
/// USB/IP from the device's own reply buffer.</summary>
public sealed class FeatureAnswerSpec
{
    [JsonPropertyName("reportId")]
    public byte ReportId { get; set; }

    [JsonPropertyName("data")]
    public byte[] Data { get; set; } = System.Array.Empty<byte>();

    /// <summary>True when Windows reads this answer after writing it, as the
    /// touchpad's Input Mode is.</summary>
    [JsonPropertyName("notify")]
    public bool Notify { get; set; }
}

/// <summary>Convenience collection so a profile's feature answers travel as
/// one list.</summary>
public sealed class FeatureAnswerList : List<FeatureAnswerSpec> { }
