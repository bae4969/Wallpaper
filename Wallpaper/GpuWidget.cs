using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Wallpaper
{
    internal sealed class GpuSample
    {
        public int Index;
        public string Name;
        public double? Utilization, MemoryUsed, MemoryTotal, Temperature, Power;
    }

    internal sealed class GpuSnapshot
    {
        public GpuSample[] Devices = new GpuSample[0];
        public string Error;
    }

    internal static class GpuMonitor
    {
        public static GpuSnapshot Read()
        {
            string executable = new[]
            {
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe"),
                System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe")
            }.FirstOrDefault(File.Exists);
            if (executable == null) return Failed("NVIDIA 드라이버와 nvidia-smi를 찾을 수 없습니다.");
            try
            {
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo(executable,
                        "--query-gpu=index,name,utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw --format=csv,noheader,nounits")
                    {
                        UseShellExecute = false, CreateNoWindow = true,
                        RedirectStandardOutput = true, RedirectStandardError = true
                    };
                    process.Start();
                    var output = process.StandardOutput.ReadToEndAsync();
                    var error = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(2500))
                    {
                        process.Kill();
                        process.WaitForExit();
                        output.GetAwaiter().GetResult(); error.GetAwaiter().GetResult();
                        return Failed("GPU 정보 응답이 지연되고 있습니다.");
                    }
                    string text = output.GetAwaiter().GetResult();
                    error.GetAwaiter().GetResult();
                    if (process.ExitCode != 0) return Failed("GPU 정보를 읽을 수 없습니다. NVIDIA 드라이버를 확인하세요.");
                    return Parse(text);
                }
            }
            catch (Win32Exception) { return Failed("GPU 정보 프로그램을 실행할 수 없습니다."); }
            catch (IOException) { return Failed("GPU 정보를 읽을 수 없습니다."); }
            catch (InvalidOperationException) { return Failed("GPU 정보 응답이 중단되었습니다."); }
        }

        public static GpuSnapshot Parse(string text)
        {
            var devices = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(',').Select(field => field.Trim()).ToArray())
                .Where(fields => fields.Length >= 7)
                .Select(fields =>
                {
                    int index;
                    if (!Int32.TryParse(fields[0], out index)) return null;
                    int metrics = fields.Length - 5;
                    return new GpuSample
                    {
                        Index = index, Name = String.Join(", ", fields.Skip(1).Take(fields.Length - 6).ToArray()).Trim('"'),
                        Utilization = Number(fields[metrics]), MemoryUsed = Number(fields[metrics + 1]),
                        MemoryTotal = Number(fields[metrics + 2]), Temperature = Number(fields[metrics + 3]),
                        Power = Number(fields[metrics + 4])
                    };
                }).Where(device => device != null).ToArray();
            return devices.Length == 0 ? Failed("NVIDIA GPU 정보가 없습니다.") : new GpuSnapshot { Devices = devices };
        }

        private static double? Number(string text)
        {
            double value;
            return Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                !Double.IsNaN(value) && !Double.IsInfinity(value) && value >= 0 ? (double?)value : null;
        }

        public static GpuSnapshot Failed(string message) { return new GpuSnapshot { Error = message }; }
    }

    // 하드웨어 위젯 시계열 버퍼(최근 약 5분, 60~150샘플). 같은 위젯을 놓은 모든 모니터가 함께 쓴다.
    internal sealed class HardwareHistory
    {
        public sealed class Sample
        {
            public double? Cpu, Ram, Download, Upload;
            public double?[] GpuUsage = Array.Empty<double?>();
            public double?[] VramPercent = Array.Empty<double?>();
        }

        public readonly int Capacity;
        public readonly List<Sample> Samples = new List<Sample>();

        public HardwareHistory(int intervalSeconds)
        {
            Capacity = Math.Max(60, Math.Min(150, 300 / Math.Max(1, intervalSeconds)));
        }

        public void Add(HardwareSnapshot snapshot)
        {
            if (snapshot == null || snapshot.Error != null) return;
            var gpus = snapshot.Gpu != null && snapshot.Gpu.Error == null ? snapshot.Gpu.Devices : Array.Empty<GpuSample>();
            var entry = new Sample
            {
                Cpu = snapshot.System.Cpu,
                Ram = snapshot.System.MemoryPercent,
                Download = snapshot.System.DownloadBytes,
                Upload = snapshot.System.UploadBytes,
                GpuUsage = gpus.Select(g => g.Utilization).ToArray(),
                VramPercent = gpus.Select(g => g.MemoryTotal > 0 && g.MemoryUsed.HasValue ? (double?)(g.MemoryUsed.Value / g.MemoryTotal.Value * 100.0) : null).ToArray()
            };
            Samples.Add(entry);
            while (Samples.Count > Capacity) Samples.RemoveAt(0);
        }
    }

    internal sealed class HardwareView : Border
    {
        private const double ContentWidth = 280;
        private const double HeaderHeight = 24;
        private const double LegendHeight = 20;
        private const double ChartHeight = 44;
        private const double SectionHeight = 8 + LegendHeight + 3 + ChartHeight;

        private static readonly FontFamily UiFont = new FontFamily("Segoe UI Variable Text, Malgun Gothic");
        private static readonly Brush PrimaryBlue = Theme.Brush("#FF3987E5");
        private static readonly Brush[] GpuColors =
        {
            Theme.Brush("#FFD95926"),
            Theme.Brush("#FFF7AE8C"),
            Theme.Brush("#FFA9532D"),
            Theme.Brush("#FFFFE0D1"),
            Theme.Brush("#FFE59866"),
            Theme.Brush("#FFC97A4A")
        };
        private static readonly Brush ChartFill = Theme.Brush("#B3181E26");
        private static readonly Brush ChartBorder = Theme.Brush("#33FFFFFF");
        private static readonly Brush GridLineBrush = Theme.Brush("#26FFFFFF");

        private readonly TextBlock timestamp;
        private readonly StackPanel sections;
        private readonly HardwareWidgetSettings settings;
        private readonly HardwareHistory ownHistory;
        private GpuSample[] knownGpus = new GpuSample[0];

        public HardwareView(HardwareWidgetSettings options = null)
        {
            settings = options ?? new HardwareWidgetSettings { Name = "하드웨어 상태" };
            ownHistory = new HardwareHistory(settings.IntervalSeconds);
            Width = ContentWidth + 256;
            Height = 256 + HeaderHeight + 30;
            Padding = new Thickness(128);
            Background = Theme.Fade(Width, Height);

            var layout = new StackPanel { VerticalAlignment = VerticalAlignment.Center };

            var header = new Grid { Height = HeaderHeight };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var heading = Text(settings.Name, 17, FontWeights.SemiBold);
            heading.TextTrimming = TextTrimming.CharacterEllipsis;
            heading.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(heading);
            timestamp = Text("", 12, FontWeights.Normal, 0.7);
            timestamp.HorizontalAlignment = HorizontalAlignment.Right;
            timestamp.VerticalAlignment = VerticalAlignment.Center;
            timestamp.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(timestamp, 1);
            header.Children.Add(timestamp);
            layout.Children.Add(header);

            sections = new StackPanel();
            var loading = Text("하드웨어 정보를 불러오는 중…", 13, FontWeights.Normal, 0.7);
            loading.Margin = new Thickness(0, 8, 0, 0);
            sections.Children.Add(loading);
            layout.Children.Add(sections);
            Child = layout;
        }

        public bool Update(HardwareSnapshot snapshot, HardwareHistory sharedHistory = null)
        {
            var history = sharedHistory;
            if (history == null) { ownHistory.Add(snapshot); history = ownHistory; }

            if (snapshot.Gpu != null && snapshot.Gpu.Devices.Length > 0) knownGpus = snapshot.Gpu.Devices;
            var gpus = snapshot.Gpu != null && snapshot.Gpu.Error == null ? snapshot.Gpu.Devices : knownGpus.Select(gpu =>
                new GpuSample { Index = gpu.Index, Name = gpu.Name }).ToArray();
            timestamp.Text = snapshot.CapturedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

            sections.Children.Clear();
            if (snapshot.Error != null)
            {
                var errorLabel = Text(snapshot.Error, 12.5, FontWeights.Normal, 0.7);
                errorLabel.TextWrapping = TextWrapping.Wrap;
                errorLabel.Margin = new Thickness(0, 8, 0, 0);
                sections.Children.Add(errorLabel);
                return ResizeTo(256 + HeaderHeight + 34);
            }

            bool showCpuGpu = settings.ShowCpu || (settings.ShowGpu && gpus.Length > 0);
            bool showRamVram = settings.ShowMemory || (settings.ShowVram && gpus.Length > 0);
            bool showNet = settings.ShowNetwork;
            int count = (showCpuGpu ? 1 : 0) + (showRamVram ? 1 : 0) + (showNet ? 1 : 0);

            if (showCpuGpu)
            {
                bool showGpuSeries = settings.ShowGpu && gpus.Length > 0;
                var gpuValues = showGpuSeries ? gpus.Select(g => g.Utilization).ToArray() : Array.Empty<double?>();
                var gpuIds = showGpuSeries ? gpus.Select(g => "GpuUtilization_" + g.Index).ToArray() : Array.Empty<string>();
                var legend = PercentLegend(settings.ShowCpu, "CPU", snapshot.System.Cpu, "HardwareCpu",
                    showGpuSeries, "GPU", gpuValues, gpuIds);
                var series = new List<(Brush brush, Func<HardwareHistory.Sample, double?> selector)>();
                if (showGpuSeries)
                    for (int i = gpus.Length - 1; i >= 0; i--)
                    {
                        int gpuIndex = i;
                        series.Add((GpuColor(i), s => gpuIndex < s.GpuUsage.Length ? s.GpuUsage[gpuIndex] : null));
                    }
                if (settings.ShowCpu)
                    series.Add((PrimaryBlue, s => s.Cpu));
                sections.Children.Add(Section(legend, Chart(history, series, 100.0)));
            }

            if (showRamVram)
            {
                bool showVramSeries = settings.ShowVram && gpus.Length > 0;
                var vramValues = showVramSeries ? gpus.Select(g => g.MemoryTotal > 0 && g.MemoryUsed.HasValue ? (double?)(g.MemoryUsed.Value / g.MemoryTotal.Value * 100.0) : null).ToArray() : Array.Empty<double?>();
                var vramIds = showVramSeries ? gpus.Select(g => "GpuMemory_" + g.Index).ToArray() : Array.Empty<string>();
                var legend = PercentLegend(settings.ShowMemory, "RAM", snapshot.System.MemoryPercent, "HardwareMemory",
                    showVramSeries, "VRAM", vramValues, vramIds);
                var series = new List<(Brush brush, Func<HardwareHistory.Sample, double?> selector)>();
                if (showVramSeries)
                    for (int i = gpus.Length - 1; i >= 0; i--)
                    {
                        int gpuIndex = i;
                        series.Add((GpuColor(i), s => gpuIndex < s.VramPercent.Length ? s.VramPercent[gpuIndex] : null));
                    }
                if (settings.ShowMemory)
                    series.Add((PrimaryBlue, s => s.Ram));
                sections.Children.Add(Section(legend, Chart(history, series, 100.0)));
            }

            if (showNet)
            {
                var legend = NetworkLegend(snapshot.System.DownloadBytes, snapshot.System.UploadBytes);
                double maxRate = 0;
                foreach (var sample in history.Samples)
                {
                    if (sample.Download.HasValue && sample.Download.Value > maxRate) maxRate = sample.Download.Value;
                    if (sample.Upload.HasValue && sample.Upload.Value > maxRate) maxRate = sample.Upload.Value;
                }
                double scaleMax = Math.Max(maxRate * 1.1, 1250.0);   // 최소 10 kbps 눈금
                var series = new List<(Brush brush, Func<HardwareHistory.Sample, double?> selector)>
                {
                    (GpuColors[0], s => s.Upload),
                    (PrimaryBlue, s => s.Download)
                };
                sections.Children.Add(Section(legend, Chart(history, series, scaleMax)));
            }

            double height = 256 + HeaderHeight + (count > 0 ? count * SectionHeight : 30);
            return ResizeTo(height);
        }

        private bool ResizeTo(double height)
        {
            bool resized = Math.Abs(Height - height) > 0.5;
            if (resized) { Height = height; Background = Theme.Fade(Width, Height); }
            return resized;
        }

        private static StackPanel Section(FrameworkElement legend, FrameworkElement chart)
        {
            var panel = new StackPanel();
            legend.Height = LegendHeight;
            legend.Margin = new Thickness(0, 8, 0, 3);
            panel.Children.Add(legend);
            panel.Children.Add(chart);
            return panel;
        }

        // 1열 97px(CPU/RAM) · 2열 왼쪽 고정(GPU/VRAM, 라벨 44px): GPU 개수나 자릿수가 달라도 위치가 흔들리지 않는다.
        private static Grid PercentLegend(bool showPrimary, string primaryLabel, double? primaryValue, string primaryId,
            bool showGpu, string gpuLabel, double?[] gpuValues, string[] gpuIds)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(97) });
            row.ColumnDefinitions.Add(new ColumnDefinition());

            if (showPrimary)
            {
                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(HorizontalPill(PrimaryBlue));
                var name = Text(primaryLabel, 14, FontWeights.Normal, 0.7);
                name.Width = 30;
                left.Children.Add(name);
                var val = ValueText(FormatPercent(primaryValue), 14, 37, primaryId);
                left.Children.Add(val);
                row.Children.Add(left);
            }

            if (showGpu && gpuValues.Length == 1)
            {
                var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                right.Children.Add(HorizontalPill(GpuColors[0]));
                var name = Text(gpuLabel, 14, FontWeights.Normal, 0.7);
                name.Width = 44;
                right.Children.Add(name);
                var val = ValueText(FormatPercent(gpuValues[0]), 14, 38, gpuIds[0]);
                right.Children.Add(val);
                Grid.SetColumn(right, showPrimary ? 1 : 0);
                row.Children.Add(right);
            }
            else if (showGpu && gpuValues.Length >= 2)
            {
                var gpuStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var gpuTitle = Text(gpuLabel, 14, FontWeights.Normal, 0.7);
                gpuTitle.Width = 44;
                gpuStrip.Children.Add(gpuTitle);
                for (int i = 0; i < gpuValues.Length; i++)
                {
                    var slot = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    slot.Children.Add(new Rectangle
                    {
                        Width = 3, Height = 11, Fill = GpuColor(i),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 1, 1, 0)
                    });
                    string text = gpuValues[i].HasValue ? gpuValues[i].Value.ToString("0", CultureInfo.InvariantCulture) : "—";
                    var num = ValueText(text, 13, 23, gpuIds[i]);
                    num.Margin = new Thickness(0, 0, 5, 0);
                    slot.Children.Add(num);
                    gpuStrip.Children.Add(slot);
                }
                var unit = Text("%", 14, FontWeights.Normal);
                unit.Margin = new Thickness(-3, 0, 0, 0);
                gpuStrip.Children.Add(unit);

                var fit = new Viewbox
                {
                    Stretch = Stretch.Uniform,
                    StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = gpuStrip
                };
                Grid.SetColumn(fit, showPrimary ? 1 : 0);
                row.Children.Add(fit);
            }
            return row;
        }

        // 네트워크: 2등분 열마다 숫자(33px 우측 정렬)와 단위(40px 고정 폭)를 분리해 갱신 시 단위가 좌우로 흔들리지 않는다.
        private static Grid NetworkLegend(double? downloadBytes, double? uploadBytes)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(NetworkItem(PrimaryBlue, "↓", downloadBytes, "NetworkDownload"));
            var up = NetworkItem(GpuColors[0], "↑", uploadBytes, "NetworkUpload");
            Grid.SetColumn(up, 1);
            row.Children.Add(up);
            return row;
        }

        private static StackPanel NetworkItem(Brush pillBrush, string arrow, double? bytes, string id)
        {
            var (number, unit) = FormatRateParts(bytes);
            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(HorizontalPill(pillBrush));
            var symbol = Text(arrow, 14, FontWeights.Normal, 0.7);
            symbol.Margin = new Thickness(0, 0, 7, 0);
            panel.Children.Add(symbol);
            var numBlock = ValueText(number, 14, 33, id, unit.Length > 0 ? number + " " + unit : number);
            panel.Children.Add(numBlock);
            var unitBlock = Text(unit, 14, FontWeights.SemiBold);
            unitBlock.Width = 40;
            unitBlock.Margin = new Thickness(5, 0, 0, 0);
            panel.Children.Add(unitBlock);
            return panel;
        }

        private static Rectangle HorizontalPill(Brush brush)
        {
            return new Rectangle
            {
                Width = 12, Height = 3, RadiusX = 1.5, RadiusY = 1.5,
                Fill = brush, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            };
        }

        private static Canvas Chart(HardwareHistory history,
            List<(Brush brush, Func<HardwareHistory.Sample, double?> selector)> series, double maxValue)
        {
            var canvas = new Canvas { Width = ContentWidth, Height = ChartHeight, ClipToBounds = true };
            canvas.Children.Add(new Rectangle
            {
                Width = ContentWidth, Height = ChartHeight, RadiusX = 5, RadiusY = 5,
                Fill = ChartFill, Stroke = ChartBorder, StrokeThickness = 1
            });
            // 상단(100%, Y=4)·중앙(50%, Y=22) 기준선
            foreach (double y in new[] { 4.0, 22.0 })
            {
                canvas.Children.Add(new Line
                {
                    X1 = 1, X2 = ContentWidth - 1, Y1 = y, Y2 = y,
                    Stroke = GridLineBrush, StrokeThickness = 1, SnapsToDevicePixels = true
                });
            }

            int count = history.Samples.Count;
            if (count > 0 && maxValue > 0)
            {
                double step = ContentWidth / Math.Max(1, history.Capacity - 1);
                foreach (var lineSpec in series)
                {
                    PointCollection segment = null;
                    for (int i = 0; i < count; i++)
                    {
                        double? raw = lineSpec.selector(history.Samples[i]);
                        if (!raw.HasValue)
                        {
                            FlushSegment(canvas, segment, lineSpec.brush);
                            segment = null;
                            continue;
                        }
                        double ratio = Math.Max(0, Math.Min(1, raw.Value / maxValue));
                        double x = ContentWidth - (count - 1 - i) * step;
                        double y = 4.0 + (1.0 - ratio) * 36.0;
                        if (segment == null) segment = new PointCollection();
                        segment.Add(new Point(x, y));
                    }
                    FlushSegment(canvas, segment, lineSpec.brush);
                }
            }
            return canvas;
        }

        private static void FlushSegment(Canvas canvas, PointCollection points, Brush brush)
        {
            if (points == null || points.Count == 0) return;
            if (points.Count == 1)
            {
                var p = points[0];
                points.Insert(0, new Point(Math.Max(0, p.X - 2), p.Y));
            }
            points.Freeze();
            canvas.Children.Add(new Polyline
            {
                Points = points,
                Stroke = brush,
                StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
        }

        private static Brush GpuColor(int index)
        {
            return GpuColors[index % GpuColors.Length];
        }

        public static string FormatRate(double? bytes)
        {
            var (number, unit) = FormatRateParts(bytes);
            return unit.Length > 0 ? number + " " + unit : number;
        }

        private static (string number, string unit) FormatRateParts(double? bytes)
        {
            if (!bytes.HasValue) return ("—", "");
            double bits = bytes.Value * 8.0;
            if (bits >= 1000000000.0) return ((bits / 1000000000.0).ToString("0.0", CultureInfo.InvariantCulture), "Gbps");
            if (bits >= 1000000.0) return ((bits / 1000000.0).ToString(bits >= 100000000.0 ? "0" : "0.0", CultureInfo.InvariantCulture), "Mbps");
            if (bits >= 1000.0) return ((bits / 1000.0).ToString("0", CultureInfo.InvariantCulture), "kbps");
            return (bits.ToString("0", CultureInfo.InvariantCulture), "bps");
        }

        private static string FormatPercent(double? value)
        {
            return value.HasValue ? value.Value.ToString("0", CultureInfo.InvariantCulture) + "%" : "—";
        }

        private static TextBlock ValueText(string text, double size, double width, string id, string automationName = null)
        {
            var label = Text(text, size, FontWeights.SemiBold);
            label.Width = width;
            label.TextAlignment = TextAlignment.Right;
            label.HorizontalAlignment = HorizontalAlignment.Right;
            if (!String.IsNullOrEmpty(id))
            {
                AutomationProperties.SetAutomationId(label, id);
                AutomationProperties.SetName(label, automationName ?? text);
            }
            return label;
        }

        private static TextBlock Text(string text, double size, FontWeight weight, double opacity = 1.0)
        {
            var label = new TextBlock
            {
                Text = text,
                FontFamily = UiFont,
                FontSize = size,
                FontWeight = weight,
                Foreground = Theme.White,
                Opacity = opacity,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
            return label;
        }
    }
}
