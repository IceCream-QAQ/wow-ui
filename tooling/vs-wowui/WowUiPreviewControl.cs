using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WowUI.VisualStudio
{
    /// <summary>
    /// Snapshot of toolbar selections preserved when the user closes and later reopens the Live Preview panel
    /// within the same editor tab.
    /// </summary>
    public sealed class WowUiPreviewUiSnapshot
    {
        public string ThemeSelection { get; set; } = "auto (VS)";
        public string PrimarySelection { get; set; } = "Default (#1677FF)";
        public string ViewportSelection { get; set; } = "Auto Fit";
        public bool InspectEnabled { get; set; }
        public bool PropsExpanded { get; set; }
        public bool StaticOnly { get; set; }
    }

    /// <summary>
    /// Native WPF interactive preview surface hosted inside the Visual Studio <c>.wowui</c> editor split margin.
    /// Zero external UI runtime dependencies; renders lossless frames from <see cref="WowUiPreviewHostClient"/>
    /// and forwards pointer, wheel, keyboard, theme, viewport, scenario, layout split, and inspect interactions.
    /// </summary>
    public sealed class WowUiPreviewControl : UserControl, IDisposable
    {
        private static readonly SolidColorBrush LiveBgBrush = CreateFrozenBrush(Color.FromArgb(48, 82, 196, 26));
        private static readonly SolidColorBrush LiveBorderBrush = CreateFrozenBrush(Color.FromArgb(128, 82, 196, 26));
        private static readonly SolidColorBrush LiveFgBrush = CreateFrozenBrush(Color.FromRgb(115, 209, 61));
        private static readonly SolidColorBrush HotBgBrush = CreateFrozenBrush(Color.FromArgb(48, 19, 194, 194));
        private static readonly SolidColorBrush HotBorderBrush = CreateFrozenBrush(Color.FromArgb(128, 19, 194, 194));
        private static readonly SolidColorBrush HotFgBrush = CreateFrozenBrush(Color.FromRgb(54, 207, 201));
        private static readonly SolidColorBrush StaticBgBrush = CreateFrozenBrush(Color.FromArgb(48, 250, 173, 20));
        private static readonly SolidColorBrush StaticBorderBrush = CreateFrozenBrush(Color.FromArgb(128, 250, 173, 20));
        private static readonly SolidColorBrush StaticFgBrush = CreateFrozenBrush(Color.FromRgb(255, 197, 61));
        private static readonly SolidColorBrush BuildBgBrush = CreateFrozenBrush(Color.FromArgb(48, 22, 119, 255));
        private static readonly SolidColorBrush BuildBorderBrush = CreateFrozenBrush(Color.FromArgb(128, 22, 119, 255));
        private static readonly SolidColorBrush BuildFgBrush = CreateFrozenBrush(Color.FromRgb(105, 177, 255));
        private static readonly SolidColorBrush BoxBorderFillBrush = CreateFrozenBrush(Color.FromArgb(38, 250, 173, 20));
        private static readonly SolidColorBrush BoxBorderStrokeBrush = CreateFrozenBrush(Color.FromArgb(225, 22, 119, 255));
        private static readonly SolidColorBrush BoxPaddingFillBrush = CreateFrozenBrush(Color.FromArgb(44, 82, 196, 26));
        private static readonly SolidColorBrush BoxContentFillBrush = CreateFrozenBrush(Color.FromArgb(52, 22, 119, 255));
        private static readonly SolidColorBrush BoxContentStrokeBrush = CreateFrozenBrush(Color.FromArgb(190, 22, 119, 255));
        private static readonly SolidColorBrush PropModifiedBarBrush = CreateFrozenBrush(Color.FromRgb(22, 119, 255));
        private static readonly SolidColorBrush PropModifiedBgBrush = CreateFrozenBrush(Color.FromArgb(18, 22, 119, 255));
        private static readonly SolidColorBrush PropTransparentBrush = CreateFrozenBrush(Colors.Transparent);

        private static SolidColorBrush CreateFrozenBrush(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private readonly string _sessionId = "vs-" + Guid.NewGuid().ToString("N");
        private readonly WowUiPreviewHostClient _client = new WowUiPreviewHostClient();
        private readonly WowUiPreviewOptions _options = new WowUiPreviewOptions();

        private readonly ResourceDictionary _themeResources;
        private readonly Border _modeBadge;
        private readonly TextBlock _modeBadgeText;
        private readonly ComboBox _themeCombo;
        private readonly ComboBox _primaryCombo;
        private readonly ComboBox _viewportCombo;
        private readonly ComboBox _scenarioCombo;
        private readonly ToggleButton _inspectToggle;
        private readonly ToggleButton _propsToggle;
        private readonly ToggleButton _modeToggle;
        private readonly Button _rebuildButton;
        private readonly TextBlock _metricsText;
        private readonly ToggleButton _splitVerticalButton;
        private readonly ToggleButton _splitHorizontalButton;
        private readonly Button _swapPanesButton;
        private readonly Button _closeButton;
        private readonly ScrollViewer _scroller;
        private readonly Border _propsDrawer;
        private readonly TextBox _propsFilterBox;
        private readonly StackPanel _propsItemsPanel;
        private readonly System.Windows.Threading.DispatcherTimer _propDebounceTimer;
        private readonly Dictionary<string, PropRowHandles> _propRowsByName = new Dictionary<string, PropRowHandles>(StringComparer.Ordinal);
        private readonly Image _frameImage;
        private readonly Border _inspectBorderBox;
        private readonly Border _inspectPaddingBox;
        private readonly Border _inspectContentBox;
        private readonly Border _inspectHud;
        private readonly TextBlock _inspectHudText;
        private readonly ListBox _diagnosticsList;
        private readonly TextBlock _statusText;
        private readonly System.Windows.Threading.DispatcherTimer _resizeDebounce;

        private string _filePath = string.Empty;
        private string _latestSource = string.Empty;
        private int _logicalWidth = 960;
        private int _logicalHeight = 640;
        private bool _autoFitViewport = true;
        private bool _ideIsDark = true;
        private bool _followIdeTheme = true;
        private bool _updatingControls;
        private bool _started;
        private bool _disposed;
        private bool _hostDragging;
        private WowUiPreviewDock _activeDock = WowUiPreviewDock.Right;
        private DateTime _lastMoveSentUtc = DateTime.MinValue;
        private long _lastAppliedFrameSequence;
        private string _lastScenarioKey = string.Empty;
        private string _lastDiagnosticsKey = string.Empty;
        private string _lastPropsSchemaKey = string.Empty;
        private WowUiPreviewProp[] _latestProps = Array.Empty<WowUiPreviewProp>();
        private string? _pendingDebouncedPropName;
        private string _pendingDebouncedPropValue = string.Empty;
        private bool _updatingPropEditors;

        // Latest-wins in-flight coalescing so rapid typing, resizing, or mouse moves never back up PreviewHost
        private bool _updateInFlight;
        private bool _hasPendingUpdate;
        private string _pendingUpdateSource = string.Empty;
        private bool _pendingUpdateRebuild;
        private bool _optionsInFlight;
        private bool _hasPendingOptions;
        private bool _moveInFlight;
        private bool _hasPendingMove;
        private float _pendingMoveX;
        private float _pendingMoveY;
        private float _lastSentMoveX = float.NaN;
        private float _lastSentMoveY = float.NaN;

        public event EventHandler<WowUiPreviewSourceLocation>? RevealSourceRequested;
        public event EventHandler<WowUiPreviewDock>? DockChangeRequested;
        public event EventHandler? SwapPanesRequested;
        public event EventHandler? CloseRequested;

        public WowUiPreviewControl(bool initialIdeIsDark = true, Color? editorBackground = null)
        {
            _ideIsDark = initialIdeIsDark;
            _options.Theme = initialIdeIsDark ? "dark" : "light";
            _options.VectorInspectOverlay = true;
            _themeResources = WowUiVsTheme.CreateResourceDictionary(initialIdeIsDark, editorBackground);
            Resources.MergedDictionaries.Add(_themeResources);

            SetResourceReference(BackgroundProperty, "WowBgBase");
            SetResourceReference(ForegroundProperty, "WowFgPrimary");
            HorizontalAlignment = HorizontalAlignment.Stretch;
            VerticalAlignment = VerticalAlignment.Stretch;
            AutomationProperties.SetAutomationId(this, "WowUiPreviewControlRoot");
            AutomationProperties.SetName(this, "WowUI Live Preview");

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Top toolbar: left wrapping preview options + right always-pinned split layout & close controls
            var toolbarGrid = new Grid();
            toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            toolbarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var toolbar = new WrapPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8, 4, 4, 4),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(toolbar, 0);
            toolbarGrid.Children.Add(toolbar);

            var layoutCluster = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(4, 6, 8, 6)
            };

            var clusterSepLeft = new Border
            {
                Width = 1,
                Height = 16,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            clusterSepLeft.SetResourceReference(Border.BackgroundProperty, "WowBorder");
            layoutCluster.Children.Add(clusterSepLeft);

            _splitVerticalButton = new ToggleButton
            {
                Content = WowUiVsTheme.CreateSplitVerticalIcon(14),
                Margin = new Thickness(0, 0, 2, 0),
                ToolTip = "Side-by-Side Split (左右分屏)",
                IsChecked = true
            };
            AutomationProperties.SetAutomationId(_splitVerticalButton, "WowUiSplitVerticalButton");
            AutomationProperties.SetName(_splitVerticalButton, "Side-by-Side Split");
            _splitVerticalButton.SetResourceReference(FrameworkElement.StyleProperty, "WowIconToggleButtonStyle");
            layoutCluster.Children.Add(_splitVerticalButton);

            _splitHorizontalButton = new ToggleButton
            {
                Content = WowUiVsTheme.CreateSplitHorizontalIcon(14),
                Margin = new Thickness(0, 0, 2, 0),
                ToolTip = "Top-Bottom Split (上下分屏)",
                IsChecked = false
            };
            AutomationProperties.SetAutomationId(_splitHorizontalButton, "WowUiSplitHorizontalButton");
            AutomationProperties.SetName(_splitHorizontalButton, "Top-Bottom Split");
            _splitHorizontalButton.SetResourceReference(FrameworkElement.StyleProperty, "WowIconToggleButtonStyle");
            layoutCluster.Children.Add(_splitHorizontalButton);

            _splitVerticalButton.Click += (_, _) =>
            {
                if (_updatingControls || _disposed) return;
                _splitVerticalButton.IsChecked = true;
                _splitHorizontalButton.IsChecked = false;
                DockChangeRequested?.Invoke(this, WowUiPreviewLayoutPreferences.ToVerticalSplit(_activeDock));
            };
            _splitHorizontalButton.Click += (_, _) =>
            {
                if (_updatingControls || _disposed) return;
                _splitHorizontalButton.IsChecked = true;
                _splitVerticalButton.IsChecked = false;
                DockChangeRequested?.Invoke(this, WowUiPreviewLayoutPreferences.ToHorizontalSplit(_activeDock));
            };

            _swapPanesButton = new Button
            {
                Content = WowUiVsTheme.CreateSwapPanesIcon(verticalAxis: false, size: 14),
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = "Swap Left / Right Panes (左右互换视图)"
            };
            AutomationProperties.SetAutomationId(_swapPanesButton, "WowUiSwapPanesButton");
            AutomationProperties.SetName(_swapPanesButton, "Swap Code and Preview Panes");
            _swapPanesButton.SetResourceReference(FrameworkElement.StyleProperty, "WowIconButtonStyle");
            _swapPanesButton.Click += (_, _) =>
            {
                if (_disposed) return;
                SwapPanesRequested?.Invoke(this, EventArgs.Empty);
            };
            layoutCluster.Children.Add(_swapPanesButton);

            var clusterSepRight = new Border
            {
                Width = 1,
                Height = 16,
                Margin = new Thickness(2, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            clusterSepRight.SetResourceReference(Border.BackgroundProperty, "WowBorder");
            layoutCluster.Children.Add(clusterSepRight);

            _closeButton = new Button
            {
                Content = WowUiVsTheme.CreateCloseIcon(12),
                ToolTip = "Close Live Preview (关闭预览视图)"
            };
            AutomationProperties.SetAutomationId(_closeButton, "WowUiClosePreviewButton");
            AutomationProperties.SetName(_closeButton, "Close Live Preview");
            _closeButton.SetResourceReference(FrameworkElement.StyleProperty, "WowCloseButtonStyle");
            _closeButton.Click += (_, _) =>
            {
                if (_disposed) return;
                CloseRequested?.Invoke(this, EventArgs.Empty);
            };
            layoutCluster.Children.Add(_closeButton);

            Grid.SetColumn(layoutCluster, 1);
            toolbarGrid.Children.Add(layoutCluster);

            var toolbarBorder = new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = toolbarGrid
            };
            toolbarBorder.SetResourceReference(Border.BackgroundProperty, "WowBgToolbar");
            toolbarBorder.SetResourceReference(Border.BorderBrushProperty, "WowBorder");

            _modeBadgeText = new TextBlock
            {
                Text = "INIT",
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(105, 177, 255))
            };
            _modeBadge = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 2, 6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(48, 22, 119, 255)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(128, 22, 119, 255)),
                BorderThickness = new Thickness(1),
                Child = _modeBadgeText
            };
            toolbar.Children.Add(_modeBadge);

            _themeCombo = CreateCombo(new[] { "auto (VS)", "light", "dark", "compact", "dark-compact" }, 104);
            _themeCombo.SelectionChanged += (_, _) => OnToolbarOptionsChanged();
            toolbar.Children.Add(_themeCombo);

            _primaryCombo = CreateCombo(new[] { "Default (#1677FF)", "#722ED1", "#52C41A", "#FA541C", "#EB2F96" }, 128);
            _primaryCombo.SelectionChanged += (_, _) => OnToolbarOptionsChanged();
            toolbar.Children.Add(_primaryCombo);

            _viewportCombo = CreateCombo(new[] { "Auto Fit", "960x640", "1280x800", "768x1024", "390x844" }, 96);
            _viewportCombo.SelectionChanged += (_, _) => OnToolbarOptionsChanged();
            toolbar.Children.Add(_viewportCombo);

            _scenarioCombo = CreateCombo(Array.Empty<string>(), 144);
            _scenarioCombo.SelectionChanged += (_, _) => OnToolbarOptionsChanged();
            toolbar.Children.Add(_scenarioCombo);

            _inspectToggle = new ToggleButton
            {
                Content = "Inspect",
                Margin = new Thickness(2, 2, 4, 2),
                Height = 24
            };
            _inspectToggle.Checked += (_, _) => OnToolbarOptionsChanged();
            _inspectToggle.Unchecked += (_, _) => OnToolbarOptionsChanged();
            toolbar.Children.Add(_inspectToggle);

            _propsToggle = new ToggleButton
            {
                Content = "Props",
                ToolTip = "Interactive @param & Signal<T> Controls Panel",
                Margin = new Thickness(0, 2, 4, 2),
                Height = 24
            };
            AutomationProperties.SetAutomationId(_propsToggle, "WowUiPropsToggleButton");
            AutomationProperties.SetName(_propsToggle, "Toggle Component Props Panel");
            _propsToggle.Checked += (_, _) => TogglePropsDrawer(true);
            _propsToggle.Unchecked += (_, _) => TogglePropsDrawer(false);
            toolbar.Children.Add(_propsToggle);

            _modeToggle = new ToggleButton
            {
                Content = "Static Only",
                Margin = new Thickness(0, 2, 4, 2),
                Height = 24
            };
            _modeToggle.Checked += (_, _) => OnToolbarOptionsChanged();
            _modeToggle.Unchecked += (_, _) => OnToolbarOptionsChanged();
            toolbar.Children.Add(_modeToggle);

            _rebuildButton = new Button
            {
                Content = "Rebuild",
                Margin = new Thickness(0, 2, 8, 2),
                Height = 24
            };
            _rebuildButton.Click += (_, _) => _ = TriggerRebuildAsync();
            toolbar.Children.Add(_rebuildButton);

            _metricsText = new TextBlock
            {
                Text = "--",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 2, 4, 2),
                FontSize = 11
            };
            _metricsText.SetResourceReference(TextBlock.ForegroundProperty, "WowFgSecondary");
            toolbar.Children.Add(_metricsText);

            Grid.SetRow(toolbarBorder, 0);
            root.Children.Add(toolbarBorder);

            // Interactive preview stage
            var canvasOverlay = new Canvas();
            _frameImage = new Image
            {
                Stretch = Stretch.Fill,
                Focusable = true
            };
            RenderOptions.SetBitmapScalingMode(_frameImage, BitmapScalingMode.HighQuality);
            _frameImage.MouseMove += OnImageMouseMove;
            _frameImage.MouseLeftButtonDown += OnImageMouseDown;
            _frameImage.MouseLeftButtonUp += OnImageMouseUp;
            _frameImage.MouseLeave += (_, _) => _ = SendPointerAsync("leave", -1, -1);
            _frameImage.MouseWheel += OnImageMouseWheel;
            _frameImage.KeyDown += OnImageKeyDown;
            _frameImage.TextInput += OnImageTextInput;

            _inspectBorderBox = new Border
            {
                Background = BoxBorderFillBrush,
                BorderBrush = BoxBorderStrokeBrush,
                BorderThickness = new Thickness(1.5),
                CornerRadius = new CornerRadius(2),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            _inspectPaddingBox = new Border
            {
                Background = BoxPaddingFillBrush,
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };
            _inspectContentBox = new Border
            {
                Background = BoxContentFillBrush,
                BorderBrush = BoxContentStrokeBrush,
                BorderThickness = new Thickness(1),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false
            };

            _inspectHudText = new TextBlock
            {
                Foreground = Brushes.White,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11
            };
            _inspectHud = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(232, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(22, 119, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 2, 6, 2),
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                Child = _inspectHudText
            };

            var surfaceHost = new Grid
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(14)
            };
            var frameBorder = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Child = _frameImage
            };
            frameBorder.SetResourceReference(Border.BorderBrushProperty, "WowBorder");
            surfaceHost.Children.Add(frameBorder);
            canvasOverlay.Children.Add(_inspectBorderBox);
            canvasOverlay.Children.Add(_inspectPaddingBox);
            canvasOverlay.Children.Add(_inspectContentBox);
            canvasOverlay.Children.Add(_inspectHud);
            surfaceHost.Children.Add(canvasOverlay);

            _scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = surfaceHost
            };
            _scroller.SetResourceReference(ScrollViewer.BackgroundProperty, "WowBgStage");
            _resizeDebounce = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _resizeDebounce.Tick += (_, _) =>
            {
                _resizeDebounce.Stop();
                if (_autoFitViewport && _started && !_disposed && SyncAutoFitViewportSize())
                {
                    _ = ApplyOptionsAsync();
                }
            };
            _scroller.SizeChanged += (_, _) =>
            {
                if (_autoFitViewport && _started && !_disposed && !_hostDragging)
                {
                    _resizeDebounce.Stop();
                    _resizeDebounce.Start();
                }
            };

            _propDebounceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _propDebounceTimer.Tick += (_, _) =>
            {
                _propDebounceTimer.Stop();
                var propName = _pendingDebouncedPropName;
                if (!string.IsNullOrEmpty(propName) && _started && !_disposed)
                {
                    _pendingDebouncedPropName = null;
                    _ = SendSetPropAsync(propName!, _pendingDebouncedPropValue);
                }
            };

            // Interactive Props & Signals side drawer (collapsible right pane inside Row 1)
            var propsHeaderGrid = new Grid { Margin = new Thickness(6, 6, 6, 6) };
            propsHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            propsHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _propsFilterBox = new TextBox
            {
                Height = 22,
                FontSize = 11,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(4, 0, 4, 0),
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = "Filter @param or Signal<T> by name..."
            };
            _propsFilterBox.TextChanged += (_, _) =>
            {
                if (_disposed) return;
                _lastPropsSchemaKey = string.Empty;
                RenderPropsPanel(_latestProps);
            };
            Grid.SetColumn(_propsFilterBox, 0);
            propsHeaderGrid.Children.Add(_propsFilterBox);

            var resetAllBtn = new Button
            {
                Content = "↺ Reset",
                Height = 22,
                FontSize = 11,
                Padding = new Thickness(6, 0, 6, 0),
                ToolTip = "Reset all modified props and signals to defaults"
            };
            resetAllBtn.Click += (_, _) => _ = SendResetPropsAsync(null);
            Grid.SetColumn(resetAllBtn, 1);
            propsHeaderGrid.Children.Add(resetAllBtn);

            var propsHeaderBorder = new Border
            {
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = propsHeaderGrid
            };
            propsHeaderBorder.SetResourceReference(Border.BorderBrushProperty, "WowBorder");

            _propsItemsPanel = new StackPanel { Orientation = Orientation.Vertical };
            var propsScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = _propsItemsPanel
            };

            var propsGrid = new Grid();
            propsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            propsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(propsHeaderBorder, 0);
            propsGrid.Children.Add(propsHeaderBorder);
            Grid.SetRow(propsScroll, 1);
            propsGrid.Children.Add(propsScroll);

            _propsDrawer = new Border
            {
                Width = 264,
                Visibility = Visibility.Collapsed,
                BorderThickness = new Thickness(1, 0, 0, 0),
                Child = propsGrid
            };
            _propsDrawer.SetResourceReference(Border.BackgroundProperty, "WowBgToolbar");
            _propsDrawer.SetResourceReference(Border.BorderBrushProperty, "WowBorder");

            var workspaceGrid = new Grid();
            workspaceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            workspaceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(_scroller, 0);
            workspaceGrid.Children.Add(_scroller);
            Grid.SetColumn(_propsDrawer, 1);
            workspaceGrid.Children.Add(_propsDrawer);

            Grid.SetRow(workspaceGrid, 1);
            root.Children.Add(workspaceGrid);

            // Diagnostics list
            _diagnosticsList = new ListBox
            {
                MaxHeight = 110,
                Visibility = Visibility.Collapsed,
                BorderThickness = new Thickness(0, 1, 0, 0),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11
            };
            _diagnosticsList.SetResourceReference(ListBox.BackgroundProperty, "WowDiagBg");
            _diagnosticsList.SetResourceReference(ListBox.ForegroundProperty, "WowDiagFg");
            _diagnosticsList.SetResourceReference(ListBox.BorderBrushProperty, "WowBorder");
            _diagnosticsList.SelectionChanged += (_, _) =>
            {
                if (_diagnosticsList.SelectedItem is WowUiPreviewDiagnostic diag && !string.IsNullOrEmpty(diag.FilePath))
                {
                    RevealSourceRequested?.Invoke(this, new WowUiPreviewSourceLocation
                    {
                        FilePath = diag.FilePath!,
                        Line = Math.Max(1, diag.Line),
                        Column = Math.Max(1, diag.Column),
                        EndLine = Math.Max(1, diag.Line),
                        EndColumn = Math.Max(1, diag.Column),
                        ElementSummary = diag.Code
                    });
                }
            };
            Grid.SetRow(_diagnosticsList, 2);
            root.Children.Add(_diagnosticsList);

            // Status bar
            _statusText = new TextBlock
            {
                Text = "Click Preview to start WowUI Live Preview",
                FontSize = 11,
                Margin = new Thickness(8, 3, 8, 3)
            };
            _statusText.SetResourceReference(TextBlock.ForegroundProperty, "WowStatusFg");
            var statusBorder = new Border
            {
                BorderThickness = new Thickness(0, 1, 0, 0),
                Child = _statusText
            };
            statusBorder.SetResourceReference(Border.BackgroundProperty, "WowStatusBg");
            statusBorder.SetResourceReference(Border.BorderBrushProperty, "WowBorder");
            Grid.SetRow(statusBorder, 3);
            root.Children.Add(statusBorder);

            Content = root;

            _client.FrameReceived += OnClientFrameReceived;
            _client.InspectHighlightReceived += OnClientInspectHighlightReceived;
            _client.StatusChanged += OnClientStatusChanged;
            _client.SourceRevealed += OnClientSourceRevealed;
        }

        private void OnClientFrameReceived(object? sender, WowUiPreviewFrame frame)
        {
            if (_disposed) return;
            _ = Dispatcher.BeginInvoke(new Action(() => ApplyFrame(frame)));
        }

        private void OnClientInspectHighlightReceived(object? sender, WowUiPreviewInspectHighlight highlight)
        {
            if (_disposed) return;
            _ = Dispatcher.BeginInvoke(new Action(() => ApplyInspectHighlight(highlight.InspectHighlight, highlight.Cursor)));
        }

        private void OnClientStatusChanged(object? sender, WowUiPreviewStatus status)
        {
            if (_disposed) return;
            _ = Dispatcher.BeginInvoke(new Action(() => ApplyStatus(status)));
        }

        private void OnClientSourceRevealed(object? sender, WowUiPreviewSourceLocation loc)
        {
            if (_disposed) return;
            _ = Dispatcher.BeginInvoke(new Action(() => RevealSourceRequested?.Invoke(this, loc)));
        }

        /// <summary>
        /// Synchronizes the toolbar split layout toggle indicators and swap arrow orientation with the active dock side.
        /// </summary>
        public void SetActiveDock(WowUiPreviewDock dock)
        {
            if (_disposed) return;
            _activeDock = dock;
            var isHorizontal = WowUiPreviewLayoutPreferences.IsHorizontalSplit(dock);

            _updatingControls = true;
            try
            {
                _splitVerticalButton.IsChecked = !isHorizontal;
                _splitHorizontalButton.IsChecked = isHorizontal;
                _swapPanesButton.Content = WowUiVsTheme.CreateSwapPanesIcon(verticalAxis: isHorizontal, size: 14);
                _swapPanesButton.ToolTip = isHorizontal
                    ? (dock == WowUiPreviewDock.Bottom
                        ? "Move Preview Above Code (上下互换：预览移至上方)"
                        : "Move Preview Below Code (上下互换：预览移至下方)")
                    : (dock == WowUiPreviewDock.Right
                        ? "Move Preview to Left of Code (左右互换：预览移至左侧)"
                        : "Move Preview to Right of Code (左右互换：预览移至右侧)");
            }
            finally
            {
                _updatingControls = false;
            }

            NotifyHostResized();
        }

        /// <summary>
        /// Pauses Auto Fit re-renders while the user is actively dragging a splitter so WPF layout runs at full frame rate,
        /// then triggers one crisp re-render immediately upon drag completion.
        /// </summary>
        public void SetHostDragging(bool isDragging)
        {
            if (_disposed) return;
            _hostDragging = isDragging;
            if (isDragging)
            {
                _resizeDebounce.Stop();
            }
            else if (_autoFitViewport && _started && SyncAutoFitViewportSize())
            {
                _ = ApplyOptionsAsync();
            }
        }

        /// <summary>
        /// Schedules a debounced viewport measurement so <c>Auto Fit</c> tracks splitter drags and dock switches cleanly.
        /// </summary>
        public void NotifyHostResized()
        {
            if (!_autoFitViewport || !_started || _disposed || _hostDragging) return;
            _resizeDebounce.Stop();
            _resizeDebounce.Start();
        }

        /// <summary>Captures current toolbar selections so reopening preview preserves user choices.</summary>
        public WowUiPreviewUiSnapshot CaptureUiState()
        {
            return new WowUiPreviewUiSnapshot
            {
                ThemeSelection = (_themeCombo.SelectedItem as string) ?? "auto (VS)",
                PrimarySelection = (_primaryCombo.SelectedItem as string) ?? "Default (#1677FF)",
                ViewportSelection = (_viewportCombo.SelectedItem as string) ?? "Auto Fit",
                InspectEnabled = _inspectToggle.IsChecked == true,
                PropsExpanded = _propsToggle.IsChecked == true,
                StaticOnly = _modeToggle.IsChecked == true
            };
        }

        /// <summary>Restores toolbar selections before opening a document session.</summary>
        public void ApplyUiState(WowUiPreviewUiSnapshot? snapshot)
        {
            if (snapshot == null || _disposed) return;
            _updatingControls = true;
            try
            {
                SelectComboString(_themeCombo, snapshot.ThemeSelection);
                SelectComboString(_primaryCombo, snapshot.PrimarySelection);
                SelectComboString(_viewportCombo, snapshot.ViewportSelection);
                _inspectToggle.IsChecked = snapshot.InspectEnabled;
                _propsToggle.IsChecked = snapshot.PropsExpanded;
                _propsDrawer.Visibility = snapshot.PropsExpanded ? Visibility.Visible : Visibility.Collapsed;
                _modeToggle.IsChecked = snapshot.StaticOnly;

                var themeSel = (_themeCombo.SelectedItem as string) ?? "auto (VS)";
                if (string.Equals(themeSel, "auto (VS)", StringComparison.OrdinalIgnoreCase))
                {
                    _followIdeTheme = true;
                    _options.Theme = _ideIsDark ? "dark" : "light";
                }
                else
                {
                    _followIdeTheme = false;
                    _options.Theme = themeSel;
                }

                var primarySel = (_primaryCombo.SelectedItem as string) ?? string.Empty;
                _options.PrimaryColor = primarySel.StartsWith("#", StringComparison.Ordinal) ? primarySel : null;

                var vpSel = (_viewportCombo.SelectedItem as string) ?? "Auto Fit";
                if (string.Equals(vpSel, "Auto Fit", StringComparison.OrdinalIgnoreCase))
                {
                    _autoFitViewport = true;
                }
                else
                {
                    _autoFitViewport = false;
                    var parts = vpSel.Split('x');
                    if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                    {
                        _options.Width = w;
                        _options.Height = h;
                    }
                }

                _options.InspectEnabled = snapshot.InspectEnabled;
                _options.Mode = snapshot.StaticOnly ? "static" : "auto";
            }
            finally
            {
                _updatingControls = false;
            }
        }

        private static void SelectComboString(ComboBox combo, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            for (var i = 0; i < combo.Items.Count; i++)
            {
                if (string.Equals(combo.Items[i] as string, value, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        /// <summary>
        /// Updates the WPF chrome palette to match Visual Studio's active Dark / Light theme, and when
        /// <c>auto (VS)</c> is selected in the theme dropdown also updates the rendered WowUI component theme.
        /// </summary>
        public void ApplyIdeTheme(bool isDark, Color? editorBackground = null)
        {
            if (_disposed) return;
            _ideIsDark = isDark;
            WowUiVsTheme.UpdatePalette(_themeResources, isDark, editorBackground);

            if (_followIdeTheme)
            {
                var nextTheme = isDark ? "dark" : "light";
                if (!string.Equals(_options.Theme, nextTheme, StringComparison.Ordinal))
                {
                    _options.Theme = nextTheme;
                    if (_started)
                    {
                        _ = ApplyOptionsAsync();
                    }
                }
            }
        }

        private static ComboBox CreateCombo(string[] items, double width)
        {
            var cb = new ComboBox
            {
                Width = width,
                Height = 24,
                Margin = new Thickness(0, 2, 4, 2),
                FontSize = 11
            };
            for (var i = 0; i < items.Length; i++)
            {
                cb.Items.Add(items[i]);
            }
            if (items.Length > 0) cb.SelectedIndex = 0;
            return cb;
        }

        private float ResolveDpiScale()
        {
            try
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                var s = (float)dpi.DpiScaleX;
                if (s >= 1f && s <= 2.5f) return s;
            }
            catch
            {
                // Fallback to 1x when not yet attached to a Visual presentation source.
            }
            return 1f;
        }

        private bool SyncAutoFitViewportSize()
        {
            var availW = _scroller.ActualWidth > 48 ? (int)Math.Floor(_scroller.ActualWidth - 32) : 0;
            var availH = _scroller.ActualHeight > 48 ? (int)Math.Floor(_scroller.ActualHeight - 32) : 0;
            if (availW <= 0 || availH <= 0) return false;
            var targetW = Math.Max(220, Math.Min(2560, availW));
            var targetH = Math.Max(140, Math.Min(1600, availH));
            if (Math.Abs(targetW - _options.Width) < 4 && Math.Abs(targetH - _options.Height) < 4)
            {
                return false;
            }
            _options.Width = targetW;
            _options.Height = targetH;
            return true;
        }

        public async Task OpenDocumentAsync(string filePath, string source)
        {
            if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;
            _filePath = filePath;
            _latestSource = source ?? string.Empty;
            _options.Scale = ResolveDpiScale();
            var syncedBeforeOpen = false;
            if (_autoFitViewport)
            {
                syncedBeforeOpen = SyncAutoFitViewportSize();
            }

            if (!_started)
            {
                _started = true;
                _statusText.Text = "Starting WowUI PreviewHost...";
                var init = await _client.StartAsync(filePath).ConfigureAwait(true);
                if (_disposed) return;
                if (init == null)
                {
                    _statusText.Text = "Unable to launch wowui-preview-host. Build tooling/WowUI.PreviewHost first.";
                    _started = false;
                    return;
                }
            }

            if (_autoFitViewport && !syncedBeforeOpen)
            {
                SyncAutoFitViewportSize();
            }

            var frame = await _client.OpenAsync(
                _sessionId,
                _filePath,
                _latestSource,
                Path.GetDirectoryName(_filePath),
                _options).ConfigureAwait(true);
            if (_disposed) return;
            if (frame != null)
            {
                ApplyFrame(frame);
            }

            if (_autoFitViewport && _scroller.ActualWidth <= 48)
            {
                _ = Dispatcher.BeginInvoke(
                    new Action(NotifyHostResized),
                    System.Windows.Threading.DispatcherPriority.Loaded);
            }
        }

        public async Task UpdateDocumentAsync(string source, bool triggerRebuild)
        {
            if (_disposed || !_started || string.IsNullOrWhiteSpace(_filePath)) return;
            _latestSource = source ?? string.Empty;

            if (_updateInFlight)
            {
                _hasPendingUpdate = true;
                _pendingUpdateSource = _latestSource;
                _pendingUpdateRebuild |= triggerRebuild;
                return;
            }

            _updateInFlight = true;
            try
            {
                var nextSource = _latestSource;
                var nextRebuild = triggerRebuild;
                while (!_disposed && _started)
                {
                    _hasPendingUpdate = false;
                    var frame = await _client.UpdateDocumentAsync(_sessionId, _filePath, nextSource, nextRebuild).ConfigureAwait(true);
                    if (_disposed) return;
                    if (frame != null)
                    {
                        ApplyFrame(frame);
                    }
                    if (!_hasPendingUpdate) break;
                    nextSource = _pendingUpdateSource;
                    nextRebuild = _pendingUpdateRebuild;
                    _pendingUpdateRebuild = false;
                }
            }
            finally
            {
                _updateInFlight = false;
            }
        }

        private void OnToolbarOptionsChanged()
        {
            if (_updatingControls || !_started || _disposed) return;

            var themeSel = (_themeCombo.SelectedItem as string) ?? "auto (VS)";
            if (string.Equals(themeSel, "auto (VS)", StringComparison.OrdinalIgnoreCase))
            {
                _followIdeTheme = true;
                _options.Theme = _ideIsDark ? "dark" : "light";
            }
            else
            {
                _followIdeTheme = false;
                _options.Theme = themeSel;
            }
            var primarySel = (_primaryCombo.SelectedItem as string) ?? string.Empty;
            _options.PrimaryColor = primarySel.StartsWith("#", StringComparison.Ordinal) ? primarySel : null;

            var vpSel = (_viewportCombo.SelectedItem as string) ?? "Auto Fit";
            if (string.Equals(vpSel, "Auto Fit", StringComparison.OrdinalIgnoreCase))
            {
                _autoFitViewport = true;
                SyncAutoFitViewportSize();
            }
            else
            {
                _autoFitViewport = false;
                var parts = vpSel.Split('x');
                if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                {
                    _options.Width = w;
                    _options.Height = h;
                }
            }

            if (_scenarioCombo.SelectedItem is ScenarioItem item)
            {
                _options.ScenarioId = item.Id;
            }

            _options.InspectEnabled = _inspectToggle.IsChecked == true;
            _options.Mode = _modeToggle.IsChecked == true ? "static" : "auto";
            _options.Scale = ResolveDpiScale();
            if (!_options.InspectEnabled)
            {
                HideInspectOverlay();
            }

            _ = ApplyOptionsAsync();
        }

        private async Task ApplyOptionsAsync()
        {
            if (_disposed || !_started) return;
            if (_optionsInFlight)
            {
                _hasPendingOptions = true;
                return;
            }

            _optionsInFlight = true;
            try
            {
                while (!_disposed && _started)
                {
                    _hasPendingOptions = false;
                    var frame = await _client.SetOptionsAsync(_sessionId, _options).ConfigureAwait(true);
                    if (_disposed) return;
                    if (frame != null)
                    {
                        ApplyFrame(frame);
                    }
                    if (!_hasPendingOptions) break;
                }
            }
            finally
            {
                _optionsInFlight = false;
            }
        }

        private async Task TriggerRebuildAsync()
        {
            if (!_started || _disposed) return;
            var frame = await _client.RebuildAsync(_sessionId).ConfigureAwait(true);
            if (frame != null)
            {
                ApplyFrame(frame);
            }
        }

        private void ApplyStatus(WowUiPreviewStatus status)
        {
            if (_disposed) return;
            _statusText.Text = status.Message;
            if (string.Equals(status.State, "building", StringComparison.OrdinalIgnoreCase))
            {
                _modeBadgeText.Text = "BUILDING";
                _modeBadge.Background = BuildBgBrush;
                _modeBadge.BorderBrush = BuildBorderBrush;
                _modeBadgeText.Foreground = BuildFgBrush;
            }
        }

        private void ApplyFrame(WowUiPreviewFrame frame)
        {
            if (_disposed) return;
            if (frame.FrameSequence > 0 && frame.FrameSequence < _lastAppliedFrameSequence)
            {
                return;
            }
            if (frame.FrameSequence > 0)
            {
                _lastAppliedFrameSequence = frame.FrameSequence;
            }

            _logicalWidth = Math.Max(1, frame.LogicalWidth);
            _logicalHeight = Math.Max(1, frame.LogicalHeight);
            if (Math.Abs(_frameImage.Width - _logicalWidth) > 0.5) _frameImage.Width = _logicalWidth;
            if (Math.Abs(_frameImage.Height - _logicalHeight) > 0.5) _frameImage.Height = _logicalHeight;

            if (frame.DecodedBitmap != null)
            {
                if (!ReferenceEquals(_frameImage.Source, frame.DecodedBitmap))
                {
                    _frameImage.Source = frame.DecodedBitmap;
                }
            }
            else if (!string.IsNullOrEmpty(frame.PngBase64))
            {
                try
                {
                    var bytes = Convert.FromBase64String(frame.PngBase64);
                    using (var ms = new MemoryStream(bytes, writable: false))
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                        bmp.StreamSource = ms;
                        bmp.EndInit();
                        bmp.Freeze();
                        _frameImage.Source = bmp;
                    }
                }
                catch
                {
                    // Ignore transient decode errors.
                }
            }

            if (string.Equals(frame.Mode, "live", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(_modeBadgeText.Text, "LIVE", StringComparison.Ordinal))
                {
                    _modeBadgeText.Text = "LIVE";
                    _modeBadge.Background = LiveBgBrush;
                    _modeBadge.BorderBrush = LiveBorderBrush;
                    _modeBadgeText.Foreground = LiveFgBrush;
                }
            }
            else if (string.Equals(frame.Mode, "hot-patched", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(_modeBadgeText.Text, "HOT PATCH", StringComparison.Ordinal))
                {
                    _modeBadgeText.Text = "HOT PATCH";
                    _modeBadge.Background = HotBgBrush;
                    _modeBadge.BorderBrush = HotBorderBrush;
                    _modeBadgeText.Foreground = HotFgBrush;
                }
            }
            else
            {
                if (!string.Equals(_modeBadgeText.Text, "STATIC AST", StringComparison.Ordinal))
                {
                    _modeBadgeText.Text = "STATIC AST";
                    _modeBadge.Background = StaticBgBrush;
                    _modeBadge.BorderBrush = StaticBorderBrush;
                    _modeBadgeText.Foreground = StaticFgBrush;
                }
            }

            _metricsText.Text = $"{frame.RenderMs:0.0} ms · {frame.NodeCount} nodes";
            _statusText.Text = string.IsNullOrEmpty(frame.StatusMessage) ? frame.ComponentName : frame.StatusMessage;

            ApplyInspectHighlight(frame.InspectHighlight, frame.Cursor);

            if (frame.Scenarios != null)
            {
                var sb = new System.Text.StringBuilder(frame.Scenarios.Length * 24);
                for (var i = 0; i < frame.Scenarios.Length; i++)
                {
                    sb.Append(frame.Scenarios[i].Id).Append(':').Append(frame.Scenarios[i].Name).Append('|');
                }
                sb.Append('#').Append(frame.ActiveScenarioId);
                var scenarioKey = sb.ToString();
                if (!string.Equals(scenarioKey, _lastScenarioKey, StringComparison.Ordinal))
                {
                    _lastScenarioKey = scenarioKey;
                    _updatingControls = true;
                    try
                    {
                        _scenarioCombo.Items.Clear();
                        var selectedIdx = 0;
                        for (var i = 0; i < frame.Scenarios.Length; i++)
                        {
                            var sc = frame.Scenarios[i];
                            _scenarioCombo.Items.Add(new ScenarioItem(sc.Id, sc.Name));
                            if (string.Equals(sc.Id, frame.ActiveScenarioId, StringComparison.Ordinal))
                            {
                                selectedIdx = i;
                            }
                        }
                        if (_scenarioCombo.Items.Count > 0)
                        {
                            _scenarioCombo.SelectedIndex = selectedIdx;
                        }
                    }
                    finally
                    {
                        _updatingControls = false;
                    }
                }
            }

            ApplyInspectOverlayBoxes(frame.InspectHighlight);
            RenderPropsPanel(frame.Props);

            if (frame.Diagnostics != null && frame.Diagnostics.Length > 0)
            {
                var dsb = new System.Text.StringBuilder(frame.Diagnostics.Length * 32);
                for (var i = 0; i < frame.Diagnostics.Length; i++)
                {
                    var d = frame.Diagnostics[i];
                    dsb.Append(d.Code).Append(':').Append(d.Line).Append(':').Append(d.Message).Append('|');
                }
                var diagKey = dsb.ToString();
                if (!string.Equals(diagKey, _lastDiagnosticsKey, StringComparison.Ordinal))
                {
                    _lastDiagnosticsKey = diagKey;
                    _diagnosticsList.Items.Clear();
                    for (var i = 0; i < frame.Diagnostics.Length; i++)
                    {
                        _diagnosticsList.Items.Add(frame.Diagnostics[i]);
                    }
                }
                if (_diagnosticsList.Visibility != Visibility.Visible)
                {
                    _diagnosticsList.Visibility = Visibility.Visible;
                }
            }
            else if (_diagnosticsList.Visibility != Visibility.Collapsed || _lastDiagnosticsKey.Length > 0)
            {
                _lastDiagnosticsKey = string.Empty;
                _diagnosticsList.Items.Clear();
                _diagnosticsList.Visibility = Visibility.Collapsed;
            }
        }

        private void ApplyInspectHighlight(WowUiPreviewSourceLocation? highlight, string? cursor)
        {
            _frameImage.Cursor = (cursor ?? "default") switch
            {
                "pointer" => Cursors.Hand,
                "text" => Cursors.IBeam,
                "crosshair" => Cursors.Cross,
                _ => Cursors.Arrow
            };
            ApplyInspectOverlayBoxes(highlight);
        }

        private void ApplyInspectOverlayBoxes(WowUiPreviewSourceLocation? highlight)
        {
            if (highlight?.Box == null)
            {
                HideInspectOverlay();
                return;
            }

            var b = highlight.Box;
            var bw = Math.Max(1.0, b.Width);
            var bh = Math.Max(1.0, b.Height);

            _inspectBorderBox.Width = bw;
            _inspectBorderBox.Height = bh;
            Canvas.SetLeft(_inspectBorderBox, b.X);
            Canvas.SetTop(_inspectBorderBox, b.Y);
            _inspectBorderBox.Visibility = Visibility.Visible;

            var padX = b.X + Math.Max(0f, b.BorderLeft);
            var padY = b.Y + Math.Max(0f, b.BorderTop);
            var padW = Math.Max(0.0, bw - Math.Max(0f, b.BorderLeft) - Math.Max(0f, b.BorderRight));
            var padH = Math.Max(0.0, bh - Math.Max(0f, b.BorderTop) - Math.Max(0f, b.BorderBottom));
            var hasPadding = (b.PaddingTop + b.PaddingRight + b.PaddingBottom + b.PaddingLeft) > 0.5f;
            if (hasPadding && padW > 1.0 && padH > 1.0)
            {
                _inspectPaddingBox.Width = padW;
                _inspectPaddingBox.Height = padH;
                Canvas.SetLeft(_inspectPaddingBox, padX);
                Canvas.SetTop(_inspectPaddingBox, padY);
                _inspectPaddingBox.Visibility = Visibility.Visible;
            }
            else
            {
                _inspectPaddingBox.Visibility = Visibility.Collapsed;
            }

            var cw = b.ContentWidth > 0f ? b.ContentWidth : (float)padW;
            var ch = b.ContentHeight > 0f ? b.ContentHeight : (float)padH;
            var cx = b.ContentWidth > 0f ? b.ContentX : (float)padX;
            var cy = b.ContentHeight > 0f ? b.ContentY : (float)padY;
            if (cw > 1f && ch > 1f)
            {
                _inspectContentBox.Width = cw;
                _inspectContentBox.Height = ch;
                Canvas.SetLeft(_inspectContentBox, cx);
                Canvas.SetTop(_inspectContentBox, cy);
                _inspectContentBox.Visibility = Visibility.Visible;
            }
            else
            {
                _inspectContentBox.Visibility = Visibility.Collapsed;
            }

            var shortFile = Path.GetFileName(highlight.FilePath ?? string.Empty);
            var padNote = hasPadding
                ? $"  pad {b.PaddingTop:0}/{b.PaddingRight:0}/{b.PaddingBottom:0}/{b.PaddingLeft:0}"
                : string.Empty;
            _inspectHudText.Text = $"{highlight.ElementSummary}  {b.Width:0}×{b.Height:0}{padNote}  {shortFile}:{highlight.Line}";
            Canvas.SetLeft(_inspectHud, Math.Max(4, Math.Min(_logicalWidth - 220, b.X)));
            Canvas.SetTop(_inspectHud, b.Y > 28 ? b.Y - 26 : b.Y + b.Height + 6);
            _inspectHud.Visibility = Visibility.Visible;
        }

        private void HideInspectOverlay()
        {
            if (_inspectBorderBox.Visibility != Visibility.Collapsed) _inspectBorderBox.Visibility = Visibility.Collapsed;
            if (_inspectPaddingBox.Visibility != Visibility.Collapsed) _inspectPaddingBox.Visibility = Visibility.Collapsed;
            if (_inspectContentBox.Visibility != Visibility.Collapsed) _inspectContentBox.Visibility = Visibility.Collapsed;
            if (_inspectHud.Visibility != Visibility.Collapsed) _inspectHud.Visibility = Visibility.Collapsed;
        }

        private void TogglePropsDrawer(bool open)
        {
            if (_disposed) return;
            _propsDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            NotifyHostResized();
        }

        private void SchedulePropUpdate(string name, string value, bool immediate)
        {
            if (_updatingPropEditors || !_started || _disposed) return;
            if (immediate)
            {
                if (string.Equals(_pendingDebouncedPropName, name, StringComparison.Ordinal))
                {
                    _propDebounceTimer.Stop();
                    _pendingDebouncedPropName = null;
                }
                _ = SendSetPropAsync(name, value);
                return;
            }

            _pendingDebouncedPropName = name;
            _pendingDebouncedPropValue = value;
            _propDebounceTimer.Stop();
            _propDebounceTimer.Start();
        }

        private async Task SendSetPropAsync(string name, string value)
        {
            if (_disposed || !_started) return;
            var frame = await _client.SetPropAsync(_sessionId, name, value).ConfigureAwait(true);
            if (!_disposed && frame != null)
            {
                ApplyFrame(frame);
            }
        }

        private async Task SendResetPropsAsync(string? name)
        {
            if (_disposed || !_started) return;
            var frame = await _client.ResetPropsAsync(_sessionId, name).ConfigureAwait(true);
            if (!_disposed && frame != null)
            {
                ApplyFrame(frame);
            }
        }

        private void RenderPropsPanel(WowUiPreviewProp[]? incomingProps)
        {
            var props = incomingProps ?? Array.Empty<WowUiPreviewProp>();
            _latestProps = props;

            var modCount = 0;
            for (var i = 0; i < props.Length; i++)
            {
                if (props[i].IsModified) modCount++;
            }

            _propsToggle.Content = props.Length == 0
                ? "Props"
                : (modCount > 0 ? $"Props ({props.Length} · {modCount}*)" : $"Props ({props.Length})");

            var filter = (_propsFilterBox.Text ?? string.Empty).Trim();
            var filtered = new List<WowUiPreviewProp>(props.Length);
            for (var i = 0; i < props.Length; i++)
            {
                var p = props[i];
                if (filter.Length == 0 ||
                    p.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    p.Category.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    p.TypeName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    filtered.Add(p);
                }
            }

            var sb = new System.Text.StringBuilder(filtered.Count * 28);
            for (var i = 0; i < filtered.Count; i++)
            {
                var p = filtered[i];
                sb.Append(p.Name).Append(':').Append(p.Category).Append(':').Append(p.EditorKind).Append(':');
                if (p.EnumOptions != null)
                {
                    for (var e = 0; e < p.EnumOptions.Length; e++)
                    {
                        if (e > 0) sb.Append(',');
                        sb.Append(p.EnumOptions[e]);
                    }
                }
                sb.Append('|');
            }

            var schemaKey = sb.ToString();
            _updatingPropEditors = true;
            try
            {
                if (!string.Equals(schemaKey, _lastPropsSchemaKey, StringComparison.Ordinal))
                {
                    _lastPropsSchemaKey = schemaKey;
                    _propRowsByName.Clear();
                    _propsItemsPanel.Children.Clear();

                    if (filtered.Count == 0)
                    {
                        var emptyText = new TextBlock
                        {
                            Text = props.Length == 0
                                ? "No editable @param or Signal<T> properties on this component."
                                : "No matching properties.",
                            FontSize = 11,
                            Margin = new Thickness(10, 14, 10, 14),
                            TextWrapping = TextWrapping.Wrap,
                            Opacity = 0.7
                        };
                        emptyText.SetResourceReference(TextBlock.ForegroundProperty, "WowFgSecondary");
                        _propsItemsPanel.Children.Add(emptyText);
                        return;
                    }

                    for (var i = 0; i < filtered.Count; i++)
                    {
                        var rowHandles = BuildPropRow(filtered[i]);
                        _propRowsByName[filtered[i].Name] = rowHandles;
                        _propsItemsPanel.Children.Add(rowHandles.Container);
                    }
                    return;
                }

                // Update existing controls in-place without stealing focus or caret position!
                for (var i = 0; i < filtered.Count; i++)
                {
                    var p = filtered[i];
                    if (!_propRowsByName.TryGetValue(p.Name, out var h)) continue;

                    h.Container.BorderBrush = p.IsModified ? PropModifiedBarBrush : PropTransparentBrush;
                    h.Container.Background = p.IsModified ? PropModifiedBgBrush : PropTransparentBrush;
                    h.ResetButton.Visibility = p.IsModified ? Visibility.Visible : Visibility.Collapsed;

                    if (h.CheckBox != null)
                    {
                        var isTrue = string.Equals(p.Value, "true", StringComparison.OrdinalIgnoreCase);
                        h.CheckBox.IsChecked = isTrue;
                        h.CheckBox.Content = isTrue ? "true" : "false";
                    }
                    else if (h.Combo != null && !h.Combo.IsKeyboardFocusWithin)
                    {
                        SelectComboString(h.Combo, p.Value);
                    }
                    else if (h.TextBox != null && !h.TextBox.IsKeyboardFocusWithin)
                    {
                        h.TextBox.Text = p.Value ?? string.Empty;
                    }

                    if (h.ColorSwatch != null && TryParseWpfHexColor(p.Value, out var parsedColor))
                    {
                        h.ColorSwatch.Background = new SolidColorBrush(parsedColor);
                    }
                }
            }
            finally
            {
                _updatingPropEditors = false;
            }
        }

        private PropRowHandles BuildPropRow(WowUiPreviewProp prop)
        {
            var propName = prop.Name;
            var sourceLine = prop.SourceLine;

            var rowStack = new StackPanel { Orientation = Orientation.Vertical };
            var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };

            var resetBtn = new Button
            {
                Content = "↺",
                FontSize = 10,
                Height = 18,
                Padding = new Thickness(4, 0, 4, 0),
                Visibility = prop.IsModified ? Visibility.Visible : Visibility.Collapsed,
                ToolTip = $"Reset {propName}"
            };
            resetBtn.Click += (_, _) => _ = SendResetPropsAsync(propName);
            DockPanel.SetDock(resetBtn, Dock.Right);
            headerDock.Children.Add(resetBtn);

            var catText = new TextBlock
            {
                Text = prop.Category,
                FontSize = 9.5,
                Margin = new Thickness(5, 1, 4, 0),
                Opacity = 0.75,
                VerticalAlignment = VerticalAlignment.Center
            };
            catText.SetResourceReference(TextBlock.ForegroundProperty, "WowFgSecondary");
            DockPanel.SetDock(catText, Dock.Right);
            headerDock.Children.Add(catText);

            var nameText = new TextBlock
            {
                Text = propName,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Cursor = sourceLine > 0 ? Cursors.Hand : Cursors.Arrow,
                ToolTip = $"{propName} : {prop.TypeName}" + (sourceLine > 0 ? $" (click to jump to line {sourceLine})" : string.Empty)
            };
            nameText.SetResourceReference(TextBlock.ForegroundProperty, "WowFgPrimary");
            if (sourceLine > 0)
            {
                nameText.MouseLeftButtonDown += (_, _) =>
                {
                    if (!string.IsNullOrEmpty(_filePath))
                    {
                        RevealSourceRequested?.Invoke(this, new WowUiPreviewSourceLocation
                        {
                            FilePath = _filePath,
                            Line = sourceLine,
                            Column = 1,
                            EndLine = sourceLine,
                            EndColumn = 1,
                            ElementSummary = propName
                        });
                    }
                };
            }
            headerDock.Children.Add(nameText);
            rowStack.Children.Add(headerDock);

            CheckBox? checkBox = null;
            ComboBox? comboBox = null;
            TextBox? textBox = null;
            Border? colorSwatch = null;

            if (string.Equals(prop.EditorKind, "bool", StringComparison.OrdinalIgnoreCase))
            {
                var isTrue = string.Equals(prop.Value, "true", StringComparison.OrdinalIgnoreCase);
                checkBox = new CheckBox
                {
                    IsChecked = isTrue,
                    Content = isTrue ? "true" : "false",
                    FontSize = 11,
                    IsEnabled = !prop.IsReadOnly
                };
                checkBox.SetResourceReference(Control.ForegroundProperty, "WowFgPrimary");
                checkBox.Checked += (_, _) =>
                {
                    checkBox.Content = "true";
                    SchedulePropUpdate(propName, "true", immediate: true);
                };
                checkBox.Unchecked += (_, _) =>
                {
                    checkBox.Content = "false";
                    SchedulePropUpdate(propName, "false", immediate: true);
                };
                rowStack.Children.Add(checkBox);
            }
            else if (string.Equals(prop.EditorKind, "enum", StringComparison.OrdinalIgnoreCase) &&
                     prop.EnumOptions != null && prop.EnumOptions.Length > 0)
            {
                comboBox = new ComboBox
                {
                    Height = 22,
                    FontSize = 11,
                    IsEnabled = !prop.IsReadOnly
                };
                for (var i = 0; i < prop.EnumOptions.Length; i++)
                {
                    comboBox.Items.Add(prop.EnumOptions[i]);
                }
                SelectComboString(comboBox, prop.Value);
                if (comboBox.SelectedIndex < 0) comboBox.SelectedIndex = 0;
                comboBox.SelectionChanged += (_, _) =>
                {
                    if (comboBox.SelectedItem is string chosen)
                    {
                        SchedulePropUpdate(propName, chosen, immediate: true);
                    }
                };
                rowStack.Children.Add(comboBox);
            }
            else if (string.Equals(prop.EditorKind, "color", StringComparison.OrdinalIgnoreCase))
            {
                var colorGrid = new Grid();
                colorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                colorGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var initCol = TryParseWpfHexColor(prop.Value, out var pc) ? pc : Color.FromRgb(22, 119, 255);
                colorSwatch = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(3),
                    BorderThickness = new Thickness(1),
                    Margin = new Thickness(0, 0, 5, 0),
                    Background = new SolidColorBrush(initCol)
                };
                colorSwatch.SetResourceReference(Border.BorderBrushProperty, "WowBorder");
                Grid.SetColumn(colorSwatch, 0);
                colorGrid.Children.Add(colorSwatch);

                textBox = CreatePropTextBox(propName, prop.Value, prop.EditorKind, prop.IsReadOnly, colorSwatch);
                Grid.SetColumn(textBox, 1);
                colorGrid.Children.Add(textBox);
                rowStack.Children.Add(colorGrid);
            }
            else
            {
                textBox = CreatePropTextBox(propName, prop.Value, prop.EditorKind, prop.IsReadOnly, null);
                rowStack.Children.Add(textBox);
            }

            var container = new Border
            {
                BorderThickness = new Thickness(2, 0, 0, 1),
                BorderBrush = prop.IsModified ? PropModifiedBarBrush : PropTransparentBrush,
                Background = prop.IsModified ? PropModifiedBgBrush : PropTransparentBrush,
                Padding = new Thickness(8, 5, 8, 6),
                Child = rowStack
            };

            return new PropRowHandles
            {
                Container = container,
                ResetButton = resetBtn,
                CheckBox = checkBox,
                Combo = comboBox,
                TextBox = textBox,
                ColorSwatch = colorSwatch
            };
        }

        private TextBox CreatePropTextBox(string propName, string initialValue, string editorKind, bool isReadOnly, Border? swatch)
        {
            var isInt = string.Equals(editorKind, "int", StringComparison.OrdinalIgnoreCase);
            var isFloat = string.Equals(editorKind, "float", StringComparison.OrdinalIgnoreCase);
            var tb = new TextBox
            {
                Text = initialValue ?? string.Empty,
                Height = 22,
                FontSize = 11,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(4, 0, 4, 0),
                IsReadOnly = isReadOnly
            };
            tb.TextChanged += (_, _) =>
            {
                if (_updatingPropEditors) return;
                if (swatch != null && TryParseWpfHexColor(tb.Text, out var c))
                {
                    swatch.Background = new SolidColorBrush(c);
                }
                SchedulePropUpdate(propName, tb.Text, immediate: false);
            };
            tb.LostFocus += (_, _) =>
            {
                if (_updatingPropEditors) return;
                SchedulePropUpdate(propName, tb.Text, immediate: true);
            };
            tb.PreviewKeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                {
                    SchedulePropUpdate(propName, tb.Text, immediate: true);
                    ke.Handled = true;
                }
                else if ((isInt || isFloat) && (ke.Key == Key.Up || ke.Key == Key.Down))
                {
                    var dir = ke.Key == Key.Up ? 1.0 : -1.0;
                    var mult = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? 10.0 : 1.0;
                    if (isInt && int.TryParse(tb.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var iv))
                    {
                        var next = iv + (int)(dir * mult);
                        tb.Text = next.ToString(CultureInfo.InvariantCulture);
                        SchedulePropUpdate(propName, tb.Text, immediate: true);
                        ke.Handled = true;
                    }
                    else if (double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dv))
                    {
                        var next = dv + dir * (0.5 * mult);
                        tb.Text = next.ToString("0.##", CultureInfo.InvariantCulture);
                        SchedulePropUpdate(propName, tb.Text, immediate: true);
                        ke.Handled = true;
                    }
                }
            };
            return tb;
        }

        private static bool TryParseWpfHexColor(string? text, out Color color)
        {
            color = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var s = text!.Trim();
            if (!s.StartsWith("#", StringComparison.Ordinal)) return false;
            var hex = s.Substring(1);
            if (hex.Length == 6 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            {
                color = Color.FromRgb((byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
                return true;
            }
            if (hex.Length == 8 && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgba))
            {
                color = Color.FromArgb((byte)(rgba & 0xFF), (byte)((rgba >> 24) & 0xFF), (byte)((rgba >> 16) & 0xFF), (byte)((rgba >> 8) & 0xFF));
                return true;
            }
            return false;
        }

        private void OnImageMouseMove(object sender, MouseEventArgs e)
        {
            if (!_started || _disposed) return;
            var pt = e.GetPosition(_frameImage);
            var fx = (float)Math.Round(pt.X);
            var fy = (float)Math.Round(pt.Y);
            if (!float.IsNaN(_lastSentMoveX) && Math.Abs(fx - _lastSentMoveX) < 1f && Math.Abs(fy - _lastSentMoveY) < 1f)
            {
                return;
            }

            if (_moveInFlight)
            {
                _hasPendingMove = true;
                _pendingMoveX = fx;
                _pendingMoveY = fy;
                return;
            }

            var now = DateTime.UtcNow;
            var throttleMs = _options.InspectEnabled ? 12 : 33;
            if ((now - _lastMoveSentUtc).TotalMilliseconds < throttleMs)
            {
                _hasPendingMove = true;
                _pendingMoveX = fx;
                _pendingMoveY = fy;
                return;
            }

            _ = PumpMouseMoveAsync(fx, fy);
        }

        private async Task PumpMouseMoveAsync(float x, float y)
        {
            _moveInFlight = true;
            try
            {
                var nextX = x;
                var nextY = y;
                while (!_disposed && _started)
                {
                    _hasPendingMove = false;
                    _lastMoveSentUtc = DateTime.UtcNow;
                    _lastSentMoveX = nextX;
                    _lastSentMoveY = nextY;
                    await _client.SendPointerEventAsync(_sessionId, "move", nextX, nextY).ConfigureAwait(true);
                    if (!_hasPendingMove) break;
                    if (Math.Abs(_pendingMoveX - _lastSentMoveX) < 1f && Math.Abs(_pendingMoveY - _lastSentMoveY) < 1f)
                    {
                        _hasPendingMove = false;
                        break;
                    }
                    nextX = _pendingMoveX;
                    nextY = _pendingMoveY;
                }
            }
            finally
            {
                _moveInFlight = false;
            }
        }

        private void OnImageMouseDown(object sender, MouseButtonEventArgs e)
        {
            _frameImage.Focus();
            var pt = e.GetPosition(_frameImage);
            _ = SendPointerAsync("down", (float)pt.X, (float)pt.Y);
        }

        private void OnImageMouseUp(object sender, MouseButtonEventArgs e)
        {
            var pt = e.GetPosition(_frameImage);
            _ = SendPointerAsync("up", (float)pt.X, (float)pt.Y);
        }

        private void OnImageMouseWheel(object sender, MouseWheelEventArgs e)
        {
            var pt = e.GetPosition(_frameImage);
            _ = _client.SendPointerEventAsync(_sessionId, "wheel", (float)pt.X, (float)pt.Y, 0f, -e.Delta / 2f);
            e.Handled = true;
        }

        private void OnImageKeyDown(object sender, KeyEventArgs e)
        {
            if (!_started || _disposed) return;
            var mods = Keyboard.Modifiers;
            _ = _client.SendKeyEventAsync(
                _sessionId,
                "keydown",
                e.Key.ToString(),
                null,
                (mods & ModifierKeys.Control) != 0,
                (mods & ModifierKeys.Shift) != 0,
                (mods & ModifierKeys.Alt) != 0,
                (mods & ModifierKeys.Windows) != 0);
        }

        private void OnImageTextInput(object sender, TextCompositionEventArgs e)
        {
            if (!_started || _disposed || string.IsNullOrEmpty(e.Text)) return;
            _ = _client.SendKeyEventAsync(_sessionId, "text", null, e.Text, false, false, false, false);
        }

        private Task SendPointerAsync(string kind, float x, float y)
        {
            if (!_started || _disposed) return Task.CompletedTask;
            return _client.SendPointerEventAsync(_sessionId, kind, x, y);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _resizeDebounce.Stop();
            _propDebounceTimer.Stop();
            _client.FrameReceived -= OnClientFrameReceived;
            _client.InspectHighlightReceived -= OnClientInspectHighlightReceived;
            _client.StatusChanged -= OnClientStatusChanged;
            _client.SourceRevealed -= OnClientSourceRevealed;

            var clientToShutdown = _client;
            var sessionId = _sessionId;
            var wasStarted = _started;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (wasStarted && clientToShutdown.IsRunning)
                    {
                        using (var cts = new System.Threading.CancellationTokenSource(300))
                        {
                            await clientToShutdown.CloseSessionAsync(sessionId, cts.Token).ConfigureAwait(false);
                        }
                        await clientToShutdown.ShutdownAsync().ConfigureAwait(false);
                    }
                }
                catch
                {
                    // Best-effort non-blocking shutdown.
                }
                finally
                {
                    clientToShutdown.Dispose();
                }
            });
        }

        private sealed class ScenarioItem
        {
            public ScenarioItem(string id, string name)
            {
                Id = id;
                Name = name;
            }

            public string Id { get; }
            public string Name { get; }
            public override string ToString() => Name;
        }

        private sealed class PropRowHandles
        {
            public Border Container { get; set; } = null!;
            public Button ResetButton { get; set; } = null!;
            public CheckBox? CheckBox { get; set; }
            public ComboBox? Combo { get; set; }
            public TextBox? TextBox { get; set; }
            public Border? ColorSwatch { get; set; }
        }
    }
}
