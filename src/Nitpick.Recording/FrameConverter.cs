using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nitpick.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Nitpick.Recording;

/// <summary>Converts captured half-float frames to the pixel format video encoders take, on the GPU.</summary>
internal sealed class FrameConverter : IDisposable
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly bool _isHdr;
    private readonly (int Width, int Height) _frame;
    private readonly ID3D11VertexShader _vertexShader;
    private readonly ID3D11PixelShader _lumaShader;
    private readonly ID3D11PixelShader _chromaShader;
    private readonly ID3D11Buffer _constants;

    /// <param name="scale">Factor from the source's values to scRGB, where 1.0 is 80 nits on HDR and white on SDR.</param>
    internal FrameConverter(ID3D11Device device, int width, int height, bool isHdr, float scale = 1f)
        : this(device, (width, height), new PixelRect(0, 0, width, height), isHdr, scale)
    {
    }

    /// <param name="frame">The size of the output.</param>
    /// <param name="picture">Where the source goes in it, at an even position. The rest becomes black.</param>
    /// <param name="scale">Factor from the source's values to scRGB, where 1.0 is 80 nits on HDR and white on SDR.</param>
    internal FrameConverter(ID3D11Device device, (int Width, int Height) frame, PixelRect picture, bool isHdr, float scale)
    {
        _device = device;
        _context = device.ImmediateContext;
        _frame = frame;
        _isHdr = isHdr;
        _vertexShader = device.CreateVertexShader(Compile("VertexMain", "vs_5_0").Span);
        _lumaShader = device.CreatePixelShader(Compile("LumaMain", "ps_5_0").Span);
        _chromaShader = device.CreatePixelShader(Compile("ChromaMain", "ps_5_0").Span);
        _constants = device.CreateBuffer([new Constants(picture.Width, picture.Height, isHdr ? 1u : 0u, scale, picture.X, picture.Y, 0, 0)], BindFlags.ConstantBuffer);

        static ReadOnlyMemory<byte> Compile(string entry, string profile) => Shaders.Compile("FrameConverter.hlsl", entry, profile);
    }

    /// <summary>The format of the textures <see cref="Convert"/> writes to.</summary>
    internal static Format OutputFormat(bool isHdr) => isHdr ? Format.P010 : Format.NV12;

    /// <summary>Converts <paramref name="source"/> into one slice of an NV12 or P010 texture.</summary>
    internal void Convert(ID3D11ShaderResourceView source, ID3D11Texture2D target, uint slice)
    {
        using ID3D11RenderTargetView luma = CreateView(_isHdr ? Format.R16_UNorm : Format.R8_UNorm);
        using ID3D11RenderTargetView chroma = CreateView(_isHdr ? Format.R16G16_UNorm : Format.R8G8_UNorm);
        _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _context.VSSetShader(_vertexShader);
        _context.PSSetShaderResource(0, source);
        _context.PSSetConstantBuffer(0, _constants);
        Draw(luma, _lumaShader, _frame.Width, _frame.Height);
        Draw(chroma, _chromaShader, _frame.Width / 2, _frame.Height / 2);
        _context.OMSetRenderTargets((ID3D11RenderTargetView?)null!);
        _context.PSSetShaderResource(0, null!);

        ID3D11RenderTargetView CreateView(Format format) => _device.CreateRenderTargetView(target, new RenderTargetViewDescription
        {
            Format = format,
            ViewDimension = RenderTargetViewDimension.Texture2DArray,
            Texture2DArray = new Texture2DArrayRenderTargetView { FirstArraySlice = slice, ArraySize = 1 },
        });
    }

    public void Dispose()
    {
        _constants.Dispose();
        _chromaShader.Dispose();
        _lumaShader.Dispose();
        _vertexShader.Dispose();
    }

    private void Draw(ID3D11RenderTargetView target, ID3D11PixelShader shader, int width, int height)
    {
        _context.OMSetRenderTargets(target);
        _context.RSSetViewport(0, 0, width, height);
        _context.PSSetShader(shader);
        _context.Draw(3, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Constants(
        int Width, int Height, uint IsHdr, float Scale, int X, int Y, int Unused0, int Unused1);
}
