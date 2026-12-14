using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AntigravityOS
{
    public class Program
    {
        private static readonly string UserHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        private static readonly string AgyExe = System.IO.Path.Combine(UserHome, @"AppData\Local\agy\bin\agy.exe");
        private static readonly string WtExe = System.IO.Path.Combine(UserHome, @"AppData\Local\Microsoft\WindowsApps\wt.exe");
        private static readonly string DefaultCwd = UserHome;
        private static readonly string ModelConfigFile = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AgyPrompt",
            "model.txt");
        private const string PipeName = "AntigravityPromptPipe";
        private const string MutexName = @"Local\AntigravityPromptDaemon";

        private const int MOD_ALT = 0x0001;
        private const int MOD_NOREPEAT = 0x4000;
        private const int VK_SPACE = 0x20;
        private const int WM_HOTKEY = 0x0312;
        private const int HOTKEY_ID = 1;

        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, int fsModifiers, int vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        [DllImport("user32.dll")]
        private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        [StructLayout(LayoutKind.Sequential)]
        private struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public uint GradientColor;
            public int AnimationId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        private static readonly Regex UuidRegex = new Regex(
            @"\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        [STAThread]
        public static void Main(string[] args)
        {
            bool daemonMode = args.Length > 0 && args[0] == "--daemon";
            string targetPath = (!daemonMode && args.Length > 0) ? args[0] : null;

            if (!daemonMode && TrySendToRunningDaemon(targetPath))
            {
                return;
            }

            Mutex mutex = null;
            if (daemonMode)
            {
                bool createdNew;
                mutex = new Mutex(true, MutexName, out createdNew);
                if (!createdNew)
                {
                    return;
                }
            }

            var app = new Application();
            app.ShutdownMode = daemonMode ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnMainWindowClose;
            var win = new PromptWindow(daemonMode, targetPath);

            if (daemonMode)
            {
                // Initialize HWND once so WM_HOTKEY is registered immediately, then hide
                win.Opacity = 0;
                win.Show();
                win.Hide();
                win.Opacity = 1;
                StartPipeServer(win);
                app.Run();
                GC.KeepAlive(mutex);
            }
            else
            {
                app.MainWindow = win;
                win.Show();
                app.Run();
            }
        }

        private static bool TrySendToRunningDaemon(string targetPath)
        {
            try
            {
                AllowSetForegroundWindow(-1); // ASFW_ANY: let daemon take focus cleanly
                using (var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out))
                {
                    client.Connect(120);
                    using (var writer = new StreamWriter(client, Encoding.UTF8))
                    {
                        writer.WriteLine(targetPath ?? "");
                        writer.Flush();
                    }
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void StartPipeServer(PromptWindow win)
        {
            var ps = new PipeSecurity();
            var curUser = WindowsIdentity.GetCurrent().User;
            if (curUser != null)
            {
                ps.AddAccessRule(new PipeAccessRule(curUser, PipeAccessRights.FullControl, AccessControlType.Allow));
            }

            var thread = new Thread(delegate()
            {
                while (true)
                {
                    try
                    {
                        using (var server = new NamedPipeServerStream(
                            PipeName,
                            PipeDirection.In,
                            1,
                            PipeTransmissionMode.Byte,
                            PipeOptions.None,
                            4096,
                            4096,
                            ps))
                        {
                            server.WaitForConnection();
                            using (var reader = new StreamReader(server, Encoding.UTF8))
                            {
                                string path = reader.ReadLine();
                                string clean = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
                                win.Dispatcher.BeginInvoke((Action)delegate()
                                {
                                    win.OpenWithTarget(clean);
                                });
                            }
                        }
                    }
                    catch
                    {
                        Thread.Sleep(100);
                    }
                }
            });
            thread.IsBackground = true;
            thread.Start();
        }

        public class ModelOption
        {
            public string Id { get; set; }
            public string Label { get; set; }
        }

        public class PromptWindow : Window
        {
            private readonly bool _daemonMode;
            private string _targetPath;
            private bool _busy;
            private string _inlineConvId;
            private bool _continued;
            private int _gen;
            private DateTime _lastOpenedUtc = DateTime.MinValue;
            private DateTime _modelPopupClosedUtc = DateTime.MinValue;
            private IntPtr _hwnd = IntPtr.Zero;
            private string _selectedModel;
            private List<ModelOption> _models = new List<ModelOption>();

            private readonly TextBox _input;
            private readonly TextBlock _hint;
            private readonly Border _chipBorder;
            private readonly TextBlock _chipText;
            private readonly Border _modelBtn;
            private readonly TextBlock _modelBtnText;
            private readonly Popup _modelPopup;
            private readonly StackPanel _modelListPanel;
            private readonly Grid _answerPanel;
            private readonly TextBox _answerBox;
            private readonly TextBlock _copyTxt;
            private readonly TextBlock _sendPhoneTxt;

            public PromptWindow(bool daemonMode, string targetPath)
            {
                _daemonMode = daemonMode;
                _targetPath = targetPath;
                _selectedModel = LoadSavedModel();

                Title = "Antigravity";
                Width = 680;
                SizeToContent = SizeToContent.Height;
                WindowStyle = WindowStyle.None;
                AllowsTransparency = true;
                Background = Brushes.Transparent;
                Topmost = true;
                ShowInTaskbar = false;
                ResizeMode = ResizeMode.NoResize;

                // Outer glass card
                var card = new Border();
                card.CornerRadius = new CornerRadius(0);
                card.BorderThickness = new Thickness(1);
                card.BorderBrush = new SolidColorBrush(Color.FromArgb(48, 255, 255, 255));
                card.Background = new LinearGradientBrush(
                    Color.FromArgb(165, 18, 25, 42),
                    Color.FromArgb(190, 10, 14, 26),
                    new Point(0, 0),
                    new Point(1, 1));
                card.Padding = new Thickness(18, 14, 18, 14);

                var stack = new StackPanel();
                card.Child = stack;

                // Header
                var header = new DockPanel();
                header.Margin = new Thickness(0, 0, 0, 10);
                header.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    if (e.ButtonState == MouseButtonState.Pressed) DragMove();
                };

                var leftBrand = new StackPanel();
                leftBrand.Orientation = Orientation.Horizontal;
                leftBrand.VerticalAlignment = VerticalAlignment.Center;

                var dot = new Ellipse();
                dot.Width = 8;
                dot.Height = 8;
                dot.Fill = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                dot.Margin = new Thickness(0, 0, 8, 0);
                leftBrand.Children.Add(dot);

                var brandLbl = new TextBlock();
                brandLbl.Text = "ANTIGRAVITY";
                brandLbl.Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                brandLbl.FontFamily = new FontFamily("Segoe UI Semibold");
                brandLbl.FontSize = 11;
                leftBrand.Children.Add(brandLbl);

                _chipBorder = new Border();
                _chipBorder.Margin = new Thickness(10, 0, 0, 0);
                _chipBorder.Padding = new Thickness(8, 2, 8, 2);
                _chipBorder.CornerRadius = new CornerRadius(10);
                _chipBorder.Background = new SolidColorBrush(Color.FromArgb(38, 56, 189, 248));
                _chipBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(80, 56, 189, 248));
                _chipBorder.BorderThickness = new Thickness(1);
                _chipBorder.Visibility = Visibility.Collapsed;

                _chipText = new TextBlock();
                _chipText.Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252));
                _chipText.FontFamily = new FontFamily("Segoe UI");
                _chipText.FontSize = 11;
                _chipText.MaxWidth = 340;
                _chipText.TextTrimming = TextTrimming.CharacterEllipsis;
                _chipBorder.Child = _chipText;
                leftBrand.Children.Add(_chipBorder);

                DockPanel.SetDock(leftBrand, Dock.Left);
                header.Children.Add(leftBrand);

                var rightControls = new StackPanel();
                rightControls.Orientation = Orientation.Horizontal;
                rightControls.VerticalAlignment = VerticalAlignment.Center;
                rightControls.HorizontalAlignment = HorizontalAlignment.Right;

                _modelBtn = new Border();
                _modelBtn.Margin = new Thickness(0, 0, 8, 0);
                _modelBtn.CornerRadius = new CornerRadius(9);
                _modelBtn.Padding = new Thickness(9, 2, 9, 2);
                _modelBtn.Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
                _modelBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(35, 255, 255, 255));
                _modelBtn.BorderThickness = new Thickness(1);
                _modelBtn.Cursor = Cursors.Hand;
                _modelBtnText = new TextBlock();
                _modelBtnText.FontFamily = new FontFamily("Segoe UI");
                _modelBtnText.FontSize = 10.5;
                _modelBtnText.Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225));
                _modelBtnText.MaxWidth = 195;
                _modelBtnText.TextTrimming = TextTrimming.CharacterEllipsis;
                _modelBtn.Child = _modelBtnText;
                _modelBtn.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                };
                _modelBtn.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    if (_modelPopup.IsOpen)
                    {
                        _modelPopup.IsOpen = false;
                        return;
                    }
                    if ((DateTime.UtcNow - _modelPopupClosedUtc).TotalMilliseconds < 180)
                    {
                        return;
                    }
                    RebuildModelPopup();
                    _modelPopup.IsOpen = true;
                };
                rightControls.Children.Add(_modelBtn);

                var escBtn = new Border();
                escBtn.CornerRadius = new CornerRadius(9);
                escBtn.Padding = new Thickness(8, 2, 8, 2);
                escBtn.Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
                escBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255));
                escBtn.BorderThickness = new Thickness(1);
                escBtn.Cursor = Cursors.Hand;
                var escTxt = new TextBlock();
                escTxt.Text = "Esc";
                escTxt.FontSize = 10;
                escTxt.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                escBtn.Child = escTxt;
                escBtn.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    Dismiss();
                };
                rightControls.Children.Add(escBtn);

                DockPanel.SetDock(rightControls, Dock.Right);
                header.Children.Add(rightControls);

                _modelListPanel = new StackPanel();
                var modelScroll = new ScrollViewer();
                modelScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                modelScroll.MaxHeight = 260;
                modelScroll.Content = _modelListPanel;

                var popupBorder = new Border();
                popupBorder.CornerRadius = new CornerRadius(10);
                popupBorder.Background = new SolidColorBrush(Color.FromArgb(245, 15, 22, 38));
                popupBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255));
                popupBorder.BorderThickness = new Thickness(1);
                popupBorder.Padding = new Thickness(4);
                popupBorder.MinWidth = 210;
                popupBorder.Child = modelScroll;

                _modelPopup = new Popup();
                _modelPopup.AllowsTransparency = true;
                _modelPopup.StaysOpen = false;
                _modelPopup.PlacementTarget = _modelBtn;
                _modelPopup.Placement = PlacementMode.Bottom;
                _modelPopup.VerticalOffset = 4;
                _modelPopup.Child = popupBorder;
                _modelPopup.Closed += delegate
                {
                    _modelPopupClosedUtc = DateTime.UtcNow;
                };

                stack.Children.Add(header);

                // Input box
                var inputBorder = new Border();
                inputBorder.CornerRadius = new CornerRadius(10);
                inputBorder.Background = new SolidColorBrush(Color.FromArgb(22, 255, 255, 255));
                inputBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(90, 56, 189, 248));
                inputBorder.BorderThickness = new Thickness(1);
                inputBorder.Padding = new Thickness(10, 7, 10, 7);

                _input = new TextBox();
                _input.Background = Brushes.Transparent;
                _input.BorderThickness = new Thickness(0);
                _input.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
                _input.CaretBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                _input.FontFamily = new FontFamily("Segoe UI");
                _input.FontSize = 15;
                _input.PreviewKeyDown += OnInputKeyDown;
                inputBorder.Child = _input;
                stack.Children.Add(inputBorder);

                // Hint
                _hint = new TextBlock();
                _hint.Text = "Enter  Quick answer   •   Ctrl+Enter  Terminal";
                _hint.Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184));
                _hint.FontFamily = new FontFamily("Segoe UI");
                _hint.FontSize = 11;
                _hint.Margin = new Thickness(2, 9, 0, 0);
                stack.Children.Add(_hint);

                // Answer area
                _answerPanel = new Grid();
                _answerPanel.Visibility = Visibility.Collapsed;
                _answerPanel.Margin = new Thickness(0, 10, 0, 0);
                _answerPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(250) });
                _answerPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var ansBorder = new Border();
                ansBorder.CornerRadius = new CornerRadius(10);
                ansBorder.Background = new SolidColorBrush(Color.FromArgb(120, 8, 12, 22));
                ansBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
                ansBorder.BorderThickness = new Thickness(1);
                ansBorder.Padding = new Thickness(10);

                _answerBox = new TextBox();
                _answerBox.Background = Brushes.Transparent;
                _answerBox.BorderThickness = new Thickness(0);
                _answerBox.Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                _answerBox.FontFamily = new FontFamily("Consolas");
                _answerBox.FontSize = 12.5;
                _answerBox.TextWrapping = TextWrapping.Wrap;
                _answerBox.IsReadOnly = true;
                _answerBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                ansBorder.Child = _answerBox;
                Grid.SetRow(ansBorder, 0);
                _answerPanel.Children.Add(ansBorder);

                var btnRow = new StackPanel();
                btnRow.Orientation = Orientation.Horizontal;
                btnRow.HorizontalAlignment = HorizontalAlignment.Right;
                btnRow.Margin = new Thickness(0, 10, 0, 0);

                var copyBtn = new Border();
                copyBtn.Margin = new Thickness(0, 0, 8, 0);
                copyBtn.Padding = new Thickness(12, 6, 12, 6);
                copyBtn.CornerRadius = new CornerRadius(14);
                copyBtn.Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
                copyBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255));
                copyBtn.BorderThickness = new Thickness(1);
                copyBtn.Cursor = Cursors.Hand;
                _copyTxt = new TextBlock();
                _copyTxt.Text = "Copy Answer";
                _copyTxt.Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                _copyTxt.FontFamily = new FontFamily("Segoe UI Semibold");
                _copyTxt.FontSize = 12;
                copyBtn.Child = _copyTxt;
                copyBtn.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    CopyAnswer();
                };
                btnRow.Children.Add(copyBtn);

                var sendBtn = new Border();
                sendBtn.Margin = new Thickness(0, 0, 8, 0);
                sendBtn.Padding = new Thickness(12, 6, 12, 6);
                sendBtn.CornerRadius = new CornerRadius(14);
                sendBtn.Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
                sendBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255));
                sendBtn.BorderThickness = new Thickness(1);
                sendBtn.Cursor = Cursors.Hand;
                _sendPhoneTxt = new TextBlock();
                _sendPhoneTxt.Text = "Send to Phone";
                _sendPhoneTxt.Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                _sendPhoneTxt.FontFamily = new FontFamily("Segoe UI Semibold");
                _sendPhoneTxt.FontSize = 12;
                sendBtn.Child = _sendPhoneTxt;
                sendBtn.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    SendAnswerToPhone();
                };
                btnRow.Children.Add(sendBtn);

                var btn = new Border();
                btn.Padding = new Thickness(14, 6, 14, 6);
                btn.CornerRadius = new CornerRadius(14);
                btn.Background = new SolidColorBrush(Color.FromArgb(180, 37, 99, 235));
                btn.BorderBrush = new SolidColorBrush(Color.FromArgb(120, 56, 189, 248));
                btn.BorderThickness = new Thickness(1);
                btn.Cursor = Cursors.Hand;
                var btnTxt = new TextBlock();
                btnTxt.Text = "Continue in Terminal  →";
                btnTxt.Foreground = Brushes.White;
                btnTxt.FontFamily = new FontFamily("Segoe UI Semibold");
                btnTxt.FontSize = 12;
                btn.Child = btnTxt;
                btn.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                {
                    e.Handled = true;
                    ContinueInTerminal();
                };
                btnRow.Children.Add(btn);

                Grid.SetRow(btnRow, 1);
                _answerPanel.Children.Add(btnRow);

                stack.Children.Add(_answerPanel);

                Content = card;
                UpdateModelButtonText();
                UpdateTargetChip();
                PositionWindow();
                StartRefreshModels();

                SourceInitialized += OnSourceInitialized;
                Deactivated += OnDeactivated;
                PreviewKeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.Key == Key.Escape)
                    {
                        e.Handled = true;
                        if (_modelPopup.IsOpen)
                        {
                            _modelPopup.IsOpen = false;
                        }
                        else
                        {
                            Dismiss();
                        }
                    }
                };
            }

            private void OnSourceInitialized(object sender, EventArgs e)
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                var source = HwndSource.FromHwnd(_hwnd);
                if (source != null)
                {
                    source.AddHook(WndProc);
                }

                ApplyGlass();

                if (_daemonMode)
                {
                    if (!RegisterHotKey(_hwnd, HOTKEY_ID, MOD_ALT | MOD_NOREPEAT, VK_SPACE))
                    {
                        var retryTimer = new System.Windows.Threading.DispatcherTimer();
                        retryTimer.Interval = TimeSpan.FromMilliseconds(500);
                        int attempts = 0;
                        retryTimer.Tick += delegate
                        {
                            attempts++;
                            if (RegisterHotKey(_hwnd, HOTKEY_ID, MOD_ALT | MOD_NOREPEAT, VK_SPACE) || attempts >= 10)
                            {
                                retryTimer.Stop();
                            }
                        };
                        retryTimer.Start();
                    }
                }
                else
                {
                    FocusInput();
                }
            }

            private void ApplyGlass()
            {
                if (_hwnd == IntPtr.Zero) return;
                int dark = 1;
                DwmSetWindowAttribute(_hwnd, 20, ref dark, sizeof(int));
                int cornerPref = 1; // DWMWCP_DONOTROUND
                DwmSetWindowAttribute(_hwnd, 33, ref cornerPref, sizeof(int));

                var accent = new AccentPolicy();
                accent.AccentState = 4; // ACCENT_ENABLE_ACRYLICBLURBEHIND
                accent.AccentFlags = 2;
                accent.GradientColor = 0x661C120B;
                int size = Marshal.SizeOf(accent);
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(accent, ptr, false);
                    var data = new WindowCompositionAttributeData();
                    data.Attribute = 19; // WCA_ACCENT_POLICY
                    data.SizeOfData = size;
                    data.Data = ptr;
                    SetWindowCompositionAttribute(_hwnd, ref data);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }

            private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
            {
                if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
                {
                    handled = true;
                    if (IsVisible) Dismiss();
                    else OpenWithTarget(null);
                }
                return IntPtr.Zero;
            }

            public void OpenWithTarget(string targetPath)
            {
                if (targetPath == "__TOGGLE__")
                {
                    if (IsVisible) { Dismiss(); return; }
                    targetPath = null;
                }
                _gen++;
                _lastOpenedUtc = DateTime.UtcNow;
                _targetPath = targetPath;
                _inlineConvId = null;
                _continued = false;
                _busy = false;
                _input.Text = "";
                _answerBox.Text = "";
                _copyTxt.Text = "Copy Answer";
                _sendPhoneTxt.Text = "Send to Phone";
                _answerPanel.Visibility = Visibility.Collapsed;
                _hint.Text = "Enter  Quick answer   •   Ctrl+Enter  Terminal";
                UpdateTargetChip();
                PositionWindow();
                Show();
                ApplyGlass();
                FocusInput();
            }

            private void FocusInput()
            {
                if (_hwnd != IntPtr.Zero) SetForegroundWindow(_hwnd);
                Activate();
                _input.Focus();
                Keyboard.Focus(_input);
            }

            private void PositionWindow()
            {
                Left = (SystemParameters.PrimaryScreenWidth - Width) / 2.0;
                Top = Math.Max(80.0, SystemParameters.PrimaryScreenHeight * 0.22);
            }

            private void UpdateTargetChip()
            {
                if (!string.IsNullOrEmpty(_targetPath))
                {
                    string trimmed = _targetPath.TrimEnd('\\', '/');
                    string name = System.IO.Path.GetFileName(trimmed);
                    _chipText.Text = string.IsNullOrEmpty(name) ? _targetPath : name;
                    _chipBorder.Visibility = Visibility.Visible;
                }
                else
                {
                    _chipBorder.Visibility = Visibility.Collapsed;
                }
            }

            private void StartRefreshModels()
            {
                var t = new Thread(delegate()
                {
                    List<ModelOption> fetched = FetchAvailableModels();
                    if (fetched.Count > 0)
                    {
                        Dispatcher.BeginInvoke((Action)delegate()
                        {
                            _models = fetched;
                            UpdateModelButtonText();
                        });
                    }
                });
                t.IsBackground = true;
                t.Start();
            }

            private void UpdateModelButtonText()
            {
                if (string.IsNullOrEmpty(_selectedModel))
                {
                    _modelBtnText.Text = "Default ▾";
                    return;
                }
                string label = _selectedModel;
                foreach (ModelOption m in _models)
                {
                    if (string.Equals(m.Id, _selectedModel, StringComparison.OrdinalIgnoreCase))
                    {
                        label = m.Label;
                        break;
                    }
                }
                _modelBtnText.Text = label + " ▾";
            }

            private void RebuildModelPopup()
            {
                _modelListPanel.Children.Clear();
                var items = new List<ModelOption>();
                items.Add(new ModelOption { Id = "", Label = "Default" });
                bool foundSelected = string.IsNullOrEmpty(_selectedModel);
                foreach (ModelOption m in _models)
                {
                    items.Add(m);
                    if (string.Equals(m.Id, _selectedModel, StringComparison.OrdinalIgnoreCase))
                    {
                        foundSelected = true;
                    }
                }
                if (!foundSelected)
                {
                    items.Add(new ModelOption { Id = _selectedModel, Label = _selectedModel });
                }

                foreach (ModelOption opt in items)
                {
                    bool isSelected = string.Equals(opt.Id ?? "", _selectedModel ?? "", StringComparison.OrdinalIgnoreCase);
                    var itemBorder = new Border();
                    itemBorder.CornerRadius = new CornerRadius(6);
                    itemBorder.Padding = new Thickness(10, 6, 10, 6);
                    itemBorder.Cursor = Cursors.Hand;
                    itemBorder.Background = isSelected
                        ? new SolidColorBrush(Color.FromArgb(45, 56, 189, 248))
                        : Brushes.Transparent;

                    var row = new DockPanel();
                    var checkTxt = new TextBlock();
                    checkTxt.Text = isSelected ? "✓ " : "   ";
                    checkTxt.FontFamily = new FontFamily("Segoe UI Semibold");
                    checkTxt.FontSize = 11.5;
                    checkTxt.Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248));
                    DockPanel.SetDock(checkTxt, Dock.Left);
                    row.Children.Add(checkTxt);

                    var lblTxt = new TextBlock();
                    lblTxt.Text = opt.Label;
                    lblTxt.FontFamily = new FontFamily("Segoe UI");
                    lblTxt.FontSize = 11.5;
                    lblTxt.Foreground = isSelected
                        ? Brushes.White
                        : new SolidColorBrush(Color.FromRgb(226, 232, 240));
                    row.Children.Add(lblTxt);

                    itemBorder.Child = row;
                    itemBorder.MouseEnter += delegate
                    {
                        if (!isSelected) itemBorder.Background = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255));
                    };
                    itemBorder.MouseLeave += delegate
                    {
                        itemBorder.Background = isSelected
                            ? new SolidColorBrush(Color.FromArgb(45, 56, 189, 248))
                            : Brushes.Transparent;
                    };
                    string chosenId = opt.Id ?? "";
                    itemBorder.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
                    {
                        e.Handled = true;
                        _selectedModel = chosenId;
                        SaveSavedModel(_selectedModel);
                        UpdateModelButtonText();
                        _modelPopup.IsOpen = false;
                        FocusInput();
                    };
                    _modelListPanel.Children.Add(itemBorder);
                }
            }

            private void OnDeactivated(object sender, EventArgs e)
            {
                if (!IsVisible || _busy || _answerPanel.Visibility == Visibility.Visible || _modelPopup.IsOpen) return;
                if ((DateTime.UtcNow - _lastOpenedUtc).TotalMilliseconds < 350) return;
                Dismiss();
            }

            private void OnInputKeyDown(object sender, KeyEventArgs e)
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                string prompt = _input.Text.Trim();
                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
                if (ctrl && string.IsNullOrEmpty(prompt) && !string.IsNullOrEmpty(_inlineConvId))
                {
                    ContinueInTerminal();
                    return;
                }
                if (string.IsNullOrEmpty(prompt) && string.IsNullOrEmpty(_targetPath)) return;

                if (ctrl)
                {
                    LaunchInteractive(prompt);
                    Dismiss();
                }
                else
                {
                    StartInline(prompt);
                }
            }

            private void StartInline(string prompt)
            {
                if (_busy) return;
                _busy = true;
                _copyTxt.Text = "Copy Answer";
                _sendPhoneTxt.Text = "Send to Phone";
                _hint.Text = "Thinking...";
                _answerBox.Text = "Running Antigravity...";
                _answerPanel.Visibility = Visibility.Visible;

                string target = _targetPath;
                string model = _selectedModel;
                string existingConv = _inlineConvId;
                int myGen = _gen;
                var t = new Thread(delegate()
                {
                    string cwd;
                    List<string> args = BuildAgyArgs(prompt, target, model, out cwd);
                    string promptText = args[args.Count - 1];
                    args.RemoveAt(args.Count - 1);

                    HashSet<string> beforeIds = string.IsNullOrEmpty(existingConv) ? ListConversationIds() : new HashSet<string>();
                    var fullArgs = new List<string>(args);
                    if (!string.IsNullOrEmpty(existingConv))
                    {
                        fullArgs.Add("--conversation");
                        fullArgs.Add(existingConv);
                    }
                    fullArgs.Add("-p");
                    fullArgs.Add(promptText);

                    string output = RunAgyPrint(cwd, fullArgs);
                    string newConv = existingConv;
                    if (string.IsNullOrEmpty(newConv))
                    {
                        var afterIds = ListConversationIds();
                        afterIds.ExceptWith(beforeIds);
                        if (afterIds.Count == 1)
                        {
                            foreach (string id in afterIds) { newConv = id; break; }
                        }
                    }

                    Dispatcher.BeginInvoke((Action)delegate()
                    {
                        if (myGen != _gen)
                        {
                            if (string.IsNullOrEmpty(existingConv) && !string.IsNullOrEmpty(newConv))
                            {
                                DeleteConversation(newConv);
                            }
                            return;
                        }
                        _busy = false;
                        _inlineConvId = newConv;
                        _hint.Text = "Enter  Re-run   •   Ctrl+Enter  Terminal   •   Esc  Close";
                        _answerBox.Text = output;
                    });
                });
                t.IsBackground = true;
                t.Start();
            }

            private void CopyAnswer()
            {
                string msg = (_answerBox.Text ?? "").Trim();
                if (string.IsNullOrEmpty(msg)) return;
                try
                {
                    Clipboard.SetText(msg);
                    _copyTxt.Text = "Copied ✓";
                }
                catch
                {
                    _copyTxt.Text = "Copy Failed";
                }
            }

            private void SendAnswerToPhone()
            {
                string msg = (_answerBox.Text ?? "").Trim();
                if (string.IsNullOrEmpty(msg)) return;
                _sendPhoneTxt.Text = "Sending...";
                var t = new Thread(delegate()
                {
                    bool ok = PostNotifyPhone("Antigravity (" + Environment.MachineName + ")", msg);
                    Dispatcher.BeginInvoke((Action)delegate()
                    {
                        _sendPhoneTxt.Text = ok ? "Sent ✓" : "Send Failed";
                    });
                });
                t.IsBackground = true;
                t.Start();
            }

            private void ContinueInTerminal()
            {
                _continued = true;
                string flag = !string.IsNullOrEmpty(_inlineConvId)
                    ? "--remote-control --conversation " + PsQuote(_inlineConvId)
                    : "--remote-control --continue";
                if (!string.IsNullOrEmpty(_selectedModel))
                {
                    flag += " --model " + PsQuote(_selectedModel);
                }
                string psCmd = "& " + PsQuote(AgyExe) + " " + flag;
                OpenTerminal(DefaultCwd, psCmd);
                Dismiss();
            }

            private void LaunchInteractive(string prompt)
            {
                string cwd;
                List<string> args = BuildAgyArgs(prompt, _targetPath, _selectedModel, out cwd);
                string promptText = args[args.Count - 1];
                args.RemoveAt(args.Count - 1);

                var sb = new StringBuilder();
                sb.Append("& ").Append(PsQuote(AgyExe)).Append(" --remote-control");
                foreach (string a in args) sb.Append(" ").Append(PsQuote(a));
                if (!string.IsNullOrEmpty(promptText)) sb.Append(" -i ").Append(PsQuote(promptText));
                OpenTerminal(cwd, sb.ToString());
            }

            private void Dismiss()
            {
                _gen++;
                _modelPopup.IsOpen = false;
                if (!string.IsNullOrEmpty(_inlineConvId) && !_continued)
                {
                    DeleteConversation(_inlineConvId);
                }
                _inlineConvId = null;
                _continued = false;
                _busy = false;

                if (_daemonMode)
                {
                    Hide();
                }
                else
                {
                    Close();
                }
            }

            protected override void OnClosed(EventArgs e)
            {
                if (_daemonMode && _hwnd != IntPtr.Zero)
                {
                    UnregisterHotKey(_hwnd, HOTKEY_ID);
                }
                base.OnClosed(e);
            }
        }

        private static string PsQuote(string s)
        {
            return "'" + s.Replace("'", "''") + "'";
        }

        private static string LoadSavedModel()
        {
            try
            {
                if (File.Exists(ModelConfigFile))
                {
                    return File.ReadAllText(ModelConfigFile, Encoding.UTF8).Trim();
                }
            }
            catch { }
            return "";
        }

        private static void SaveSavedModel(string modelId)
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(ModelConfigFile);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(ModelConfigFile, (modelId ?? "").Trim(), Encoding.UTF8);
            }
            catch { }
        }

        private static List<ModelOption> FetchAvailableModels()
        {
            var models = new List<ModelOption>();
            try
            {
                var psi = new ProcessStartInfo(AgyExe, "models");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                using (var p = Process.Start(psi))
                {
                    string text = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(10000);
                    foreach (string rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        int tab = rawLine.IndexOf('\t');
                        if (tab > 0)
                        {
                            string id = rawLine.Substring(0, tab).Trim();
                            string label = rawLine.Substring(tab + 1).Trim();
                            if (!string.IsNullOrEmpty(id))
                            {
                                models.Add(new ModelOption { Id = id, Label = string.IsNullOrEmpty(label) ? id : label });
                            }
                        }
                    }
                }
            }
            catch { }
            return models;
        }

        private static List<string> BuildAgyArgs(string prompt, string targetPath, string model, out string cwd)
        {
            cwd = DefaultCwd;
            var args = new List<string>();
            if (!string.IsNullOrEmpty(model))
            {
                args.Add("--model");
                args.Add(model);
            }
            if (!string.IsNullOrEmpty(targetPath) && (File.Exists(targetPath) || Directory.Exists(targetPath)))
            {
                if (Directory.Exists(targetPath))
                {
                    cwd = targetPath;
                    args.Add("--add-dir");
                    args.Add(targetPath);
                    prompt = string.IsNullOrEmpty(prompt)
                        ? "Help me with the folder " + targetPath
                        : "In folder " + PsQuote(targetPath) + ": " + prompt;
                }
                else
                {
                    string dir = System.IO.Path.GetDirectoryName(targetPath);
                    cwd = string.IsNullOrEmpty(dir) ? DefaultCwd : dir;
                    args.Add("--add-dir");
                    args.Add(cwd);
                    prompt = string.IsNullOrEmpty(prompt)
                        ? "Inspect " + targetPath + " and tell me what it is or how you can help with it."
                        : "Regarding file " + targetPath + ": " + prompt;
                }
            }
            args.Add(prompt ?? "");
            return args;
        }

        private static string QuoteCliArgs(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (string a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                string escaped = Regex.Replace(a, @"(\\*)" + "\"", "$1$1\\\"");
                escaped = Regex.Replace(escaped, @"(\\+)$", "$1$1");
                sb.Append('"').Append(escaped).Append('"');
            }
            return sb.ToString();
        }

        private static string RunAgyPrint(string cwd, List<string> args)
        {
            try
            {
                var psi = new ProcessStartInfo(AgyExe, QuoteCliArgs(args));
                psi.WorkingDirectory = cwd;
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                psi.StandardErrorEncoding = Encoding.UTF8;
                using (var p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd().Trim();
                    string stderr = p.StandardError.ReadToEnd().Trim();
                    p.WaitForExit(120000);
                    if (!string.IsNullOrEmpty(stdout)) return stdout;
                    if (!string.IsNullOrEmpty(stderr)) return stderr;
                    return "(No output)";
                }
            }
            catch (Exception ex)
            {
                return "Error: " + ex.Message;
            }
        }

        private static HashSet<string> ListConversationIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var psi = new ProcessStartInfo(AgyExe, "conversations list");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.StandardOutputEncoding = Encoding.UTF8;
                using (var p = Process.Start(psi))
                {
                    string text = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(10000);
                    foreach (Match m in UuidRegex.Matches(text))
                    {
                        ids.Add(m.Value);
                    }
                }
            }
            catch { }
            return ids;
        }

        private static void DeleteConversation(string convId)
        {
            if (string.IsNullOrEmpty(convId) || !Regex.IsMatch(convId, @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"))
            {
                return;
            }
            try
            {
                var args = new List<string> { "conversations", "clean", "--yes", convId };
                var psi = new ProcessStartInfo(AgyExe, QuoteCliArgs(args));
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                Process.Start(psi);
            }
            catch { }
        }

        private static string JsonEscape(string s)
        {
            return (s ?? "")
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", "\\r")
                .Replace("\n", "\\n")
                .Replace("\t", "\\t");
        }

        private static bool PostNotifyPhone(string title, string message)
        {
            try
            {
                string notifyUrl = Environment.GetEnvironmentVariable("AGY_NOTIFY_URL");
                if (string.IsNullOrWhiteSpace(notifyUrl))
                {
                    string baseUrl = Environment.GetEnvironmentVariable("AGY_BRIDGE_URL");
                    if (string.IsNullOrWhiteSpace(baseUrl)) return false;
                    notifyUrl = baseUrl.TrimEnd('/') + "/notify/phone";
                }
                var req = (HttpWebRequest)WebRequest.Create(notifyUrl);
                req.Method = "POST";
                req.ContentType = "application/json";
                req.Timeout = 5000;
                string json = "{\"title\":\"" + JsonEscape(title) + "\",\"message\":\"" + JsonEscape(message) + "\"}";
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    return (int)resp.StatusCode == 200;
                }
            }
            catch
            {
                return false;
            }
        }

        private static string SafeWtCwd(string cwd)
        {
            try
            {
                string full = System.IO.Path.GetFullPath(string.IsNullOrEmpty(cwd) ? DefaultCwd : cwd);
                if (full.IndexOf('"') >= 0 || full.IndexOf(';') >= 0 || full.IndexOf('\r') >= 0 || full.IndexOf('\n') >= 0 || !Directory.Exists(full))
                {
                    return DefaultCwd;
                }
                return full;
            }
            catch
            {
                return DefaultCwd;
            }
        }

        private static void OpenTerminal(string cwd, string psCommand)
        {
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(psCommand));
            string safeCwd = SafeWtCwd(cwd);
            if (File.Exists(WtExe))
            {
                var wtArgs = new List<string> { "-d", safeCwd, "powershell.exe", "-NoLogo", "-NoExit", "-EncodedCommand", encoded };
                Process.Start(WtExe, QuoteCliArgs(wtArgs));
            }
            else
            {
                var psArgs = new List<string> { "-NoLogo", "-NoExit", "-EncodedCommand", encoded };
                var psi = new ProcessStartInfo("powershell.exe", QuoteCliArgs(psArgs));
                psi.WorkingDirectory = safeCwd;
                Process.Start(psi);
            }
        }
    }
}
