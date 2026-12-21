using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Audio_HD.Core.Profiles
{
    public class MacroControls
    {
        [JsonPropertyName("footsteps_boost")]
        public int FootstepsBoost { get; set; } = 85;

        [JsonPropertyName("gunshot_limiter")]
        public int GunshotLimiter { get; set; } = 80;

        [JsonPropertyName("bass_cleanup")]
        public int BassCleanup { get; set; } = 70;

        [JsonPropertyName("spatial_clarity")]
        public int SpatialClarity { get; set; } = 65;

        [JsonPropertyName("anti_jumpscare")]
        public bool AntiJumpscare { get; set; } = true;

        [JsonPropertyName("heavy_weapon_dampener")]
        public int HeavyWeaponDampener { get; set; } = 80;
    }

    public class MixerChannel
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "";

        [JsonPropertyName("sub_label")]
        public string SubLabel { get; set; } = "";

        [JsonPropertyName("headphones_vol")]
        public int HeadphonesVolume { get; set; } = 100;

        [JsonPropertyName("stream_vol")]
        public int StreamVolume { get; set; } = 80;

        [JsonPropertyName("is_muted")]
        public bool IsMuted { get; set; } = false;

        [JsonPropertyName("fx_send")]
        public bool FxSend { get; set; } = true;

        [JsonPropertyName("is_active")]
        public bool IsActive { get; set; } = true;
    }

    public class EqBand
    {
        [JsonPropertyName("freq")]
        public double Freq { get; set; }

        [JsonPropertyName("gain_db")]
        public double GainDb { get; set; }

        [JsonPropertyName("q")]
        public double Q { get; set; } = 1.0;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "peaking";

        [JsonPropertyName("label")]
        public string Label { get; set; } = "";
    }

    public class CompressorSettings
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("threshold_db")]
        public double ThresholdDb { get; set; } = -21.0;

        [JsonPropertyName("ratio")]
        public double Ratio { get; set; } = 5.5;

        [JsonPropertyName("attack_ms")]
        public double AttackMs { get; set; } = 0.8;

        [JsonPropertyName("release_ms")]
        public double ReleaseMs { get; set; } = 90.0;

        [JsonPropertyName("makeup_gain_db")]
        public double MakeupGainDb { get; set; } = 3.5;
    }

    public class AudioProfile
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = "custom";

        [JsonPropertyName("name")]
        public string Name { get; set; } = "Custom Profile";

        [JsonPropertyName("description")]
        public string Description { get; set; } = "";

        [JsonPropertyName("target_processes")]
        public List<string> TargetProcesses { get; set; } = new();

        [JsonPropertyName("window_titles")]
        public List<string> WindowTitles { get; set; } = new();

        [JsonPropertyName("macro_controls")]
        public MacroControls MacroControls { get; set; } = new();

        [JsonPropertyName("eq_bands")]
        public List<EqBand> EqBands { get; set; } = new();

        [JsonPropertyName("compressor")]
        public CompressorSettings Compressor { get; set; } = new();

        [JsonPropertyName("channels")]
        public List<MixerChannel> Channels { get; set; } = new();
    }
}
