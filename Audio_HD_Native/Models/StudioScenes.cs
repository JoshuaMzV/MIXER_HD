using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.Json.Serialization;

namespace Audio_HD.Models;

// Los nombres en minúsculas son los del archivo studio_scenes.json, que también lee AudioHD.Studio.

public sealed class StudioLayer : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string name { get; set; } = "";
    public string kind { get; set; } = "monitor";
    public string source { get; set; } = "0";
    public float x { get; set; }
    public float y { get; set; }
    public float w { get; set; } = 1920;
    public float h { get; set; } = 1080;
    public float crop_l { get; set; }
    public float crop_r { get; set; }
    public float crop_t { get; set; }
    public float crop_b { get; set; }
    public float opacity { get; set; } = 1f;
    public int z { get; set; }
    public bool visible { get; set; } = true;
    public bool locked { get; set; }
    public string color { get; set; } = "#EDF0F2";
    public bool bg { get; set; } = true;

    [JsonIgnore]
    public string Title => name != "" ? name : kind switch
    {
        "monitor" => source == "0" ? "Pantalla principal" : $"Pantalla {(int.TryParse(source, out var n) ? n + 1 : 1)}",
        "window" => source.Split('|') is { Length: > 1 } p && p[1] != "" ? p[1] : source,
        "text" => source,
        "image" => Path.GetFileName(source),
        "color" => $"Color {source}",
        _ => source
    };

    [JsonIgnore]
    public string KindName => kind switch
    {
        "monitor" => "Pantalla",
        "window" => "Ventana",
        "text" => "Texto",
        "image" => "Imagen",
        "color" => "Color",
        _ => kind
    };

    [JsonIgnore] public string EyeText => visible ? "Ocultar" : "Mostrar";
    [JsonIgnore] public double RowOpacity => visible ? 1 : 0.45;

    /// <summary>Vuelve a leer todos los datos de esta fuente en la lista.</summary>
    public void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
}

public sealed class StudioScene
{
    public string name { get; set; } = "Escena 1";
    /// <summary>De atrás hacia delante.</summary>
    public List<StudioLayer> layers { get; set; } = new();
}

public sealed class StudioScenesFile
{
    public int version { get; set; } = 1;
    /// <summary>La que está al aire.</summary>
    public string active_scene { get; set; } = "Escena 1";
    /// <summary>La que se está preparando.</summary>
    public string preview_scene { get; set; } = "";
    public List<StudioScene> scenes { get; set; } = new();
    public string transition { get; set; } = "fade";
    public int transition_ms { get; set; } = 300;
    public int quality { get; set; }
    public double game_volume { get; set; } = 1;
    public double mic_volume { get; set; } = 1;
}
