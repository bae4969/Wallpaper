using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml.Linq;

namespace Wallpaper
{
    // 장면의 첫 모습(위젯 제외)을 Windows 배경화면으로 지정한다. 로그온 직후 앱이 뜨기 전이나 앱이 꺼져 있을 때도 같은 그림이 보인다.
    // 원래 Windows 배경은 original.xml 에 적어 두었다가 기능을 끄면 되돌린다.
    internal static class StartupBackdrop
    {
        internal sealed class Item
        {
            public Rectangle Bounds;
            public SceneDefinition Scene;
            public bool Sub;
            public SceneView View;
        }

        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wallpaper", "StartupBackdrop");
        private static string OriginalPath { get { return Path.Combine(Folder, "original.xml"); } }

        // 앱이 그리는 첫 프레임과 비슷한 시점(초)
        private const float StillTime = 0.5f;
        private const int Fill = 4;   // DESKTOP_WALLPAPER_POSITION: DWPOS_FILL
        private static readonly object gate = new object();
        private static int version;

        // 화면 구성이 잠깐 바뀌는 동안(로그온·해상도 전환)에는 그리지 않도록 잠시 기다렸다가 마지막 요청만 처리한다.
        public static void Update(IList<Item> items, double quality)
        {
            Start(3000, () => Apply(items, quality));
        }

        public static void Restore()
        {
            if (File.Exists(OriginalPath)) Start(0, RestoreOriginal);
            else Interlocked.Increment(ref version);
        }

