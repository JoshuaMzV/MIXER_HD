using System;
using System.IO;
using System.IO.Pipes;
using System.Text;

namespace Audio_HD.Services;

/// <summary>Una orden JSON por conexión hacia los procesos nativos (Clips y Studio).</summary>
public static class PipeClient
{
    public static string? Send(string name, string json, int connectMs)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut);
            pipe.Connect(connectMs);
            var utf8 = new UTF8Encoding(false);
            using var w = new StreamWriter(pipe, utf8, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            using var r = new StreamReader(pipe, utf8, leaveOpen: true);
            w.WriteLine(json);
            return r.ReadLine();
        }
        catch
        {
            return null;
        }
    }
}
