using System;
using System.IO;
using System.Linq;
using System.Text;
using Audio_HD.Core.Profiles;

namespace Audio_HD.Core.Apo
{
    public class ApoManager
    {
        public static readonly string[] DefaultApoPaths = new[]
        {
            @"C:\Program Files\EqualizerAPO\config\config.txt",
            @"C:\Program Files (x86)\EqualizerAPO\config\config.txt"
        };

        public string ConfigPath { get; set; }
        public string SelectedDeviceId { get; set; } = "all";
        private string? _backupPath;
        private string? _originalContent;

        public ApoManager(string? customPath = null)
        {
            ConfigPath = customPath ?? DetectApoPath();
            BackupOriginalConfig();
        }

        private string DetectApoPath()
        {
            foreach (var path in DefaultApoPaths)
            {
                var dir = Path.GetDirectoryName(path);
                if (dir != null && Directory.Exists(dir))
                {
                    return path;
                }
            }
            return DefaultApoPaths[0];
        }

        public bool IsApoInstalled()
        {
            var dir = Path.GetDirectoryName(ConfigPath);
            return dir != null && Directory.Exists(dir);
        }

        public void BackupOriginalConfig()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    _originalContent = File.ReadAllText(ConfigPath);
                    _backupPath = ConfigPath + ".bak_audiohd";
                    if (!File.Exists(_backupPath))
                    {
                        File.WriteAllText(_backupPath, _originalContent);
                    }
                }
                else
                {
                    _originalContent = "# Audio_HD - Estado Original Limpio\n";
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error creando backup de audio original: {ex.Message}");
            }
        }

        public bool RestoreOriginalConfig()
        {
            try
            {
                if (!IsApoInstalled()) return true;

                string cleanContent = !string.IsNullOrEmpty(_originalContent) 
                    ? _originalContent 
                    : "# Audio_HD - Sonido Original Restaurado (Bypass)\nDevice: all\nPreamp: 0 dB\n";

                File.WriteAllText(ConfigPath, cleanContent, Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error restaurando audio original: {ex.Message}");
                return false;
            }
        }

        public string GenerateApoConfigText(AudioProfile profile, string targetDevice = "all", bool isBypassed = false)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# ========================================================");
            if (isBypassed)
            {
                sb.AppendLine("# Audio_HD - MODO NORMAL (BYPASS / SONIDO ORIGINAL)");
                sb.AppendLine("# Efectos desactivados: El audio pasa 100% limpio y original.");
            }
            else
            {
                sb.AppendLine($"# Audio_HD - Tactical Audio Profile: {profile.Name}");
                sb.AppendLine("# 100% Anti-Cheat Compliant (OS Level Audio Processing)");
            }
            sb.AppendLine("# ========================================================");
            sb.AppendLine();

            // Directiva de Dispositivo Seleccionado
            if (string.IsNullOrEmpty(targetDevice) || targetDevice.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("Device: all");
            }
            else
            {
                sb.AppendLine("Device: \"" + targetDevice + "\"");
            }
            sb.AppendLine();

            if (isBypassed)
            {
                sb.AppendLine("Preamp: 0 dB");
                return sb.ToString();
            }

            double maxBoost = profile.EqBands.Count > 0 ? profile.EqBands.Max(b => Math.Max(0.0, b.GainDb)) : 0.0;
            double preampVal = -Math.Round(maxBoost * 0.4, 1);
            sb.AppendLine($"Preamp: {preampVal:0.0} dB");
            sb.AppendLine();

            sb.AppendLine("# --- Ecualización Táctica Multibanda ---");
            int i = 1;
            foreach (var band in profile.EqBands)
            {
                sb.AppendLine($"# {band.Label}");
                if (band.Type == "highpass")
                {
                    sb.AppendLine($"Filter {i}: ON HP Fc {band.Freq} Hz");
                }
                else if (band.Type == "highshelf")
                {
                    sb.AppendLine($"Filter {i}: ON HSC 6 dB Fc {band.Freq} Hz Gain {band.GainDb:+0.0;-0.0;0.0} dB");
                }
                else
                {
                    sb.AppendLine($"Filter {i}: ON PK Fc {band.Freq} Hz Gain {band.GainDb:+0.0;-0.0;0.0} dB Q {band.Q:0.00}");
                }
                i++;
            }

            if (profile.Compressor.Enabled)
            {
                sb.AppendLine();
                sb.AppendLine("# --- Compresor Dinámico Inteligente (Atenuador de Disparos) ---");
                sb.AppendLine($"# Threshold: {profile.Compressor.ThresholdDb:0.0} dBFS | Ratio: {profile.Compressor.Ratio:0.0}:1 | Attack: {profile.Compressor.AttackMs:0.0}ms | Release: {profile.Compressor.ReleaseMs:0.0}ms");
            }

            return sb.ToString();
        }

        public bool ExportToApo(AudioProfile profile, string targetDevice = "all", bool isBypassed = false)
        {
            try
            {
                string text = GenerateApoConfigText(profile, targetDevice, isBypassed);
                var dir = Path.GetDirectoryName(ConfigPath);
                if (dir != null) Directory.CreateDirectory(dir);
                File.WriteAllText(ConfigPath, text, Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error exportando a Equalizer APO: {ex.Message}");
                return false;
            }
        }
    }
}