        private static void Start(int delay, Action action)
        {
            int current = Interlocked.Increment(ref version);
            var thread = new Thread(() =>
            {
                Thread.Sleep(delay);
                lock (gate)
                {
                    if (current != Volatile.Read(ref version)) return;
                    try { action(); }
                    catch (Exception error) { SceneLibrary.LogError("Windows 배경 변경 실패: " + error.Message); }
                }
            }) { IsBackground = true, Name = "StartupBackdrop" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal static void Apply(IList<Item> items, double quality)
        {
            Directory.CreateDirectory(Folder);
            var desktop = WallpaperBackdrop.OpenDesktop();
            try
            {
                var monitors = Connected(desktop);
                SaveOriginal(desktop, monitors);
                var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool changed = false;
                foreach (var item in items)
                {
                    var monitor = monitors.FirstOrDefault(m => m.Bounds == item.Bounds);
                    if (monitor == null) continue;
                    var path = Path.Combine(Folder, Name(item, quality) + ".png");
                    used.Add(path);
                    if (File.Exists(path) && String.Equals(monitor.Current, path, StringComparison.OrdinalIgnoreCase)) continue;
                    WallpaperScene.RenderToFile(item.Scene, item.Bounds.Width, item.Bounds.Height, StillTime, path, quality, item.Sub, item.View);
                    desktop.SetWallpaper(monitor.Id, path);
                    changed = true;
                }
                if (!changed) return;
                desktop.SetPosition(Fill);
                DeleteImages(used);
                SceneLibrary.LogError("Windows 배경을 장면 정지 화면으로 지정: " + used.Count + "개 화면");
            }
            finally { Marshal.FinalReleaseComObject(desktop); }
        }

        internal static void RestoreOriginal()
        {
            var original = XElement.Load(OriginalPath);
            var desktop = WallpaperBackdrop.OpenDesktop();
            try
            {
                // 그 사이 사용자가 Windows 설정에서 직접 바꾼 화면은 건드리지 않는다.
                // 지정 직후에 되돌리면 Explorer 가 앞선 지정을 뒤늦게 적용하기도 하므로, 두 번 연속 깨끗할 때까지 확인하며 되돌린다.
                Func<string, string> saved = id => original.Elements("monitor").Where(e => (string)e.Attribute("id") == id)
                    .Select(e => (string)e.Attribute("path")).FirstOrDefault() ?? "";
                int clean = 0;
                for (int attempt = 0; attempt < 12 && clean < 2; attempt++)
                {
                    var monitors = Connected(desktop);
                    var ours = monitors.Where(m => IsOurs(m.Current)).ToList();
                    clean = ours.Count == 0 ? clean + 1 : 0;
                    if (ours.Count > 0)
                    {
                        // 단색 배경(빈 경로): 그림을 없애면 원래 배경색이 보인다.
                        if (ours.Count == monitors.Count && ours.All(m => saved(m.Id).Length == 0)) SystemParametersInfo(0x0014, 0, "", 1 | 2);
                        foreach (var monitor in ours) desktop.SetWallpaper(monitor.Id, saved(monitor.Id));
                        desktop.SetPosition((int?)original.Attribute("position") ?? Fill);
                    }
                    if (clean < 2) Thread.Sleep(400);
                }
                if (clean < 2) throw new InvalidOperationException("원래 배경으로 되돌리지 못했습니다. 다음 실행 때 다시 시도합니다.");
            }
            finally { Marshal.FinalReleaseComObject(desktop); }
            File.Delete(OriginalPath);
            DeleteImages(new HashSet<string>());
            SceneLibrary.LogError("Windows 배경을 원래대로 되돌림");
        }

        // 배경이 바뀌는 순간에는 Explorer 나 이 앱(WallpaperBackdrop)이 그림을 읽고 있을 수 있어 잠시 다시 시도한다. 남은 파일은 다음 지정 때 지운다.
        private static void DeleteImages(HashSet<string> keep)
        {
            foreach (var file in Directory.GetFiles(Folder, "*.png").Where(f => !keep.Contains(f)))
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try { File.Delete(file); break; }
                    catch (IOException) { Thread.Sleep(200); }
                    catch (UnauthorizedAccessException) { Thread.Sleep(200); }
                }
        }

        // 앱이 지정하지 않은 배경만 원래 배경으로 기록한다.
        private static void SaveOriginal(WallpaperBackdrop.IDesktopWallpaper desktop, List<Target> monitors)
        {
            var foreign = monitors.Where(m => !IsOurs(m.Current)).ToList();
            if (foreign.Count == 0) return;
            var original = File.Exists(OriginalPath) ? XElement.Load(OriginalPath) : new XElement("original");
            if (original.Attribute("position") == null || foreign.Count == monitors.Count)
            {
                int position;
                desktop.GetPosition(out position);
                original.SetAttributeValue("position", position);
            }
            foreach (var monitor in foreign)
            {
                original.Elements("monitor").Where(e => (string)e.Attribute("id") == monitor.Id).Remove();
                original.Add(new XElement("monitor", new XAttribute("id", monitor.Id), new XAttribute("path", monitor.Current)));
            }
            original.Save(OriginalPath);
        }

        private sealed class Target
        {
            public string Id, Current;
            public Rectangle Bounds;
        }

        private static List<Target> Connected(WallpaperBackdrop.IDesktopWallpaper desktop)
        {
            var targets = new List<Target>();
            uint count;
            desktop.GetMonitorDevicePathCount(out count);
            for (uint i = 0; i < count; i++)
            {
                string id, current;
                WallpaperBackdrop.Rect rect;
                desktop.GetMonitorDevicePathAt(i, out id);
                if (desktop.GetMonitorRECT(id, out rect) != 0) continue;   // 분리된 모니터
                desktop.GetWallpaper(id, out current);
                targets.Add(new Target { Id = id, Current = current ?? "", Bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) });
            }
            return targets;
        }

        private static bool IsOurs(string path)
        {
            return path.StartsWith(Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        // 그림이 달라질 조건(장면·레이어 파일, 크기·배치, 품질)이 같으면 같은 이름이라 다시 그리지 않는다.
        private static string Name(Item item, double quality)
        {
            var view = item.View;
            var files = new[] { SceneLibrary.ScenePath(item.Scene.Id) }.Concat(Directory.GetFiles(SceneLibrary.LayersFolder).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
            var key = FormattableString.Invariant($"{item.Scene.Id}|{item.Sub}|{item.Bounds}|{quality}|{view.OriginX},{view.OriginY},{view.CanvasWidth},{view.CanvasHeight},{view.Mirror},{view.SpanLeft},{view.SpanWidth}|")
                + String.Join("|", files.Select(f => Path.GetFileName(f) + File.GetLastWriteTimeUtc(f).Ticks));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).Substring(0, 16).ToLowerInvariant();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SystemParametersInfo(uint action, uint parameter, string value, uint flags);
    }
}
