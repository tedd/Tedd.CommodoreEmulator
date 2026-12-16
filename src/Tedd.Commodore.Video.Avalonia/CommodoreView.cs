using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Tedd.Commodore.Embedding;
using Tedd.Commodore.Hosting;

namespace Tedd.Commodore.Video.Avalonia;

/// <summary>
/// Ready-to-use Avalonia control that renders an <see cref="AvaloniaVideoSink"/> with sharp nearest-neighbor
/// scaling (preserving aspect ratio) and optionally forwards keyboard input to an <see cref="EmbeddedEmulator"/>
/// or <see cref="EmulatorSession"/>.
/// </summary>
public class CommodoreView : Control
{
    private AvaloniaVideoSink? _sink;
    private EmbeddedEmulator? _emulator;
    private EmulatorSession? _session;

    public CommodoreView()
    {
        Focusable = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);
    }

    /// <summary>The video sink whose bitmap this control displays.</summary>
    public AvaloniaVideoSink? Sink
    {
        get => _sink;
        set
        {
            if (ReferenceEquals(_sink, value)) return;
            if (_sink is not null)
                _sink.BitmapUpdated -= OnBitmapUpdated;
            _sink = value;
            if (_sink is not null)
                _sink.BitmapUpdated += OnBitmapUpdated;
            InvalidateVisual();
        }
    }

    /// <summary>Optional <see cref="EmbeddedEmulator"/> to receive keyboard events when this control has focus.</summary>
    public EmbeddedEmulator? Emulator
    {
        get => _emulator;
        set => _emulator = value;
    }

    /// <summary>Optional <see cref="EmulatorSession"/> to receive keyboard events when <see cref="Emulator"/> is not set.</summary>
    public EmulatorSession? Session
    {
        get => _session;
        set => _session = value;
    }

    /// <summary>When true (default), preserves the picture aspect ratio inside the control bounds.</summary>
    public bool PreserveAspectRatio { get; set; } = true;

    /// <summary>Background brush drawn in letterbox/pillarbox regions (default black).</summary>
    public IBrush Background { get; set; } = Brushes.Black;

    private void OnBitmapUpdated(bool _) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (Background is not null)
            context.FillRectangle(Background, bounds);

        var bitmap = _sink?.Bitmap;
        if (bitmap is null || bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var sourceRect = new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height);
        var destRect = PreserveAspectRatio ? ComputeAspectFit(bounds, sourceRect.Size) : bounds;
        context.DrawImage(bitmap, sourceRect, destRect);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var code = AvaloniaKeyCodes.ToWebCode(e.PhysicalKey.ToString());
        if (string.IsNullOrEmpty(code)) return;

        if (_emulator is not null)
        {
            _emulator.KeyDown(code);
            e.Handled = true;
        }
        else if (_session is not null)
        {
            _session.KeyDown(code);
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        var code = AvaloniaKeyCodes.ToWebCode(e.PhysicalKey.ToString());
        if (string.IsNullOrEmpty(code)) return;

        if (_emulator is not null)
        {
            _emulator.KeyUp(code);
            e.Handled = true;
        }
        else if (_session is not null)
        {
            _session.KeyUp(code);
            e.Handled = true;
        }
    }

    protected override void OnLostFocus(global::Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        _emulator?.ReleaseAllInput();
        _session?.ReleaseAllInput();
    }

    private static Rect ComputeAspectFit(Rect bounds, Size source)
    {
        if (source.Width <= 0 || source.Height <= 0)
            return bounds;
        double scale = Math.Min(bounds.Width / source.Width, bounds.Height / source.Height);
        double w = source.Width * scale;
        double h = source.Height * scale;
        double x = (bounds.Width - w) * 0.5;
        double y = (bounds.Height - h) * 0.5;
        return new Rect(x, y, w, h);
    }
}
