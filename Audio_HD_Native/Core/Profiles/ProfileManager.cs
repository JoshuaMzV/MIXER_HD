using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Audio_HD.Core.Profiles
{
    public class ProfileManager
    {
        public string ProfilesDirectory { get; }
        public Dictionary<string, AudioProfile> Profiles { get; } = new();
        public string ActiveProfileId { get; private set; } = "arena_breakout";

        public ProfileManager(string profilesDirectory)
        {
            ProfilesDirectory = profilesDirectory;
            LoadAllProfiles();
        }

        public void LoadAllProfiles()
        {
            Profiles.Clear();
            if (!Directory.Exists(ProfilesDirectory))
            {
                Directory.CreateDirectory(ProfilesDirectory);
            }

            var files = Directory.GetFiles(ProfilesDirectory, "*.json");
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            foreach (var file in files)
            {
                try
                {
                    string json = File.ReadAllText(file);
                    var profile = JsonSerializer.Deserialize<AudioProfile>(json, options);
                    if (profile != null && !string.IsNullOrEmpty(profile.Id))
                    {
                        Profiles[profile.Id] = profile;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Error cargando {file}: {ex.Message}");
                }
            }

            if (Profiles.Count == 0)
            {
                CreateDefaultArenaBreakoutProfile();
            }
        }

        public AudioProfile? GetProfile(string profileId)
        {
            return Profiles.GetValueOrDefault(profileId);
        }

        public AudioProfile GetActiveProfile()
        {
            if (Profiles.TryGetValue(ActiveProfileId, out var profile))
            {
                return profile;
            }
            return Profiles.Values.FirstOrDefault() ?? CreateDefaultArenaBreakoutProfile();
        }

        public bool SetActiveProfile(string profileId)
        {
            if (Profiles.ContainsKey(profileId))
            {
                ActiveProfileId = profileId;
                return true;
            }
            return false;
        }

        public void SaveProfile(AudioProfile profile)
        {
            if (string.IsNullOrEmpty(profile.Id)) return;
            Profiles[profile.Id] = profile;

            string filePath = Path.Combine(ProfilesDirectory, $"{profile.Id}.json");
            var options = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(profile, options);
            File.WriteAllText(filePath, json);
        }

        public void ApplyMacroControls(string profileId, int footsteps, int gunshots, int bassClean, int clarity, bool antiJumpscare = true, int heavyDampener = 80)
        {
            if (!Profiles.TryGetValue(profileId, out var profile)) return;

            profile.MacroControls.FootstepsBoost = footsteps;
            profile.MacroControls.GunshotLimiter = gunshots;
            profile.MacroControls.BassCleanup = bassClean;
            profile.MacroControls.SpatialClarity = clarity;
            profile.MacroControls.AntiJumpscare = antiJumpscare;
            profile.MacroControls.HeavyWeaponDampener = heavyDampener;

            double footstepsGain = (footsteps / 100.0) * 7.0;
            
            // Protección extra para armas pesadas (.338 / .50 / Granadas)
            double extraDamping = antiJumpscare ? (heavyDampener / 100.0) * 3.0 : 0.0;
            double gunshotCut = -((gunshots / 100.0) * 4.5 + extraDamping);
            
            double compThresh = -10.0 - (gunshots / 100.0) * 12.0 - (antiJumpscare ? (heavyDampener / 100.0) * 4.0 : 0.0);
            double compRatio = 2.0 + (gunshots / 100.0) * 3.5 + (antiJumpscare ? (heavyDampener / 100.0) * 1.5 : 0.0);
            double makeup = 1.0 + (gunshots / 100.0) * 3.5;
            double attackMs = antiJumpscare ? Math.Max(0.5, 2.0 - (heavyDampener / 100.0) * 1.5) : 2.0;

            double subCut = -(bassClean / 100.0) * 12.0 - (antiJumpscare ? 2.5 : 0.0);
            double mudCut = -(bassClean / 100.0) * 4.5;
            double clarity1k = (clarity / 100.0) * 2.5;
            double clarity4k = (clarity / 100.0) * 4.5;

            foreach (var band in profile.EqBands)
            {
                if (Math.Abs(band.Freq - 40) < 1) band.GainDb = Math.Round(subCut, 1);
                else if (Math.Abs(band.Freq - 400) < 1) band.GainDb = Math.Round(mudCut, 1);
                else if (Math.Abs(band.Freq - 1000) < 1) band.GainDb = Math.Round(clarity1k, 1);
                else if (Math.Abs(band.Freq - 2800) < 1) band.GainDb = Math.Round(footstepsGain, 1);
                else if (Math.Abs(band.Freq - 4000) < 1) band.GainDb = Math.Round(clarity4k, 1);
                else if (Math.Abs(band.Freq - 6000) < 1) band.GainDb = Math.Round(gunshotCut, 1);
            }

            profile.Compressor.ThresholdDb = Math.Round(compThresh, 1);
            profile.Compressor.Ratio = Math.Round(compRatio, 1);
            profile.Compressor.AttackMs = Math.Round(attackMs, 1);
            profile.Compressor.MakeupGainDb = Math.Round(makeup, 1);
            profile.Compressor.Enabled = (gunshots > 0 || antiJumpscare);
        }

        private AudioProfile CreateDefaultArenaBreakoutProfile()
        {
            var profile = new AudioProfile
            {
                Id = "arena_breakout",
                Name = "Arena Breakout: Infinite",
                Description = "Optimizado para pasos (2.8 kHz) y atenuación de disparos por compresión dinámica.",
                TargetProcesses = new List<string> { "UAP_Client.exe", "ArenaBreakoutInfinite.exe", "ArenaBreakout.exe", "ABInfinite.exe" },
                WindowTitles = new List<string> { "Arena Breakout", "Arena Breakout: Infinite" },
                MacroControls = new MacroControls { FootstepsBoost = 85, GunshotLimiter = 80, BassCleanup = 70, SpatialClarity = 75, AntiJumpscare = true, HeavyWeaponDampener = 80 },
                EqBands = new List<EqBand>
                {
                    new() { Freq = 40, GainDb = -10.5, Q = 1.0, Type = "highpass", Label = "Sub-Bass & Blast Cut" },
                    new() { Freq = 120, GainDb = 2.0, Q = 1.4, Type = "peaking", Label = "Footstep Body" },
                    new() { Freq = 400, GainDb = -3.0, Q = 1.1, Type = "peaking", Label = "De-Mud" },
                    new() { Freq = 1000, GainDb = 1.5, Q = 1.2, Type = "peaking", Label = "Gear/Interact" },
                    new() { Freq = 2800, GainDb = 5.2, Q = 2.0, Type = "peaking", Label = "Footstep Attack (CRITICAL)" },
                    new() { Freq = 4000, GainDb = 3.5, Q = 1.6, Type = "peaking", Label = "Movement/Reloads" },
                    new() { Freq = 6000, GainDb = -4.5, Q = 1.8, Type = "peaking", Label = "Heavy Shot Snap Cut" },
                    new() { Freq = 10000, GainDb = -1.0, Q = 0.9, Type = "highshelf", Label = "Air/Fatigue Reduction" }
                },
                Compressor = new CompressorSettings { Enabled = true, ThresholdDb = -21.0, Ratio = 5.5, AttackMs = 0.8, ReleaseMs = 90.0, MakeupGainDb = 3.5 }
            };

            Profiles[profile.Id] = profile;
            return profile;
        }
    }
}
