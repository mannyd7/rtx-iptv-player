using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using RtxIptvPlayer.Services;

namespace RtxIptvPlayer.Dialogs;

public partial class PerspectivePickerDialog : Window
{
    private readonly string _videoPath;
    private readonly List<string> _tempImages = new();

    private int _vidW;
    private int _vidH;

    // Normalized [0..1] corner coordinates relative to the video image
    private Point _tl = new(0.0, 0.0);
    private Point _tr = new(1.0, 0.0);
    private Point _bl = new(0.0, 1.0);
    private Point _br = new(1.0, 1.0);

    private string? _draggingCorner;

    public PerspectiveQuad? ResultQuad { get; private set; }
    public bool Cleared { get; private set; }

    public PerspectivePickerDialog(string videoPath, PerspectiveQuad? existing = null)
    {
        InitializeComponent();
        _videoPath = videoPath;

        if (existing != null && existing.VideoWidth > 0 && existing.VideoHeight > 0)
        {
            _tl = new Point(Math.Clamp(existing.TlX / existing.VideoWidth, 0, 1), Math.Clamp(existing.TlY / existing.VideoHeight, 0, 1));
            _tr = new Point(Math.Clamp(existing.TrX / existing.VideoWidth, 0, 1), Math.Clamp(existing.TrY / existing.VideoHeight, 0, 1));
            _bl = new Point(Math.Clamp(existing.BlX / existing.VideoWidth, 0, 1), Math.Clamp(existing.BlY / existing.VideoHeight, 0, 1));
            _br = new Point(Math.Clamp(existing.BrX / existing.VideoWidth, 0, 1), Math.Clamp(existing.BrY / existing.VideoHeight, 0, 1));
        }

        Loaded += async (_, _) => await LoadPreviewFrameAsync(0.15);
    }

    private async Task LoadPreviewFrameAsync(double normalizedPos)
    {
        LoadingText.Visibility = Visibility.Visible;
        try
        {
            var (imgPath, w, h, _) = await YouTubeService.ExtractPreviewFrameAsync(_videoPath, normalizedPos);
            _tempImages.Add(imgPath);
            _vidW = w;
            _vidH = h;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(imgPath);
            bmp.EndInit();
            bmp.Freeze();

            PreviewImage.Source = bmp;
            LoadingText.Visibility = Visibility.Collapsed;
            UpdateOverlayVisuals();
        }
        catch (Exception ex)
        {
            LoadingText.Text = $"Preview failed: {ex.Message}";
        }
    }

    private Rect GetDisplayedImageRect()
    {
        double hostW = CanvasHost.ActualWidth;
        double hostH = CanvasHost.ActualHeight;
        if (hostW <= 1 || hostH <= 1 || _vidW <= 0 || _vidH <= 0)
            return new Rect(0, 0, Math.Max(1, hostW), Math.Max(1, hostH));

        double scale = Math.Min(hostW / _vidW, hostH / _vidH);
        double dispW = _vidW * scale;
        double dispH = _vidH * scale;
        double offsetX = (hostW - dispW) / 2.0;
        double offsetY = (hostH - dispH) / 2.0;
        return new Rect(offsetX, offsetY, dispW, dispH);
    }

    private void UpdateOverlayVisuals()
    {
        var r = GetDisplayedImageRect();
        Point pTL = new(r.Left + _tl.X * r.Width, r.Top + _tl.Y * r.Height);
        Point pTR = new(r.Left + _tr.X * r.Width, r.Top + _tr.Y * r.Height);
        Point pBR = new(r.Left + _br.X * r.Width, r.Top + _br.Y * r.Height);
        Point pBL = new(r.Left + _bl.X * r.Width, r.Top + _bl.Y * r.Height);

        QuadOutline.Points = new PointCollection { pTL, pTR, pBR, pBL };

        PositionHandle(HandleTL, pTL);
        PositionHandle(HandleTR, pTR);
        PositionHandle(HandleBL, pBL);
        PositionHandle(HandleBR, pBR);

        if (_vidW > 0 && _vidH > 0)
        {
            CoordsText.Text = $"TL({(int)(_tl.X * _vidW)},{(int)(_tl.Y * _vidH)})  BR({(int)(_br.X * _vidW)},{(int)(_br.Y * _vidH)})";
        }
    }

