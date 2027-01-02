using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Audio_HD.Services;

/// <summary>Un clip guardado, tal como se muestra en la biblioteca y en la ventana sobre el juego.</summary>
public sealed record ClipItem(string Path, DateTime When, long Bytes, double Seconds, int AudioTracks, string? Thumb)
{
    /// <summary>Encabezado del día; solo lo lleva el primer clip de cada fecha.</summary>
    public string Day { get; init; } = "";
    public string Title
    {
        get
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(Path);
            if (name.StartsWith("clip_", StringComparison.Ordinal) && name[5..].All(char.IsDigit)) return $"Clip de las {When:HH:mm}";
            return name.StartsWith("Recorte ", StringComparison.Ordinal) ? $"Recorte de las {When:HH:mm}" : name;
        }
    }
    public string Detail => $"{ClipFiles.Seconds(Seconds)}, {ClipFiles.Megas(Bytes)}";
    /// <summary>Mezcla, sonido del PC y voz por separado.</summary>
    public bool Split => AudioTracks == 3;
}

/// <summary>Qué parte de un clip se guarda y con qué sonido.</summary>
public sealed record ClipCut(string Path, double Start, double End, double Duration, bool Split, bool Pc, bool Voice)
{
    public double Length => End - Start;
    public bool Trimmed => Start > 0.02 || End < Duration - 0.05;
    /// <summary>Pista que corresponde a lo que se quiere oír; -1 es sin sonido.</summary>
    public int Track => !Split ? (Pc ? 0 : -1) : Pc && Voice ? 0 : Pc ? 1 : Voice ? 2 : -1;
}

/// <summary>Lee, recorta y prepara clips con el ffmpeg que acompaña al programa.</summary>
public static class ClipFiles
{
    public const long DiscordBytes = 19_500_000;
    public static string Folder { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "AudioHD_Clips");
    public static string Cache { get; } = Path.Combine(Path.GetTempPath(), "AudioHD_Thumbs");

    private static string Ffmpeg
    {
        get
        {
            string local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            return File.Exists(local) ? local : @"D:\Dev\ffmpeg\bin\ffmpeg.exe";
        }
    }

    public static string Seconds(double s) => s >= 60 ? $"{(int)s / 60} min {(int)s % 60} s" : $"{s:0} s";
    public static string Megas(double bytes) => $"{bytes / 1048576:0.0} MB";
    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- biblioteca

