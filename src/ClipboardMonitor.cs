using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AgosClip;

/// <summary>Listens for clipboard changes (no polling) and records text and images into the store.</summary>
public sealed class ClipboardMonitor : IDisposable
{
    const int MaxTextChars = 2_000_000;
    const int MaxImagePixels = 60_000_000;

    readonly Store _store;
    readonly Func<Settings> _settings;
    readonly int _myPid = Environment.ProcessId;
    readonly Dispatcher _ui;           // the app's UI thread: all Store writes go here
    readonly Dispatcher _reader;       // our own STA thread: all clipboard reading happens here
    internal Dispatcher ReaderForTest => _reader;
    HwndSource _wnd = null!;
    DispatcherTimer _debounce = null!;

    /// <summary>
    /// Clipboard data is read on a dedicated thread. Reading can block for as long as the program that
    /// copied it takes to produce the data (delayed rendering — e.g. a chat app fetching the full image);
    /// on the UI thread that froze the whole panel ("未响应").
    /// </summary>
    public ClipboardMonitor(Store store, Func<Settings> settings)
    {
        _store = store;
        _settings = settings;
        _ui = Dispatcher.CurrentDispatcher;
        Dispatcher? reader = null;
        Exception? startError = null;
        using var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            try
            {
                reader = Dispatcher.CurrentDispatcher;
                // message-only window (HWND_MESSAGE = -3)
                _wnd = new HwndSource(new HwndSourceParameters("AgosClipMonitor") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
                _wnd.AddHook(WndProc);
                _debounce = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
                _debounce.Tick += (_, _) => { _debounce.Stop(); Capture(); };
                if (!Native.AddClipboardFormatListener(_wnd.Handle))
                    throw new InvalidOperationException("AddClipboardFormatListener failed: " + Marshal.GetLastWin32Error());
            }
            catch (Exception ex) { startError = ex; }
            ready.Set();
            if (startError == null) Dispatcher.Run();
        }) { IsBackground = true, Name = "clipboard-reader" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.Wait();
        if (startError != null) throw startError;
        _reader = reader!;
    }

    void OnUi(Action a) => _ui.BeginInvoke(() =>
    {
        try { a(); } catch (Exception ex) { App.Log("store write failed: " + ex); }
    });

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
    {
        if (msg == Native.WM_CLIPBOARDUPDATE)
        {
            _debounce.Stop();
            _debounce.Start();
            handled = true;
        }
        return IntPtr.Zero;
    }

    static IDataObject? GetData()
    {
        for (int i = 0; i < 8; i++)
        {
            try { return Clipboard.GetDataObject(); }
            catch (COMException) { Thread.Sleep(25); }
            catch (ExternalException) { Thread.Sleep(25); }
        }
        return null;
    }

    static bool Has(IDataObject d, string fmt)
    {
        try { return d.GetDataPresent(fmt, false); } catch { return false; }
    }

    static object? Get(IDataObject d, string fmt)
    {
        try { return d.GetData(fmt, false); } catch { return null; }
    }

    void Capture()
    {
        try { CaptureCore(); }
        catch (Exception ex) { App.Log("capture failed: " + ex); }
    }

    void CaptureCore() => CaptureCore(retry: true);

    /// <summary>
    /// One diagnostic line per clipboard event: format names, owner app and what was done. Never content.
    /// </summary>
    static void Diag(string? source, string[] formats, string what) =>
        App.Log($"clip [{source ?? "?"}] {{{string.Join(", ", formats)}}} → {what}");

