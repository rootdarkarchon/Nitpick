using System.Numerics;
using System.Runtime.InteropServices;
using Nitpick.Capture;
using Nitpick.Imaging;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectComposition;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Nitpick.App;

/// <summary>
/// Shows one monitor's frozen capture with the selection on top. It draws in the monitor's own half-float
/// color space, so the picture looks the same as the live screen in both HDR and SDR.
/// </summary>
internal sealed class OverlayForm : Form
{
    private const int WmDpiChanged = 0x02E0;
    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoRedirectionBitmap = 0x00200000;
    private const int DwmTransitionsForceDisabled = 3;

    private const float IdleDim = 0.2f;
    private const float SelectingDim = 0.5f;

    private readonly RegionSelection _selection;
    private readonly PixelRect _bounds;
    private readonly float _scale;
    private readonly IDXGISwapChain1 _swapChain;
    private readonly IDCompositionTarget _compositionTarget;
    private readonly IDCompositionVisual _visual;
    private readonly ID2D1DeviceContext _context;
    private readonly ID2D1Bitmap1 _target;
    private readonly ID2D1Bitmap1 _frozen;
    private readonly ID2D1SolidColorBrush _dim;
    private readonly ID2D1SolidColorBrush _light;
    private readonly ID2D1SolidColorBrush _dark;
    private readonly IDWriteTextFormat _textFormat;
    private readonly IDWriteFactory _text;

    /// <param name="frozen">The picture to show. It must stay alive as long as the window.</param>
    internal OverlayForm(OverlayGraphics graphics, FrozenMonitor frozen, RegionSelection selection)
    {
        MonitorInfo monitor = frozen.Monitor;
        _selection = selection;
        _bounds = monitor.Bounds;
        _text = graphics.Text;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        Cursor = Cursors.Cross;
        Text = "Nitpick region";
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        SetBounds(_bounds.X, _bounds.Y, _bounds.Width, _bounds.Height);

        int disabled = 1;
        _ = DwmSetWindowAttribute(Handle, DwmTransitionsForceDisabled, in disabled, sizeof(int));
        _scale = MonitorScale.Get(monitor);

        // A window that covers a monitor and draws directly to the screen turns on variable refresh rate. The refresh
        // rate then follows the mouse, which makes OLED monitors flicker. A surface that can be transparent always goes
        // through the desktop compositor, even though the picture leaves nothing transparent.
        _swapChain = graphics.Dxgi.CreateSwapChainForComposition(graphics.Device, new SwapChainDescription1(
            (uint)_bounds.Width,
            (uint)_bounds.Height,
            Format.R16G16B16A16_Float,
            stereo: false,
            Usage.RenderTargetOutput,
            bufferCount: 2,
            Scaling.Stretch,
            SwapEffect.FlipDiscard,
            Vortice.DXGI.AlphaMode.Premultiplied,
            SwapChainFlags.None));
        using (IDXGISwapChain3 swapChain3 = _swapChain.QueryInterface<IDXGISwapChain3>())
            swapChain3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
        graphics.Composition.CreateTargetForHwnd(Handle, topmost: true, out _compositionTarget).CheckError();
        graphics.Composition.CreateVisual(out _visual).CheckError();
        _visual.SetContent(_swapChain).CheckError();
        _compositionTarget.SetRoot(_visual).CheckError();

        _context = graphics.Direct2D.CreateDeviceContext(DeviceContextOptions.None);
        _context.SetDpi(96, 96);
        _context.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        var opaque = new PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Ignore);
        var target = new PixelFormat(Format.R16G16B16A16_Float, Vortice.DCommon.AlphaMode.Premultiplied);
        using (IDXGISurface surface = _swapChain.GetBuffer<IDXGISurface>(0))
        {
            _target = _context.CreateBitmapFromDxgiSurface(
                surface, new BitmapProperties1(target, 96, 96, BitmapOptions.Target | BitmapOptions.CannotDraw));
        }

