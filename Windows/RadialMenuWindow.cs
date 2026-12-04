using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics;
using WinUIEx;
using TaskTile.Helpers;
using TaskTile.Models;
using TaskTile.Services;

namespace TaskTile.Popups;

/// <summary>
/// A native WinUI 3 circular Radial menu that floats directly around the user's cursor.
/// Features:
/// - True transparent borderless window via WinUIEx TransparentTintBackdrop + TiledWindow style removal.
/// - Dynamic rounded annular-sector ("slice") geometry that scales with app count (1–16+).
/// - Balanced Fluent 2 colors, ThemeOverride (Auto/Light/Dark), AppIconStyle, RunningIndicatorStyle,
///   DisableRoundedCorners, DisableFloat, and toggleable UI flags.
/// - Crisp GPU Composition entrance, hover, and pulse animations (no XAML ScaleTransform raster blur).
/// </summary>
public sealed class RadialMenuWindow : Window
{
    /// <summary>Toggle alternating zebra slice colors (strict 1-0-1-0 lighter/darker).</summary>
    public static bool UseZebraStyle { get; set; } = true;

    /// <summary>Toggle the circular hub disc in the middle of the radial menu.</summary>
    public static bool ShowCenterCircle { get; set; } = true;

    /// <summary>Toggle the subtle glass well/border around each app icon.</summary>
    public static bool ShowAppIconBorder { get; set; } = true;

    /// <summary>Toggle per-slice Composition DropShadows.</summary>
    public static bool ShowShadows { get; set; } = true;

    /// <summary>Disable all animations (entrance + hover + pulse).</summary>
    public static bool DisableAllAnimations { get; set; } = false;

    /// <summary>Disable entrance bloom animation.</summary>
    public static bool DisableEntranceAnimation { get; set; } = false;

    /// <summary>Disable slice hover scale animation.</summary>
    public static bool DisableHoverAnimation { get; set; } = false;

    private readonly AppGroup _group;
    private readonly Canvas _canvasRoot;
    private DispatcherQueueTimer? _hitboxTimer;
    private bool _isClosing = false;
    private bool _isFlyoutOpen = false;
    private bool _isEditMode = false;
    private DateTime _openedAt;

    private int _screenCenterX;
    private int _screenCenterY;
    private double _innerRadius;
    private double _outerRadius;
    private double _hitboxRadius;
    private int _winSize;

    private readonly List<Microsoft.UI.Xaml.Shapes.Path> _slicePaths = new();
    private readonly List<Grid> _sliceContainers = new();

    public Guid GroupId => _group.Id;
    public bool IsEditMode => _isEditMode;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public int dwFlags;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class OPENFILENAME
    {
        public int lStructSize = 0;
        public IntPtr hwndOwner = IntPtr.Zero;
        public IntPtr hInstance = IntPtr.Zero;
        public string? lpstrFilter = null;
        public string? lpstrCustomFilter = null;
        public int nMaxCustFilter = 0;
        public int nFilterIndex = 0;
        public string? lpstrFile = null;
        public int nMaxFile = 0;
        public string? lpstrFileTitle = null;
        public int nMaxFileTitle = 0;
        public string? lpstrInitialDir = null;
        public string? lpstrTitle = null;
        public int Flags = 0;
        public short nFileOffset = 0;
        public short nFileExtension = 0;
        public string? lpstrDefExt = null;
        public IntPtr lCustData = IntPtr.Zero;
        public IntPtr lpfnHook = IntPtr.Zero;
        public string? lpTemplateName = null;
        public IntPtr pvReserved = IntPtr.Zero;
        public int dwReserved = 0;
        public int FlagsEx = 0;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativeMethods.POINT pt, int dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("comdlg32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool GetOpenFileName([In, Out] OPENFILENAME ofn);

    private sealed record FluentRadialPalette(
        bool IsDark,
        Windows.UI.Color AccentColor,
        Brush EvenSliceFill,
        Brush OddSliceFill,
        Brush HoverSliceFill,
        Brush CenterHubFill,
        Brush ElevationStroke,
        Brush HoverStroke,
        Brush CenterStroke,
        Brush IconWellFill,
        Brush IconWellBorder,
        Brush SecondaryTextBrush,
        Brush AccentBrush);

    public RadialMenuWindow(AppGroup group, bool isEditMode = false)
    {
        _group = group;
        _isEditMode = isEditMode;
        _openedAt = DateTime.UtcNow;

        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.IsResizable = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
            op.IsAlwaysOnTop = true;
            op.SetBorderAndTitleBar(false, false);
        }
        try { AppWindow.IsShownInSwitchers = false; } catch { }

        // True transparent WinUI 3 backdrop
        SystemBackdrop = new TransparentTintBackdrop();

        // Strip Win32 frame/caption styles + disable DWM border & corner rounding
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        HwndExtensions.ToggleWindowStyle(hwnd, false, WindowStyle.TiledWindow);

        int colorNone = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
        DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, ref colorNone, sizeof(int));

        int noRound = 1; // DWMWCP_DONOTROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref noRound, sizeof(int));

        // Calculate dynamic dimensions based on app count
        CalculateDimensions(out double orbitRadius, out double iconSize);

        // Root container: transparent canvas
        _canvasRoot = new Canvas
        {
            Width = _winSize,
            Height = _winSize,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };

        _canvasRoot.PointerMoved += CanvasRoot_PointerMoved;
        _canvasRoot.PointerPressed += CanvasRoot_PointerPressed;
        _canvasRoot.DoubleTapped += CanvasRoot_DoubleTapped;
        _canvasRoot.KeyDown += CanvasRoot_KeyDown;

        this.Content = _canvasRoot;

        // Build slices with Fluent 2 styling & GPU Composition bloom animation
        BuildSlicesUi(_winSize, orbitRadius, iconSize);

        // Position window centered on cursor
        PositionAtCursor(_winSize);

        // Auto-dismiss on window deactivation
        this.Activated += RadialMenuWindow_Activated;

        // Poll cursor every 25ms to detect when cursor leaves outer hitbox
        _hitboxTimer = this.DispatcherQueue.CreateTimer();
        _hitboxTimer.Interval = TimeSpan.FromMilliseconds(25);
        _hitboxTimer.Tick += HitboxTimer_Tick;
        _hitboxTimer.Start();
    }