    void CaptureCore(bool retry)
    {
        if (App.Paused || App.Moving) return;
        var data = GetData();
        string? source = SourceApp(out bool fromUs);
        string who = fromUs ? "self" : source ?? "?";
        if (data == null) { App.Log($"clip [{source ?? "?"}] → clipboard locked, skipped"); return; }
        string[] formats;
        try { formats = data.GetFormats(false); } catch { formats = Array.Empty<string>(); }
        if (formats.Length == 0) return; // clipboard was emptied (apps do this right before writing)

        // Respect apps (password managers etc.) that ask clipboard history to skip their content.
        foreach (var flag in new[] { "ExcludeClipboardContentFromMonitorProcessing", "Clipboard Viewer Ignore" })
            if (Has(data, flag)) { Diag(who, formats, "skipped: " + flag); return; }
        if (Get(data, "CanIncludeInClipboardHistory") is MemoryStream ms && ms.Length >= 4)
        {
            var b = new byte[4];
            ms.Read(b, 0, 4);
            if (BitConverter.ToInt32(b, 0) == 0) { Diag(who, formats, "skipped: CanIncludeInClipboardHistory=0"); return; }
        }

        bool hasImage = formats.Any(f => f is "PNG" or "image/png" or "DeviceIndependentBitmap" or "Format17" or "Bitmap" or "System.Drawing.Bitmap");
        var who2 = fromUs ? null : source;

        // Files/folders copied in Explorer (issue #4): keep the path list; pasting restores it as a copy.
        if (Has(data, DataFormats.FileDrop) && Get(data, DataFormats.FileDrop) is string[] { Length: > 0 } paths)
        {
            var list = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Take(5000).ToArray();
            if (list.Length > 0)
            {
                var joined = string.Join("\n", list);
                OnUi(() => _store.Upsert(ClipKind.Files, Store.FilesHash(list), joined, null, null, list.Length, 0, who2));
                Diag(who, formats, $"files ({list.Length})");
                return;
            }
        }

        var text = Has(data, DataFormats.UnicodeText) ? Get(data, DataFormats.UnicodeText) as string : null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            if (text.Length > MaxTextChars) { Diag(who, formats, $"skipped: text too long ({text.Length})"); return; }
            var extra = ReadRichFormats(data, formats);
            OnUi(() => _store.Upsert(ClipKind.Text, Store.TextHash(text), text, null, null, 0, 0, who2, formats: extra));
            Diag(who, formats, $"text ({text.Length} chars)" + (extra.Count > 0 ? " + " + string.Join(", ", extra.Select(f => f.Name)) : ""));
            return;
        }
        // Empty/whitespace text next to a picture (some screenshot tools do this) → record the picture.

