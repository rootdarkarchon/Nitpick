using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Benchmark;

/// <summary>
/// Covers every monitor, so the user's desktop is never captured. The measured monitor shows a
/// <see cref="FixtureContent"/> through a swap chain, the others are plain dark windows.
/// </summary>
internal sealed class Fixture : IDisposable
{
    private const int MaximumRectangles = 16;

    private const string Shader = """
        cbuffer Constants : register(b0)
        {
            uint Offset; uint Code; uint Animated; float White;
            int4 Clock;
            int4 Stationary[16];
        };
        Texture2D<float4> Picture : register(t0);

        float4 VertexMain(uint id : SV_VertexID) : SV_Position
        {
            float2 corner = float2((id << 1) & 2, id & 2);
            return float4(corner * float2(2, -2) + float2(-1, 1), 0, 1);
        }

        float4 PixelMain(float4 position : SV_Position) : SV_Target
        {
            int2 p = int2(position.xy);
            if (Animated == 0)
                return Picture.Load(int3(p, 0));
            if (all(p >= Clock.xy) && all(p < Clock.zw))
            {
                float level = (Code >> ((p.x - Clock.x) / 32)) & 1 ? White : 0;
                return float4(level, level, level, 1);
            }

            bool stays = false;
            [unroll] for (int i = 0; i < 16; i++)
                stays = stays || (all(p >= Stationary[i].xy) && all(p < Stationary[i].zw));
            uint width, height;
            Picture.GetDimensions(width, height);
            return Picture.Load(int3(stays ? p.x : (p.x + Offset) % width, p.y, 0));
        }
        """;

    private readonly Lock _lock = new();
    private readonly ManualResetEventSlim _shown = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly ManualResetEventSlim _applied = new();
    private readonly Thread _windows;
    private readonly Thread _render;
    private readonly List<MonitorDetails> _monitors;
    private FixtureForm? _main;
    private List<Form> _forms = [];
    private FixtureContent? _content;
    private bool _animated;
    private Exception? _failure;
    private volatile bool _closing;

