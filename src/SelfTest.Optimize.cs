using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AgosClip;

/// <summary>Checks for the 1.12.2 fixes: proxy refresh, translation fallback, list and store hygiene.</summary>
internal static partial class SelfTest
{
    static void OptimizeTests(App app)
    {
        ProxyTests();
        TranslateFallbackTests();
        PathProbeTests();
        StoreHygieneTests(app.Store);
        ImageHashTests(app);
        PanelReloadTests(app);
    }

    sealed class FakeProxy : IWebProxy
    {
        public readonly Uri? Target;
        public FakeProxy(string? target) => Target = target == null ? null : new Uri(target);
        public ICredentials? Credentials { get; set; }
        public Uri? GetProxy(Uri destination) => Target ?? destination;
        public bool IsBypassed(Uri host) => Target == null;
    }

    static void ProxyTests()
    {
        Check(SystemProxy.CanRebuild, "this runtime still has SystemProxyInfo.ConstructSystemProxy (proxy changes are picked up without a restart)");
        var probe = new Uri("https://translate.googleapis.com/");
        string sig = "off";
        int builds = 0;
        var p = new SystemProxy(() => sig, () => { builds++; return new FakeProxy(sig == "off" ? null : "http://127.0.0.1:7890"); }, checkEveryMs: 0);
        bool directAtStart = p.IsBypassed(probe);
        sig = "clash";
        var after = p.GetProxy(probe);
        Check(directAtStart && !p.IsBypassed(probe) && after?.Authority == "127.0.0.1:7890" && builds == 2,
            $"a proxy switched on after start is used by the next request ({after?.Authority}, {builds} builds)");
        p.GetProxy(probe);
        Check(builds == 2, "the proxy is rebuilt only when the settings change");
        try
        {
            var real = SystemProxy.Instance.IsBypassed(probe) ? null : SystemProxy.Instance.GetProxy(probe);
            Check(true, $"the real system proxy answers ({(real == null || real == probe ? "direct" : real.Authority)})");
        }
        catch (Exception ex) { Check(false, "the real system proxy: " + ex.Message); }
    }

    static void TranslateFallbackTests()
    {
        int google = 0, mymemory = 0;
        long now = 1_000_000;
        try
        {
            Translator.Clock = () => now;
            Translator.GoogleEngine = (t, to, ct) => { google++; throw new HttpRequestException("connect timeout"); };
            Translator.MyMemoryEngine = (t, to, ct) => { mymemory++; return Task.FromResult(t.Select(x => "译" + x).ToArray()); };
            var (r1, e1) = Wait(Translator.TranslateAsync(new[] { "hello" }, "zh-Hans"));
            Check(r1[0] == "译hello" && e1 == "MyMemory" && google == 1 && mymemory == 1, "Google unreachable → MyMemory");
            var (_, e2) = Wait(Translator.TranslateAsync(new[] { "again" }, "zh-Hans"));
            Check(e2 == "MyMemory" && google == 1 && mymemory == 2, "…and the next translation doesn't wait for Google again");
            now += (long)Translator.GoogleRest.TotalMilliseconds + 1;
            Wait(Translator.TranslateAsync(new[] { "later" }, "zh-Hans"));
            Check(google == 2, "Google is tried again once the pause is over");
            Translator.GoogleEngine = (t, to, ct) => { google++; return Task.FromResult(t.Select(x => "G" + x).ToArray()); };
            Translator.MyMemoryEngine = (t, to, ct) => { mymemory++; throw new HttpRequestException("今天的免费额度用完了"); };
            var (r4, e4) = Wait(Translator.TranslateAsync(new[] { "x" }, "zh-Hans"));
            Check(r4[0] == "Gx" && e4 == "谷歌翻译" && google == 3, "while Google rests it is still the last resort when MyMemory fails");
            var (_, e5) = Wait(Translator.TranslateAsync(new[] { "y" }, "zh-Hans"));
            Check(e5 == "谷歌翻译" && google == 4 && !Translator.GoogleResting, "a Google success ends the pause");
        }
        catch (Exception ex) { Check(false, "translate fallback: " + ex.Message); }
        finally { Translator.ResetForTest(); }
    }