        using (IDXGISurface surface = frozen.Texture.QueryInterface<IDXGISurface>())
        {
            _frozen = _context.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(opaque, 96, 96, BitmapOptions.None));
        }

        _context.Target = _target;

        // White must be as bright as SDR white, which is not 1.0 on an HDR monitor.
        float white = frozen.SdrWhite;
        _dim = _context.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 1f), null);
        _light = _context.CreateSolidColorBrush(new Color4(white, white, white, 1f), null);
        _dark = _context.CreateSolidColorBrush(new Color4(0f, 0f, 0f, 0.75f), null);
        _textFormat = graphics.Text.CreateTextFormat("Segoe UI", 13f * _scale);

        // The first frame must exist before the window appears, or it would flash.
        Render();
        graphics.Composition.Commit().CheckError();
    }

    /// <summary>Raised in physical desktop pixels.</summary>
    internal event Action<Point>? PointerDown;

    internal event Action<Point>? PointerMoved;

    internal event Action<Point>? PointerUp;

    internal event Action? Cancelled;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams parameters = base.CreateParams;
            parameters.ExStyle |= WsExTopmost | WsExToolWindow | WsExNoRedirectionBitmap;
            return parameters;
        }
    }

    #region Input

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
            PointerDown?.Invoke(ToDesktop(e.Location));
        else if (e.Button == MouseButtons.Right)
            Cancelled?.Invoke();
    }

    protected override void OnMouseMove(MouseEventArgs e) => PointerMoved?.Invoke(ToDesktop(e.Location));

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
            PointerUp?.Invoke(ToDesktop(e.Location));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
            Cancelled?.Invoke();
    }

    private Point ToDesktop(Point client) => new(_bounds.X + client.X, _bounds.Y + client.Y);

    #endregion

    protected override void OnPaint(PaintEventArgs e) => Render();

    /// <summary>Ignores DPI changes, because the window already has its final physical size.</summary>
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmDpiChanged)
            return;
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _textFormat.Dispose();
            _dark.Dispose();
            _light.Dispose();
            _dim.Dispose();
            _frozen.Dispose();
            _target.Dispose();
            _context.Dispose();
            _visual.Dispose();
            _compositionTarget.Dispose();
            _swapChain.Dispose();
        }

        base.Dispose(disposing);
    }

    #region Drawing

    private void Render()
    {
        _context.BeginDraw();
        _context.DrawBitmap(_frozen, 1f, InterpolationMode.NearestNeighbor);

        var screen = new Rect(0, 0, _bounds.Width, _bounds.Height);
        if (_selection.Area is not { } area)
        {
            _dim.Opacity = IdleDim;
            _context.FillRectangle(screen, _dim);
        }
        else
        {
            float left = area.X - _bounds.X;
            float top = area.Y - _bounds.Y;
            float right = area.Right - _bounds.X;
            float bottom = area.Bottom - _bounds.Y;
            _dim.Opacity = SelectingDim;
            Dim(0, 0, screen.Width, top);
            Dim(0, bottom, screen.Width, screen.Height);
            Dim(0, Math.Max(top, 0), left, Math.Min(bottom, screen.Height));
            Dim(right, Math.Max(top, 0), screen.Width, Math.Min(bottom, screen.Height));

            // Lines sit just outside the selection, so they never hide a selected pixel.
            float line = MathF.Max(1f, MathF.Round(_scale));
            Outline(left - line / 2, top - line / 2, right + line / 2, bottom + line / 2, line, _light);
            Outline(left - line * 1.5f, top - line * 1.5f, right + line * 1.5f, bottom + line * 1.5f, line, _dark);
            DrawSize(area);
        }

        _context.EndDraw().CheckError();
        _swapChain.Present(0, PresentFlags.None).CheckError();
    }

    private void Dim(float left, float top, float right, float bottom)
    {
        if (right > left && bottom > top)
            _context.FillRectangle(new Rect(left, top, right - left, bottom - top), _dim);
    }

    private void Outline(float left, float top, float right, float bottom, float width, ID2D1Brush brush) =>
        _context.DrawRectangle(new Rect(left, top, right - left, bottom - top), brush, width);

    /// <summary>Shows the selection's size next to the cursor, on the cursor's monitor only.</summary>
    private void DrawSize(PixelRect area)
    {
        var cursor = new PixelRect(_selection.Cursor.X, _selection.Cursor.Y, 1, 1);
        if (_bounds.Intersect(cursor).IsEmpty)
            return;

        using IDWriteTextLayout layout = _text.CreateTextLayout($"{area.Width} × {area.Height}", _textFormat, 1000, 1000);
        float padding = 6 * _scale;
        float offset = 16 * _scale;
        float width = layout.Metrics.Width + 2 * padding;
        float height = layout.Metrics.Height + padding;
        float x = cursor.X - _bounds.X + offset;
        float y = cursor.Y - _bounds.Y + offset;
        if (x + width > _bounds.Width)
            x -= width + 2 * offset;
        if (y + height > _bounds.Height)
            y -= height + 2 * offset;

        _context.FillRoundedRectangle(new RoundedRectangle(new RectangleF(x, y, width, height), 4 * _scale, 4 * _scale), _dark);
        _context.DrawTextLayout(new Vector2(x + padding, y + padding / 2), layout, _light);
    }

    #endregion

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);
}
