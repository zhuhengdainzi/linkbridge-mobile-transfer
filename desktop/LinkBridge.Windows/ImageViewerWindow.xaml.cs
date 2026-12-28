using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using LinkBridge.Core;

namespace LinkBridge.Windows;

/// <summary>Viewer snapshots one chat's image list; switching the underlying chat never changes its targets.</summary>
internal partial class ImageViewerWindow : Window
{
    internal sealed record Entry(TransferStore Store, TransferItem Item);
    private readonly Entry[] entries;
    private int index, generation;
    private bool closed, fitting = true, panning;
    private double zoom = 1;
    private Point panStart;
    private double panX, panY;
    private ImageDecodeService.Decoded? decoded;
    private bool hasLoaded;
    public ImageViewerWindow(Window owner, IEnumerable<Entry> entries, string selectedId)
    {
        this.entries = entries.ToArray();
        index = Array.FindIndex(this.entries, x => x.Item.Id == selectedId);
        if (index < 0) throw new ArgumentException("图片记录不存在");
        InitializeComponent();
        Owner = owner;
        Closed += (_, _) => { closed = true; generation++; };
    }
    private Entry Current => entries[index];
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (hasLoaded) return;
        hasLoaded = true;
        await LoadCurrentAsync();
    }
    private async Task LoadCurrentAsync()
    {
        int ticket = ++generation;
        var entry = Current;
        PreviousButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index < entries.Length - 1;
        CountLabel.Text = $"{index + 1} / {entries.Length}";
        NameLabel.Text = entry.Item.Name;
        ImageInfo.Text = "双击适应 / 原始大小 · 滚轮缩放 · 拖动查看";
        Photo.Source = null;
        Photo.Width = Photo.Height = 0;
        decoded = null;
        fitting = true;
        EmptyLabel.Text = "正在打开图片…";
        EmptyLabel.Visibility = Visibility.Visible;
        try
        {
            var next = await Task.Run(() => ImageDecodeService.Read(entry.Store.FilePath(entry.Item)));
            if (closed || ticket != generation) return;
            decoded = next;
            Photo.Source = next.Bitmap;
            EmptyLabel.Visibility = Visibility.Collapsed;
            ImageInfo.Text = $"{next.OriginalWidth} × {next.OriginalHeight} 像素" +
                (next.IsReduced ? " · 大图已按安全尺寸预览" : "") + "   |   滚轮缩放 · 拖动查看";
            Fit();
        }
        catch (Exception)
        {
            if (closed || ticket != generation) return;
            EmptyLabel.Text = "无法预览此图片\n可另存原图，或用系统图片查看器打开。";
            ImageInfo.Text = "系统图片解码器不支持此格式或图像损坏";
        }
    }

    private (double W, double H) NaturalSize()
    {
        if (decoded is null) return (0, 0);
        var dpi = VisualTreeHelper.GetDpi(Viewport);
        // One decoded pixel per physical screen pixel at 100%.
        return (decoded.Bitmap.PixelWidth / dpi.DpiScaleX, decoded.Bitmap.PixelHeight / dpi.DpiScaleY);
    }
    private double WidthOfViewport => Math.Max(1, Viewport.ViewportWidth > 0 ? Viewport.ViewportWidth : Viewport.ActualWidth);
    private double HeightOfViewport => Math.Max(1, Viewport.ViewportHeight > 0 ? Viewport.ViewportHeight : Viewport.ActualHeight);
    private void Fit()
    {
        if (decoded is null) return;
        var size = NaturalSize();
        fitting = true;
        // Avoid enlarging small pictures automatically; give large pictures an edge margin.
        var fit = Math.Min(1, Math.Min(Math.Max(1, Viewport.ActualWidth - 16) / size.W, Math.Max(1, Viewport.ActualHeight - 16) / size.H));
        ApplyZoom(fit, null);
        Viewport.ScrollToHorizontalOffset(0);
        Viewport.ScrollToVerticalOffset(0);
    }
    private void Actual() { if (decoded is null) return; fitting = false; ApplyZoom(1, null); }
    private void ChangeZoom(double factor, Point? anchor = null)
    {
        if (decoded is null) return;
        fitting = false;
        ApplyZoom(Math.Clamp(zoom * factor, .02, 12), anchor);
    }
    private void ApplyZoom(double value, Point? anchor)
    {
        if (decoded is null) return;
        var size = NaturalSize();
        var x = anchor?.X ?? WidthOfViewport / 2;
        var y = anchor?.Y ?? HeightOfViewport / 2;
        // Image is centered in the available viewport until it needs scrolling.
        double ix = Photo.Width > 0 ? Math.Clamp((Viewport.HorizontalOffset + x - Math.Max(0, (WidthOfViewport - Photo.Width) / 2)) / Photo.Width, 0, 1) : .5;
        double iy = Photo.Height > 0 ? Math.Clamp((Viewport.VerticalOffset + y - Math.Max(0, (HeightOfViewport - Photo.Height) / 2)) / Photo.Height, 0, 1) : .5;
        zoom = value; Photo.Width = Math.Max(1, size.W * zoom); Photo.Height = Math.Max(1, size.H * zoom);
        ZoomLabel.Text = $"{zoom * 100:F0}%";
        Viewport.UpdateLayout();
        Viewport.ScrollToHorizontalOffset(Math.Max(0, ix * Photo.Width + Math.Max(0, (WidthOfViewport - Photo.Width) / 2) - x));
        Viewport.ScrollToVerticalOffset(Math.Max(0, iy * Photo.Height + Math.Max(0, (HeightOfViewport - Photo.Height) / 2) - y));
    }
    private void OnViewportChanged(object sender, SizeChangedEventArgs e) { if (fitting && decoded is not null) Fit(); }
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (decoded is null) return;
        ChangeZoom(Math.Pow(1.22, e.Delta / 120d), e.GetPosition(Viewport));
        e.Handled = true;
    }
    private void OnPanStart(object sender, MouseButtonEventArgs e)
    {
        if (decoded is null || !ImageHost.IsMouseOver) return; // Keep scrollbar controls native.
        if (e.ClickCount == 2) { if (fitting) Actual(); else Fit(); e.Handled = true; return; }
        if (Viewport.ScrollableHeight <= 0 && Viewport.ScrollableWidth <= 0) return;
        panStart = e.GetPosition(Viewport); panX = Viewport.HorizontalOffset; panY = Viewport.VerticalOffset;
        panning = Viewport.CaptureMouse();
        if (panning) { Viewport.Cursor = Cursors.Hand; e.Handled = true; }
    }
    private void OnPanMove(object sender, MouseEventArgs e)
    {
        if (!panning) return;
        var p = e.GetPosition(Viewport);
        Viewport.ScrollToHorizontalOffset(panX + panStart.X - p.X);
        Viewport.ScrollToVerticalOffset(panY + panStart.Y - p.Y);
        e.Handled = true;
    }
    private void OnPanEnd(object sender, MouseButtonEventArgs e) { if (panning) { Viewport.ReleaseMouseCapture(); e.Handled = true; } }
    private void OnCaptureLost(object sender, MouseEventArgs e) { panning = false; Viewport.Cursor = Cursors.Arrow; }
    private async Task MoveAsync(int delta)
    {
        var next = index + delta;
        if (next < 0 || next >= entries.Length) return;
        index = next; await LoadCurrentAsync();
    }
    private async void PreviousClick(object sender, RoutedEventArgs e) => await MoveAsync(-1);
    private async void NextClick(object sender, RoutedEventArgs e) => await MoveAsync(1);
    private void FitClick(object sender, RoutedEventArgs e) => Fit();
    private void ActualClick(object sender, RoutedEventArgs e) => Actual();
    private void ZoomIn(object sender, RoutedEventArgs e) => ChangeZoom(1.22);
    private void ZoomOut(object sender, RoutedEventArgs e) => ChangeZoom(1 / 1.22);
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private async void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Left: e.Handled=true; await MoveAsync(-1); break;
            case Key.Right: e.Handled=true; await MoveAsync(1); break;
            case Key.Add: case Key.OemPlus: ChangeZoom(1.22); break;
            case Key.Subtract: case Key.OemMinus: ChangeZoom(1 / 1.22); break;
            case Key.D0: case Key.NumPad0: Fit(); break;
            case Key.D1: case Key.NumPad1: Actual(); break;
            default: return;
        }
        e.Handled = true;
    }
    private void SaveOriginal(object sender, RoutedEventArgs e)
    {
        var entry = Current;
        var dialog = new SaveFileDialog { FileName = entry.Item.Name };
        if (dialog.ShowDialog(this) != true) return;
        try { File.Copy(entry.Store.FilePath(entry.Item), dialog.FileName, true); }
        catch (Exception error) { MessageBox.Show(this, "保存原图失败：" + error.GetBaseException().Message); }
    }
    private async void OpenOriginal(object sender, RoutedEventArgs e)
    {
        var entry = Current;
        try
        {
            // Restore the genuine extension only for an image, after verifying the payload digest.
            var path = await entry.Store.RevealNamedFileAsync(entry.Item.Id, CancellationToken.None);
            if (closed) return;
            if (TransferStore.MediaKind(path) != "image") throw new InvalidDataException("图片类型不支持");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) { if (!closed) MessageBox.Show(this, "打开原图失败：" + error.GetBaseException().Message); }
    }
    internal async Task VerifyViewerAsync()
    {
        // Called by the real WPF --smoke-ui path after window shown.
        await LoadCurrentAsync();
        if (decoded is null || !decoded.Bitmap.IsFrozen || zoom <= 0 || Photo.Source is null)
            throw new InvalidOperationException("Image viewer failed to decode/fit an original file");
        if (decoded.Bitmap.PixelWidth < 1500) throw new InvalidOperationException("Viewer loaded a reduced chat thumbnail instead of the original");
        Actual();
        if (Math.Abs(zoom - 1) > .0001) throw new InvalidOperationException("Actual-size mode failed");
        ChangeZoom(1.22);
        if (zoom <= 1) throw new InvalidOperationException("Zoom failed");
        Fit();
        if (!fitting || zoom > 1) throw new InvalidOperationException("Fit-to-window failed");
        if (index + 1 < entries.Length) { var expected = index + 1; await MoveAsync(1); if (index != expected || decoded is null) throw new InvalidOperationException("Next-image navigation failed"); }
        if (index > 0) { var expected = index - 1; await MoveAsync(-1); if (index != expected || decoded is null) throw new InvalidOperationException("Previous-image navigation failed"); }
    }
}
