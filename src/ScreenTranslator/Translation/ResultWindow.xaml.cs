using ScreenTranslator.Capture;
using ScreenTranslator.Configuration;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace ScreenTranslator.Translation;

public partial class ResultWindow : Window
{
    private readonly DispatcherTimer _autoHideTimer;
    private readonly Int32Rect? _selectionScreenRect;
    private readonly Int32Rect _monitorBounds;

    private static ResultWindow? _currentWindow;
    private readonly CancellationTokenSource _closedCts = new();
    private bool _finalized;
    private bool _closed;

    internal CancellationToken ClosedToken => _closedCts.Token;

    private ResultWindow(
        string? original,
        ResultWindowOptions options,
        Int32Rect? selectionScreenRect,
        Int32Rect monitorBounds)
    {
        InitializeComponent();

        if (original is null)
        {
            OriginalText.Visibility = Visibility.Collapsed;
            Divider.Visibility = Visibility.Collapsed;
        }
        else
        {
            OriginalText.Text = original;
        }

        OriginalText.FontSize = options.FontSize;
        TranslatedText.FontSize = options.FontSize;

        _selectionScreenRect = selectionScreenRect;
        _monitorBounds = monitorBounds;

        _autoHideTimer = new() { Interval = TimeSpan.FromSeconds(options.AutoHideSeconds) };
        _autoHideTimer.Tick += (_, _) => Close();

        ContentRendered += (_, _) => PositionWindow();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        var newStyle = exStyle | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, newStyle);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        _closed = true;
        _autoHideTimer.Stop();
        _closedCts.Cancel();
        _closedCts.Dispose();

        if (ReferenceEquals(_currentWindow, this))
            _currentWindow = null;
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        if (_finalized) _autoHideTimer.Stop();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (_finalized) _autoHideTimer.Start();
    }
    
    private void PositionWindow()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var widthPx = (int)Math.Round(ActualWidth * dpi.DpiScaleX);
        var heightPx = (int)Math.Round(ActualHeight * dpi.DpiScaleY);

        var (targetX, targetY) = _selectionScreenRect is { } rect
            ? ResultWindowPositioner.GetPositionNextToSelection(rect, _monitorBounds, widthPx, heightPx)
            : ResultWindowPositioner.GetCenteredPosition(_monitorBounds, widthPx, heightPx);

        var hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowPos(
            hwnd, IntPtr.Zero,
            targetX, targetY, 0, 0,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    internal static void ShowImmediate(
        string message, 
        ResultWindowOptions options,
        Int32Rect? selectionScreenRect,
        Int32Rect monitorBounds)
    {
        CloseCurrentWindow();
        var window = new ResultWindow(null, options, selectionScreenRect, monitorBounds);
        window.TranslatedText.Text = message;
        window.OuterBorder.BorderBrush = Brushes.IndianRed;
        window.Show();
        window.Complete();
        _currentWindow = window;
    }

    internal static ResultWindow ShowLoading(
        ResultWindowOptions options,
        Int32Rect selectionScreenRect,
        Int32Rect monitorBounds)
    {
        CloseCurrentWindow();
        var window = new ResultWindow(null, options, selectionScreenRect, monitorBounds);
        window.TranslatedText.Text = "😩 Translate...";
        window.Show();
        _currentWindow = window;
        return window;
    }

    private static void CloseCurrentWindow()
    {
        if (_currentWindow is not { } previousWindow)
            return;

        previousWindow.Close();
        _currentWindow = null;
    }

    private void Complete()
    {
        _finalized = true;

        if (!string.IsNullOrEmpty(OriginalText.Text))
        {
            OriginalText.Visibility = Visibility.Visible;
            Divider.Visibility = Visibility.Visible;
        }

        _autoHideTimer.Start();
        if (!IsLoaded) return;
        
        UpdateLayout();
        PositionWindow();
    }

    internal void SetTranslation(string original, string translated)
    {
        if (_closed || _finalized) return;
        OriginalText.Text = original;
        TranslatedText.Text = translated;
        Complete();
    }

    internal void SetError(string? original, string message)
    {
        if (_closed || _finalized) return;

        if (!string.IsNullOrWhiteSpace(original))
            OriginalText.Text = original;
        
        TranslatedText.Text = message;
        OuterBorder.BorderBrush = Brushes.IndianRed;
        
        Complete();
    }
}
