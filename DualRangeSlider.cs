using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace OpenReplay;

/// <summary>Slim dual-handle range slider (trim timeline): drag either handle, click track to jump the nearer one.</summary>
public class DualRangeSlider : System.Windows.Controls.Control
{
    public static readonly DependencyProperty MinimumProperty =
        DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(DualRangeSlider), new PropertyMetadata(0.0, OnChanged));
    public static readonly DependencyProperty MaximumProperty =
        DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(DualRangeSlider), new PropertyMetadata(100.0, OnChanged));
    public static readonly DependencyProperty LowerProperty =
        DependencyProperty.Register(nameof(Lower), typeof(double), typeof(DualRangeSlider), new PropertyMetadata(0.0, OnChanged));
    public static readonly DependencyProperty UpperProperty =
        DependencyProperty.Register(nameof(Upper), typeof(double), typeof(DualRangeSlider), new PropertyMetadata(100.0, OnChanged));

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Lower { get => (double)GetValue(LowerProperty); set => SetValue(LowerProperty, value); }
    public double Upper { get => (double)GetValue(UpperProperty); set => SetValue(UpperProperty, value); }

    public event EventHandler? RangeChanged;

    private static readonly System.Windows.Media.Brush TrackBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x26, 0x2B, 0x38));
    private static readonly System.Windows.Media.Brush FillBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x63, 0x66, 0xF1));
    private static readonly System.Windows.Media.Brush TickBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x41, 0x52));
    private static readonly System.Windows.Media.Brush HandleBrush = System.Windows.Media.Brushes.White;
    private static readonly System.Windows.Media.Brush HandleHoverBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE0, 0xE7, 0xFF));

    private bool _draggingLower;
    private bool _hoverLower, _hoverUpper;
    private const double Pad = 10, HandleR = 9;

    static DualRangeSlider() => DefaultStyleKeyProperty.OverrideMetadata(typeof(DualRangeSlider), new FrameworkPropertyMetadata(typeof(DualRangeSlider)));

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var s = (DualRangeSlider)d;
        s.InvalidateVisual();
        s.RangeChanged?.Invoke(s, EventArgs.Empty);
    }

    private double Span => Math.Max(0.0001, Maximum - Minimum);
    private double X(double v) => Pad + (v - Minimum) / Span * (ActualWidth - 2 * Pad);
    private double ValueAt(double x) => Minimum + Math.Clamp((x - Pad) / Math.Max(1, ActualWidth - 2 * Pad), 0, 1) * Span;
    private double MinSpan => Span * 0.01;

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        if (ActualWidth < 4 || ActualHeight < 4) return;
        double cy = ActualHeight / 2;
        // tick marks
        for (int i = 0; i <= 10; i++)
        {
            double x = X(Minimum + Span * i / 10.0);
            dc.DrawRectangle(TickBrush, null, new Rect(x - 0.5, cy - 8, 1, 4));
        }
        // track + fill
        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(Pad, cy - 2, ActualWidth - 2 * Pad, 4), 2, 2);
        double lx = X(Lower), ux = X(Upper);
        dc.DrawRoundedRectangle(FillBrush, null, new Rect(lx, cy - 2, Math.Max(0, ux - lx), 4), 2, 2);
        // handles
        DrawHandle(dc, lx, cy, _hoverLower || (_draggingLower && _dragging));
        DrawHandle(dc, ux, cy, _hoverUpper || (!_draggingLower && _dragging));
    }

    private bool _dragging;
    private void DrawHandle(DrawingContext dc, double x, double y, bool hot)
    {
        double r = hot ? HandleR + 2 : HandleR;
        var glow = new SolidColorBrush(System.Windows.Media.Color.FromArgb(120, 0x63, 0x66, 0xF1));
        dc.DrawEllipse(glow, null, new System.Windows.Point(x, y), r + 4, r + 4);
        dc.DrawEllipse(hot ? HandleHoverBrush : HandleBrush, new System.Windows.Media.Pen(FillBrush, 2), new System.Windows.Point(x, y), r, r);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (ActualWidth < 4) return;
        var p = e.GetPosition(this);
        double lx = X(Lower), ux = X(Upper);
        _draggingLower = Math.Abs(p.X - lx) <= Math.Abs(p.X - ux);
        _dragging = true;
        CaptureMouse();
        ApplyDrag(p.X);
        e.Handled = true;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        _hoverLower = Math.Abs(p.X - X(Lower)) < 14 && Math.Abs(p.Y - ActualHeight / 2) < 16;
        _hoverUpper = Math.Abs(p.X - X(Upper)) < 14 && Math.Abs(p.Y - ActualHeight / 2) < 16;
        Cursor = (_hoverLower || _hoverUpper) ? System.Windows.Input.Cursors.SizeWE : System.Windows.Input.Cursors.Hand;
        if (_dragging) ApplyDrag(p.X);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        _dragging = false;
        ReleaseMouseCapture();
        InvalidateVisual();
    }

    private void ApplyDrag(double x)
    {
        double v = ValueAt(x);
        if (_draggingLower) Lower = Math.Clamp(v, Minimum, Upper - MinSpan);
        else Upper = Math.Clamp(v, Lower + MinSpan, Maximum);
    }
}
