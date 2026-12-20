using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Wallpaper
{
    internal sealed partial class ClockApplication
    {
        private readonly CancellationTokenSource mcpStopping = new CancellationTokenSource();
        private Task mcpLifetime;
        private string optionsEditingId;

        internal void WaitForMcpExit()
        {
            mcpStopping.Cancel();
            if (mcpLifetime != null) mcpLifetime.GetAwaiter().GetResult();
            mcpStopping.Dispose();
        }

        private void StartMcp()
        {
            var context = new WidgetMcpContext(preferences, Dispatcher, () => preferences.Save(), ApplyMcpOptions,
                id => memoEditingId == id || optionsEditingId == id, WidgetNames,
                id => snapshots.GetValueOrDefault(id), ApplyMcpData);
            var desktop = new DesktopMcpContext(context, McpDisplays,
                () => editorWindow != null || memoEditingId != null || optionsEditingId != null ||
                    (settingsWindow != null && !settingsWindow.IsEnabled),
                RefreshMcpWidgets, () => { ReloadScenes(); SyncMonitors(); settingsWindow?.RefreshDisplays(); });
            mcpLifetime = Task.Run(async () =>
            {
                try
                {
                    var config = McpConfiguration.Load();
                    if (!config.Enabled) return;
                    await using (var server = new LocalMcpServer(new WidgetMcpRegistry(context, desktop), config))
                    {
                        await server.StartAsync(mcpStopping.Token).ConfigureAwait(false);
                        SceneLibrary.LogError("MCP 서버 시작 " + config.Endpoint);
                        await Task.Delay(Timeout.Infinite, mcpStopping.Token).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (mcpStopping.IsCancellationRequested) { }
                catch (Exception error) { SceneLibrary.LogError("MCP 서버 오류: " + error.Message); }
            });
        }

        private McpDisplay[] McpDisplays()
        {
            var screens = Monitors.All();
            var main = MainScreen(screens);
            return screens.Select(screen =>
            {
                monitors.TryGetValue(screen.DeviceName, out var monitor);
                return new McpDisplay
                {
                    Id = Monitors.Key(screen.DeviceName), Device = screen.DeviceName, Main = screen.DeviceName == main?.DeviceName,
                    X = screen.Bounds.X, Y = screen.Bounds.Y, Width = screen.Bounds.Width, Height = screen.Bounds.Height,
                    SceneReady = monitor?.Scene != null,
                    VisibleWidgets = monitor?.Items.Keys.ToArray() ?? System.Array.Empty<string>(),
                    FailedWidgets = monitor?.Failed.ToArray() ?? System.Array.Empty<string>()
                };
            }).ToArray();
        }

        private void RefreshMcpWidgets()
        {
            foreach (var monitor in monitors.Values) monitor.Failed.Clear();
            SyncWidgets();
            foreach (var monitor in monitors.Values)
            {
                foreach (var runtime in monitor.Items.Values) runtime.Spot = Spot(runtime.Settings, monitor);
                PlaceWidgets(monitor);
            }
            settingsWindow?.RefreshDisplays();
        }

        private void ApplyMcpOptions(WidgetSettings widget)
        {
            if (widget.Kind == "hardware")
            {
                StopFeed(widget.Id);
                foreach (var monitor in monitors.Values.Where(m => m.Items.ContainsKey(widget.Id))) DestroyWidget(monitor, widget.Id);
                SyncWidgets();
            }
            else ApplyOptions(widget);
        }

        // 실시간 데이터를 메모리에만 반영하고 해당 위젯만 다시 그린다(설정 저장·배경 재생성·타 위젯 재배치 없음).
        private int ApplyMcpData(WidgetSettings widget, Dictionary<string, string> values)
        {
            var runtimes = monitors.Values
                .Select(m => m.Items.TryGetValue(widget.Id, out var r) && r.Script != null ? r : null)
                .Where(r => r != null).ToArray();
            var fields = runtimes.Length > 0 ? runtimes[0].Script.DataFields : WidgetScript.Load(widget.Type).DataFields;
            var merged = liveData.Merge(widget.Id, fields, values);
            foreach (var runtime in runtimes)
            {
                runtime.Data.SetData(runtime.Script.DataFields, merged);
                runtime.Widget.Render();
            }
            return runtimes.Length;
        }
    }
}