    static void PathProbeTests()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool unc = PathProbe.IsNetwork(@"\\192.0.2.1\share\a.txt") && PathProbe.Exists(@"\\192.0.2.1\share\a.txt")
                   && PathProbe.IsNetwork(@"\\?\UNC\192.0.2.1\share\b.txt") && PathProbe.IsFolder(@"\\192.0.2.1\share\dir");
        Check(unc && sw.ElapsedMilliseconds < 200, $"network paths are never probed on the UI thread ({sw.ElapsedMilliseconds} ms)");
        var tmp = Path.Combine(Path.GetTempPath(), "agosclip-probe-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(tmp, "x");
        Check(!PathProbe.IsNetwork(tmp) && PathProbe.Exists(tmp) && !PathProbe.IsFolder(tmp) && PathProbe.IsFolder(Path.GetTempPath())
              && !PathProbe.Exists(tmp + ".missing") && PathProbe.Exists(@"\\?\" + tmp), "local paths are still checked");
        File.Delete(tmp);
    }

    static void StoreHygieneTests(Store s)
    {
        s.ClearAll(false);
        // UpdateText on an item deleted meanwhile must not take the duplicate with it
        s.Upsert(ClipKind.Text, Store.TextHash("keep me"), "keep me", null, null, 0, 0, "test");
        s.Upsert(ClipKind.Text, Store.TextHash("gone"), "gone", null, null, 0, 0, "test");
        var gone = s.Search("gone").Single();
        s.Delete(gone.Id);
        bool updated = s.UpdateText(gone.Id, "keep me");
        Check(!updated && s.Search("keep me").Count == 1, "editing an item that was deleted meanwhile keeps the other item");

        // 清空 really shrinks history.db and the WAL
        var big = string.Concat(Enumerable.Repeat("清空之后这段文字不能再留在数据库文件里。", 60_000));
        s.Upsert(ClipKind.Text, Store.TextHash(big), big, null, null, 0, 0, "test");
        long Size() => new[] { "", "-wal" }.Sum(x => File.Exists(Store.DbFile + x) ? new FileInfo(Store.DbFile + x).Length : 0);
        long before = Size();
        s.ClearAll(false);
        long after = Size();
        Check(before > 2_000_000 && after < 200_000, $"清空 shrinks the database ({before / 1024} KB → {after / 1024} KB)");
        s.Upsert(ClipKind.Text, Store.TextHash("pinned one"), "pinned one", null, null, 0, 0, "test");
        var pin = s.Search("pinned one").Single();
        s.SetPinned(pin.Id, true);
        Check(s.PinnedCount() == 1 && s.PinnedItems().Single().Id == pin.Id, "pinned count and list (partial index)");
        s.ClearAll(false);
    }

    static void ImageHashTests(App app)
    {
        _mon ??= new ClipboardMonitor(app.Store, () => app.Settings);
        // 300 px wide, 9000 rows: three 4 MB strips; the hash must equal the old one-buffer hash
        int w = 300, h = 9000, stride = w * 4;
        var px = new byte[stride * h];
        for (int i = 0; i < px.Length; i++) px[i] = (byte)(i * 31 + i / 997);
        var img = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        img.Freeze();
        using var sha = SHA256.Create();
        var head = BitConverter.GetBytes(((long)w << 32) | (uint)h);
        sha.TransformBlock(head, 0, head.Length, null, 0);
        sha.TransformFinalBlock(px, 0, px.Length);
        var old = "I" + Convert.ToHexString(sha.Hash!).ToLowerInvariant();
        var (hash, rel, thumb) = _mon.SaveImage(img);
        Check(hash == old, "image hashes computed in strips match the stored ones (dedupe keeps working across versions)");

        // a 2560×1440 screenshot's 640×360 thumbnail is decoded at the shown size, not the stored one
        var shot = BitmapSource.Create(2560, 1440, 96, 96, PixelFormats.Bgra32, null, new byte[2560 * 1440 * 4], 2560 * 4);
        shot.Freeze();
        var (_, rel2, thumb2) = _mon.SaveImage(shot);
        var vm = new ItemVm(new ClipItem { Kind = ClipKind.Image, ImagePath = rel2, ThumbPath = thumb2, Width = 2560, Height = 1440, Time = DateTime.Now }, false);
        var t = vm.Thumb;
        Check(t != null && t.PixelHeight <= Math.Ceiling(vm.DisplayHeight * 2) && t.PixelHeight >= vm.DisplayHeight,
            $"thumbnails are decoded at the shown size ({t?.PixelWidth}x{t?.PixelHeight} for {vm.DisplayWidth}x{vm.DisplayHeight} DIP)");
        var small = new ItemVm(new ClipItem { Kind = ClipKind.Image, ImagePath = rel, ThumbPath = thumb, Width = w, Height = h, Time = DateTime.Now }, false);
        Check(small.Thumb is { } st && st.PixelHeight <= 360, $"tall thumbnails are never upscaled ({small.Thumb?.PixelWidth}x{small.Thumb?.PixelHeight})");
        foreach (var f in new[] { rel, thumb, rel2, thumb2 }.Where(x => x != null).Distinct())
            try { File.Delete(Path.Combine(Settings.DataDir, f!)); } catch { }
    }

    static void PanelReloadTests(App app)
    {
        var s = app.Store;
        s.ClearAll(false);
        long t0 = DateTimeOffset.Now.ToUnixTimeMilliseconds() - 60_000;
        var names = new[] { "reload-a", "reload-b", "reload-c", "reload-d" };
        for (int i = 0; i < names.Length; i++)
            s.Upsert(ClipKind.Text, Store.TextHash(names[i]), names[i], null, null, 0, 0, "test", atMs: t0 + i * 1000);
        var panel = new PanelWindow();
        InputMethod.SetIsInputMethodEnabled(panel.SearchBox, false);
        try
        {
            panel.ShowFor(IntPtr.Zero);
            Pump(400);
            if (!panel.IsVisible) { Skip("panel reload checks: the panel did not stay open"); return; }
            // newest first: d c b a → select b, then b is copied again (moves to the top)
            panel.ItemList.SelectedIndex = 2;
            var picked = ((ItemVm)panel.ItemList.SelectedItem).Item;
            s.Upsert(ClipKind.Text, Store.TextHash(picked.Text!), picked.Text, null, null, 0, 0, "test");
            Pump(400);
            var sel = panel.ItemList.SelectedItem as ItemVm;
            Check(sel?.Item.Id == picked.Id && panel.ItemList.SelectedIndex == 0,
                $"a reload keeps the selected item, not its old position ({picked.Text} → {sel?.Item.Text} at {panel.ItemList.SelectedIndex})");

            int count = panel.ItemList.Items.Count;
            panel.HandleKey(Key.F, ModifierKeys.Control);
            Pump(300);
            if (panel.SearchBox.IsKeyboardFocusWithin && panel.SearchBox.Text.Length == 0)
            {
                panel.HandleKey(Key.Delete, ModifierKeys.None);
                panel.HandleKey(Key.Delete, ModifierKeys.None);
                Pump(200);
                Check(panel.ItemList.Items.Count == count && s.Search("reload-").Count == names.Length,
                    "Delete in the (empty) search box never deletes history items");
            }
            else Skip("Delete in the search box: the search box did not get keyboard focus");
        }
        finally
        {
            panel.HidePanel();
            Pump(300);
            panel.Close();
            s.ClearAll(false);
        }
    }
}
