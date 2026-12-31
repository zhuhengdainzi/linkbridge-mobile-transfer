using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LinkBridge.Core;

namespace LinkBridge.Windows;

/// <summary>Creates bounded derived previews without modifying original media.</summary>
public static class MediaPreviewService
{
    public static BitmapSource? ReadImage(string path, int width = 320)
    {
        try
        {
            if(new FileInfo(path).Length > 32L * 1024 * 1024) return null;
            return ImageDecodeService.Read(path, width, (long)width * width).Bitmap;
        }
        catch { return null; }
    }
    private static byte[] Jpeg(BitmapSource source)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = 76 };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream(); encoder.Save(stream);
        return stream.ToArray();
    }
    // JPEG cannot encode transparency. Render a light matte for the thumbnail
    // only, rather than letting transparent pixels become a misleading black
    // preview. The transferred PNG remains untouched.
    internal static BitmapSource ImageThumbnailMatte(BitmapSource source)
    {
        var visual=new DrawingVisual();
        var rect=new Rect(0,0,source.PixelWidth,source.PixelHeight);
        using(var ctx=visual.RenderOpen())
        {
            ctx.DrawRectangle(Brushes.White,null,rect);
            ctx.DrawImage(source,rect);
        }
        var rendered=new RenderTargetBitmap(source.PixelWidth,source.PixelHeight,96,96,PixelFormats.Pbgra32);
        rendered.Render(visual);
        var output=new FormatConvertedBitmap(rendered,PixelFormats.Bgr24,null,0);
        output.Freeze();
        return output;
    }
    public static async Task<(byte[] Bytes, int? Duration)?> CreateAsync(string source, string name)
    {
        var kind = TransferStore.MediaKind(name);
        if (kind == "image")
        {
            var img = ReadImage(source);
            if (img is null) return null;
            BitmapSource thumbnail=img;
            if(Math.Max(img.PixelWidth,img.PixelHeight)>320)
            {
                var factor=320d/Math.Max(img.PixelWidth,img.PixelHeight);
                thumbnail=new TransformedBitmap(img,new ScaleTransform(factor,factor));
            }
            var bytes = Jpeg(ImageThumbnailMatte(thumbnail));
            return bytes.Length <= TransferStore.MaxPreviewBytes ? (bytes,null) : null;
        }
        if (kind != "video") return null;
        // MediaPlayer decodes locally, on the WPF dispatcher. Unsupported codecs
        // must not prevent the original file from being transferred.
        var player = new MediaPlayer { Volume = 0 };
        var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.MediaOpened += (_,_)=>opened.TrySetResult(true);
        player.MediaFailed += (_,_)=>opened.TrySetResult(false);
        try
        {
            player.Open(new Uri(source));
            if (!await opened.Task.WaitAsync(TimeSpan.FromSeconds(5)) || player.NaturalVideoWidth<=0 || player.NaturalVideoHeight<=0) return null;
            var hold = Math.Min(1d, 320d / Math.Max(player.NaturalVideoWidth, player.NaturalVideoHeight));
            int width = Math.Max(1,(int)(player.NaturalVideoWidth*hold)),height=Math.Max(1,(int)(player.NaturalVideoHeight*hold));
            player.Position = TimeSpan.FromMilliseconds(300);player.Play();
            await Task.Delay(500);player.Pause();
            var visual=new DrawingVisual();
            using(var ctx=visual.RenderOpen())ctx.DrawVideo(player,new Rect(0,0,width,height));
            var bmp=new RenderTargetBitmap(width,height,96,96,PixelFormats.Pbgra32);bmp.Render(visual);
            var bytes=Jpeg(bmp);
            int? duration=player.NaturalDuration.HasTimeSpan ? (int)Math.Clamp(player.NaturalDuration.TimeSpan.TotalSeconds,0,86400):null;
            return bytes.Length<=TransferStore.MaxPreviewBytes ? (bytes,duration):null;
        }
        catch {return null;}
        finally {player.Close();}
    }

    public static async Task ShowAsync(Window owner,string storedPath,TransferItem item)
    {
        var kind=TransferStore.MediaKind(item.Name);
        var win=new Window{Title=item.Name,Owner=owner,Width=760,Height=560,WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Brushes.Black};
        if(kind is not ("video" or "audio"))return;
        win.MinWidth=520;win.MinHeight=260;win.ResizeMode=ResizeMode.CanResize;
        string directory=Path.Combine(Path.GetTempPath(),"LinkBridge-Media",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string media=Path.Combine(directory,"media"+Path.GetExtension(item.Name));
        var element=new System.Windows.Controls.MediaElement{LoadedBehavior=System.Windows.Controls.MediaState.Manual,UnloadedBehavior=System.Windows.Controls.MediaState.Close,Stretch=Stretch.Uniform};
        var timer=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMilliseconds(350)};
        try
        {
            await Task.Run(()=>File.Copy(storedPath,media));
            var layout=new System.Windows.Controls.DockPanel();
            var controls=new System.Windows.Controls.StackPanel{Orientation=System.Windows.Controls.Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center,Margin=new Thickness(8)};
            var play=new System.Windows.Controls.Button{Content="播放",Padding=new Thickness(12,6,12,6)};
            var pause=new System.Windows.Controls.Button{Content="暂停",Padding=new Thickness(12,6,12,6),Margin=new Thickness(8,0,0,0)};
            var scrub=new System.Windows.Controls.Slider{Width=230,Minimum=0,Maximum=1,Margin=new Thickness(14,0,8,0)};
            var label=new System.Windows.Controls.TextBlock{Foreground=Brushes.White,VerticalAlignment=VerticalAlignment.Center,Text="0:00",Margin=new Thickness(5)};
            controls.Children.Add(play);controls.Children.Add(pause);controls.Children.Add(scrub);controls.Children.Add(label);
            if(kind=="video")
            {
                var full=new System.Windows.Controls.Button{Content="全屏",ToolTip="F11 或双击视频全屏，Esc 退出",Padding=new Thickness(12,6,12,6),Margin=new Thickness(8,0,0,0)};
                controls.Children.Add(full);
                bool fullscreen=false;
                WindowState previousState=WindowState.Normal;
                void ToggleFullscreen()
                {
                    if(!fullscreen)
                    {
                        previousState=win.WindowState;
                        win.WindowState=WindowState.Normal;
                        win.WindowStyle=WindowStyle.None;win.ResizeMode=ResizeMode.NoResize;
                        win.WindowState=WindowState.Maximized;
                    }
                    else
                    {
                        win.WindowState=WindowState.Normal;
                        win.WindowStyle=WindowStyle.SingleBorderWindow;win.ResizeMode=ResizeMode.CanResize;
                        win.WindowState=previousState;
                    }
                    fullscreen=!fullscreen;full.Content=fullscreen?"退出全屏":"全屏";
                }
                // Reuse the same MediaElement and Source: playback position and
                // play/pause state continue unchanged when the window is resized.
                full.Click+=(_,_)=>ToggleFullscreen();
                element.MouseLeftButtonDown+=(_,e)=>{if(e.ClickCount==2){ToggleFullscreen();e.Handled=true;}};
                win.PreviewKeyDown+=(_,e)=>{
                    if(e.Key==System.Windows.Input.Key.F11||(fullscreen&&e.Key==System.Windows.Input.Key.Escape)){
                        ToggleFullscreen();e.Handled=true;
                    }
                };
            }
            System.Windows.Controls.DockPanel.SetDock(controls,System.Windows.Controls.Dock.Bottom);layout.Children.Add(controls);layout.Children.Add(element);
            win.Content=layout;play.Click+=(_,_)=>element.Play();pause.Click+=(_,_)=>element.Pause();
            element.MediaOpened+=(_,_)=>{if(element.NaturalDuration.HasTimeSpan)scrub.Maximum=Math.Max(1,element.NaturalDuration.TimeSpan.TotalSeconds);};
            element.MediaFailed+=(_,_)=>MessageBox.Show(win,"此电脑缺少对应媒体解码器，请保存原文件后使用其他播放器。");
            scrub.PreviewMouseLeftButtonUp+=(_,_)=>{try{element.Position=TimeSpan.FromSeconds(scrub.Value);}catch{}};
            timer.Tick+=(_,_)=>{if(!scrub.IsMouseCaptureWithin){scrub.Value=Math.Min(scrub.Maximum,element.Position.TotalSeconds);label.Text=element.Position.ToString(@"m\:ss");}};
            win.Loaded+=(_,_)=>{element.Source=new Uri(media);element.Play();timer.Start();};
            win.ShowDialog();
        }
        finally{timer.Stop();element.Close();try{Directory.Delete(directory,true);}catch{}}
    }
}
