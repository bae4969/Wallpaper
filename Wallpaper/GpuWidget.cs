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
        private const double ContentWidth = 288;
        private const double HeaderHeight = 34;
        private const double LegendHeight = 20;
        private const double ChartHeight = 44;
        private const double SectionGap = 8;
        private const double SectionHeight = LegendHeight + 4 + ChartHeight;

        private static readonly Brush PrimaryBlue = Theme.Brush("#FF388CEB");
        private static readonly Brush[] GpuColors =
        {
            Theme.Brush("#FFDA5B24"),
            Theme.Brush("#FFF6AF8B"),
            Theme.Brush("#FFA6572B"),
            Theme.Brush("#FFFFE0D1"),
            Theme.Brush("#FFE59866"),
            Theme.Brush("#FFC97A4A")
        };
        private static readonly Brush ChartFill = Theme.Brush("#4A0A0E15");
        private static readonly Brush ChartBorder = Theme.Brush("#38FFFFFF");
        private static readonly Brush GridLineBrush = Theme.Brush("#1CFFFFFF");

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

            var layout = new Grid();
            layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
            layout.RowDefinitions.Add(new RowDefinition());

            var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var heading = Label(settings.Name, 19, Theme.White);
            heading.FontWeight = FontWeights.SemiBold;
            heading.TextTrimming = TextTrimming.CharacterEllipsis;
            heading.VerticalAlignment = VerticalAlignment.Bottom;
            header.Children.Add(heading);
            timestamp = Label("", 11.5, Theme.Muted);
            timestamp.HorizontalAlignment = HorizontalAlignment.Right;
            timestamp.VerticalAlignment = VerticalAlignment.Bottom;
            timestamp.Margin = new Thickness(8, 0, 0, 2);
            Grid.SetColumn(timestamp, 1);
            header.Children.Add(timestamp);
            layout.Children.Add(header);

            sections = new StackPanel();
            sections.Children.Add(Label("하드웨어 정보를 불러오는 중…", 13, Theme.Muted));
            Grid.SetRow(sections, 1);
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
                var errorLabel = Label(snapshot.Error, 12.5, Theme.Muted);
                errorLabel.TextWrapping = TextWrapping.Wrap;
                errorLabel.Margin = new Thickness(0, 6, 0, 0);
                sections.Children.Add(errorLabel);
                return ResizeTo(256 + HeaderHeight + 36);
            }

            bool showCpuGpu = settings.ShowCpu || (settings.ShowGpu && gpus.Length > 0);
            bool showRamVram = settings.ShowMemory || (settings.ShowVram && gpus.Length > 0);
            bool showNet = settings.ShowNetwork;
            int count = (showCpuGpu ? 1 : 0) + (showRamVram ? 1 : 0) + (showNet ? 1 : 0);

            int rendered = 0;
            if (showCpuGpu)
            {
                bool showGpuSeries = settings.ShowGpu && gpus.Length > 0;
                var gpuValues = showGpuSeries ? gpus.Select(g => g.Utilization).ToArray() : Array.Empty<double?>();
                var gpuIds = showGpuSeries ? gpus.Select(g => "GpuUtilization_" + g.Index).ToArray() : Array.Empty<string>();
                var legend = PercentLegend(settings.ShowCpu, "CPU", snapshot.System.Cpu, "HardwareCpu",
                    showGpuSeries, "GPU", gpuValues, gpuIds);
                var series = new List<(Brush brush, double thickness, Func<HardwareHistory.Sample, double?> selector)>();
                if (showGpuSeries)
                    for (int i = 0; i < gpus.Length; i++)
                    {
                        int gpuIndex = i;
                        series.Add((GpuColor(i), 1.6, s => gpuIndex < s.GpuUsage.Length ? s.GpuUsage[gpuIndex] : null));
                    }
                if (settings.ShowCpu)
                    series.Add((PrimaryBlue, 1.8, s => s.Cpu));
                sections.Children.Add(Section(legend, Chart(history, series, 100.0), ++rendered < count));
            }

            if (showRamVram)
            {
                bool showVramSeries = settings.ShowVram && gpus.Length > 0;
                var vramValues = showVramSeries ? gpus.Select(g => g.MemoryTotal > 0 && g.MemoryUsed.HasValue ? (double?)(g.MemoryUsed.Value / g.MemoryTotal.Value * 100.0) : null).ToArray() : Array.Empty<double?>();
                var vramIds = showVramSeries ? gpus.Select(g => "GpuMemory_" + g.Index).ToArray() : Array.Empty<string>();
                var legend = PercentLegend(settings.ShowMemory, "RAM", snapshot.System.MemoryPercent, "HardwareMemory",
                    showVramSeries, "VRAM", vramValues, vramIds);
                var series = new List<(Brush brush, double thickness, Func<HardwareHistory.Sample, double?> selector)>();
                if (showVramSeries)
                    for (int i = 0; i < gpus.Length; i++)
                    {
                        int gpuIndex = i;
                        series.Add((GpuColor(i), 1.6, s => gpuIndex < s.VramPercent.Length ? s.VramPercent[gpuIndex] : null));
                    }
                if (settings.ShowMemory)
                    series.Add((PrimaryBlue, 1.8, s => s.Ram));
                sections.Children.Add(Section(legend, Chart(history, series, 100.0), ++rendered < count));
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
                var series = new List<(Brush brush, double thickness, Func<HardwareHistory.Sample, double?> selector)>
                {
                    (GpuColors[0], 1.6, s => s.Upload),
                    (PrimaryBlue, 1.8, s => s.Download)
                };
                sections.Children.Add(Section(legend, Chart(history, series, scaleMax), ++rendered < count));
            }

            double height = 256 + HeaderHeight + (count > 0 ? count * SectionHeight + (count - 1) * SectionGap : 30);
            return ResizeTo(height);
        }

        private bool ResizeTo(double height)
        {
            bool resized = Math.Abs(Height - height) > 0.5;
            if (resized) { Height = height; Background = Theme.Fade(Width, Height); }
            return resized;
        }

        private static StackPanel Section(FrameworkElement legend, FrameworkElement chart, bool withGap)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 0, 0, withGap ? SectionGap : 0) };
            legend.Height = LegendHeight;
            legend.Margin = new Thickness(0, 0, 0, 4);
            panel.Children.Add(legend);
            panel.Children.Add(chart);
            return panel;
        }

        // 단일 GPU 는 가로 막대 2열(첨부 '내 PC' 레이아웃), 다중 GPU 는 세로 색 막대 + 숫자 나열(첨부 'Node2' 레이아웃).
        private static Grid PercentLegend(bool showPrimary, string primaryLabel, double? primaryValue, string primaryId,
            bool showGpu, string gpuLabel, double?[] gpuValues, string[] gpuIds)
        {
            var row = new Grid();
            bool multiGpu = showGpu && gpuValues.Length >= 2;
            if (!multiGpu)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(106) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                if (showPrimary)
                {
                    var left = SingleItem(PrimaryBlue, primaryLabel, FormatPercent(primaryValue), primaryId, 38);
                    row.Children.Add(left);
                }
                if (showGpu && gpuValues.Length == 1)
                {
                    var right = SingleItem(GpuColors[0], gpuLabel, FormatPercent(gpuValues[0]), gpuIds[0], 44);
                    Grid.SetColumn(right, showPrimary ? 1 : 0);
                    row.Children.Add(right);
                }
                return row;
            }

            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            if (showPrimary)
            {
                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                left.Children.Add(HorizontalPill(PrimaryBlue));
                var name = Label(primaryLabel, 13, Theme.Muted);
                name.MinWidth = 32;
                name.Margin = new Thickness(6, 0, 4, 0);
                left.Children.Add(name);
                var val = ValueLabel(FormatPercent(primaryValue), 13.5, primaryId);
                left.Children.Add(val);
                row.Children.Add(left);
            }

            var gpuStrip = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var gpuTitle = Label(gpuLabel, 13, Theme.Muted);
            gpuTitle.Margin = new Thickness(0, 0, 4, 0);
            gpuStrip.Children.Add(gpuTitle);
            for (int i = 0; i < gpuValues.Length; i++)
            {
                gpuStrip.Children.Add(VerticalBar(GpuColor(i), i == 0 ? 2 : 5));
                string text = gpuValues[i].HasValue ? gpuValues[i].Value.ToString("0", CultureInfo.InvariantCulture) : "—";
                var num = ValueLabel(text, 13, gpuIds[i]);
                num.MinWidth = 22;
                num.TextAlignment = TextAlignment.Right;
                num.HorizontalAlignment = HorizontalAlignment.Right;
                gpuStrip.Children.Add(num);
            }
            var unit = Label("%", 13, Theme.White);
            unit.FontWeight = FontWeights.SemiBold;
            unit.Margin = new Thickness(1, 0, 0, 0);
            gpuStrip.Children.Add(unit);

            var fit = new Viewbox
            {
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = gpuStrip
            };
            Grid.SetColumn(fit, showPrimary ? 1 : 0);
            row.Children.Add(fit);
            return row;
        }

        private static Grid NetworkLegend(double? downloadBytes, double? uploadBytes)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(144) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(SingleItem(PrimaryBlue, "↓", FormatRate(downloadBytes), "NetworkDownload", 16));
            var up = SingleItem(GpuColors[0], "↑", FormatRate(uploadBytes), "NetworkUpload", 16);
            Grid.SetColumn(up, 1);
            row.Children.Add(up);
            return row;
        }

        private static StackPanel SingleItem(Brush pillBrush, string labelText, string valueText, string id, double labelWidth)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            panel.Children.Add(HorizontalPill(pillBrush));
            var name = Label(labelText, 13, Theme.Muted);
            name.Margin = new Thickness(6, 0, 4, 0);
            if (labelWidth > 0) name.MinWidth = labelWidth;
            panel.Children.Add(name);
            panel.Children.Add(ValueLabel(valueText, 14, id));
            return panel;
        }

        private static Border HorizontalPill(Brush brush)
        {
            return new Border
            {
                Width = 11, Height = 3, CornerRadius = new CornerRadius(1.5),
                Background = brush, VerticalAlignment = VerticalAlignment.Center
            };
        }

        private static Border VerticalBar(Brush brush, double leftMargin)
        {
            return new Border
            {
                Width = 3, Height = 12, CornerRadius = new CornerRadius(1),
                Background = brush, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(leftMargin, 0, 3, 0)
            };
        }

        private static Border Chart(HardwareHistory history,
            List<(Brush brush, double thickness, Func<HardwareHistory.Sample, double?> selector)> series, double maxValue)
        {
            double innerWidth = ContentWidth - 2;
            double innerHeight = ChartHeight - 2;
            var canvas = new Canvas { Width = innerWidth, Height = innerHeight, ClipToBounds = true };

            // 미세 가로 기준선 3개(상단·중앙·하단)
            foreach (double ratio in new[] { 0.12, 0.5, 0.88 })
            {
                double y = Math.Round(innerHeight * ratio) + 0.5;
                canvas.Children.Add(new Line
                {
                    X1 = 0, X2 = innerWidth, Y1 = y, Y2 = y,
                    Stroke = GridLineBrush, StrokeThickness = 1, SnapsToDevicePixels = true
                });
            }

            int count = history.Samples.Count;
            if (count > 0 && maxValue > 0)
            {
                double step = innerWidth / Math.Max(1, history.Capacity - 1);
                double padTop = 3.0, padBottom = 3.0;
                double usableHeight = Math.Max(1, innerHeight - padTop - padBottom);
                foreach (var lineSpec in series)
                {
                    PointCollection segment = null;
                    for (int i = 0; i < count; i++)
                    {
                        double? raw = lineSpec.selector(history.Samples[i]);
                        if (!raw.HasValue)
                        {
                            FlushSegment(canvas, segment, lineSpec.brush, lineSpec.thickness);
                            segment = null;
                            continue;
                        }
                        double ratio = Math.Max(0, Math.Min(1, raw.Value / maxValue));
                        double x = innerWidth - (count - 1 - i) * step;
                        double y = padTop + (1.0 - ratio) * usableHeight;
                        if (segment == null) segment = new PointCollection();
                        segment.Add(new Point(x, y));
                    }
                    FlushSegment(canvas, segment, lineSpec.brush, lineSpec.thickness);
                }
            }

            return new Border
            {
                Height = ChartHeight,
                CornerRadius = new CornerRadius(5),
                Background = ChartFill,
                BorderBrush = ChartBorder,
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Child = canvas
            };
        }

        private static void FlushSegment(Canvas canvas, PointCollection points, Brush brush, double thickness)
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
                StrokeThickness = thickness,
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
            if (!bytes.HasValue) return "—";
            double bits = bytes.Value * 8.0;
            if (bits >= 1000000000.0) return (bits / 1000000000.0).ToString("0.0", CultureInfo.InvariantCulture) + " Gbps";
            if (bits >= 1000000.0) return (bits / 1000000.0).ToString(bits >= 100000000.0 ? "0" : "0.0", CultureInfo.InvariantCulture) + " Mbps";
            if (bits >= 1000.0) return (bits / 1000.0).ToString("0", CultureInfo.InvariantCulture) + " kbps";
            return bits.ToString("0", CultureInfo.InvariantCulture) + " bps";
        }

        private static string FormatPercent(double? value)
        {
            return value.HasValue ? value.Value.ToString("0", CultureInfo.InvariantCulture) + "%" : "—";
        }

        private static TextBlock ValueLabel(string text, double size, string id)
        {
            var label = Label(text, size, Theme.White);
            label.FontWeight = FontWeights.SemiBold;
            if (!String.IsNullOrEmpty(id))
            {
                AutomationProperties.SetAutomationId(label, id);
                AutomationProperties.SetName(label, text);
            }
            return label;
        }

        private static TextBlock Label(string text, double size, Brush brush)
        {
            var label = Theme.Text(text, size, brush);
            label.HorizontalAlignment = HorizontalAlignment.Left;
            return label;
        }
    }
}