    public static List<ClipItem> List(CancellationToken stop)
    {
        var items = new List<ClipItem>();
        if (!Directory.Exists(Folder)) return items;
        Directory.CreateDirectory(Cache);
        string day = "";
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in new DirectoryInfo(Folder).GetFiles("*.mp4").Where(f => f.Length > 1024 && !f.Name.EndsWith(".tmp.mp4")).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            if (stop.IsCancellationRequested) break;
            var (seconds, tracks) = Probe(f.FullName);
            string thumb = CacheFile(f.FullName, ".jpg");
            used.Add(thumb);
            used.Add(CacheFile(f.FullName, ".film.jpg"));
            if (!File.Exists(thumb))
                Run(stop, "-ss", N(Math.Min(1, seconds / 2)), "-i", f.FullName, "-frames:v", "1", "-q:v", "5", "-vf", "scale=240:-2", thumb).GetAwaiter().GetResult();
            string label = DayName(f.LastWriteTime);
            items.Add(new ClipItem(f.FullName, f.LastWriteTime, f.Length, seconds, tracks, File.Exists(thumb) ? thumb : null) { Day = label == day ? "" : label });
            day = label;
        }
        if (!stop.IsCancellationRequested)
            foreach (var old in Directory.GetFiles(Cache, "*.jpg").Where(p => !used.Contains(p))) Forget(old);
        return items;
    }

    /// <summary>El tamaño va en el nombre: al recortar un clip, sus imágenes viejas dejan de valer.</summary>
    private static string CacheFile(string clip, string ending) =>
        Path.Combine(Cache, $"{Path.GetFileNameWithoutExtension(clip)}.{(File.Exists(clip) ? new FileInfo(clip).Length : 0):x}{ending}");

    private static string DayName(DateTime when) => (DateTime.Today - when.Date).Days switch
    {
        <= 0 => "Hoy",
        1 => "Ayer",
        _ => when.ToString("d 'de' MMMM", CultureInfo.GetCultureInfo("es"))
    };

    /// <summary>Duración y número de pistas de sonido, leídas del índice del MP4 sin abrir otro programa.</summary>
    public static (double Seconds, int AudioTracks) Probe(string path)
    {
        try
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[16];
            while (f.Position + 8 <= f.Length)
            {
                long at = f.Position;
                f.ReadExactly(head[..8]);
                long size = BinaryPrimitives.ReadUInt32BigEndian(head);
                bool index = head[4..8].SequenceEqual("moov"u8);
                if (size == 1) { f.ReadExactly(head[8..16]); size = BinaryPrimitives.ReadInt64BigEndian(head[8..]); }
                if (size == 0) size = f.Length - at;
                if (size < 8) break;
                if (!index) { f.Position = at + size; continue; }
                var box = new byte[Math.Min(size - 8, 32 << 20)];
                f.ReadExactly(box);
                int h = box.AsSpan().IndexOf("mvhd"u8);
                if (h < 0) break;
                var m = box.AsSpan(h + 4);
                bool wide = m[0] == 1;
                double scale = BinaryPrimitives.ReadUInt32BigEndian(m[(wide ? 20 : 12)..]);
                double units = wide ? BinaryPrimitives.ReadInt64BigEndian(m[24..]) : BinaryPrimitives.ReadUInt32BigEndian(m[16..]);
                int sounds = 0;
                for (var rest = box.AsSpan(); (h = rest.IndexOf("hdlr"u8)) >= 0 && rest.Length > h + 16; rest = rest[(h + 4)..])
                    if (rest.Slice(h + 12, 4).SequenceEqual("soun"u8)) sounds++;
                return (scale > 0 ? units / scale : 0, sounds);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { }
        return (0, 0);
    }

    // ---------------------------------------------------------------- lo que dibuja la línea de tiempo

    /// <summary>Tira de imágenes del clip. Solo decodifica los cuadros clave, así que casi no cuesta.</summary>
    public static async Task<string?> FilmAsync(ClipItem clip, CancellationToken stop)
    {
        string film = CacheFile(clip.Path, ".film.jpg");
        if (File.Exists(film)) return film;
        double every = Math.Max(clip.Seconds, 1) / 12;
        var r = await Run(stop, "-skip_frame", "nokey", "-i", clip.Path, "-vf", $"fps=1/{N(every)},tpad=stop_mode=clone:stop=4,scale=-2:54,tile=12x1", "-frames:v", "1", "-q:v", "5", film);
        return r.Code == 0 && File.Exists(film) ? film : null;
    }

    /// <summary>Picos de una pista, de 0 a 1.</summary>
    public static async Task<float[]> WaveAsync(string path, int track, CancellationToken stop)
    {
        var r = await Run(stop, "-i", path, "-map", $"0:a:{track}", "-ac", "1", "-ar", "4000", "-f", "s16le", "pipe:1");
        int samples = r.Output.Length / 2;
        var wave = new float[Math.Min(900, samples)];
        for (int i = 0; i < wave.Length; i++)
        {
            int peak = 0;
            for (long s = (long)i * samples / wave.Length, end = (long)(i + 1) * samples / wave.Length; s < end; s++)
                peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(r.Output.AsSpan((int)s * 2))));
            wave[i] = MathF.Sqrt(peak / 32768f);
        }
        return wave;
    }

    /// <summary>Copia con una sola pista para oír el clip sin tu voz (o solo con ella). No recodifica.</summary>
    public static async Task<string?> ListenAsync(string path, int track, CancellationToken stop)
    {
        string copy = CacheFile(path, $".oir{track}.mp4");
        if (File.Exists(copy)) return copy;
        string part = copy + ".part";
        var r = await Run(stop, "-i", path, "-map", "0:v", "-map", $"0:a:{track}", "-c", "copy", "-disposition:a", "default", "-f", "mp4", part);
        if (r.Code != 0) { Forget(part); return null; }
        File.Move(part, copy, true);
        return copy;
    }

    /// <summary>Borra las copias para escuchar, que pesan como el clip.</summary>
    public static void ForgetCopies()
    {
        if (!Directory.Exists(Cache)) return;
        foreach (var f in Directory.GetFiles(Cache, "*.oir*")) Forget(f);
    }

    private static void Forget(string file) { try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    // ---------------------------------------------------------------- recorte

    /// <summary>Tamaño aproximado de lo que se guardaría.</summary>
    public static double Estimate(ClipCut cut, long bytes) => cut.Duration > 0 ? bytes * cut.Length / cut.Duration : bytes;

    /// <summary>
    /// Reemplaza el clip por el tramo elegido, con el mismo nombre y fecha. El video anterior va a la papelera.
    /// <paramref name="release"/> cierra el reproductor cuando el recorte ya está listo.
    /// </summary>
    public static async Task OverwriteAsync(ClipCut cut, Func<Task> release, CancellationToken stop = default)
    {
        string dir = Path.GetDirectoryName(cut.Path)!, name = Path.GetFileNameWithoutExtension(cut.Path);
        string next = Path.Combine(dir, name + ".tmp.mp4"), old = Path.Combine(dir, name + " (original).mp4");
        var when = File.GetLastWriteTimeUtc(cut.Path);
        try
        {
            await ExportAsync(cut, next, 0, stop);
            await release();
            for (int attempt = 0; ; attempt++)
            {
                try { File.Replace(next, cut.Path, old, true); break; }
                // El reproductor de Windows suelta el archivo un momento después de cerrarse.
                catch (IOException) when (attempt < 20) { await Task.Delay(100, stop); }
            }
        }
        finally { Forget(next); }
        File.SetLastWriteTimeUtc(cut.Path, when);
        Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(old, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
    }

    /// <summary>Archivo listo para arrastrar o pegar en Discord: una pista de sonido y dentro del límite.</summary>
    public static async Task<string> ForDiscordAsync(ClipCut cut, CancellationToken stop = default)
    {
        string dir = Path.Combine(Cache, "Discord");
        Directory.CreateDirectory(dir);
        // Discord ya leyó las copias de otros días.
        foreach (var old in Directory.GetFiles(dir).Where(f => File.GetLastWriteTime(f) < DateTime.Now.AddDays(-1))) Forget(old);
        string file = Path.Combine(dir, $"Clip {DateTime.Now:yyyy-MM-dd HH-mm-ss}.mp4");
        await ExportAsync(cut, file, DiscordBytes, stop);
        return file;
    }

    private static async Task ExportAsync(ClipCut cut, string file, long limit, CancellationToken stop)
    {
        double source = new FileInfo(cut.Path).Length * 8 / 1000.0 / Math.Max(cut.Duration, 0.1);
        // Copiar sin recodificar solo puede empezar en un cuadro clave; el inicio del clip siempre lo es.
        bool copy = cut.Start <= 0.02 && (limit == 0 || Estimate(cut, new FileInfo(cut.Path).Length) < limit * 0.98);
        var args = new List<string> { "-ss", N(copy ? 0 : cut.Start), "-i", cut.Path, "-t", N(cut.Length), "-map", "0:v:0" };
        if (cut.Track >= 0) args.AddRange(["-map", limit == 0 && cut is { Split: true, Track: 0 } ? "0:a" : $"0:a:{cut.Track}"]);
        if (copy) args.AddRange(["-c", "copy"]);
        else
        {
            double kbps = Math.Clamp(source * 1.15, 1500, 20000);
            if (limit > 0)
            {
                kbps = Math.Min(kbps, limit * 0.96 * 8 / 1000 / cut.Length - 160);
                if (kbps < 6000) args.AddRange(["-vf", "scale=-2:'min(720,ih)'"]);
            }
            string rate = $"{Math.Max(kbps, 300):0}k";
            args.AddRange(["-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-b:v", rate, "-maxrate", rate, "-bufsize", rate, "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "160k"]);
        }
        if (cut.Track >= 0) args.AddRange(["-disposition:a", "0", "-disposition:a:0", "default"]);
        string part = file + ".part";
        args.AddRange(["-movflags", "+faststart", "-f", "mp4", part]);
        var r = await Run(stop, [.. args]);
        if (r.Code != 0) { Forget(part); throw new IOException(r.Error.Trim().Split('\n')[^1].Trim()); }
        File.Move(part, file, true);
    }

    private static async Task<(int Code, byte[] Output, string Error)> Run(CancellationToken stop, params string[] args)
    {
        var info = new ProcessStartInfo(Ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8 };
        // Pocos hilos y prioridad baja: normalmente hay un juego abierto al lado.
        foreach (var a in (string[])["-y", "-hide_banner", "-nostdin", "-loglevel", "error", "-threads", "3", .. args]) info.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(info)!;
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (InvalidOperationException) { }
            using var kill = stop.Register(() => { try { p.Kill(); } catch (InvalidOperationException) { } });
            var output = new MemoryStream();
            var error = p.StandardError.ReadToEndAsync(CancellationToken.None);
            await p.StandardOutput.BaseStream.CopyToAsync(output, CancellationToken.None).ConfigureAwait(false);
            await p.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            stop.ThrowIfCancellationRequested();
            return (p.ExitCode, output.ToArray(), await error.ConfigureAwait(false));
        }
        catch (System.ComponentModel.Win32Exception ex) { return (-1, [], ex.Message); }
    }
}