    private bool ResolveIsDarkTheme()
    {
        var s = SettingsService.Current;
        int themeOverride = _group.ThemeOverride;
        if (themeOverride == 0 && s.ApplyGlobalConfigToPopups)
        {
            themeOverride = s.Theme;
        }

        if (themeOverride == 1) return false; // Light
        if (themeOverride == 2) return true;  // Dark

        var uiSettings = new Windows.UI.ViewManagement.UISettings();
        var bg = uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
        return bg.R < 128;
    }

    private static FluentRadialPalette CreateFluent2Palette(bool isDark)
    {
        var uiSettings = new Windows.UI.ViewManagement.UISettings();
        var accent = uiSettings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Accent);

        byte Blend(byte b, byte a, double t) => (byte)Math.Clamp((b * (1.0 - t)) + (a * t), 0, 255);
        Windows.UI.Color Tinted(byte neutral, double tintStrength) =>
            Windows.UI.Color.FromArgb(
                255,
                Blend(neutral, accent.R, tintStrength),
                Blend(neutral, accent.G, tintStrength),
                Blend(neutral, accent.B, tintStrength));

        // Balanced Windows 11 Fluent 2 neutral surface ramp:
        // Dark: #2C2C2C (44) / #242424 (36), Hover #383838 (56), Center #202020 (32)
        // Light: #FCFCFC (252) / #F0F0F0 (240), Hover #FFFFFF (255), Center #E8E8E8 (232)
        var evenColor = isDark ? Tinted(44, 0.05) : Tinted(252, 0.03);
        var oddColor = isDark ? Tinted(36, 0.04) : Tinted(240, 0.03);
        var hoverColor = isDark ? Tinted(56, 0.09) : Tinted(255, 0.07);
        var centerColor = isDark ? Tinted(32, 0.04) : Tinted(232, 0.03);