    private static void PositionHandle(Ellipse el, Point center)
    {
        Canvas.SetLeft(el, center.X - el.Width / 2.0);
        Canvas.SetTop(el, center.Y - el.Height / 2.0);
    }

    private void CanvasHost_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateOverlayVisuals();

    private void Handle_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Ellipse el && el.Tag is string tag)
        {
            _draggingCorner = tag;
            OverlayCanvas.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OverlayCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingCorner == null) return;
        var pos = e.GetPosition(OverlayCanvas);
        var r = GetDisplayedImageRect();
        if (r.Width <= 1 || r.Height <= 1) return;

        double nx = Math.Clamp((pos.X - r.Left) / r.Width, 0.0, 1.0);
        double ny = Math.Clamp((pos.Y - r.Top) / r.Height, 0.0, 1.0);

        switch (_draggingCorner)
        {
            case "TL": _tl = new Point(nx, ny); break;
            case "TR": _tr = new Point(nx, ny); break;
            case "BL": _bl = new Point(nx, ny); break;
            case "BR": _br = new Point(nx, ny); break;
        }

        UpdateOverlayVisuals();
    }

    private void OverlayCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingCorner != null)
        {
            _draggingCorner = null;
            OverlayCanvas.ReleaseMouseCapture();
        }
    }

    private async void FrameSlider_MouseUp(object sender, MouseButtonEventArgs e)
    {
        await LoadPreviewFrameAsync(FrameSlider.Value / 100.0);
    }

    private async void AutoCrop_Click(object sender, RoutedEventArgs e)
    {
        AutoCropBtn.IsEnabled = false;
        AutoCropBtn.Content = "Detecting...";
        try
        {
            var quad = await YouTubeService.DetectCropQuadAsync(_videoPath);
            if (quad != null && quad.VideoWidth > 0 && quad.VideoHeight > 0)
            {
                _tl = new Point(quad.TlX / quad.VideoWidth, quad.TlY / quad.VideoHeight);
                _tr = new Point(quad.TrX / quad.VideoWidth, quad.TrY / quad.VideoHeight);
                _bl = new Point(quad.BlX / quad.VideoWidth, quad.BlY / quad.VideoHeight);
                _br = new Point(quad.BrX / quad.VideoWidth, quad.BrY / quad.VideoHeight);
                UpdateOverlayVisuals();
            }
            else
            {
                MessageBox.Show(this, "No distinct dark borders detected automatically — drag the 4 green handles manually.",
                    "Auto-Detect Borders", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            AutoCropBtn.Content = "Auto-Detect Borders";
            AutoCropBtn.IsEnabled = true;
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _tl = new Point(0, 0);
        _tr = new Point(1, 0);
        _bl = new Point(0, 1);
        _br = new Point(1, 1);
        UpdateOverlayVisuals();
    }

    private void ClearDisable_Click(object sender, RoutedEventArgs e)
    {
        ResultQuad = null;
        Cleared = true;
        DialogResult = true;
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_vidW <= 0 || _vidH <= 0)
        {
            DialogResult = false;
            return;
        }

        // If still at exact full frame (0,0 -> 1,1), treat as no perspective needed
        bool isFullFrame = _tl.X < 0.002 && _tl.Y < 0.002 &&
                           _tr.X > 0.998 && _tr.Y < 0.002 &&
                           _bl.X < 0.002 && _bl.Y > 0.998 &&
                           _br.X > 0.998 && _br.Y > 0.998;

        if (isFullFrame)
        {
            ResultQuad = null;
            Cleared = true;
        }
        else
        {
            ResultQuad = new PerspectiveQuad(
                _vidW, _vidH,
                _tl.X * _vidW, _tl.Y * _vidH,
                _tr.X * _vidW, _tr.Y * _vidH,
                _bl.X * _vidW, _bl.Y * _vidH,
                _br.X * _vidW, _br.Y * _vidH);
            Cleared = false;
        }

        DialogResult = true;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        foreach (var path in _tempImages)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }
}
