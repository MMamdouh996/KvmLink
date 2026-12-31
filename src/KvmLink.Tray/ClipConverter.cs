using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KvmLink.Core.Protocol;

namespace KvmLink.Tray;

/// <summary>Translates between Windows clipboard data and ClipPayload.</summary>
internal static class ClipConverter
{
    /// <summary>Marks clipboard content that KvmLink put there, so it is not sent back.</summary>
    public const string Marker = "KvmLink.Received";
    private const string PngFormat = "PNG";

    // Best first. If everything together is too large, items are dropped from the end.
    private static readonly string[] Priority = { ClipPayload.Text, ClipPayload.Rtf, ClipPayload.Html, ClipPayload.Png };

    /// <summary>Everything except files. Empty when there is nothing usable.</summary>
    public static ClipPayload Read(IDataObject data, long maxBytes)
    {
        var all = new Dictionary<string, byte[]>();
        void Str(string format, string item)
        {
            if (data.GetDataPresent(format) && data.GetData(format) is string { Length: > 0 } s) all[item] = Encoding.UTF8.GetBytes(s);
        }
        Str(DataFormats.UnicodeText, ClipPayload.Text);
        Str(DataFormats.Rtf, ClipPayload.Rtf);
        Str(DataFormats.Html, ClipPayload.Html);
        if (ReadPng(data) is { } png) all[ClipPayload.Png] = png;

        var p = new ClipPayload();
        long total = 1024; // room for names and lengths
        foreach (var name in Priority)
        {
            if (!all.TryGetValue(name, out var bytes) || total + bytes.Length > maxBytes) continue;
            total += bytes.Length;
            p.Items[name] = bytes;
        }
        return p;
    }

    private static byte[]? ReadPng(IDataObject data)
    {
        if (data.GetDataPresent(PngFormat) && data.GetData(PngFormat) is Stream s)
        {
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            if (copy.Length > 0) return copy.ToArray();
        }
        if (!data.GetDataPresent(DataFormats.Bitmap, true) || data.GetData(DataFormats.Bitmap, true) is not BitmapSource bmp) return null;
        // Screenshots often have an alpha channel full of zeros, which would arrive as an invisible picture.
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bmp, PixelFormats.Bgr24, null, 0)));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    public static DataObject Write(ClipPayload p, IEnumerable<string>? files)
    {
        var d = new DataObject();
        void Str(string item, string format)
        {
            if (p.Items.TryGetValue(item, out var b)) d.SetData(format, Encoding.UTF8.GetString(b));
        }
        Str(ClipPayload.Text, DataFormats.UnicodeText);
        Str(ClipPayload.Rtf, DataFormats.Rtf);
        Str(ClipPayload.Html, DataFormats.Html);
        if (p.Items.TryGetValue(ClipPayload.Png, out var png))
        {
            d.SetImage(BitmapFrame.Create(new MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad));
            d.SetData(PngFormat, new MemoryStream(png));
        }
        if (files is not null)
        {
            var list = new System.Collections.Specialized.StringCollection();
            list.AddRange(files.ToArray());
            d.SetFileDropList(list);
        }
        d.SetData(Marker, new MemoryStream(new byte[] { 1 }));
        return d;
    }

    // ---- Files travel as one zip archive (not compressed: a LAN is faster than the processor) ----

    /// <summary>Null when the files are larger than the limit or cannot be read.</summary>
    public static byte[]? Zip(IEnumerable<string> paths, long maxBytes)
    {
        var entries = new List<(string Name, string? File)>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 1024;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };

        bool Add(string name, string file)
        {
            entries.Add((name, file));
            total += new FileInfo(file).Length + 2L * name.Length + 256;
            return total <= maxBytes;
        }

        foreach (var path in paths)
        {
            var top = Path.GetFileName(path.TrimEnd('\\', '/'));
            if (top.Length == 0) return null; // a whole drive
            var unique = top;
            for (int i = 2; !names.Add(unique); i++) unique = $"{Path.GetFileNameWithoutExtension(top)} ({i}){Path.GetExtension(top)}";

            if (Directory.Exists(path))
            {
                entries.Add((unique + "/", null));
                foreach (var dir in Directory.EnumerateDirectories(path, "*", options))
                {
                    entries.Add(($"{unique}/{Path.GetRelativePath(path, dir).Replace('\\', '/')}/", null));
                    if ((total += 512) > maxBytes) return null;
                }
                foreach (var file in Directory.EnumerateFiles(path, "*", options))
                    if (!Add($"{unique}/{Path.GetRelativePath(path, file).Replace('\\', '/')}", file)) return null;
            }
            else if (!File.Exists(path) || !Add(unique, path)) return null;
        }
        if (entries.Count == 0) return null;

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, file) in entries)
                if (file is null) zip.CreateEntry(name);
                else zip.CreateEntryFromFile(file, name, CompressionLevel.NoCompression);
        return ms.Length <= maxBytes ? ms.ToArray() : null;
    }

    /// <summary>Returns the top-level files and folders. ExtractToDirectory refuses names that point outside the folder.</summary>
    public static string[] Unzip(byte[] zip, string folder)
    {
        Directory.CreateDirectory(folder);
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        archive.ExtractToDirectory(folder);
        return Directory.GetFileSystemEntries(folder);
    }
}