        var elevationStroke = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1)
        };
        if (isDark)
        {
            elevationStroke.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(34, 255, 255, 255), Offset = 0.0 });
            elevationStroke.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(16, 255, 255, 255), Offset = 0.35 });
            elevationStroke.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(12, 0, 0, 0), Offset = 1.0 });
        }
        else
        {
            elevationStroke.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(18, 0, 0, 0), Offset = 0.0 });
            elevationStroke.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(26, 0, 0, 0), Offset = 1.0 });
        }

        var hoverStroke = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1)
        };
        hoverStroke.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(95, accent.R, accent.G, accent.B), Offset = 0.0 });
        hoverStroke.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(isDark ? (byte)45 : (byte)55, 255, 255, 255), Offset = 1.0 });

        var centerStroke = new SolidColorBrush(
            isDark
                ? Windows.UI.Color.FromArgb(22, 255, 255, 255)
                : Windows.UI.Color.FromArgb(22, 0, 0, 0));

        var iconWellFill = new SolidColorBrush(
            isDark
                ? Windows.UI.Color.FromArgb(16, 255, 255, 255)
                : Windows.UI.Color.FromArgb(10, 0, 0, 0));

        var iconWellBorder = new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1)
        };
        iconWellBorder.GradientStops.Add(new GradientStop
        {
            Color = isDark ? Windows.UI.Color.FromArgb(30, 255, 255, 255) : Windows.UI.Color.FromArgb(20, 0, 0, 0),
            Offset = 0.0
        });
        iconWellBorder.GradientStops.Add(new GradientStop
        {
            Color = isDark ? Windows.UI.Color.FromArgb(10, 255, 255, 255) : Windows.UI.Color.FromArgb(10, 0, 0, 0),
            Offset = 1.0
        });

        var secondaryText = new SolidColorBrush(
            isDark
                ? Windows.UI.Color.FromArgb(190, 255, 255, 255)
                : Windows.UI.Color.FromArgb(180, 0, 0, 0));

        return new FluentRadialPalette(
            isDark,
            accent,
            new SolidColorBrush(evenColor),
            new SolidColorBrush(oddColor),
            new SolidColorBrush(hoverColor),
            new SolidColorBrush(centerColor),
            elevationStroke,
            hoverStroke,
            centerStroke,
            iconWellFill,
            iconWellBorder,
            secondaryText,
            new SolidColorBrush(accent));
    }

    private static void AttachShapeDropShadow(Grid shadowHost, Microsoft.UI.Xaml.Shapes.Shape shape, double width, double height, bool isDark)
    {
        if (!ShowShadows) return;

        shadowHost.Loaded += (_, _) =>
        {
            if (!ShowShadows) return;
            try
            {
                var compositor = ElementCompositionPreview.GetElementVisual(shadowHost).Compositor;
                var dropShadow = compositor.CreateDropShadow();
                dropShadow.Color = Microsoft.UI.Colors.Black;
                dropShadow.BlurRadius = 15f;
                dropShadow.Offset = new Vector3(0f, 3f, 0f);
                dropShadow.Opacity = isDark ? 0.28f : 0.14f;
                dropShadow.Mask = shape.GetAlphaMask();

                var spriteVisual = compositor.CreateSpriteVisual();
                spriteVisual.Size = new Vector2((float)width, (float)height);
                spriteVisual.Shadow = dropShadow;
                ElementCompositionPreview.SetElementChildVisual(shadowHost, spriteVisual);
            }
            catch { }
        };
    }

    private void CalculateDimensions(out double orbitRadius, out double iconSize)
    {
        iconSize = 26.0;
        int n = Math.Max(1, _group.Apps.Count + (_isEditMode ? 1 : 0));

        double sliceThickness = 64.0;
        double minInnerRadius = 46.0;

        double requiredMidR = (n * 54.0) / (2.0 * Math.PI);
        _innerRadius = Math.Max(minInnerRadius, requiredMidR - (sliceThickness / 2.0));
        _outerRadius = _innerRadius + sliceThickness;

        orbitRadius = (_innerRadius + _outerRadius) / 2.0;
        _hitboxRadius = _outerRadius + 24.0;

        _winSize = (int)Math.Ceiling((_hitboxRadius + 38.0) * 2.0);
        _winSize = Math.Max(304, _winSize);
    }

    private void HitboxTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (_isClosing || _isFlyoutOpen || _isEditMode) return;
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 120) return;

        if (NativeMethods.GetCursorPos(out var pt))
        {
            double dx = pt.X - _screenCenterX;
            double dy = pt.Y - _screenCenterY;
            double dist = Math.Sqrt(dx * dx + dy * dy);

            if (dist > _hitboxRadius)
            {
                Dismiss();
            }
        }
    }

    private void CanvasRoot_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_isClosing || _isFlyoutOpen || _isEditMode) return;
        if ((DateTime.UtcNow - _openedAt).TotalMilliseconds < 120) return;

        var pos = e.GetCurrentPoint(_canvasRoot).Position;
        double dx = pos.X - (_winSize / 2.0);
        double dy = pos.Y - (_winSize / 2.0);
        double dist = Math.Sqrt(dx * dx + dy * dy);

        if (dist > _hitboxRadius)
        {
            Dismiss();
        }
    }

    private void CanvasRoot_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!_isEditMode && !_isFlyoutOpen)
        {
            Dismiss();
        }
    }

    private void CanvasRoot_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!_isEditMode)
        {
            LaunchAllWithTrainAnim();
        }
    }

    private void RadialMenuWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated)
        {
            if (_isFlyoutOpen || _isEditMode) return;
            if ((DateTime.UtcNow - _openedAt).TotalMilliseconds > 250)
            {
                Dismiss();
            }
        }
    }

    private void CanvasRoot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape)
        {
            if (_isEditMode)
            {
                ExitEditMode();
            }
            else
            {
                Dismiss();
            }
            e.Handled = true;
        }
    }

    private void PositionAtCursor(int winSize)
    {
        NativeMethods.GetCursorPos(out var pt);
        int x = pt.X - winSize / 2;
        int y = pt.Y - winSize / 2;

        try
        {
            var hMon = MonitorFromPoint(pt, 2 /* MONITOR_DEFAULTTONEAREST */);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                int minX = mi.rcWork.left;
                int maxX = mi.rcWork.right - winSize;
                int minY = mi.rcWork.top;
                int maxY = mi.rcWork.bottom - winSize;

                x = Math.Clamp(x, minX, maxX);
                y = Math.Clamp(y, minY, maxY);
            }
        }
        catch { }

        AppWindow.MoveAndResize(new RectInt32(x, y, winSize, winSize));

        _screenCenterX = x + winSize / 2;
        _screenCenterY = y + winSize / 2;
    }

    private static Geometry BuildSliceGeometry(
        double cx, double cy,
        double innerRadius, double outerRadius,
        double startAngle, double endAngle,
        int totalCount,
        double gapPx = 4.0,
        double cornerRadius = 10.0)
    {
        if (totalCount == 1)
        {
            var group = new GeometryGroup { FillRule = FillRule.EvenOdd };
            group.Children.Add(new EllipseGeometry { Center = new Windows.Foundation.Point(cx, cy), RadiusX = outerRadius, RadiusY = outerRadius });
            group.Children.Add(new EllipseGeometry { Center = new Windows.Foundation.Point(cx, cy), RadiusX = innerRadius, RadiusY = innerRadius });
            return group;
        }

        double halfGap = gapPx / 2.0;
        double r = Math.Min(cornerRadius, (outerRadius - innerRadius) * 0.35);

        double gapIn = Math.Asin(Math.Clamp(halfGap / innerRadius, 0, 0.9));
        double gapOut = Math.Asin(Math.Clamp(halfGap / outerRadius, 0, 0.9));

        double aIn1 = startAngle + gapIn;
        double aIn2 = endAngle - gapIn;
        double aOut1 = startAngle + gapOut;
        double aOut2 = endAngle - gapOut;

        double arcOffIn = Math.Min(r / innerRadius, (aIn2 - aIn1) * 0.4);
        double arcOffOut = Math.Min(r / outerRadius, (aOut2 - aOut1) * 0.4);

        double rIn = innerRadius + r;
        double rOut = outerRadius - r;
        double gapRIn = Math.Asin(Math.Clamp(halfGap / rIn, 0, 0.9));
        double gapROut = Math.Asin(Math.Clamp(halfGap / rOut, 0, 0.9));

        Windows.Foundation.Point Pt(double rad, double ang) =>
            new(cx + rad * Math.Cos(ang), cy + rad * Math.Sin(ang));

        var fig = new PathFigure
        {
            StartPoint = Pt(rIn, startAngle + gapRIn),
            IsClosed = true,
            IsFilled = true
        };

        // Left radial edge -> outer-start corner
        fig.Segments.Add(new LineSegment { Point = Pt(rOut, startAngle + gapROut) });
        if (r > 0.5)
        {
            fig.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = Pt(outerRadius, aOut1),
                Point2 = Pt(outerRadius, aOut1 + arcOffOut)
            });
        }

        // Outer arc -> outer-end corner
        double outerSweep = (aOut2 - arcOffOut) - (aOut1 + arcOffOut);
        fig.Segments.Add(new ArcSegment
        {
            Point = Pt(outerRadius, aOut2 - arcOffOut),
            Size = new Windows.Foundation.Size(outerRadius, outerRadius),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = outerSweep > Math.PI
        });
        if (r > 0.5)
        {
            fig.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = Pt(outerRadius, aOut2),
                Point2 = Pt(rOut, endAngle - gapROut)
            });
        }

        // Right radial edge -> inner-end corner
        fig.Segments.Add(new LineSegment { Point = Pt(rIn, endAngle - gapRIn) });
        if (r > 0.5)
        {
            fig.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = Pt(innerRadius, aIn2),
                Point2 = Pt(innerRadius, aIn2 - arcOffIn)
            });
        }

        // Inner arc -> inner-start corner
        double innerSweep = (aIn2 - arcOffIn) - (aIn1 + arcOffIn);
        fig.Segments.Add(new ArcSegment
        {
            Point = Pt(innerRadius, aIn1 + arcOffIn),
            Size = new Windows.Foundation.Size(innerRadius, innerRadius),
            SweepDirection = SweepDirection.Counterclockwise,
            IsLargeArc = innerSweep > Math.PI
        });
        if (r > 0.5)
        {
            fig.Segments.Add(new QuadraticBezierSegment
            {
                Point1 = Pt(innerRadius, aIn1),
                Point2 = fig.StartPoint
            });
        }

        var geom = new PathGeometry();
        geom.Figures.Add(fig);
        return geom;
    }

    private void BuildSlicesUi(int winSize, double orbitRadius, double iconSize)
    {
        double center = winSize / 2.0;
        _slicePaths.Clear();
        _sliceContainers.Clear();

        var s = SettingsService.Current;
        bool isDark = ResolveIsDarkTheme();
        _canvasRoot.RequestedTheme = isDark ? ElementTheme.Dark : ElementTheme.Light;

        bool disableCorners = _group.DisableRoundedCorners || s.DisableRoundedCorners;
        bool disableGap = _group.DisableFloat || s.DisableFloat;
        bool skipEntrance = DisableAllAnimations || DisableEntranceAnimation || _group.DisableAnimation || s.DisableAnimation;

        double gapPx = disableGap ? 0.0 : 4.0;
        double cornerRadius = disableCorners ? 0.0 : 10.0;

        var palette = CreateFluent2Palette(isDark);
        var apps = _group.Apps;

        // Center hub
        if (_isEditMode)
        {
            var centerPill = new Border
            {
                CornerRadius = new CornerRadius(disableCorners ? 0 : 16),
                Background = palette.CenterHubFill,
                BorderBrush = palette.ElevationStroke,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 5, 8, 5)
            };

            var pillStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center
            };

            pillStack.Children.Add(new FontIcon
            {
                Glyph = "\uE70F",
                FontSize = 11,
                Foreground = palette.AccentBrush,
                VerticalAlignment = VerticalAlignment.Center
            });

            pillStack.Children.Add(new TextBlock
            {
                Text = $"Editing {_group.Name}",
                FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                MaxWidth = 90,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            var doneBtn = new Button
            {
                Content = "Done",
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Padding = new Thickness(8, 2, 8, 2),
                Height = 24,
                CornerRadius = new CornerRadius(disableCorners ? 0 : 6),
                Style = (Style)Application.Current.Resources["AccentButtonStyle"]
            };
            doneBtn.Click += (_, _) => ExitEditMode();
            pillStack.Children.Add(doneBtn);

            centerPill.Child = pillStack;
            centerPill.Measure(new Windows.Foundation.Size(200, 50));
            double pillW = Math.Max(140, centerPill.DesiredSize.Width);
            double pillH = 34;
            Canvas.SetLeft(centerPill, center - (pillW / 2.0));
            Canvas.SetTop(centerPill, center - (pillH / 2.0));
            Canvas.SetZIndex(centerPill, 20);
            _canvasRoot.Children.Add(centerPill);
        }
        else if (ShowCenterCircle)
        {
            double discDiameter = disableGap ? (_innerRadius * 2.0) : ((_innerRadius * 2.0) - 8.0);
            var centerContainer = new Grid
            {
                Width = discDiameter,
                Height = discDiameter,
                IsHitTestVisible = false
            };
            var centerShadowHost = new Grid
            {
                Width = discDiameter,
                Height = discDiameter,
                IsHitTestVisible = false
            };
            var centerEllipse = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = discDiameter,
                Height = discDiameter,
                Fill = palette.CenterHubFill,
                Stroke = palette.CenterStroke,
                StrokeThickness = 1,
                IsHitTestVisible = false
            };
            AttachShapeDropShadow(centerShadowHost, centerEllipse, discDiameter, discDiameter, palette.IsDark);
            centerContainer.Children.Add(centerShadowHost);
            centerContainer.Children.Add(centerEllipse);

            Canvas.SetLeft(centerContainer, center - (discDiameter / 2.0));
            Canvas.SetTop(centerContainer, center - (discDiameter / 2.0));
            _canvasRoot.Children.Add(centerContainer);
        }

        if (apps.Count == 0 && !_isEditMode)
        {
            var emptyCard = new Border
            {
                Width = 140,
                Height = 44,
                CornerRadius = new CornerRadius(disableCorners ? 0 : 10),
                Background = palette.EvenSliceFill,
                BorderBrush = palette.ElevationStroke,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 6, 10, 6)
            };
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            panel.Children.Add(new FontIcon
            {
                Glyph = "\uEE94",
                FontSize = 14,
                Foreground = palette.AccentBrush
            });
            panel.Children.Add(new TextBlock
            {
                Text = "No apps in group",
                FontSize = 11,
                Foreground = palette.SecondaryTextBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            emptyCard.Child = panel;
            Canvas.SetLeft(emptyCard, center - 70);
            Canvas.SetTop(emptyCard, center - 22);
            _canvasRoot.Children.Add(emptyCard);
            return;
        }

        int totalItems = apps.Count + (_isEditMode ? 1 : 0);
        double sliceSpan = (2.0 * Math.PI) / totalItems;
        double startOffset = (totalItems % 2 == 0) ? (sliceSpan / 2.0) : 0.0;

        // Strict 1-0-1-0 alternating zebra pattern clockwise around the ring:
        // even indices (0, 2, 4...) -> lighter EvenSliceFill; odd indices (1, 3, 5...) -> darker OddSliceFill.
        for (int i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            double centerAngle = -Math.PI / 2.0 + startOffset + (i * sliceSpan);
            Brush sliceFill = (UseZebraStyle && (i % 2 == 1)) ? palette.OddSliceFill : palette.EvenSliceFill;

            var (container, slicePath, iconCenterX, iconCenterY) =
                CreateSliceItem(app, centerAngle, sliceSpan, totalItems, orbitRadius, iconSize, gapPx, cornerRadius, disableCorners, sliceFill, palette);

            _slicePaths.Add(slicePath);
            _sliceContainers.Add(container);

            Canvas.SetLeft(container, 0);
            Canvas.SetTop(container, 0);
            _canvasRoot.Children.Add(container);

            if (!skipEntrance)
            {
                StartSliceCompositionEntrance(container, center, iconCenterX, iconCenterY, i);
            }
            else
            {
                var visual = ElementCompositionPreview.GetElementVisual(container);
                visual.CenterPoint = new Vector3((float)iconCenterX, (float)iconCenterY, 0f);
                visual.Offset = Vector3.Zero;
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
            }
        }

        if (_isEditMode)
        {
            int addIndex = apps.Count;
            double centerAngle = -Math.PI / 2.0 + startOffset + (addIndex * sliceSpan);
            Brush addFill = (UseZebraStyle && (addIndex % 2 == 1)) ? palette.OddSliceFill : palette.EvenSliceFill;

            var (addContainer, iconCenterX, iconCenterY) =
                CreateAddAppSliceItem(centerAngle, sliceSpan, totalItems, orbitRadius, gapPx, cornerRadius, addFill, palette);

            Canvas.SetLeft(addContainer, 0);
            Canvas.SetTop(addContainer, 0);
            _canvasRoot.Children.Add(addContainer);

            if (!skipEntrance)
            {
                StartSliceCompositionEntrance(addContainer, center, iconCenterX, iconCenterY, addIndex);
            }
            else
            {
                var visual = ElementCompositionPreview.GetElementVisual(addContainer);
                visual.CenterPoint = new Vector3((float)iconCenterX, (float)iconCenterY, 0f);
                visual.Offset = Vector3.Zero;
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
            }
        }
    }

    private static void StartSliceCompositionEntrance(
        Grid container,
        double center,
        double iconCenterX,
        double iconCenterY,
        int index)
    {
        var visual = ElementCompositionPreview.GetElementVisual(container);
        var compositor = visual.Compositor;

        visual.CenterPoint = new Vector3((float)iconCenterX, (float)iconCenterY, 0f);

        float deltaX = (float)(center - iconCenterX) * 0.35f;
        float deltaY = (float)(center - iconCenterY) * 0.35f;

        visual.Offset = new Vector3(deltaX, deltaY, 0f);
        visual.Scale = new Vector3(0.76f, 0.76f, 1f);
        visual.Opacity = 0f;

        var delay = TimeSpan.FromMilliseconds(index * 28);
        var duration = TimeSpan.FromMilliseconds(190);
        var backEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.34f, 1.42f), new Vector2(0.64f, 1f));
        var fadeEase = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));

        var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.DelayTime = delay;
        offsetAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        offsetAnim.Duration = duration;
        offsetAnim.InsertKeyFrame(0f, new Vector3(deltaX, deltaY, 0f));
        offsetAnim.InsertKeyFrame(1f, Vector3.Zero, backEase);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.DelayTime = delay;
        scaleAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        scaleAnim.Duration = duration;
        scaleAnim.InsertKeyFrame(0f, new Vector3(0.76f, 0.76f, 1f));
        scaleAnim.InsertKeyFrame(1f, Vector3.One, backEase);

        var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.DelayTime = delay;
        opacityAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        opacityAnim.Duration = TimeSpan.FromMilliseconds(130);
        opacityAnim.InsertKeyFrame(0f, 0f);
        opacityAnim.InsertKeyFrame(1f, 1f, fadeEase);

        visual.StartAnimation("Offset", offsetAnim);
        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Opacity", opacityAnim);
    }

    private static void AnimateSliceScale(Grid container, float targetScale, int durationMs = 120)
    {
        var visual = ElementCompositionPreview.GetElementVisual(container);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.Duration = TimeSpan.FromMilliseconds(durationMs);
        scaleAnim.InsertKeyFrame(1f, new Vector3(targetScale, targetScale, 1f), ease);
        visual.StartAnimation("Scale", scaleAnim);
    }

    private static string? ResolveStyledIconPath(AppEntry app, int appIconStyle, Windows.UI.Color accent)
    {
        string? rawPath = (!string.IsNullOrEmpty(app.IconPath) && File.Exists(app.IconPath))
            ? app.IconPath
            : (!string.IsNullOrEmpty(app.ExePath) ? IconHelper.GetOrExtractIcon(app.ExePath) : null);

        if (string.IsNullOrEmpty(rawPath) || !File.Exists(rawPath)) return null;

        // 0 = Default, 1 = Monochrome, 2 = One-Tone (and legacy 3 = One-Tone)
        if (appIconStyle == 1)
        {
            try
            {
                using var bmp = new System.Drawing.Bitmap(rawPath);
                float[][] matrixElements =
                {
                    new[] { 0.33f, 0.33f, 0.33f, 0f, 0f },
                    new[] { 0.33f, 0.33f, 0.33f, 0f, 0f },
                    new[] { 0.33f, 0.33f, 0.33f, 0f, 0f },
                    new[] { 0f,    0f,    0f,    1f, 0f },
                    new[] { 0f,    0f,    0f,    0f, 1f }
                };
                var cm = new System.Drawing.Imaging.ColorMatrix(matrixElements);
                using var ia = new System.Drawing.Imaging.ImageAttributes();
                ia.SetColorMatrix(cm, System.Drawing.Imaging.ColorMatrixFlag.Default, System.Drawing.Imaging.ColorAdjustType.Bitmap);

                using var outBmp = new System.Drawing.Bitmap(bmp.Width, bmp.Height);
                using (var gfx = System.Drawing.Graphics.FromImage(outBmp))
                {
                    gfx.DrawImage(bmp, new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height), 0, 0, bmp.Width, bmp.Height, System.Drawing.GraphicsUnit.Pixel, ia);
                }

                string safeName = Path.GetFileNameWithoutExtension(rawPath);
                string tmp = Path.Combine(Path.GetTempPath(), $"radial_mono_{safeName}.png");
                outBmp.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
                return tmp;
            }
            catch { return rawPath; }
        }
        else if (appIconStyle == 2 || appIconStyle == 3)
        {
            try
            {
                using var bmp = new System.Drawing.Bitmap(rawPath);
                float r = accent.R / 255f;
                float g = accent.G / 255f;
                float b = accent.B / 255f;
                float[][] matrixElements =
                {
                    new[] { 0.33f * r, 0.33f * g, 0.33f * b, 0f, 0f },
                    new[] { 0.33f * r, 0.33f * g, 0.33f * b, 0f, 0f },
                    new[] { 0.33f * r, 0.33f * g, 0.33f * b, 0f, 0f },
                    new[] { 0f,        0f,        0f,        1f, 0f },
                    new[] { 0f,        0f,        0f,        0f, 1f }
                };
                var cm = new System.Drawing.Imaging.ColorMatrix(matrixElements);
                using var ia = new System.Drawing.Imaging.ImageAttributes();
                ia.SetColorMatrix(cm, System.Drawing.Imaging.ColorMatrixFlag.Default, System.Drawing.Imaging.ColorAdjustType.Bitmap);

                using var outBmp = new System.Drawing.Bitmap(bmp.Width, bmp.Height);
                using (var gfx = System.Drawing.Graphics.FromImage(outBmp))
                {
                    gfx.DrawImage(bmp, new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height), 0, 0, bmp.Width, bmp.Height, System.Drawing.GraphicsUnit.Pixel, ia);
                }

                string safeName = Path.GetFileNameWithoutExtension(rawPath);
                string tmp = Path.Combine(Path.GetTempPath(), $"radial_onetone_{safeName}.png");
                outBmp.Save(tmp, System.Drawing.Imaging.ImageFormat.Png);
                return tmp;
            }
            catch { return rawPath; }
        }

        return rawPath;
    }

    private (Grid container, Microsoft.UI.Xaml.Shapes.Path slicePath, double iconCenterX, double iconCenterY)
        CreateSliceItem(
            AppEntry app,
            double centerAngle,
            double sliceSpan,
            int totalItems,
            double orbitRadius,
            double iconSize,
            double gapPx,
            double cornerRadius,
            bool disableCorners,
            Brush sliceFill,
            FluentRadialPalette palette)
    {
        double center = _winSize / 2.0;
        double startAngle = centerAngle - (sliceSpan / 2.0);
        double endAngle = centerAngle + (sliceSpan / 2.0);

        double iconCenterX = center + orbitRadius * Math.Cos(centerAngle);
        double iconCenterY = center + orbitRadius * Math.Sin(centerAngle);

        var container = new Grid
        {
            Width = _winSize,
            Height = _winSize
        };

        var shadowHost = new Grid
        {
            Width = _winSize,
            Height = _winSize,
            IsHitTestVisible = false
        };

        var slicePath = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = BuildSliceGeometry(center, center, _innerRadius, _outerRadius, startAngle, endAngle, totalItems, gapPx, cornerRadius),
            Fill = sliceFill,
            Stroke = palette.ElevationStroke,
            StrokeThickness = 1
        };

        AttachShapeDropShadow(shadowHost, slicePath, _winSize, _winSize, palette.IsDark);
        ToolTipService.SetToolTip(slicePath, app.Name);
        slicePath.ContextFlyout = CreateAppContextMenu(app);

        var iconHost = new Grid
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(disableCorners ? 0 : 8),
            Background = ShowAppIconBorder ? palette.IconWellFill : null,
            BorderBrush = ShowAppIconBorder ? palette.IconWellBorder : null,
            BorderThickness = ShowAppIconBorder ? new Thickness(1) : new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(iconCenterX - 19, iconCenterY - 19, 0, 0),
            IsHitTestVisible = false
        };

        var img = new Image
        {
            Width = iconSize,
            Height = iconSize,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        iconHost.Children.Add(img);

        // Running app indicator (0 = Bar, 1 = Corner Dot)
        int indicatorStyle = _group.RunningIndicatorStyle >= 0
            ? _group.RunningIndicatorStyle
            : SettingsService.Current.RunningIndicatorStyle;

        var runningBar = new Border
        {
            Width = 14,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = palette.AccentBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 1),
            Visibility = Visibility.Collapsed
        };

        var runningDot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = palette.AccentBrush,
            BorderBrush = palette.EvenSliceFill,
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 1, 1),
            Visibility = Visibility.Collapsed
        };

        iconHost.Children.Add(runningBar);
        iconHost.Children.Add(runningDot);

        int iconStyle = _group.AppIconStyle;
        var accent = palette.AccentColor;

        _ = System.Threading.Tasks.Task.Run(() =>
        {
            string? resolvedIcon = ResolveStyledIconPath(app, iconStyle, accent);
            bool isRunning = !string.IsNullOrEmpty(app.ExePath) && AppRunningService.IsAppRunning(app.ExePath);
            return (resolvedIcon, isRunning);
        }).ContinueWith(t =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                var (resolvedIcon, isRunning) = t.Result;
                if (!string.IsNullOrEmpty(resolvedIcon) && File.Exists(resolvedIcon))
                {
                    try
                    {
                        var bi = new BitmapImage(new Uri(resolvedIcon))
                        {
                            DecodePixelWidth = 56,
                            DecodePixelHeight = 56
                        };
                        img.Source = bi;
                    }
                    catch { }
                }
                else
                {
                    img.Visibility = Visibility.Collapsed;
                    iconHost.Children.Insert(0, new FontIcon
                    {
                        Glyph = "\uE71D",
                        FontSize = 18,
                        Foreground = palette.AccentBrush
                    });
                }

                if (isRunning && !_isEditMode)
                {
                    if (indicatorStyle == 1)
                        runningDot.Visibility = Visibility.Visible;
                    else
                        runningBar.Visibility = Visibility.Visible;
                }
            });
        });

        container.Children.Add(shadowHost);
        container.Children.Add(slicePath);
        container.Children.Add(iconHost);

        bool skipHover = DisableAllAnimations || DisableHoverAnimation || _group.DisableAnimation || SettingsService.Current.DisableAnimation;

        slicePath.PointerEntered += (_, _) =>
        {
            Canvas.SetZIndex(container, 10);
            slicePath.Fill = palette.HoverSliceFill;
            slicePath.Stroke = palette.HoverStroke;
            if (!skipHover)
            {
                AnimateSliceScale(container, 1.05f, 120);
            }
        };

        slicePath.PointerExited += (_, _) =>
        {
            Canvas.SetZIndex(container, 0);
            slicePath.Fill = sliceFill;
            slicePath.Stroke = palette.ElevationStroke;
            if (!skipHover)
            {
                AnimateSliceScale(container, 1.0f, 120);
            }
        };

        slicePath.PointerPressed += (_, e) =>
        {
            if (_isEditMode) return;
            if (e.GetCurrentPoint(slicePath).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                LaunchApp(app);
                Dismiss();
            }
        };

        if (_isEditMode)
        {
            var removeBtn = new Button
            {
                Width = 20,
                Height = 20,
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(iconCenterX + 8, iconCenterY - 26, 0, 0),
                CornerRadius = new CornerRadius(disableCorners ? 0 : 6),
                Background = palette.HoverSliceFill,
                BorderBrush = palette.ElevationStroke,
                BorderThickness = new Thickness(1),
                Content = new FontIcon
                {
                    Glyph = "\uE711",
                    FontSize = 8,
                    Foreground = palette.SecondaryTextBrush
                }
            };
            ToolTipService.SetToolTip(removeBtn, $"Remove {app.Name}");
            removeBtn.Click += (_, _) => RemoveApp(app);
            container.Children.Add(removeBtn);
        }

        return (container, slicePath, iconCenterX, iconCenterY);
    }

    private (Grid container, double iconCenterX, double iconCenterY)
        CreateAddAppSliceItem(
            double centerAngle,
            double sliceSpan,
            int totalItems,
            double orbitRadius,
            double gapPx,
            double cornerRadius,
            Brush sliceFill,
            FluentRadialPalette palette)
    {
        double center = _winSize / 2.0;
        double startAngle = centerAngle - (sliceSpan / 2.0);
        double endAngle = centerAngle + (sliceSpan / 2.0);

        double iconCenterX = center + orbitRadius * Math.Cos(centerAngle);
        double iconCenterY = center + orbitRadius * Math.Sin(centerAngle);

        var container = new Grid
        {
            Width = _winSize,
            Height = _winSize
        };

        var shadowHost = new Grid
        {
            Width = _winSize,
            Height = _winSize,
            IsHitTestVisible = false
        };

        var slicePath = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = BuildSliceGeometry(center, center, _innerRadius, _outerRadius, startAngle, endAngle, totalItems, gapPx, cornerRadius),
            Fill = sliceFill,
            Stroke = palette.ElevationStroke,
            StrokeThickness = 1.5
        };

        AttachShapeDropShadow(shadowHost, slicePath, _winSize, _winSize, palette.IsDark);
        ToolTipService.SetToolTip(slicePath, "Add application to radial menu");

        var addIcon = new FontIcon
        {
            Glyph = "\uE710",
            FontSize = 18,
            Foreground = palette.AccentBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(iconCenterX - 9, iconCenterY - 9, 0, 0),
            IsHitTestVisible = false
        };

        container.Children.Add(shadowHost);
        container.Children.Add(slicePath);
        container.Children.Add(addIcon);

        bool skipHover = DisableAllAnimations || DisableHoverAnimation || _group.DisableAnimation || SettingsService.Current.DisableAnimation;

        slicePath.PointerEntered += (_, _) =>
        {
            Canvas.SetZIndex(container, 10);
            slicePath.Fill = palette.HoverSliceFill;
            slicePath.Stroke = palette.HoverStroke;
            if (!skipHover)
            {
                AnimateSliceScale(container, 1.06f, 90);
            }
        };

        slicePath.PointerExited += (_, _) =>
        {
            Canvas.SetZIndex(container, 0);
            slicePath.Fill = sliceFill;
            slicePath.Stroke = palette.ElevationStroke;
            if (!skipHover)
            {
                AnimateSliceScale(container, 1.0f, 90);
            }
        };

        slicePath.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(slicePath).Properties.IsLeftButtonPressed)
            {
                e.Handled = true;
                ShowAddAppMenu(slicePath);
            }
        };

        return (container, iconCenterX, iconCenterY);
    }

    private MenuFlyout CreateAppContextMenu(AppEntry app)
    {
        var menu = new MenuFlyout();

        var openItem = new MenuFlyoutItem { Text = "Open" };
        openItem.Icon = new FontIcon { Glyph = "\uE768" };
        openItem.Click += (_, _) => { LaunchApp(app); Dismiss(); };
        menu.Items.Add(openItem);

        var adminItem = new MenuFlyoutItem { Text = "Run as administrator" };
        adminItem.Icon = new FontIcon { Glyph = "\uE7EF" };
        adminItem.Click += (_, _) => { LaunchAppAsAdmin(app); Dismiss(); };
        menu.Items.Add(adminItem);

        if (!string.IsNullOrEmpty(app.ExePath))
        {
            var locItem = new MenuFlyoutItem { Text = "Open file location" };
            locItem.Icon = new FontIcon { Glyph = "\uE838" };
            locItem.Click += (_, _) => { OpenFileLocation(app.ExePath); Dismiss(); };
            menu.Items.Add(locItem);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var editItem = new MenuFlyoutItem { Text = _isEditMode ? "Done editing" : "Edit group" };
        editItem.Icon = new FontIcon { Glyph = "\uE70F" };
        editItem.Click += (_, _) => ToggleEditMode();
        menu.Items.Add(editItem);

        var removeItem = new MenuFlyoutItem { Text = "Remove from radial menu" };
        removeItem.Icon = new FontIcon { Glyph = "\uE74D" };
        removeItem.Click += (_, _) => RemoveApp(app);
        menu.Items.Add(removeItem);

        var settingsItem = new MenuFlyoutItem { Text = "Group settings in TaskTile" };
        settingsItem.Icon = new FontIcon { Glyph = "\uE713" };
        settingsItem.Click += (_, _) =>
        {
            Dismiss();
            OpenGroupSettingsInTaskTile();
        };
        menu.Items.Add(settingsItem);

        menu.Opening += (_, _) => _isFlyoutOpen = true;
        menu.Closed += (_, _) =>
        {
            _isFlyoutOpen = false;
            _openedAt = DateTime.UtcNow;
        };

        return menu;
    }

    private void ShowAddAppMenu(FrameworkElement target)
    {
        _isFlyoutOpen = true;
        var flyout = new MenuFlyout();

        var installedItem = new MenuFlyoutItem { Text = "Installed app..." };
        installedItem.Icon = new FontIcon { Glyph = "\uE71D" };
        installedItem.Click += (_, _) => ShowInstalledAppsPicker();
        flyout.Items.Add(installedItem);

        var browseItem = new MenuFlyoutItem { Text = "Browse for file..." };
        browseItem.Icon = new FontIcon { Glyph = "\uE838" };
        browseItem.Click += (_, _) => ShowFilePicker();
        flyout.Items.Add(browseItem);

        flyout.Closed += (_, _) =>
        {
            _isFlyoutOpen = false;
            _openedAt = DateTime.UtcNow;
        };

        flyout.ShowAt(target);
    }

    private void ShowInstalledAppsPicker()
    {
        try
        {
            _isFlyoutOpen = true;
            var parentRect = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
            var pickerWin = new InstalledAppsPickerWindow(
                parentRect,
                onAppSelected: (entry) =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        _isFlyoutOpen = false;
                        _openedAt = DateTime.UtcNow;
                        AddAppToGroup(entry.Name, entry.ExePath);
                    });
                },
                onBrowseFile: () =>
                {
                    DispatcherQueue.TryEnqueue(() => ShowFilePicker());
                });

            pickerWin.Closed += (_, _) =>
            {
                _isFlyoutOpen = false;
                _openedAt = DateTime.UtcNow;
            };
            pickerWin.Activate();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RadialMenuWindow] Error opening installed apps picker: {ex.Message}");
            ShowFilePicker();
        }
    }

    private void ShowFilePicker()
    {
        _isFlyoutOpen = true;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            var picked = PickExecutableWin32(hwnd);
            DispatcherQueue.TryEnqueue(() =>
            {
                _isFlyoutOpen = false;
                _openedAt = DateTime.UtcNow;
                if (!string.IsNullOrEmpty(picked) && File.Exists(picked))
                {
                    var name = Path.GetFileNameWithoutExtension(picked);
                    AddAppToGroup(name, picked);
                }
            });
        });
    }

    private static string? PickExecutableWin32(IntPtr hwnd)
    {
        var ofn = new OPENFILENAME();
        ofn.lStructSize = Marshal.SizeOf(ofn);
        ofn.hwndOwner = hwnd;
        ofn.lpstrFilter = "Applications & Shortcuts (*.exe;*.lnk;*.url;*.bat;*.cmd;*.msi)\0*.exe;*.lnk;*.url;*.bat;*.cmd;*.msi\0All Files (*.*)\0*.*\0\0";
        ofn.lpstrFile = new string(new char[2048]);
        ofn.nMaxFile = 2048;
        ofn.lpstrTitle = "Select an Application or Shortcut for Radial Menu";
        ofn.Flags = 0x00001000 | 0x00000800 | 0x00080000 | 0x00000008;

        if (GetOpenFileName(ofn))
        {
            return ofn.lpstrFile?.TrimEnd('\0');
        }
        return null;
    }

    private void AddAppToGroup(string name, string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        var newEntry = new AppEntry
        {
            Name = name,
            ExePath = exePath,
            TileSize = 1
        };
        _group.Apps.Add(newEntry);
        GroupService.Instance.Save();
        RebuildUi();
    }

    private void RemoveApp(AppEntry app)
    {
        _group.Apps.Remove(app);
        GroupService.Instance.Save();
        RebuildUi();
    }

    private void RebuildUi()
    {
        _canvasRoot.Children.Clear();
        CalculateDimensions(out double orbitRadius, out double iconSize);
        _canvasRoot.Width = _winSize;
        _canvasRoot.Height = _winSize;
        AppWindow.Resize(new SizeInt32(_winSize, _winSize));
        BuildSlicesUi(_winSize, orbitRadius, iconSize);
    }

    public void ToggleEditMode()
    {
        if (_isEditMode)
            ExitEditMode();
        else
            EnterEditMode();
    }

    public void EnterEditMode()
    {
        if (_isEditMode) return;
        _isEditMode = true;
        _openedAt = DateTime.UtcNow;
        RebuildUi();
    }

    public void ExitEditMode()
    {
        if (!_isEditMode) return;
        _isEditMode = false;
        _openedAt = DateTime.UtcNow;
        RebuildUi();
    }

    /// <summary>
    /// Launches all apps in a delayed train sequence with sequential slice pulse animations.
    /// </summary>
    public void LaunchAllWithTrainAnim()
    {
        if (_isClosing) return;
        _isClosing = true;
        _hitboxTimer?.Stop();

        var apps = _group.Apps.ToList();
        if (apps.Count == 0)
        {
            Dismiss();
            return;
        }

        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            for (int i = 0; i < apps.Count; i++)
            {
                var app = apps[i];
                int index = i;

                if (!DisableAllAnimations)
                {
                    DispatcherQueue.TryEnqueue(() => PulseSlice(index));
                }
                LaunchApp(app);

                if (i < apps.Count - 1)
                {
                    await System.Threading.Tasks.Task.Delay(120);
                }
            }

            await System.Threading.Tasks.Task.Delay(260);
            DispatcherQueue.TryEnqueue(() =>
            {
                try { RadialMenuManager.CloseCurrent(); } catch { }
            });
        });
    }

    private void PulseSlice(int index)
    {
        if (index < 0 || index >= _slicePaths.Count || index >= _sliceContainers.Count) return;
        var slicePath = _slicePaths[index];
        var container = _sliceContainers[index];

        Canvas.SetZIndex(container, 10);
        slicePath.Stroke = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
        slicePath.Fill = (Brush)Application.Current.Resources["AccentFillColorSecondaryBrush"];

        if (DisableAllAnimations) return;

        var visual = ElementCompositionPreview.GetElementVisual(container);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));

        var pulseAnim = compositor.CreateVector3KeyFrameAnimation();
        pulseAnim.Duration = TimeSpan.FromMilliseconds(220);
        pulseAnim.InsertKeyFrame(0f, Vector3.One);
        pulseAnim.InsertKeyFrame(0.5f, new Vector3(1.12f, 1.12f, 1f), ease);
        pulseAnim.InsertKeyFrame(1f, Vector3.One, ease);
        visual.StartAnimation("Scale", pulseAnim);
    }

    private static void LaunchApp(AppEntry app)
    {
        if (string.IsNullOrWhiteSpace(app.ExePath)) return;
        bool isShift = TaskTile.Services.AppRunningService.IsShiftPressed();
        if (!isShift && TaskTile.Services.AppRunningService.IsAppRunning(app.ExePath))
        {
            if (TaskTile.Services.AppRunningService.TryActivateRunningInstance(app.ExePath))
            {
                return;
            }
        }

        try
        {
            var psi = new ProcessStartInfo(app.ExePath)
            {
                UseShellExecute = true
            };

            try
            {
                if (File.Exists(app.ExePath) || Directory.Exists(app.ExePath))
                {
                    var dir = Path.GetDirectoryName(app.ExePath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        psi.WorkingDirectory = dir;
                }
            }
            catch { }

            var proc = Process.Start(psi);
            if (proc != null)
            {
                TaskTile.Services.AppRunningService.RegisterLaunchedProcess(app.ExePath, proc.Id);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RadialMenuWindow] Launch error for {app.Name}: {ex.Message}");
        }
    }

    private static void LaunchAppAsAdmin(AppEntry app)
    {
        if (string.IsNullOrWhiteSpace(app.ExePath)) return;
        try
        {
            var psi = new ProcessStartInfo(app.ExePath)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RadialMenuWindow] Admin launch error for {app.Name}: {ex.Message}");
        }
    }

    private static void OpenFileLocation(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void OpenGroupSettingsInTaskTile()
    {
        try
        {
            if (App.MainWindowInstance != null)
            {
                App.MainWindowInstance.DispatcherQueue.TryEnqueue(() =>
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
                    App.ShowWindow(hwnd, 9); // SW_RESTORE
                    App.SetForegroundWindow(hwnd);
                    App.MainWindowInstance.NavigateTo(typeof(TaskTile.Pages.GroupsPage));
                });
            }
        }
        catch { }
    }

    private void Dismiss()
    {
        if (_isClosing) return;
        _isClosing = true;

        try
        {
            _hitboxTimer?.Stop();
            _hitboxTimer = null;
        }
        catch { }

        try
        {
            RadialMenuManager.CloseCurrent();
        }
        catch { }
    }
}