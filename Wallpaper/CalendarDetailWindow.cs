using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Wallpaper
{
    // 바탕화면 달력을 클릭했을 때 열리는 일정 상세 창.
    // 미니 월간 달력으로 다른 날짜·다른 달도 탐색할 수 있고, 바깥 클릭 또는 Esc로 안전하게 닫힌다.
    internal sealed class CalendarDetailWindow : Window
    {
        private static readonly string[] KoreanDays = { "일", "월", "화", "수", "목", "금", "토" };

        private readonly System.Drawing.Rectangle anchorBounds;
        private readonly System.Drawing.Rectangle screenBounds;
        private readonly bool mondayFirst;
        private readonly Func<int, int, CalendarMonthData> getMonth;
        private readonly Func<int, int, bool, Task<CalendarMonthData>> fetchMonth;
        private readonly Action openSettings;

        private readonly TextBlock dateTitle;
        private readonly TextBlock dateSubtitle;
        private readonly TextBlock monthLabel;
        private readonly Grid miniWeek;
        private readonly Grid miniDays;
        private readonly StackPanel eventList;
        private readonly TextBlock statusText;
        private readonly Button refreshButton;

        private DateTime selectedDate;
        private DateTime displayMonth;
        private bool loadingMonth;
        private bool closing;
        private bool closed;

        public CalendarDetailWindow(System.Drawing.Rectangle anchor, System.Drawing.Rectangle monitorWorkArea,
            DateTime initialDate, bool startMonday,
            Func<int, int, CalendarMonthData> getMonthData,
            Func<int, int, bool, Task<CalendarMonthData>> fetchMonthAsync,
            Action onOpenSettings)
        {
            anchorBounds = anchor;
            screenBounds = monitorWorkArea;
            selectedDate = initialDate.Date;
            displayMonth = new DateTime(selectedDate.Year, selectedDate.Month, 1);
            mondayFirst = startMonday;
            getMonth = getMonthData;
            fetchMonth = fetchMonthAsync;
            openSettings = onOpenSettings;

            ModernTheme.Apply(this);
            Title = "달력 일정 상세";
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Width = 720;
            Height = 468;

            var root = new Grid { Margin = new Thickness(18, 16, 18, 14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 헤더
            root.RowDefinitions.Add(new RowDefinition());                            // 좌: 월간 달력 / 우: 일정 목록
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 하단 상태바

            // ---- 상단 헤더 (드래그 이동 가능) ----
            var header = new Grid { Margin = new Thickness(0, 0, 0, 12), Background = Brushes.Transparent };
            header.ColumnDefinitions.Add(new ColumnDefinition());
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.LeftButton == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
            };

            var titleStack = new StackPanel();
            dateTitle = new TextBlock { FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = ModernTheme.Brush("Bae.TextPrimary") };
            AutomationProperties.SetAutomationId(dateTitle, "DetailDateTitle");
            dateSubtitle = new TextBlock { FontSize = 12, Foreground = ModernTheme.Brush("Bae.TextDim"), Margin = new Thickness(0, 2, 0, 0) };
            AutomationProperties.SetAutomationId(dateSubtitle, "DetailDateSubtitle");
            titleStack.Children.Add(dateTitle);
            titleStack.Children.Add(dateSubtitle);
            header.Children.Add(titleStack);

            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
            var todayBtn = CompactButton("오늘", "DetailToday");
            todayBtn.Click += delegate { SelectDate(DateTime.Today, true); };
            refreshButton = CompactButton("↻", "DetailRefresh");
            refreshButton.ToolTip = "Google 캘린더 새로고침";
            refreshButton.Click += async delegate { await LoadMonthAsync(displayMonth.Year, displayMonth.Month, true); };
            var settingsBtn = CompactButton("설정", "DetailSettings");
            settingsBtn.Click += delegate { OpenSettingsAndClose(); };
            var closeBtn = CompactButton("×", "DetailClose");
            closeBtn.ToolTip = "닫기 (Esc)";
            closeBtn.Click += delegate { SafeClose(); };
            actions.Children.Add(todayBtn);
            actions.Children.Add(refreshButton);
            actions.Children.Add(settingsBtn);
            actions.Children.Add(closeBtn);
            Grid.SetColumn(actions, 1);
            header.Children.Add(actions);
            root.Children.Add(header);

            // ---- 본문 2단: 좌측 정사각 월간 달력 + 우측 일정 상세 ----
            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(316) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            body.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            var miniStack = new StackPanel();
            var nav = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            nav.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            nav.ColumnDefinitions.Add(new ColumnDefinition());
            nav.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var prevMonth = CompactButton("◀", "DetailPrevMonth");
            prevMonth.Margin = new Thickness(0);
            prevMonth.Click += delegate { ChangeMonth(-1); };
            nav.Children.Add(prevMonth);

            monthLabel = new TextBlock
            {
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetAutomationId(monthLabel, "DetailMonthLabel");
            Grid.SetColumn(monthLabel, 1);
            nav.Children.Add(monthLabel);

            var nextMonth = CompactButton("▶", "DetailNextMonth");
            nextMonth.Margin = new Thickness(0);
            nextMonth.Click += delegate { ChangeMonth(1); };
            Grid.SetColumn(nextMonth, 2);
            nav.Children.Add(nextMonth);
            miniStack.Children.Add(nav);

            miniWeek = new Grid { Height = 22, Margin = new Thickness(0, 0, 0, 4) };
            for (int c = 0; c < 7; c++) miniWeek.ColumnDefinitions.Add(new ColumnDefinition());
            BuildMiniWeek();
            miniStack.Children.Add(miniWeek);

            miniDays = new Grid();
            for (int c = 0; c < 7; c++) miniDays.ColumnDefinitions.Add(new ColumnDefinition());
            for (int r = 0; r < 6; r++) miniDays.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
            miniStack.Children.Add(miniDays);

            var miniCard = new Border
            {
                Style = ModernTheme.Style("Bae.Card"),
                Padding = new Thickness(12, 10, 12, 10),
                VerticalAlignment = VerticalAlignment.Stretch,
                Child = miniStack
            };
            Grid.SetColumn(miniCard, 0);
            body.Children.Add(miniCard);

            // ---- 우측 일정 목록 ----
            eventList = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
            AutomationProperties.SetAutomationId(eventList, "DetailEventList");
            var scroller = new ScrollViewer
            {
                Content = eventList,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetColumn(scroller, 2);
            body.Children.Add(scroller);

            // ---- 하단 상태바 ----
            var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            footer.Children.Add(new Border { Style = ModernTheme.Style("Bae.DividerLine"), Margin = new Thickness(0, 0, 0, 10) });
            var footerRow = new Grid();
            footerRow.ColumnDefinitions.Add(new ColumnDefinition());
            footerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            statusText = new TextBlock
            {
                FontSize = 11.5,
                Foreground = ModernTheme.Brush("Bae.TextDim"),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            AutomationProperties.SetAutomationId(statusText, "DetailStatusText");
            footerRow.Children.Add(statusText);

            var openWeb = CompactButton("Google 캘린더 열기", "DetailOpenGoogleWeb");
            openWeb.Click += delegate
            {
                string url = "https://calendar.google.com/calendar/u/0/r/day/"
                    + selectedDate.Year + "/" + selectedDate.Month + "/" + selectedDate.Day;
                OpenSafeUrl(url);
            };
            Grid.SetColumn(openWeb, 1);
            footerRow.Children.Add(openWeb);
            footer.Children.Add(footerRow);
            Grid.SetRow(footer, 2);
            root.Children.Add(footer);

            Content = new Border
            {
                Background = ModernTheme.Brush("Bae.Bg"),
                BorderBrush = ModernTheme.Brush("Bae.Accent"),
                BorderThickness = new Thickness(1),
                Child = root
            };

            Loaded += async delegate
            {
                PositionNearAnchor();
                Activate();
                await LoadMonthAsync(displayMonth.Year, displayMonth.Month, false);
            };
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape) { e.Handled = true; SafeClose(); }
                else if (e.Key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt) { e.Handled = true; SelectDate(selectedDate.AddDays(-1), true); }
                else if (e.Key == Key.Right && Keyboard.Modifiers == ModifierKeys.Alt) { e.Handled = true; SelectDate(selectedDate.AddDays(1), true); }
                else if (e.Key == Key.F5) { e.Handled = true; _ = LoadMonthAsync(displayMonth.Year, displayMonth.Month, true); }
            };
            Deactivated += delegate { SafeClose(); };
            Closing += delegate { closing = true; };
            Closed += delegate { closed = true; };

            RenderAll();
        }

        public void SelectDate(DateTime date, bool ensureMonth)
        {
            selectedDate = date.Date;
            bool monthChanged = selectedDate.Year != displayMonth.Year || selectedDate.Month != displayMonth.Month;
            if (monthChanged) displayMonth = new DateTime(selectedDate.Year, selectedDate.Month, 1);
            RenderAll();
            if (ensureMonth && monthChanged) _ = LoadMonthAsync(displayMonth.Year, displayMonth.Month, false);
        }

        public void ApplyMonthData(CalendarMonthData data)
        {
            if (closed || data == null) return;
            if (data.Year == displayMonth.Year && data.Month == displayMonth.Month) RenderAll();
        }

        private void ChangeMonth(int delta)
        {
            displayMonth = displayMonth.AddMonths(delta);
            int day = Math.Min(selectedDate.Day, DateTime.DaysInMonth(displayMonth.Year, displayMonth.Month));
            selectedDate = new DateTime(displayMonth.Year, displayMonth.Month, day);
            RenderAll();
            _ = LoadMonthAsync(displayMonth.Year, displayMonth.Month, false);
        }

        private async Task LoadMonthAsync(int year, int month, bool force)
        {
            if (closed || fetchMonth == null) return;
            loadingMonth = true;
            refreshButton.IsEnabled = false;
            UpdateStatus();
            try
            {
                await fetchMonth(year, month, force);
            }
            catch (Exception error)
            {
                if (!closed)
                {
                    statusText.Text = "동기화 실패: " + error.Message;
                    statusText.Foreground = ModernTheme.Brush("Bae.Danger");
                }
            }
            finally
            {
                loadingMonth = false;
                if (!closed)
                {
                    refreshButton.IsEnabled = true;
                    RenderAll();
                }
            }
        }

        private void PositionNearAnchor()
        {
            var source = PresentationSource.FromVisual(this);
            double dpi = source != null && source.CompositionTarget != null ? source.CompositionTarget.TransformToDevice.M11 : 1.0;
            int wPx = (int)Math.Ceiling(Width * dpi);
            int hPx = (int)Math.Ceiling(Height * dpi);
            int gap = (int)Math.Round(12 * dpi);

            int x;
            if (anchorBounds.Right + gap + wPx <= screenBounds.Right)
                x = anchorBounds.Right + gap;
            else if (anchorBounds.Left - gap - wPx >= screenBounds.Left)
                x = anchorBounds.Left - gap - wPx;
            else
                x = anchorBounds.Left + (anchorBounds.Width - wPx) / 2;

            int y = anchorBounds.Top;
            x = Math.Max(screenBounds.Left + gap, Math.Min(screenBounds.Right - wPx - gap, x));
            y = Math.Max(screenBounds.Top + gap, Math.Min(screenBounds.Bottom - hPx - gap, y));

            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero) Native.SetWindowPos(handle, IntPtr.Zero, x, y, wPx, hPx, 0x0004);
        }

        private void BuildMiniWeek()
        {
            miniWeek.Children.Clear();
            for (int col = 0; col < 7; col++)
            {
                int day = mondayFirst ? (col + 1) % 7 : col;
                var fg = day == 0 ? Theme.Sunday : day == 6 ? Theme.Saturday : ModernTheme.Brush("Bae.TextDim");
                var text = new TextBlock
                {
                    Text = KoreanDays[day],
                    FontSize = 11,
                    Foreground = fg,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                Grid.SetColumn(text, col);
                miniWeek.Children.Add(text);
            }
        }

        private void RenderAll()
        {
            var data = getMonth != null ? getMonth(displayMonth.Year, displayMonth.Month) : new CalendarMonthData { Year = displayMonth.Year, Month = displayMonth.Month };
            var dayEvents = data.EventsOn(selectedDate);

            dateTitle.Text = selectedDate.ToString("yyyy년 M월 d일", CultureInfo.InvariantCulture) + " (" + KoreanDays[(int)selectedDate.DayOfWeek] + ")";
            string dayTag = selectedDate == DateTime.Today ? "오늘" : selectedDate == DateTime.Today.AddDays(1) ? "내일"
                : selectedDate == DateTime.Today.AddDays(-1) ? "어제" : "";
            string holidayName = data.Connected ? data.HolidayName(selectedDate) : "";
            string countTag = !data.Connected ? "Google 캘린더 미연결"
                : dayEvents.Count == 0 ? "일정 없음" : "일정 " + dayEvents.Count + "개";
            var subParts = new List<string>();
            if (!String.IsNullOrEmpty(dayTag)) subParts.Add(dayTag);
            if (!String.IsNullOrEmpty(holidayName)) subParts.Add(holidayName);
            subParts.Add(countTag);
            dateSubtitle.Text = String.Join(" · ", subParts);
            dateSubtitle.Foreground = !String.IsNullOrEmpty(holidayName) ? Theme.Sunday : ModernTheme.Brush("Bae.TextDim");
            monthLabel.Text = displayMonth.ToString("yyyy년 M월", CultureInfo.InvariantCulture);

            RenderMiniDays(data);
            RenderEventList(data, dayEvents);
            UpdateStatus(data);
        }

        private void RenderMiniDays(CalendarMonthData data)
        {
            miniDays.Children.Clear();
            var dates = CalendarMath.Dates(displayMonth, mondayFirst);
            for (int i = 0; i < dates.Length; i++)
            {
                var date = dates[i];
                bool inMonth = date.Month == displayMonth.Month;
                bool isSelected = date == selectedDate;
                bool isToday = date == DateTime.Today;
                bool isHoliday = data != null && data.Connected && data.IsHoliday(date);

                var fg = isSelected ? ModernTheme.Brush("Bae.AccentText")
                    : !inMonth ? ModernTheme.Brush("Bae.TextDim")
                    : (date.DayOfWeek == DayOfWeek.Sunday || isHoliday) ? Theme.Sunday
                    : date.DayOfWeek == DayOfWeek.Saturday ? Theme.Saturday
                    : ModernTheme.Brush("Bae.TextPrimary");

                var inner = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                inner.Children.Add(new TextBlock
                {
                    Text = date.Day.ToString(CultureInfo.InvariantCulture),
                    FontSize = 13,
                    FontWeight = isSelected || isToday ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = fg,
                    Opacity = inMonth || isSelected ? 1.0 : 0.42,
                    HorizontalAlignment = HorizontalAlignment.Center
                });

                var dots = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Height = 5, Margin = new Thickness(0, 3, 0, 0) };
                if (data != null && data.Connected)
                {
                    foreach (var hex in data.ColorsOn(date, 3))
                    {
                        dots.Children.Add(new Ellipse
                        {
                            Width = 4.5, Height = 4.5,
                            Fill = isSelected ? ModernTheme.Brush("Bae.AccentText") : (WidgetParameter.Brush(hex) ?? ModernTheme.Brush("Bae.Accent")),
                            Opacity = inMonth || isSelected ? 0.95 : 0.4,
                            Margin = new Thickness(1.2, 0, 1.2, 0)
                        });
                    }
                }
                inner.Children.Add(dots);

                var cell = new Border
                {
                    Width = 37,
                    Height = 37,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    CornerRadius = new CornerRadius(9),
                    Background = isSelected ? ModernTheme.Brush("Bae.Accent") : Brushes.Transparent,
                    BorderBrush = !isSelected && isToday ? ModernTheme.Brush("Bae.Accent") : Brushes.Transparent,
                    BorderThickness = new Thickness(1.2),
                    Cursor = Cursors.Hand,
                    Child = inner
                };
                var clickedDate = date;
                cell.MouseLeftButtonUp += delegate { SelectDate(clickedDate, true); };
                cell.MouseEnter += delegate { if (!isSelected) cell.Background = ModernTheme.Brush("Bae.SurfaceHover"); };
                cell.MouseLeave += delegate { if (!isSelected) cell.Background = Brushes.Transparent; };

                Grid.SetRow(cell, i / 7);
                Grid.SetColumn(cell, i % 7);
                miniDays.Children.Add(cell);
            }
        }

        private void RenderEventList(CalendarMonthData data, List<CalendarEventItem> dayEvents)
        {
            eventList.Children.Clear();
            if (!data.Connected)
            {
                var emptyCard = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(12, 24, 12, 24) };
                emptyCard.Children.Add(new TextBlock
                {
                    Text = "Google 캘린더가 연결되어 있지 않습니다.",
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 6)
                });
                emptyCard.Children.Add(new TextBlock
                {
                    Text = "달력 설정에서 OAuth JSON을 불러와 로그인하면\n바탕화면 달력과 이 창에 일정이 표시됩니다.",
                    Style = ModernTheme.Style("Bae.Text.Subtitle"),
                    TextAlignment = TextAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 14)
                });
                var connect = new Button
                {
                    Content = "Google 캘린더 연결하기",
                    Style = ModernTheme.Style("AccentButton"),
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                AutomationProperties.SetAutomationId(connect, "DetailConnectGoogle");
                connect.Click += delegate { OpenSettingsAndClose(); };
                emptyCard.Children.Add(connect);
                eventList.Children.Add(new Border { Style = ModernTheme.Style("Bae.Card"), Child = emptyCard });
                return;
            }

            if (loadingMonth && !data.SyncedAt.HasValue)
            {
                eventList.Children.Add(new TextBlock
                {
                    Text = "일정을 불러오는 중…",
                    Style = ModernTheme.Style("Bae.Text.Subtitle"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 28, 0, 0)
                });
                return;
            }

            if (dayEvents.Count == 0)
            {
                eventList.Children.Add(new TextBlock
                {
                    Text = "선택한 날짜에 예정된 일정이 없습니다.",
                    Style = ModernTheme.Style("Bae.Text.Subtitle"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 28, 0, 0)
                });
                return;
            }

            foreach (var ev in dayEvents) eventList.Children.Add(BuildEventCard(ev));
        }

        private Border BuildEventCard(CalendarEventItem ev)
        {
            var colorBrush = WidgetParameter.Brush(ev.Color) ?? ModernTheme.Brush("Bae.Accent");
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());

            var bar = new Border
            {
                Background = colorBrush,
                CornerRadius = new CornerRadius(2),
                Margin = new Thickness(0, 2, 0, 2)
            };
            grid.Children.Add(bar);

            var content = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
            content.Children.Add(new TextBlock
            {
                Text = ev.Summary,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ModernTheme.Brush("Bae.TextPrimary")
            });

            var meta = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
            meta.Children.Add(new TextBlock
            {
                Text = ev.TimeRangeText(selectedDate),
                FontSize = 11.5,
                Foreground = ModernTheme.Brush("Bae.TextMuted"),
                Margin = new Thickness(0, 0, 8, 0)
            });
            if (ev.IsPublicHoliday)
            {
                meta.Children.Add(new TextBlock
                {
                    Text = "· 공휴일",
                    FontSize = 11.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Theme.Sunday,
                    Margin = new Thickness(0, 0, 6, 0)
                });
            }
            if (!String.IsNullOrEmpty(ev.CalendarName))
            {
                meta.Children.Add(new TextBlock
                {
                    Text = "· " + ev.CalendarName,
                    FontSize = 11.5,
                    Foreground = ModernTheme.Brush("Bae.TextDim")
                });
            }
            content.Children.Add(meta);

            if (!String.IsNullOrEmpty(ev.Location))
            {
                content.Children.Add(new TextBlock
                {
                    Text = "장소: " + ev.Location,
                    FontSize = 11.5,
                    Foreground = ModernTheme.Brush("Bae.TextMuted"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 5, 0, 0)
                });
            }

            if (!String.IsNullOrEmpty(ev.Description))
            {
                bool longText = ev.Description.Length > 140 || ev.Description.Count(c => c == '\n') >= 4;
                string preview = longText ? TruncateDescription(ev.Description) : ev.Description;
                var descBlock = new TextBlock
                {
                    Text = preview,
                    FontSize = 11.5,
                    Foreground = ModernTheme.Brush("Bae.TextDim"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 5, 0, 0)
                };
                content.Children.Add(descBlock);
                if (longText)
                {
                    bool expanded = false;
                    var toggle = new TextBlock
                    {
                        Text = "더 보기",
                        FontSize = 11,
                        Foreground = ModernTheme.Brush("Bae.Accent"),
                        Cursor = Cursors.Hand,
                        Margin = new Thickness(0, 3, 0, 0),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    toggle.MouseLeftButtonUp += delegate
                    {
                        expanded = !expanded;
                        descBlock.Text = expanded ? ev.Description : preview;
                        toggle.Text = expanded ? "접기" : "더 보기";
                    };
                    content.Children.Add(toggle);
                }
            }

            bool hasMeet = IsHttpUrl(ev.MeetLink);
            bool hasWeb = IsHttpUrl(ev.HtmlLink);
            if (hasMeet || hasWeb)
            {
                var links = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
                if (hasMeet)
                {
                    var meetBtn = CompactButton("화상회의 참여", null);
                    meetBtn.Style = ModernTheme.Style("AccentButton");
                    meetBtn.Margin = new Thickness(0, 0, 6, 0);
                    meetBtn.Padding = new Thickness(10, 3, 10, 3);
                    meetBtn.MinHeight = 24;
                    meetBtn.MinWidth = 0;
                    meetBtn.FontSize = 11.5;
                    string url = ev.MeetLink;
                    meetBtn.Click += delegate { OpenSafeUrl(url); };
                    links.Children.Add(meetBtn);
                }
                if (hasWeb)
                {
                    var webBtn = CompactButton("일정 열기", null);
                    webBtn.Margin = new Thickness(0);
                    string url = ev.HtmlLink;
                    webBtn.Click += delegate { OpenSafeUrl(url); };
                    links.Children.Add(webBtn);
                }
                content.Children.Add(links);
            }

            Grid.SetColumn(content, 1);
            grid.Children.Add(content);

            return new Border
            {
                Style = ModernTheme.Style("Bae.Card"),
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 8),
                Child = grid
            };
        }

        private void UpdateStatus(CalendarMonthData data = null)
        {
            if (loadingMonth)
            {
                statusText.Text = "동기화 중…";
                statusText.Foreground = ModernTheme.Brush("Bae.TextMuted");
                return;
            }
            if (data == null && getMonth != null) data = getMonth(displayMonth.Year, displayMonth.Month);
            if (data == null || !data.Connected)
            {
                statusText.Text = "바깥 클릭 또는 Esc로 닫기";
                statusText.Foreground = ModernTheme.Brush("Bae.TextDim");
                return;
            }
            if (!String.IsNullOrEmpty(data.Error))
            {
                statusText.Text = data.Error;
                statusText.Foreground = ModernTheme.Brush("Bae.Danger");
                return;
            }
            statusText.Text = data.SyncedAt.HasValue
                ? "마지막 동기화 " + data.SyncedAt.Value.ToString("HH:mm", CultureInfo.InvariantCulture) + " · Esc로 닫기"
                : "Esc로 닫기";
            statusText.Foreground = ModernTheme.Brush("Bae.TextDim");
        }

        private void OpenSettingsAndClose()
        {
            SafeClose();
            if (openSettings != null) Dispatcher.BeginInvoke(openSettings);
        }

        private void SafeClose()
        {
            if (closing || closed) return;
            closing = true;
            try { Close(); }
            catch { }
        }

        private static string TruncateDescription(string text)
        {
            var lines = text.Split('\n');
            string joined = lines.Length > 4 ? String.Join("\n", lines.Take(4)) : text;
            if (joined.Length > 140) joined = joined.Substring(0, 140).TrimEnd();
            return joined + "…";
        }

        private static bool IsHttpUrl(string url)
        {
            return !String.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
        }

        private static void OpenSafeUrl(string url)
        {
            if (!IsHttpUrl(url)) return;
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }

        private static Button CompactButton(string label, string automationId)
        {
            var button = new Button
            {
                Content = label,
                MinWidth = 0,
                MinHeight = 26,
                Padding = new Thickness(9, 2, 9, 2),
                FontSize = 11.5,
                Margin = new Thickness(4, 0, 0, 0),
                Focusable = false
            };
            if (!String.IsNullOrEmpty(automationId)) AutomationProperties.SetAutomationId(button, automationId);
            return button;
        }
    }
}