    internal Fixture(List<MonitorDetails> monitors, MonitorDetails main)
    {
        _monitors = monitors;
        Monitor = main;
        _windows = new Thread(RunWindows) { IsBackground = true };
        _windows.SetApartmentState(ApartmentState.STA);
        _windows.Start();
        _shown.Wait();
        _render = new Thread(Render) { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _render.Start();
    }

    internal MonitorDetails Monitor { get; }

    /// <summary>Milliseconds since the benchmark started, as the clock in the picture counts.</summary>
    internal static uint Now => (uint)(Timing.Milliseconds(0, Timing.Now) - Epoch);

    /// <summary>The <see cref="Timing"/> value in milliseconds at which the clock showed 0.</summary>
    internal static double Epoch { get; } = Timing.Milliseconds(0, Timing.Now);

    /// <summary>Shows a picture and returns once it is on the screen.</summary>
    internal void Show(FixtureContent content, bool animated)
    {
        lock (_lock)
        {
            if (_content == content && _animated == animated)
                return;
            _content = content;
            _animated = animated;
            _applied.Reset();
        }

        _changed.Set();
        if (!_applied.Wait(TimeSpan.FromSeconds(10)) || _failure is not null)
            throw new InvalidOperationException($"The fixture window failed: {_failure?.Message}");
        Thread.Sleep(600);
    }

    public void Dispose()
    {
        _closing = true;
        _changed.Set();
        _render.Join();
        _main?.BeginInvoke(() =>
        {
            foreach (Form form in _forms)
                form.Close();
            Application.ExitThread();
        });
        _windows.Join();
        _shown.Dispose();
        _changed.Dispose();
        _applied.Dispose();
    }

    private void RunWindows()
    {
        _forms = [.. _monitors.Select(m => (Form)new FixtureForm(m.Bounds))];
        _main = (FixtureForm)_forms[_monitors.IndexOf(Monitor)];
        foreach (Form form in _forms)
            form.Show();
        _ = _main.Handle;
        _shown.Set();
        Application.Run();
    }

    private void Render()
    {
        try
        {
            Draw();
        }
        catch (Exception exception)
        {
            _failure = exception;
            _applied.Set();
        }
    }

    private void Draw()
    {
        D3D11.D3D11CreateDevice((IDXGIAdapter?)null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, [], out ID3D11Device? created)
            .CheckError();
        using ID3D11Device device = created!;
        ID3D11DeviceContext context = device.ImmediateContext;
        using ID3D11VertexShader vertex = device.CreateVertexShader(Compile("VertexMain", "vs_5_0").Span);
        using ID3D11PixelShader pixel = device.CreatePixelShader(Compile("PixelMain", "ps_5_0").Span);
        int constantsSize = Marshal.SizeOf<Constants>() + MaximumRectangles * 16;
        using ID3D11Buffer constants = device.CreateBuffer((uint)constantsSize, BindFlags.ConstantBuffer);
        var values = new int[constantsSize / 4];
        int width = Monitor.Bounds.Width;
        int height = Monitor.Bounds.Height;
        nint handle = (nint)_main!.Invoke(() => _main.Handle);
        using IDXGIFactory2 factory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);
        using IDXGISwapChain1 swapChain = factory.CreateSwapChainForHwnd(device, handle, new SwapChainDescription1(
            (uint)width, (uint)height, Format.R16G16B16A16_Float, stereo: false, Usage.RenderTargetOutput,
            bufferCount: 3, Scaling.None, SwapEffect.FlipDiscard, AlphaMode.Ignore, SwapChainFlags.None));
        using IDXGISwapChain3 colorSpace = swapChain.QueryInterface<IDXGISwapChain3>();
        ID3D11ShaderResourceView? picture = null;
        FixtureContent? loaded = null;
        bool animated = false;
        while (!_closing)
        {
            FixtureContent? wanted;
            bool move;
            lock (_lock)
            {
                wanted = _content;
                move = _animated;
            }

            bool isNew = wanted != loaded || move != animated;
            if (wanted is null || (!isNew && !move))
            {
                _changed.WaitOne(50);
                continue;
            }

            if (wanted != loaded)
            {
                picture?.Dispose();
                Format format = wanted.ScRgb is null ? Format.B8G8R8A8_UNorm : Format.R16G16B16A16_Float;
                context.ClearState();
                context.Flush();
                swapChain.ResizeBuffers(3, (uint)width, (uint)height, format, SwapChainFlags.None).CheckError();
                colorSpace.SetColorSpace1(wanted.ScRgb is null ? ColorSpaceType.RgbFullG22NoneP709 : ColorSpaceType.RgbFullG10NoneP709);
                picture = CreatePicture(device, wanted, format);
                Rectangle[] stationary = wanted.Stationary();
                for (int i = 0; i < MaximumRectangles; i++)
                {
                    Rectangle r = i < stationary.Length ? stationary[i] : Rectangle.Empty;
                    (values[8 + i * 4], values[9 + i * 4], values[10 + i * 4], values[11 + i * 4]) = (r.Left, r.Top, r.Right, r.Bottom);
                }

                Rectangle clock = FixtureContent.Clock;
                (values[4], values[5], values[6], values[7]) = (clock.Left, clock.Top, clock.Right, clock.Bottom);
                loaded = wanted;
            }

            animated = move;
            uint stamp = Now;
            values[0] = wanted.Offset(stamp);
            values[1] = (int)FixtureContent.ClockCode(stamp);
            values[2] = move ? 1 : 0;

            // SDR content is drawn as sRGB values, HDR content as linear scRGB.
            values[3] = BitConverter.SingleToInt32Bits(wanted.ScRgb is null ? 1f : wanted.White);
            context.UpdateSubresource(values, constants);
            using (ID3D11Texture2D buffer = swapChain.GetBuffer<ID3D11Texture2D>(0))
            using (ID3D11RenderTargetView target = device.CreateRenderTargetView(buffer))
            {
                context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                context.VSSetShader(vertex);
                context.PSSetShader(pixel);
                context.PSSetConstantBuffer(0, constants);
                context.PSSetShaderResource(0, picture!);
                context.OMSetRenderTargets(target);
                context.RSSetViewport(0, 0, width, height);
                context.Draw(3, 0);
            }

            swapChain.Present(1, PresentFlags.None).CheckError();
            if (isNew)
                _applied.Set();
        }

        picture?.Dispose();

        static ReadOnlyMemory<byte> Compile(string entry, string profile) =>
            Compiler.Compile(Shader, entry, "fixture", profile, ShaderFlags.OptimizationLevel3, EffectFlags.None);
    }

    private static unsafe ID3D11ShaderResourceView CreatePicture(ID3D11Device device, FixtureContent content, Format format)
    {
        fixed (byte* bytes = content.Bgra)
        fixed (Half* halves = content.ScRgb)
        {
            var data = new SubresourceData(
                content.ScRgb is null ? bytes : (void*)halves, (uint)(content.Width * (content.ScRgb is null ? 4 : 8)));
            using ID3D11Texture2D texture = device.CreateTexture2D(
                new Texture2DDescription(format, (uint)content.Width, (uint)content.Height, 1, 1, BindFlags.ShaderResource, ResourceUsage.Immutable),
                [data]);
            return device.CreateShaderResourceView(texture);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Constants(uint Offset, uint Code, uint Animated, float White, int Left, int Top, int Right, int Bottom);
}
