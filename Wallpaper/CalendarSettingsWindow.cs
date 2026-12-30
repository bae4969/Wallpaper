using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Wallpaper
{
    // 달력 위젯 전용 설정 창: Google 캘린더 연동(접이식 OAuth 설정) + 캘린더 선택 + 기존 달력 모양·배경 옵션.
    internal sealed class CalendarSettingsWindow : Window
    {
        private readonly Dictionary<string, string> values;
        private readonly GoogleCalendarService service;
        private readonly Action changed;
        private readonly Action syncRequested;

        private readonly Ellipse statusDot;
        private readonly TextBlock authBadge;
        private readonly TextBlock authSubtext;
        private readonly TextBlock authStatus;
        private readonly TextBox clientIdBox;
        private readonly PasswordBox clientSecretBox;
        private readonly StackPanel oauthConfigPanel;
        private readonly Button toggleOAuthButton;
        private readonly Button signInButton;
        private readonly Button cancelSignInButton;
        private readonly Button signOutButton;
        private readonly Button refreshCalendarsButton;
        private readonly StackPanel calendarListPanel;
        private readonly Border calendarListCard;
        private readonly TextBox syncMinutesBox;
        private readonly CheckBox showAgendaCheck;
        private readonly StackPanel appearanceRows = new StackPanel();

        private CancellationTokenSource loginCts;
        private bool oauthExpanded;
        private bool loading;
        private bool closed;
        private readonly List<Tuple<string, CheckBox>> calendarChecks = new List<Tuple<string, CheckBox>>();

        public CalendarSettingsWindow(string title, Dictionary<string, string> optionValues,
            GoogleCalendarService calendarService, Action onChanged, Action onSyncRequested)
        {
            values = optionValues;
            service = calendarService;
            changed = onChanged;
            syncRequested = onSyncRequested;

            ModernTheme.Apply(this);
            Title = title + " — 위젯 설정";
            Width = 540;
            Height = 680;
            MinHeight = 460;
            MaxHeight = SystemParameters.VirtualScreenHeight - 40;
            ResizeMode = ResizeMode.CanResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Topmost = true;

            // OAuth 키가 아직 없을 때만 입력 영역을 펼쳐 두고, 연결됐거나 키가 저장돼 있으면 깔끔하게 접어 둔다.
            oauthExpanded = !service.IsSignedIn && (String.IsNullOrWhiteSpace(service.ClientId) || String.IsNullOrWhiteSpace(service.ClientSecret));

            var layout = new Grid { Margin = new Thickness(24, 20, 24, 18) };
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            layout.RowDefinitions.Add(new RowDefinition());
            layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            layout.Children.Add(new TextBlock
            {
                Text = title,
                Style = ModernTheme.Style("Bae.Text.Title"),
                Margin = new Thickness(0, 0, 0, 14)
            });

            var body = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };

            // ---- 섹션 1: Google 캘린더 연동 (단일 행 요약 + 접이식 OAuth 설정) ----
            body.Children.Add(new TextBlock { Text = "Google 캘린더", Style = ModernTheme.Style("Bae.Text.Label"), Margin = new Thickness(2, 0, 0, 6) });

            var googleCardContent = new StackPanel();
            var summaryRow = new Grid();
            summaryRow.ColumnDefinitions.Add(new ColumnDefinition());
            summaryRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var accountLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            statusDot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            accountLeft.Children.Add(statusDot);

            var accountText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            authBadge = new TextBlock { FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 210 };
            AutomationProperties.SetAutomationId(authBadge, "CalendarAuthBadge");
            authSubtext = new TextBlock { FontSize = 11, Foreground = ModernTheme.Brush("Bae.TextDim") };
            accountText.Children.Add(authBadge);
            accountText.Children.Add(authSubtext);
            accountLeft.Children.Add(accountText);
            summaryRow.Children.Add(accountLeft);

            var summaryButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            signInButton = SmallButton("Google로 로그인", "GoogleSignIn");
            signInButton.Click += SignInClick;

            cancelSignInButton = SmallButton("취소", "CancelGoogleSignIn");
            cancelSignInButton.Margin = new Thickness(6, 0, 0, 0);
            cancelSignInButton.Visibility = Visibility.Collapsed;
            cancelSignInButton.Click += delegate { if (loginCts != null) loginCts.Cancel(); };

            signOutButton = SmallButton("연결 해제", "GoogleSignOut");
            signOutButton.Margin = new Thickness(6, 0, 0, 0);
            signOutButton.Click += SignOutClick;

            toggleOAuthButton = SmallButton("OAuth ▾", "ToggleOAuthConfig");
            toggleOAuthButton.Margin = new Thickness(6, 0, 0, 0);
            toggleOAuthButton.ToolTip = "OAuth Client ID / Secret 설정 열기·접기";
            toggleOAuthButton.Click += delegate
            {
                oauthExpanded = !oauthExpanded;
                UpdateOAuthPanelVisibility();
            };

            summaryButtons.Children.Add(signInButton);
            summaryButtons.Children.Add(cancelSignInButton);
            summaryButtons.Children.Add(signOutButton);
            summaryButtons.Children.Add(toggleOAuthButton);
            Grid.SetColumn(summaryButtons, 1);
            summaryRow.Children.Add(summaryButtons);
            googleCardContent.Children.Add(summaryRow);

            // 접이식 OAuth 자격 증명 입력 영역
            oauthConfigPanel = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
            AutomationProperties.SetAutomationId(oauthConfigPanel, "OAuthConfigPanel");
            oauthConfigPanel.Children.Add(new Border { Style = ModernTheme.Style("Bae.DividerLine"), Margin = new Thickness(0, 0, 0, 10) });
            oauthConfigPanel.Children.Add(new TextBlock
            {
                Text = "Google Calendar API가 켜진 데스크톱 앱 OAuth JSON을 불러오거나 ID·Secret을 입력하세요.",
                Style = ModernTheme.Style("Bae.Text.Hint"),
                Margin = new Thickness(0, 0, 0, 8)
            });

            oauthConfigPanel.Children.Add(FieldLabel("OAuth Client ID"));
            clientIdBox = new TextBox { Text = service.ClientId, Margin = new Thickness(0, 0, 0, 8) };
            AutomationProperties.SetAutomationId(clientIdBox, "CalendarClientId");
            AutomationProperties.SetName(clientIdBox, "OAuth Client ID");
            oauthConfigPanel.Children.Add(clientIdBox);

            oauthConfigPanel.Children.Add(FieldLabel("OAuth Client Secret"));
            clientSecretBox = new PasswordBox { Margin = new Thickness(0, 0, 0, 10) };
            if (!String.IsNullOrEmpty(service.ClientSecret)) clientSecretBox.Password = service.ClientSecret;
            AutomationProperties.SetAutomationId(clientSecretBox, "CalendarClientSecret");
            AutomationProperties.SetName(clientSecretBox, "OAuth Client Secret");
            oauthConfigPanel.Children.Add(clientSecretBox);

            var oauthTools = new StackPanel { Orientation = Orientation.Horizontal };
            var loadJson = SmallButton("JSON 불러오기", "LoadClientSecretJson");
            loadJson.Click += LoadJsonClick;
            var consoleLink = SmallButton("Cloud Console 열기", "OpenGoogleCloudConsole");
            consoleLink.Margin = new Thickness(8, 0, 0, 0);
            consoleLink.Click += delegate
            {
                try { Process.Start(new ProcessStartInfo("https://console.cloud.google.com/apis/credentials") { UseShellExecute = true }); }
                catch { }
            };
            oauthTools.Children.Add(loadJson);
            oauthTools.Children.Add(consoleLink);
            oauthConfigPanel.Children.Add(oauthTools);

            googleCardContent.Children.Add(oauthConfigPanel);

            authStatus = new TextBlock
            {
                Style = ModernTheme.Style("Bae.Text.Hint"),
                Margin = new Thickness(0, 8, 0, 0),
                Visibility = Visibility.Collapsed
            };
            AutomationProperties.SetAutomationId(authStatus, "CalendarAuthStatus");
            googleCardContent.Children.Add(authStatus);

            body.Children.Add(new Border
            {
                Style = ModernTheme.Style("Bae.Card"),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 14),
                Child = googleCardContent
            });

            // ---- 표시할 캘린더 목록 + 동기화 옵션 ----
            var calSection = new StackPanel();
            var calHeader = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            calHeader.ColumnDefinitions.Add(new ColumnDefinition());
            calHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            calHeader.Children.Add(new TextBlock { Text = "표시할 캘린더", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            refreshCalendarsButton = SmallButton("목록 새로고침", "RefreshCalendars");
            refreshCalendarsButton.Click += async delegate { await LoadCalendarsAsync(true); };
            Grid.SetColumn(refreshCalendarsButton, 1);
            calHeader.Children.Add(refreshCalendarsButton);
            calSection.Children.Add(calHeader);

            calendarListPanel = new StackPanel();
            AutomationProperties.SetAutomationId(calendarListPanel, "GoogleCalendarList");
            calSection.Children.Add(calendarListPanel);

            calSection.Children.Add(new Border { Style = ModernTheme.Style("Bae.DividerLine"), Margin = new Thickness(0, 10, 0, 10) });

            var syncRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            syncRow.ColumnDefinitions.Add(new ColumnDefinition());
            syncRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            syncRow.Children.Add(new TextBlock { Text = "동기화 간격 (분, 1~60)", VerticalAlignment = VerticalAlignment.Center });
            syncMinutesBox = new TextBox { Width = 80, Text = CalendarOptions.ReadSyncMinutes(values).ToString(CultureInfo.InvariantCulture) };
            AutomationProperties.SetAutomationId(syncMinutesBox, "CalendarSyncMinutes");
            syncMinutesBox.TextChanged += delegate
            {
                if (loading) return;
                if (Int32.TryParse(syncMinutesBox.Text.Trim(), out int min))
                {
                    syncMinutesBox.BorderBrush = ModernTheme.Brush("Bae.Border");
                    values[CalendarOptions.SyncMinutes] = Math.Max(1, Math.Min(60, min)).ToString(CultureInfo.InvariantCulture);
                    changed();
                    syncRequested();
                }
                else syncMinutesBox.BorderBrush = ModernTheme.Brush("Bae.Danger");
            };
            Grid.SetColumn(syncMinutesBox, 1);
            syncRow.Children.Add(syncMinutesBox);
            calSection.Children.Add(syncRow);

            showAgendaCheck = new CheckBox
            {
                Content = "달력 아래에 오늘·다가오는 일정 요약 표시 (위젯 높이 확장)",
                IsChecked = CalendarOptions.ReadShowAgenda(values),
                Margin = new Thickness(0, 2, 0, 0)
            };
            AutomationProperties.SetAutomationId(showAgendaCheck, "CalendarShowAgenda");
            showAgendaCheck.Checked += delegate { if (!loading) { values[CalendarOptions.ShowAgenda] = "true"; changed(); } };
            showAgendaCheck.Unchecked += delegate { if (!loading) { values[CalendarOptions.ShowAgenda] = "false"; changed(); } };
            calSection.Children.Add(showAgendaCheck);

            calendarListCard = new Border
            {
                Style = ModernTheme.Style("Bae.Card"),
                Padding = new Thickness(16, 12, 16, 12),
                Margin = new Thickness(0, 0, 0, 14),
                Child = calSection
            };
            body.Children.Add(calendarListCard);

            // ---- 섹션 2: 달력 모양 & 배경 ----
            body.Children.Add(new TextBlock { Text = "달력 모양", Style = ModernTheme.Style("Bae.Text.Label"), Margin = new Thickness(2, 0, 0, 6) });
            body.Children.Add(new Border
            {
                Style = ModernTheme.Style("Bae.Card"),
                Padding = new Thickness(16, 6, 14, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Child = appearanceRows
            });

            var scroller = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetRow(scroller, 1);
            layout.Children.Add(scroller);

            var footer = new StackPanel();
            footer.Children.Add(new Border { Style = ModernTheme.Style("Bae.DividerLine"), Margin = new Thickness(0, 12, 0, 12) });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var reset = new Button { Content = "모양 기본값", Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetAutomationId(reset, "ResetCalendarAppearance");
            reset.Click += delegate
            {
                foreach (var p in BuiltInWidgetOptions.Calendar.Concat(BuiltInWidgetOptions.Common)) values.Remove(p.Name);
                values.Remove(CalendarOptions.ShowAgenda);
                loading = true;
                showAgendaCheck.IsChecked = false;
                loading = false;
                BuildAppearance();
                changed();
            };
            var close = new Button { Content = "닫기", IsCancel = true, IsDefault = true };
            AutomationProperties.SetAutomationId(close, "CloseCalendarSettings");
            close.Click += delegate { Close(); };
            buttons.Children.Add(reset);
            buttons.Children.Add(close);
            footer.Children.Add(buttons);
            Grid.SetRow(footer, 2);
            layout.Children.Add(footer);

            Content = layout;
            BuildAppearance();
            UpdateAuthUi();

            Loaded += async delegate
            {
                if (service.IsSignedIn) await LoadCalendarsAsync(false);
            };
            Closed += delegate
            {
                closed = true;
                if (loginCts != null) { loginCts.Cancel(); loginCts.Dispose(); loginCts = null; }
                var id = clientIdBox.Text.Trim();
                var secret = clientSecretBox.Password.Trim();
                if (!String.IsNullOrEmpty(id) && !String.IsNullOrEmpty(secret) &&
                    (!String.Equals(id, service.ClientId, StringComparison.Ordinal) || !String.Equals(secret, service.ClientSecret, StringComparison.Ordinal)))
                {
                    try { service.SaveClientConfig(id, secret); }
                    catch { }
                }
            };
        }

        private void LoadJsonClick(object sender, RoutedEventArgs e)
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Google OAuth client_secret.json 선택",
                Filter = "JSON 파일 (*.json)|*.json|모든 파일 (*.*)|*.*",
                CheckFileExists = true
            };
            if (picker.ShowDialog(this) != true) return;
            try
            {
                string json = File.ReadAllText(picker.FileName, Encoding.UTF8);
                if (!GoogleCalendarService.TryParseClientSecretJson(json, out string id, out string secret, out string error))
                {
                    ShowAuthStatus(error, true);
                    return;
                }
                clientIdBox.Text = id;
                clientSecretBox.Password = secret;
                service.SaveClientConfig(id, secret);
                ShowAuthStatus("JSON을 불러왔습니다. 'Google로 로그인'을 눌러 연결하세요.", false);
                UpdateAuthUi();
            }
            catch (Exception error)
            {
                ShowAuthStatus("파일을 읽지 못했습니다: " + error.Message, true);
            }
        }

        private async void SignInClick(object sender, RoutedEventArgs e)
        {
            string id = clientIdBox.Text.Trim();
            string secret = clientSecretBox.Password.Trim();
            if (String.IsNullOrEmpty(id) || String.IsNullOrEmpty(secret))
            {
                oauthExpanded = true;
                UpdateOAuthPanelVisibility();
                ShowAuthStatus("Client ID와 Client Secret을 입력하거나 JSON 파일을 불러와 주세요.", true);
                return;
            }
            loginCts = new CancellationTokenSource();
            signInButton.IsEnabled = false;
            signOutButton.IsEnabled = false;
            cancelSignInButton.Visibility = Visibility.Visible;
            ShowAuthStatus("브라우저에서 Google 로그인을 완료해 주세요…", false);
            try
            {
                var calendars = await service.SignInAsync(id, secret, loginCts.Token);
                if (closed) return;
                if (CalendarOptions.ReadCalendars(values).Count == 0 && calendars.Count > 0)
                {
                    var defaults = calendars.Where(c => c.Selected || c.Primary).Select(c => c.Id).ToList();
                    if (defaults.Count == 0) defaults.Add(calendars[0].Id);
                    CalendarOptions.WriteCalendars(values, defaults);
                }
                oauthExpanded = false;
                RenderCalendarList(calendars);
                ShowAuthStatus("연결 완료 · 캘린더 " + calendars.Count + "개를 불러왔습니다.", false);
                UpdateAuthUi();
                changed();
                syncRequested();
            }
            catch (OperationCanceledException)
            {
                if (!closed) ShowAuthStatus("로그인이 취소되었습니다.", false);
            }
            catch (Exception error)
            {
                if (!closed) ShowAuthStatus(error.Message, true);
            }
            finally
            {
                if (loginCts != null) { loginCts.Dispose(); loginCts = null; }
                if (!closed)
                {
                    signInButton.IsEnabled = true;
                    cancelSignInButton.Visibility = Visibility.Collapsed;
                    UpdateAuthUi();
                }
            }
        }

        private async void SignOutClick(object sender, RoutedEventArgs e)
        {
            signOutButton.IsEnabled = false;
            try
            {
                await service.SignOutAsync(keepClient: true);
                if (closed) return;
                calendarListPanel.Children.Clear();
                calendarChecks.Clear();
                ShowAuthStatus("Google 캘린더 연결을 해제했습니다.", false);
                UpdateAuthUi();
                changed();
                syncRequested();
            }
            catch (Exception error)
            {
                if (!closed) ShowAuthStatus("연결 해제 실패: " + error.Message, true);
            }
            finally
            {
                if (!closed) UpdateAuthUi();
            }
        }

        private async Task LoadCalendarsAsync(bool force)
        {
            if (!service.IsSignedIn) return;
            refreshCalendarsButton.IsEnabled = false;
            try
            {
                IReadOnlyList<GoogleCalendarInfo> list = !force && service.CachedCalendars.Count > 0
                    ? service.CachedCalendars
                    : await service.FetchCalendarListAsync(CancellationToken.None);
                if (closed) return;
                RenderCalendarList(list);
                UpdateAuthUi();
                if (force)
                {
                    if (CalendarOptions.ReadCalendars(values).Count == 0 && list.Count > 0)
                    {
                        var defaults = list.Where(c => c.Selected || c.Primary).Select(c => c.Id).ToList();
                        if (defaults.Count == 0) defaults.Add(list[0].Id);
                        CalendarOptions.WriteCalendars(values, defaults);
                        changed();
                    }
                    syncRequested();
                    ShowAuthStatus("캘린더 목록을 새로고침했습니다(" + list.Count + "개).", false);
                }
            }
            catch (Exception error)
            {
                if (!closed) ShowAuthStatus("캘린더 목록 조회 실패: " + error.Message, true);
            }
            finally
            {
                if (!closed) refreshCalendarsButton.IsEnabled = true;
            }
        }

        private void RenderCalendarList(IReadOnlyList<GoogleCalendarInfo> calendars)
        {
            loading = true;
            calendarListPanel.Children.Clear();
            calendarChecks.Clear();
            var selected = new HashSet<string>(CalendarOptions.ReadCalendars(values), StringComparer.OrdinalIgnoreCase);
            bool useDefaults = selected.Count == 0;

            if (calendars == null || calendars.Count == 0)
            {
                calendarListPanel.Children.Add(new TextBlock
                {
                    Text = "표시할 캘린더가 없습니다.",
                    Style = ModernTheme.Style("Bae.Text.Subtitle"),
                    Margin = new Thickness(0, 4, 0, 4)
                });
                loading = false;
                return;
            }

            foreach (var cal in calendars)
            {
                bool isChecked = useDefaults ? (cal.Selected || cal.Primary) : selected.Contains(cal.Id);
                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(new Ellipse
                {
                    Width = 10,
                    Height = 10,
                    Fill = WidgetParameter.Brush(cal.BackgroundColor) ?? ModernTheme.Brush("Bae.Accent"),
                    Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                string label = cal.Summary;
                if (cal.Primary) label += " (기본)";
                else if (GoogleCalendarService.IsHolidayCalendar(cal)) label += " (공휴일 자동 인식)";
                row.Children.Add(new TextBlock
                {
                    Text = label,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 380,
                    VerticalAlignment = VerticalAlignment.Center
                });
                var check = new CheckBox
                {
                    Content = row,
                    IsChecked = isChecked,
                    Margin = new Thickness(0, 4, 0, 4)
                };
                check.Checked += delegate { SaveSelectedCalendars(); };
                check.Unchecked += delegate { SaveSelectedCalendars(); };
                calendarChecks.Add(Tuple.Create(cal.Id, check));
                calendarListPanel.Children.Add(check);
            }
            loading = false;
        }

        private void SaveSelectedCalendars()
        {
            if (loading) return;
            var ids = calendarChecks.Where(c => c.Item2.IsChecked == true).Select(c => c.Item1).ToList();
            CalendarOptions.WriteCalendars(values, ids);
            changed();
            syncRequested();
        }

        private void UpdateAuthUi()
        {
            bool signedIn = service.IsSignedIn;
            statusDot.Fill = ModernTheme.Brush(signedIn ? "Bae.Success" : "Bae.TextDim");
            authBadge.Text = signedIn
                ? (String.IsNullOrEmpty(service.AccountLabel) ? "연결됨" : service.AccountLabel)
                : "연결 안 됨";
            authSubtext.Text = signedIn
                ? "Google 캘린더 동기화 중"
                : (!String.IsNullOrWhiteSpace(service.ClientId) ? "OAuth 키 저장됨 · 로그인하여 연결" : "OAuth 키를 입력해 연결하세요");

            signInButton.Content = signedIn ? "다시 로그인" : "Google로 로그인";
            signInButton.Style = ModernTheme.Style(signedIn ? (object)typeof(Button) : "AccentButton");
            signInButton.MinWidth = 0;
            signInButton.MinHeight = 26;
            signInButton.Padding = new Thickness(10, 3, 10, 3);
            signInButton.FontSize = 12;

            signOutButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            signOutButton.IsEnabled = signedIn;
            calendarListCard.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
            UpdateOAuthPanelVisibility();
        }

        private void UpdateOAuthPanelVisibility()
        {
            oauthConfigPanel.Visibility = oauthExpanded ? Visibility.Visible : Visibility.Collapsed;
            toggleOAuthButton.Content = oauthExpanded ? "OAuth ▴" : "OAuth ▾";
        }

        private void ShowAuthStatus(string message, bool isError)
        {
            authStatus.Text = message;
            authStatus.Foreground = ModernTheme.Brush(isError ? "Bae.Danger" : "Bae.TextMuted");
            authStatus.Visibility = Visibility.Visible;
        }

        private void BuildAppearance()
        {
            loading = true;
            appearanceRows.Children.Clear();
            var parameters = BuiltInWidgetOptions.Calendar.Concat(BuiltInWidgetOptions.Common).ToArray();
            foreach (var parameter in parameters)
            {
                if (appearanceRows.Children.Count > 0) appearanceRows.Children.Add(new Border { Style = ModernTheme.Style("Bae.DividerLine") });
                appearanceRows.Children.Add(OptionRow(parameter));
            }
            loading = false;
        }

        private string Current(WidgetParameter parameter)
        {
            return values.TryGetValue(parameter.Name, out var val) ? val : parameter.Default;
        }

        private void Set(WidgetParameter parameter, string value)
        {
            if (loading) return;
            values[parameter.Name] = value;
            changed();
        }

        private FrameworkElement OptionRow(WidgetParameter parameter)
        {
            var label = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock { Text = parameter.Label, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
            if (!String.IsNullOrEmpty(parameter.Description))
                label.Children.Add(new TextBlock
                {
                    Text = "ⓘ",
                    Margin = new Thickness(6, 0, 0, 0),
                    Foreground = ModernTheme.Brush("Bae.TextDim"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Cursor = System.Windows.Input.Cursors.Help,
                    ToolTip = new ToolTip { Style = ModernTheme.Style(typeof(ToolTip)), Content = new TextBlock { Text = parameter.Description, TextWrapping = TextWrapping.Wrap, MaxWidth = 260 } }
                });
            var control = OptionControl(parameter);
            AutomationProperties.SetAutomationId(control, "Option_" + parameter.Name);
            AutomationProperties.SetName(control, parameter.Label);
            var row = new Grid { Margin = new Thickness(0, 9, 0, 9) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(label);
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            row.Children.Add(control);
            return row;
        }

        private FrameworkElement OptionControl(WidgetParameter parameter)
        {
            var current = Current(parameter);
            switch (parameter.Type)
            {
                case "bool":
                    var check = new CheckBox { IsChecked = String.Equals(current, "true", StringComparison.OrdinalIgnoreCase) };
                    check.Checked += delegate { Set(parameter, "true"); };
                    check.Unchecked += delegate { Set(parameter, "false"); };
                    return check;
                case "choice":
                    var combo = new ComboBox { Width = 170 };
                    foreach (var choice in parameter.Choices) combo.Items.Add(choice.Key);
                    combo.SelectedIndex = Math.Max(0, parameter.Choices.FindIndex(c => c.Key == current));
                    combo.SelectionChanged += delegate { if (combo.SelectedIndex >= 0) Set(parameter, parameter.Choices[combo.SelectedIndex].Key); };
                    return combo;
                case "color":
                    var swatch = new Border
                    {
                        Width = 22, Height = 22, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1),
                        BorderBrush = ModernTheme.Brush("Bae.BorderHover"),
                        Background = WidgetParameter.Brush(current) ?? Brushes.Transparent, Margin = new Thickness(0, 0, 8, 0)
                    };
                    var colorBox = new TextBox { Width = 110, Text = current };
                    colorBox.TextChanged += delegate
                    {
                        var brush = WidgetParameter.Brush(colorBox.Text.Trim());
                        colorBox.BorderBrush = brush == null ? ModernTheme.Brush("Bae.Danger") : ModernTheme.Brush("Bae.Border");
                        if (brush == null) return;
                        swatch.Background = brush;
                        Set(parameter, colorBox.Text.Trim());
                    };
                    var panel = new StackPanel { Orientation = Orientation.Horizontal };
                    panel.Children.Add(swatch);
                    panel.Children.Add(colorBox);
                    return panel;
                case "number":
                    var numberBox = new TextBox { Width = 110, Text = current };
                    numberBox.TextChanged += delegate
                    {
                        if (Double.TryParse(numberBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
                        {
                            numberBox.BorderBrush = ModernTheme.Brush("Bae.Border");
                            Set(parameter, Math.Max(parameter.Min, Math.Min(parameter.Max, number)).ToString(CultureInfo.InvariantCulture));
                        }
                        else numberBox.BorderBrush = ModernTheme.Brush("Bae.Danger");
                    };
                    return numberBox;
                default:
                    var textBox = new TextBox { Width = 200, Text = current };
                    textBox.TextChanged += delegate { Set(parameter, textBox.Text); };
                    return textBox;
            }
        }

        private static TextBlock FieldLabel(string text)
        {
            return new TextBlock { Text = text, Style = ModernTheme.Style("Bae.Text.Label"), Margin = new Thickness(2, 0, 0, 4) };
        }

        private static Button SmallButton(string label, string id)
        {
            var button = new Button
            {
                Content = label,
                MinWidth = 0,
                MinHeight = 26,
                Padding = new Thickness(10, 3, 10, 3),
                FontSize = 12
            };
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }
    }
}
