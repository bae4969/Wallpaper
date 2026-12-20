using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Wallpaper
{
    // design.onulkit.com (components/drag-reorder.md · 40.ai_agent WPF 선례) 규격의 세로 목록 드래그·키보드 재정렬.
    // 손잡이: 점 2열×3행(10×16, r=1.2), 시각 16×20, 터치 감지 시 히트 44×44, 행 왼쪽 끝 배치.
    // 표시(Move)와 적용(Drop)은 반드시 ComputeRowDrop 단일 공식을 공유한다.
    internal sealed class GripDrag
    {
        public readonly struct RowRect
        {
            public readonly double Left, Top, Width, Bottom;
            public RowRect(double left, double top, double width, double bottom)
            {
                Left = left; Top = top; Width = width; Bottom = bottom;
            }
        }

        public readonly struct DropResult
        {
            public readonly bool Ok;
            public readonly bool IsSameSpot;
            public readonly int From, To;
            public readonly double LineLeft, LineTop, LineWidth;

            public DropResult(bool ok, bool isSameSpot, int from, int to, double left, double top, double width)
            {
                Ok = ok; IsSameSpot = isSameSpot; From = from; To = to;
                LineLeft = left; LineTop = top; LineWidth = width;
            }

            public static readonly DropResult None = new DropResult(false, false, -1, -1, 0, 0, 0);
            public static DropResult SameSpot(int index) => new DropResult(false, true, index, index, 0, 0, 0);
        }

        private sealed class Entry
        {
            public string Id;
            public FrameworkElement Row;
            public Border Handle;
        }

        private static readonly Color DimColor = Color.FromRgb(0x9A, 0x9A, 0x9A);       // --bae-text-dim
        private static readonly Color MutedColor = Color.FromRgb(0xC7, 0xC7, 0xC7);     // --bae-text-muted
        private static readonly Color AccentColor = Color.FromRgb(0xC4, 0xB5, 0xFD);    // --bae-accent
        private static readonly SolidColorBrush AccentBrush = Frozen(AccentColor);
        private static readonly SolidColorBrush GhostBg = Frozen(Color.FromRgb(0x32, 0x32, 0x32)); // --bae-surface-alt
        private static readonly TimeSpan HoverDuration = TimeSpan.FromMilliseconds(150);
        private const double AutoScrollZone = 24.0;
        private const double MaxAutoScrollStep = 12.0;
        private const double TouchMoveCancelPx = 8.0;

        private readonly Window owner;
        private readonly Canvas overlay;
        private readonly Panel listPanel;
        private readonly Action<IList<string>, string> onApplyOrder;
        private readonly Action<IList<string>> onPersistOrder;
        private readonly Action<Exception> onSaveError;
        private readonly Action<bool> onDragStateChanged;

        private readonly List<Entry> entries = new List<Entry>();
        private readonly Border dropLine;
        private readonly DispatcherTimer saveDebounce;
        private readonly DispatcherTimer touchHoldTimer;
        private readonly DispatcherTimer safetyTimer;

        private bool dragging;
        private int dragFrom = -1;
        private Entry dragEntry;
        private Border ghost;
        private double ghostOffX, ghostOffY;
        private Point lastPointer;
        private DropResult lastDrop = DropResult.None;
        private ScrollViewer activeScroller;

        private Entry touchPendingEntry;
        private Point touchStart;
        private IList<string> pendingSaveIds;

        public bool IsDragging => dragging;

        public GripDrag(Window owner, Canvas overlay, Panel listPanel,
            Action<IList<string>, string> onApplyOrder,
            Action<IList<string>> onPersistOrder,
            Action<Exception> onSaveError,
            Action<bool> onDragStateChanged = null)
        {
            this.owner = owner;
            this.overlay = overlay;
            this.listPanel = listPanel;
            this.onApplyOrder = onApplyOrder;
            this.onPersistOrder = onPersistOrder;
            this.onSaveError = onSaveError;
            this.onDragStateChanged = onDragStateChanged;

            dropLine = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Background = AccentBrush,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Effect = new DropShadowEffect { ShadowDepth = 0, BlurRadius = 4, Color = AccentColor, Opacity = 0.7 }
            };
            Panel.SetZIndex(dropLine, 2);
            this.overlay.Children.Add(dropLine);

            saveDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            saveDebounce.Tick += delegate { FlushPendingSave(); };

            touchHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            touchHoldTimer.Tick += OnTouchHoldElapsed;

            safetyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(5000) };
            safetyTimer.Tick += delegate
            {
                // 포인터를 잡고 있는 동안에는 해제하지 않는다.
                if (dragging && Mouse.Captured != this.owner) Cancel();
            };

            owner.PreviewMouseMove += OnWindowMouseMove;
            owner.PreviewMouseLeftButtonUp += OnWindowMouseUp;
            owner.PreviewKeyDown += OnWindowPreviewKeyDown;
            owner.LostMouseCapture += OnWindowLostCapture;
            owner.Deactivated += OnWindowDeactivated;
            owner.Closed += delegate { Cancel(); FlushPendingSave(); };
        }

        // 목록을 다시 채울 때 호출한다.
        public void Clear()
        {
            CancelTouchHold();
            entries.Clear();
        }

        // 행 왼쪽 끝에 붙일 점 2×3 손잡이를 만들고 등록한다.
        public Border CreateHandle(string id, FrameworkElement row)
        {
            bool touch = Tablet.TabletDevices != null && Tablet.TabletDevices.Count > 0;
            var dotBrush = new SolidColorBrush(DimColor);
            var icon = new Canvas { Width = 10, Height = 16, IsHitTestVisible = false };
            foreach (double cx in new[] { 3.0, 7.0 })
                foreach (double cy in new[] { 4.0, 8.0, 12.0 })
                {
                    var dot = new Ellipse { Width = 2.4, Height = 2.4, Fill = dotBrush };
                    Canvas.SetLeft(dot, cx - 1.2);
                    Canvas.SetTop(dot, cy - 1.2);
                    icon.Children.Add(dot);
                }

            var visualFrame = new Border
            {
                Width = 16,
                Height = 20,
                CornerRadius = new CornerRadius(4),
                BorderThickness = new Thickness(2),
                BorderBrush = Brushes.Transparent,
                Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = icon
            };

            var hit = new Border
            {
                Width = touch ? 44 : 24,
                Height = touch ? 44 : 28,
                Background = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(touch ? -10 : -4, 0, touch ? -4 : 6, 0),
                Cursor = Cursors.SizeNS,
                Focusable = true,
                FocusVisualStyle = null,
                ToolTip = "끌어서 순서 변경",
                Child = visualFrame
            };
            AutomationProperties.SetAutomationId(hit, "Grip_" + id);
            AutomationProperties.SetName(hit, "순서 변경 (위·아래 방향키)");

            var entry = new Entry { Id = id, Row = row, Handle = hit };
            entries.Add(entry);

            bool focusedByPointer = false;
            hit.MouseEnter += delegate { AnimateColor(dotBrush, MutedColor); };
            hit.MouseLeave += delegate { if (!dragging || dragEntry != entry) AnimateColor(dotBrush, DimColor); };
            hit.PreviewMouseDown += delegate { focusedByPointer = true; };
            hit.GotKeyboardFocus += delegate
            {
                if (!focusedByPointer) visualFrame.BorderBrush = AccentBrush;
            };
            hit.LostKeyboardFocus += delegate
            {
                visualFrame.BorderBrush = Brushes.Transparent;
                focusedByPointer = false;
            };
            hit.PreviewMouseLeftButtonDown += (s, e) => OnHandleMouseDown(entry, e);
            hit.PreviewKeyDown += (s, e) => OnHandleKeyDown(entry, e);

            return hit;
        }

        // 키보드 이동 후 같은 항목 손잡이에 포커스를 복원한다.
        public void FocusHandle(string id)
        {
            if (String.IsNullOrEmpty(id)) return;
            var target = entries.FirstOrDefault(e => e.Id == id);
            if (target == null) return;
            target.Handle.Focus();
            Keyboard.Focus(target.Handle);
        }

        // 지연 저장 중인 순서가 있으면 즉시 저장한다.
        public void FlushPendingSave()
        {
            saveDebounce.Stop();
            if (pendingSaveIds == null) return;
            var ids = pendingSaveIds;
            pendingSaveIds = null;
            PersistNow(ids);
        }

        // 표시(Move)와 적용(Drop)이 공유하는 단일 자리 계산 공식.
        internal static DropResult ComputeRowDrop(IReadOnlyList<RowRect> rects, int fromIndex, double pointerY, bool insideList, double fallbackGap = 1.0)
        {
            if (!insideList || rects == null || rects.Count < 2 || fromIndex < 0 || fromIndex >= rects.Count)
                return DropResult.None;

            int rawIndex = 0;
            for (int i = 0; i < rects.Count; i++)
            {
                double midY = (rects[i].Top + rects[i].Bottom) / 2.0;
                if (pointerY > midY) rawIndex++;
            }

            int to = rawIndex > fromIndex ? rawIndex - 1 : rawIndex;
            if (to == fromIndex) return DropResult.SameSpot(fromIndex);

            bool before = rawIndex < rects.Count;
            var anchor = before ? rects[rawIndex] : rects[rects.Count - 1];
            double gap = rects.Count >= 2 ? Math.Max(0, rects[1].Top - rects[0].Bottom) : fallbackGap;
            double lineTop = (before ? anchor.Top - gap / 2.0 : anchor.Bottom + gap / 2.0) - 1.0;
            return new DropResult(true, false, fromIndex, to, anchor.Left, lineTop, anchor.Width);
        }

        private void OnHandleMouseDown(Entry entry, MouseButtonEventArgs e)
        {
            if (entries.Count < 2) return;
            e.Handled = true;
            // 터치 입력은 400ms 길게 누른 뒤 끌기 시작(8px 초과 이동 시 스크롤 패닝으로 전환). 마우스는 즉시 시작.
            if (e.StylusDevice != null)
            {
                touchPendingEntry = entry;
                touchStart = e.GetPosition(overlay);
                touchHoldTimer.Stop();
                touchHoldTimer.Start();
                return;
            }
            BeginDrag(entry, e.GetPosition(overlay));
        }

        private void OnTouchHoldElapsed(object sender, EventArgs e)
        {
            touchHoldTimer.Stop();
            var entry = touchPendingEntry;
            touchPendingEntry = null;
            if (entry == null || Mouse.LeftButton != MouseButtonState.Pressed) return;
            BeginDrag(entry, Mouse.GetPosition(overlay));
        }

        private void CancelTouchHold()
        {
            touchHoldTimer.Stop();
            touchPendingEntry = null;
        }

        private void BeginDrag(Entry entry, Point pointerInOverlay)
        {
            int index = entries.IndexOf(entry);
            if (index < 0 || entries.Count < 2) return;

            dragging = true;
            dragFrom = index;
            dragEntry = entry;
            lastPointer = pointerInOverlay;
            lastDrop = DropResult.None;
            activeScroller = FindAncestorScrollViewer(listPanel);

            var rowOrigin = entry.Row.TranslatePoint(new Point(0, 0), overlay);
            ghostOffX = pointerInOverlay.X - rowOrigin.X;
            ghostOffY = pointerInOverlay.Y - rowOrigin.Y;

            // 원본을 흐리기 전에 스냅샷을 떠 고스트는 Opacity 0.9 선명도를 유지한다.
            ghost = CreateGhost(entry.Row);
            Panel.SetZIndex(ghost, 1);
            Canvas.SetLeft(ghost, rowOrigin.X);
            Canvas.SetTop(ghost, rowOrigin.Y);
            overlay.Children.Add(ghost);

            entry.Row.Opacity = 0.45;
            owner.Cursor = Cursors.SizeNS;
            Mouse.Capture(owner, CaptureMode.SubTree);
            CompositionTarget.Rendering += OnRenderAutoScroll;
            safetyTimer.Stop();
            safetyTimer.Start();
            onDragStateChanged?.Invoke(true);
            UpdateDrag(pointerInOverlay);
        }

        private void OnWindowMouseMove(object sender, MouseEventArgs e)
        {
            if (touchPendingEntry != null)
            {
                var pos = e.GetPosition(overlay);
                if ((pos - touchStart).Length > TouchMoveCancelPx) CancelTouchHold();
                return;
            }
            if (!dragging) return;
            UpdateDrag(e.GetPosition(overlay));
        }

        private void OnWindowMouseUp(object sender, MouseButtonEventArgs e)
        {
            CancelTouchHold();
            if (!dragging) return;
            e.Handled = true;
            UpdateDrag(e.GetPosition(overlay));
            EndDrag(true);
        }

        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (!dragging) return;
            if (e.Key == Key.Escape)
            {
                // 설정 창의 IsCancel 닫기 버튼으로 번지지 않게 드래그만 취소한다.
                e.Handled = true;
                Cancel();
            }
        }

        private void OnWindowLostCapture(object sender, MouseEventArgs e)
        {
            if (dragging && Mouse.Captured != owner) Cancel();
        }

        private void OnWindowDeactivated(object sender, EventArgs e)
        {
            CancelTouchHold();
            if (dragging) Cancel();
        }

        public void Cancel()
        {
            CancelTouchHold();
            if (dragging) EndDrag(false);
        }

        private void UpdateDrag(Point pointerInOverlay)
        {
            lastPointer = pointerInOverlay;
            if (ghost != null)
            {
                Canvas.SetLeft(ghost, pointerInOverlay.X - ghostOffX);
                Canvas.SetTop(ghost, pointerInOverlay.Y - ghostOffY);
            }

            var rects = MeasureRows();
            bool inside = IsInsideListArea(pointerInOverlay);
            lastDrop = ComputeRowDrop(rects, dragFrom, pointerInOverlay.Y, inside);

            if (lastDrop.Ok)
            {
                dropLine.Width = Math.Max(0, lastDrop.LineWidth);
                Canvas.SetLeft(dropLine, lastDrop.LineLeft);
                Canvas.SetTop(dropLine, lastDrop.LineTop);
                dropLine.Visibility = Visibility.Visible;
                owner.Cursor = Cursors.SizeNS;
            }
            else
            {
                dropLine.Visibility = Visibility.Collapsed;
                // 제자리는 금지 커서 대신 일반 끌기 커서를 유지하고, 목록 영역 밖만 금지 커서 표시.
                owner.Cursor = lastDrop.IsSameSpot ? Cursors.SizeNS : Cursors.No;
            }
        }

        private void OnRenderAutoScroll(object sender, EventArgs e)
        {
            if (!dragging || activeScroller == null || activeScroller.ScrollableHeight <= 0) return;
            var inScroller = overlay.TranslatePoint(lastPointer, activeScroller);
            double height = activeScroller.ActualHeight;
            double delta = 0;
            if (inScroller.Y >= 0 && inScroller.Y < AutoScrollZone && activeScroller.VerticalOffset > 0)
            {
                double dist = Math.Max(0, inScroller.Y);
                delta = -Math.Min(MaxAutoScrollStep, Math.Ceiling((AutoScrollZone - dist) / 2.0));
            }
            else if (inScroller.Y <= height && inScroller.Y > height - AutoScrollZone && activeScroller.VerticalOffset < activeScroller.ScrollableHeight)
            {
                double dist = Math.Max(0, height - inScroller.Y);
                delta = Math.Min(MaxAutoScrollStep, Math.Ceiling((AutoScrollZone - dist) / 2.0));
            }
            if (delta == 0) return;
            activeScroller.ScrollToVerticalOffset(Math.Max(0, Math.Min(activeScroller.ScrollableHeight, activeScroller.VerticalOffset + delta)));
            activeScroller.UpdateLayout();
            UpdateDrag(lastPointer);
        }

        private void EndDrag(bool commit)
        {
            var result = lastDrop;
            var dragged = dragEntry;

            dragging = false;
            dragFrom = -1;
            dragEntry = null;
            lastDrop = DropResult.None;
            activeScroller = null;

            CompositionTarget.Rendering -= OnRenderAutoScroll;
            safetyTimer.Stop();
            dropLine.Visibility = Visibility.Collapsed;
            if (ghost != null) { overlay.Children.Remove(ghost); ghost = null; }
            if (dragged != null) dragged.Row.Opacity = 1.0;
            owner.Cursor = null;
            if (Mouse.Captured == owner) Mouse.Capture(null);

            onDragStateChanged?.Invoke(false);

            if (commit && result.Ok) MoveItem(result.From, result.To, null, debounce: false);
        }

        private void OnHandleKeyDown(Entry entry, KeyEventArgs e)
        {
            if (dragging || entries.Count < 2) return;
            int index = entries.IndexOf(entry);
            if (index < 0) return;
            if (e.Key == Key.Up && index > 0)
            {
                e.Handled = true;
                MoveItem(index, index - 1, entry.Id, debounce: true);
            }
            else if (e.Key == Key.Down && index < entries.Count - 1)
            {
                e.Handled = true;
                MoveItem(index, index + 1, entry.Id, debounce: true);
            }
        }

        private void MoveItem(int from, int to, string focusId, bool debounce)
        {
            if (from < 0 || from >= entries.Count || to < 0 || to >= entries.Count || from == to) return;
            var ids = entries.Select(item => item.Id).ToList();
            var moved = ids[from];
            ids.RemoveAt(from);
            ids.Insert(to, moved);

            // 화면 먼저(낙관적) 반영하고, 키보드 연타는 400ms 디바운스 후 저장한다.
            onApplyOrder(ids, focusId);
            if (debounce)
            {
                pendingSaveIds = ids;
                saveDebounce.Stop();
                saveDebounce.Start();
            }
            else
            {
                saveDebounce.Stop();
                pendingSaveIds = null;
                PersistNow(ids);
            }
        }

        private void PersistNow(IList<string> ids)
        {
            try { onPersistOrder(ids); }
            catch (Exception error) { onSaveError?.Invoke(error); }
        }

        private List<RowRect> MeasureRows()
        {
            var result = new List<RowRect>(entries.Count);
            foreach (var entry in entries)
            {
                if (!entry.Row.IsVisible || entry.Row.ActualHeight <= 0)
                {
                    result.Add(new RowRect(0, 0, 0, 0));
                    continue;
                }
                var topLeft = entry.Row.TranslatePoint(new Point(0, 0), overlay);
                result.Add(new RowRect(topLeft.X, topLeft.Y, entry.Row.ActualWidth, topLeft.Y + entry.Row.ActualHeight));
            }
            return result;
        }

        private bool IsInsideListArea(Point pointerInOverlay)
        {
            FrameworkElement clip = (FrameworkElement)activeScroller ?? listPanel;
            if (!clip.IsVisible || clip.ActualWidth <= 0 || clip.ActualHeight <= 0) return false;
            var origin = clip.TranslatePoint(new Point(0, 0), overlay);
            const double padX = 24, padY = 16;
            return pointerInOverlay.X >= origin.X - padX && pointerInOverlay.X <= origin.X + clip.ActualWidth + padX &&
                   pointerInOverlay.Y >= origin.Y - padY && pointerInOverlay.Y <= origin.Y + clip.ActualHeight + padY;
        }

        private static Border CreateGhost(FrameworkElement row)
        {
            double width = Math.Max(1, row.ActualWidth);
            double height = Math.Max(1, row.ActualHeight);
            var source = PresentationSource.FromVisual(row);
            double dpiX = source != null ? source.CompositionTarget.TransformToDevice.M11 : 1.0;
            double dpiY = source != null ? source.CompositionTarget.TransformToDevice.M22 : 1.0;
            var bitmap = new RenderTargetBitmap(
                Math.Max(1, (int)Math.Ceiling(width * dpiX)),
                Math.Max(1, (int)Math.Ceiling(height * dpiY)),
                96 * dpiX, 96 * dpiY, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawRectangle(new VisualBrush(row) { Stretch = Stretch.None }, null, new Rect(0, 0, width, height));
            bitmap.Render(dv);
            bitmap.Freeze();

            return new Border
            {
                Width = width,
                Height = height,
                Background = GhostBg,
                BorderBrush = Frozen(Color.FromRgb(0x4A, 0x4A, 0x4A)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Opacity = 0.9,
                IsHitTestVisible = false,
                Effect = new DropShadowEffect { Direction = 270, ShadowDepth = 4, BlurRadius = 12, Color = Colors.Black, Opacity = 0.35 },
                Child = new Image { Source = bitmap, Stretch = Stretch.Fill, IsHitTestVisible = false }
            };
        }

        private static ScrollViewer FindAncestorScrollViewer(DependencyObject current)
        {
            while (current != null)
            {
                var scroller = current as ScrollViewer;
                if (scroller != null) return scroller;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private static void AnimateColor(SolidColorBrush brush, Color target)
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(target, HoverDuration));
        }

        private static SolidColorBrush Frozen(Color color)
        {
            var b = new SolidColorBrush(color);
            b.Freeze();
            return b;
        }
    }
}
