using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using KvmLink.Core.Config;
using KvmLink.Core.Diagnostics;
using KvmLink.Core.Protocol;

namespace KvmLink.Tray;

/// <summary>
/// Watches the Windows clipboard for the agent. It only reports that something was copied; the content is read when the
/// agent asks for it, which is when the cursor moves to another PC. Content that password managers mark as private is skipped.
/// </summary>
internal sealed class ClipboardBridge : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private static readonly string[] PrivateFormats = { "ExcludeClipboardContentFromMonitorProcessing", "Clipboard Viewer Ignore" };
    private static readonly string[] AllowFormats = { "CanUploadToCloudClipboard", "CanIncludeInClipboardHistory" }; // a DWORD 0 means "no"
    private static readonly string ReceivedDir = Path.Combine(Path.GetTempPath(), "KvmLink-Clipboard");

    private readonly AgentClient _agent;
    private readonly Dispatcher _ui;
    private readonly HwndSource _window;

    public ClipboardBridge(AgentClient agent, Dispatcher ui)
    {
        _agent = agent;
        _ui = ui;
        _window = new HwndSource(new HwndSourceParameters("KvmLink clipboard") { ParentWindow = new IntPtr(-3) /* message-only */ });
        _window.AddHook(WndProc);
        if (!AddClipboardFormatListener(_window.Handle)) Log.Warn($"Clipboard cannot be watched ({Marshal.GetLastWin32Error()})");
        agent.ClipRequested += () => _ui.BeginInvoke(() => _ = Guard(SendAsync, "send"));
        agent.ClipReceived += blob => _ = Guard(() => ReceiveAsync(blob), "receive");
        Task.Run(DeleteOldFiles);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && !IsPresent(ClipConverter.Marker) && !PrivateFormats.Any(IsPresent))
            _agent.Send(PipeFrameType.ClipOffer);
        return IntPtr.Zero;
    }

    private static async Task Guard(Func<Task> action, string what)
    {
        try { await action(); }
        catch (Exception ex) { Log.Warn($"Clipboard {what}: {ex.Message}"); }
    }

    /// <summary>Runs on the UI thread (the clipboard needs an STA thread).</summary>
    private async Task SendAsync()
    {
        ClipboardSettings settings;
        try { settings = ConfigStore.Load().Clipboard; } catch (InvalidDataException) { settings = new(); }
        if (!settings.Enabled) return;
        long max = settings.MaxBytes;

        var (payload, files) = await Retry<(ClipPayload?, string[]?)>(() =>
        {
            // Check again: the content may have changed since it was reported.
            if (IsPresent(ClipConverter.Marker) || PrivateFormats.Any(IsPresent)) return (null, null);
            var data = Clipboard.GetDataObject();
            if (data is null || AllowFormats.Any(f => IsZero(data, f))) return (null, null);
            if (data.GetDataPresent(DataFormats.FileDrop)) return (null, data.GetData(DataFormats.FileDrop) as string[]);
            return (ClipConverter.Read(data, max), null);
        });

        if (files is { Length: > 0 } && settings.Files)
        {
            var zip = await Task.Run(() => ClipConverter.Zip(files, max - 1024));
            if (zip is null) { Log.Info($"Copied files are not sent: larger than {settings.MaxMegabytes} MB or not readable"); return; }
            payload = new ClipPayload();
            payload.Items[ClipPayload.FilesZip] = zip;
        }
        if (payload is { Items.Count: > 0 }) _agent.Send(PipeFrameType.ClipData, payload.Serialize());
    }

    private async Task ReceiveAsync(byte[] blob)
    {
        var payload = ClipPayload.Deserialize(blob);
        string[]? files = null;
        if (payload.Items.TryGetValue(ClipPayload.FilesZip, out var zip))
            files = ClipConverter.Unzip(zip, Path.Combine(ReceivedDir, Guid.NewGuid().ToString("N")));
        await await _ui.InvokeAsync(() => Retry<object?>(() =>
        {
            Clipboard.SetDataObject(ClipConverter.Write(payload, files), copy: true);
            return null;
        }));
    }

    /// <summary>Another program may have the clipboard open for a moment.</summary>
    private static async Task<T> Retry<T>(Func<T> action)
    {
        for (int i = 0; ; i++)
        {
            try { return action(); }
            catch (COMException) when (i < 10) { await Task.Delay(50); }
        }
    }

    private static bool IsZero(IDataObject data, string format)
    {
        if (!data.GetDataPresent(format) || data.GetData(format) is not Stream s) return false;
        var b = new byte[4];
        return s.ReadAtLeast(b, 4, throwOnEndOfStream: false) == 4 && BitConverter.ToInt32(b) == 0;
    }

    private static bool IsPresent(string format) => IsClipboardFormatAvailable(RegisterClipboardFormat(format));

    /// <summary>Received files stay for a day, so they can still be pasted later.</summary>
    private static void DeleteOldFiles()
    {
        try
        {
            if (!Directory.Exists(ReceivedDir)) return;
            foreach (var d in new DirectoryInfo(ReceivedDir).EnumerateDirectories().Where(d => d.CreationTimeUtc < DateTime.UtcNow.AddDays(-1)))
                try { d.Delete(recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use */ }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Warn($"Old clipboard files: {ex.Message}"); }
    }

    public void Dispose()
    {
        RemoveClipboardFormatListener(_window.Handle);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
}
