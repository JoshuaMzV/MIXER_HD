using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Audio_HD.Services;

/// <summary>Una de las imágenes que Studio deja en memoria compartida, lista para mostrarla en pantalla.</summary>
public sealed class SharedPicture
{
    private const int Header = 64, Slots = 3, Magic = 0x50484441;
    private MemoryMappedViewAccessor? _view;
    private int _seq;

    public WriteableBitmap? Bitmap { get; private set; }
    /// <summary>Última vez que llegó una imagen nueva.</summary>
    public DateTime LastFrame { get; set; }
    /// <summary>Falso desde <see cref="Restart"/> hasta la primera imagen nueva.</summary>
    public bool Ready { get; private set; }

    /// <summary>Lo que quedó de la última vez ya no sirve.</summary>
    public void Restart()
    {
        if (_view != null) _seq = _view.ReadInt32(16);
        Ready = false;
        LastFrame = DateTime.UtcNow;
    }

    /// <summary>Copia la última imagen. Devuelve true si es nueva.</summary>
    public bool Read(string map)
    {
        try
        {
            if (_view == null)
            {
                using var file = MemoryMappedFile.OpenExisting(map, MemoryMappedFileRights.Read);
                _view = file.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
            }
        }
        catch (FileNotFoundException) { return false; } // Studio aún no ha creado la memoria compartida.
        int w = _view.ReadInt32(4), h = _view.ReadInt32(8), stride = _view.ReadInt32(12), seq = _view.ReadInt32(16);
        if (seq == 0 || seq == _seq || _view.ReadInt32(0) != Magic) return false;
        int size = stride * h;
        if (w <= 0 || h <= 0 || stride < w * 4 || _view.Capacity < Header + (long)Slots * size) return false;
        if (Bitmap == null || Bitmap.PixelWidth != w || Bitmap.PixelHeight != h) Bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
        IntPtr src = _view.SafeMemoryMappedViewHandle.DangerousGetHandle() + (Header + (int)((uint)seq % Slots) * size);
        Bitmap.WritePixels(new Int32Rect(0, 0, w, h), src, size, stride);
        _seq = seq;
        LastFrame = DateTime.UtcNow;
        Ready = true;
        return true;
    }
}