        if (!hasImage) { Diag(who, formats, "nothing to record (no text or image)"); return; }
        if (!_settings().RecordImages) { Diag(who, formats, "skipped: 记录图片 is off"); return; }
        var img = ReadImage(data, out var why);
        if (img == null)
        {
            if (retry)
            {
                // delayed rendering: the owner may still be producing the bitmap; try once more shortly
                Diag(who, formats, "image not readable yet (" + why + "), retrying");
                var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                t.Tick += (_, _) => { t.Stop(); try { CaptureCore(retry: false); } catch (Exception ex) { App.Log("capture retry: " + ex); } };
                t.Start();
            }
            else Diag(who, formats, "image FAILED: " + why);
            return;
        }
        if ((long)img.PixelWidth * img.PixelHeight > MaxImagePixels) { Diag(who, formats, $"skipped: image too large {img.PixelWidth}x{img.PixelHeight}"); return; }
        img.Freeze();
        var src = fromUs ? null : source;
        Diag(who, formats, $"image {img.PixelWidth}x{img.PixelHeight}");
        Task.Run(() =>
        {
            try
            {
                var (hash, rel, thumb) = SaveImage(img);
                OnUi(() => _store.Upsert(ClipKind.Image, hash, null, rel, thumb, img.PixelWidth, img.PixelHeight, src));
            }
            catch (Exception ex) { App.Log("save image failed: " + ex); }
        });
    }

    internal (string hash, string? rel, string? thumb) SaveImage(BitmapSource img)
    {
        var bgra = new FormatConvertedBitmap(img, PixelFormats.Bgra32, null, 0);
        int w = bgra.PixelWidth, h = bgra.PixelHeight, stride = w * 4;
        // hash in strips of ≤4 MB instead of one full-size copy (a 4K screenshot is 33 MB, the cap 240 MB);
        // same bytes in the same order, so the hashes match the ones stored by earlier versions
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        sha.AppendData(BitConverter.GetBytes(((long)w << 32) | (uint)h));
        int rows = Math.Clamp((4 << 20) / Math.Max(1, stride), 1, Math.Max(1, h));
        var strip = new byte[stride * rows];
        for (int y = 0; y < h; y += rows)
        {
            int n = Math.Min(rows, h - y);
            bgra.CopyPixels(new Int32Rect(0, y, w, n), strip, stride, 0);
            sha.AppendData(strip, 0, stride * n);
        }
        var hash = "I" + Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();

        if (_store.Exists(hash)) return (hash, null, null); // upsert keeps the stored paths

        var day = DateTime.Now.ToString("yyyy-MM-dd");
        var dir = Path.Combine(Store.ImagesDir, day);
        Directory.CreateDirectory(dir);
        var name = hash.Substring(1, 20);
        var rel = Path.Combine("images", day, name + ".png");
        WritePng(bgra, Path.Combine(Settings.DataDir, rel));

        string? thumbRel = null;
        double scale = Math.Min(1.0, Math.Min(680.0 / bgra.PixelWidth, 360.0 / bgra.PixelHeight));
        if (scale < 0.999)
        {
            var t = new TransformedBitmap(bgra, new ScaleTransform(scale, scale));
            thumbRel = Path.Combine("images", day, name + "_t.png");
            WritePng(t, Path.Combine(Settings.DataDir, thumbRel));
        }
        return (hash, rel, thumbRel ?? rel);
    }

    static void WritePng(BitmapSource bmp, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        var tmp = path + ".tmp";
        using (var fs = File.Create(tmp)) enc.Save(fs);
        File.Move(tmp, path, true);
    }

    /// <summary>
    /// Formats kept next to plain text so paste-back keeps styling and table structure (issue #4):
    /// HTML (web pages, Word, Excel tables), RTF (Word, WordPad, mail), Excel's own XML Spreadsheet and CSV.
    /// Each is capped; plain text stays the fallback for editors that take nothing else.
    /// </summary>
    static readonly string[] RichFormats = { DataFormats.Html, DataFormats.Rtf, "XML Spreadsheet", DataFormats.CommaSeparatedValue };
    const int MaxFormatBytes = 4 << 20;

    static System.Collections.Generic.List<ClipFormat> ReadRichFormats(IDataObject data, string[] present)
    {
        var list = new System.Collections.Generic.List<ClipFormat>();
        foreach (var name in RichFormats)
        {
            if (!present.Contains(name)) continue;
            try
            {
                switch (Get(data, name))
                {
                    case string str when str.Length > 0:
                        var bytes = Encoding.UTF8.GetBytes(str);
                        if (bytes.Length <= MaxFormatBytes) list.Add(new ClipFormat(name, bytes, IsText: true));
                        break;
                    case MemoryStream ms when ms.Length is > 0 and <= MaxFormatBytes:
                        list.Add(new ClipFormat(name, ms.ToArray(), IsText: false));
                        break;
                }
            }
            catch (Exception ex) { App.Log($"rich format {name} unreadable: {ex.GetType().Name}"); }
        }
        return list;
    }

    static Stream? AsStream(object? o) => o switch
    {
        MemoryStream m => m,
        byte[] bytes => new MemoryStream(bytes),
        Stream st => st,
        _ => null,
    };

    /// <summary>Tries every common clipboard picture format; <paramref name="why"/> says what failed.</summary>
    static BitmapSource? ReadImage(IDataObject data, out string why)
    {
        var errors = new System.Collections.Generic.List<string>();
        foreach (var fmt in new[] { "PNG", "image/png" })
        {
            try
            {
                if (Has(data, fmt) && AsStream(Get(data, fmt)) is { } png)
                {
                    png.Position = 0;
                    var dec = BitmapDecoder.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                    why = "";
                    return dec.Frames[0];
                }
            }
            catch (Exception ex) { errors.Add($"{fmt}: {ex.GetType().Name} {ex.Message}"); }
        }
        foreach (var fmt in new[] { DataFormats.Dib, "Format17" /* CF_DIBV5 */ })
        {
            try
            {
                if (Has(data, fmt) && AsStream(Get(data, fmt)) is MemoryStream dib)
                {
                    var bmp = DecodeDib(dib.ToArray());
                    if (bmp != null) { why = ""; return bmp; }
                    errors.Add(fmt + ": too short");
                }
            }
            catch (Exception ex) { errors.Add($"{fmt}: {ex.GetType().Name} {ex.Message}"); }
        }
        try
        {
            if (Has(data, DataFormats.Bitmap) && Get(data, DataFormats.Bitmap) is BitmapSource bs) { why = ""; return bs; }
        }
        catch (Exception ex) { errors.Add($"Bitmap: {ex.GetType().Name} {ex.Message}"); }
        try
        {
            // GDI+ path: understands DIB variants the WPF BMP decoder rejects
            if (System.Windows.Forms.Clipboard.GetImage() is System.Drawing.Bitmap gdi)
            {
                using (gdi)
                {
                    var h = gdi.GetHbitmap();
                    try
                    {
                        why = "";
                        return Imaging.CreateBitmapSourceFromHBitmap(h, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    }
                    finally { DeleteObject(h); }
                }
            }
            errors.Add("GDI+: no image");
        }
        catch (Exception ex) { errors.Add($"GDI+: {ex.GetType().Name} {ex.Message}"); }
        why = string.Join("; ", errors);
        return null;
    }

    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr h);

    /// <summary>Turns a CF_DIB blob into a bitmap by prepending a BITMAPFILEHEADER.</summary>
    static BitmapSource? DecodeDib(byte[] dib)
    {
        if (dib.Length < 40) return null;
        int biSize = BitConverter.ToInt32(dib, 0);
        int bitCount = BitConverter.ToInt16(dib, 14);
        int compression = BitConverter.ToInt32(dib, 16);
        int clrUsed = BitConverter.ToInt32(dib, 32);
        int colors = clrUsed != 0 ? clrUsed : (bitCount <= 8 ? 1 << bitCount : 0);
        int masks = biSize == 40 && compression == 3 ? 12 : biSize == 40 && compression == 6 ? 16 : 0;
        int offset = 14 + biSize + masks + colors * 4;

        var file = new byte[14 + dib.Length];
        file[0] = (byte)'B'; file[1] = (byte)'M';
        BitConverter.GetBytes(file.Length).CopyTo(file, 2);
        BitConverter.GetBytes(offset).CopyTo(file, 10);
        dib.CopyTo(file, 14);
        var dec = new BmpBitmapDecoder(new MemoryStream(file), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        return dec.Frames[0];
    }

    string? SourceApp(out bool fromUs)
    {
        fromUs = false;
        try
        {
            var owner = Native.GetClipboardOwner();
            if (owner == IntPtr.Zero) owner = Native.GetForegroundWindow();
            if (owner == IntPtr.Zero) return null;
            Native.GetWindowThreadProcessId(owner, out uint pid);
            if (pid == 0) return null;
            if (pid == _myPid) { fromUs = true; return null; }
            using var p = Process.GetProcessById((int)pid);
            try
            {
                var desc = p.MainModule?.FileVersionInfo.FileDescription;
                if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
            }
            catch { /* access denied for elevated processes */ }
            return p.ProcessName;
        }
        catch { return null; }
    }

    public void Dispose()
    {
        try
        {
            _reader.Invoke(() =>
            {
                Native.RemoveClipboardFormatListener(_wnd.Handle);
                _wnd.Dispose();
            }, TimeSpan.FromSeconds(2));
            _reader.InvokeShutdown();
        }
        catch { /* process is exiting anyway */ }
    }
}
