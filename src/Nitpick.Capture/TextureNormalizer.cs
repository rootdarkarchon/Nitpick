using System.Runtime.InteropServices;
using System.Text;
using Nitpick.Imaging;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Nitpick.Capture;

/// <summary>
/// Turns captured textures into upright linear half-float textures on the GPU, and notes whether they show
/// anything but black. Uses the immediate context of its device.
/// </summary>
internal sealed class TextureNormalizer : IDisposable
{
    private const int GroupSize = 8;

    private const string Source = """
        cbuffer Settings : register(b0) { uint2 Size; uint Rotation; uint IsEncoded; };
        Texture2D<float4> Input : register(t0);
        Buffer<float> Linear : register(t1);
        RWTexture2D<float4> Output : register(u0);
        RWByteAddressBuffer Lit : register(u1);
        groupshared uint GroupIsLit;

        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID, uint3 group : SV_GroupThreadID, uint index : SV_GroupIndex)
        {
            if (index == 0)
                GroupIsLit = 0;
            GroupMemoryBarrierWithGroupSync();

            if (id.x < Size.x && id.y < Size.y)
            {
                uint2 from = id.xy;
                if (Rotation == 90) from = uint2(id.y, Size.x - 1 - id.x);
                else if (Rotation == 180) from = Size - 1 - id.xy;
                else if (Rotation == 270) from = uint2(Size.y - 1 - id.y, id.x);

                float4 color = Input.Load(int3(from, 0));
                if (IsEncoded)
                {
                    uint3 code = uint3(color.rgb * 255 + 0.5);
                    color.rgb = float3(Linear[code.r], Linear[code.g], Linear[code.b]);
                }

                Output[id.xy] = float4(color.rgb, 1);
                if (any(color.rgb > 0))
                    InterlockedOr(GroupIsLit, 1);
            }

            GroupMemoryBarrierWithGroupSync();
            if (index == 0 && GroupIsLit != 0)
                Lit.Store(0, 1);
        }
        """;

    private static readonly Lazy<byte[]> Bytecode = new(Compile);

    private readonly ID3D11Device _device;
    private readonly ID3D11ComputeShader _shader;
    private readonly ID3D11Buffer _linear;
    private readonly ID3D11ShaderResourceView _linearView;

    internal TextureNormalizer(ID3D11Device device)
    {
        _device = device;
        _shader = device.CreateComputeShader(Bytecode.Value);

        // Already rounded to half floats, so the GPU stores them exactly, however it rounds.
        float[] table = [.. Enumerable.Range(0, 256).Select(v => (float)(Half)ColorMath.DecodeSrgb(v / 255f))];
        _linear = device.CreateBuffer(table, BindFlags.ShaderResource);
        _linearView = device.CreateShaderResourceView(
            _linear, new ShaderResourceViewDescription(_linear, Format.R32_Float, 0, (uint)table.Length));
    }

    /// <summary>Returns a copy of <paramref name="texture"/>, which may be released afterwards.</summary>
    /// <param name="rotationDegrees">Rotation still to be applied to the texture to make it upright.</param>
    internal FrozenMonitor Convert(ID3D11Texture2D texture, MonitorInfo monitor, int rotationDegrees, CaptureApi api)
    {
        Texture2DDescription description = texture.Description;
        bool isFloat = description.Format == Format.R16G16B16A16_Float;
        if (!isFloat && description.Format != Format.B8G8R8A8_UNorm)
        {
            throw new NotSupportedException($"Captured frame has unexpected format {description.Format}.");
        }

        (int width, int height) = (monitor.Bounds.Width, monitor.Bounds.Height);
        (int sourceWidth, int sourceHeight) = rotationDegrees is 90 or 270 ? (height, width) : (width, height);
        if (description.Width < sourceWidth || description.Height < sourceHeight)
        {
            throw new InvalidOperationException(
                Strings.FormatDisplayModeChanged(description.Width, description.Height, sourceWidth, sourceHeight));
        }

        ID3D11DeviceContext context = _device.ImmediateContext;
        using ID3D11Texture2D? readable = description.BindFlags.HasFlag(BindFlags.ShaderResource) ? null : _device.CreateTexture2D(
            description with { BindFlags = BindFlags.ShaderResource, MiscFlags = ResourceOptionFlags.None, Usage = ResourceUsage.Default });
        if (readable is not null)
            context.CopyResource(readable, texture);

        ID3D11Texture2D target = _device.CreateTexture2D(new Texture2DDescription(
            Format.R16G16B16A16_Float, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource | BindFlags.UnorderedAccess));
        ID3D11Buffer lit = _device.CreateBuffer(new BufferDescription(
            sizeof(uint), BindFlags.UnorderedAccess, ResourceUsage.Default, miscFlags: ResourceOptionFlags.BufferAllowRawViews));
        using ID3D11ShaderResourceView input = _device.CreateShaderResourceView(readable ?? texture);
        using ID3D11UnorderedAccessView output = _device.CreateUnorderedAccessView(target);
        using ID3D11UnorderedAccessView flag = _device.CreateUnorderedAccessView(lit, new UnorderedAccessViewDescription(
            lit, Format.R32_Typeless, 0, 1, BufferUnorderedAccessViewFlags.Raw));
        using ID3D11Buffer settings = _device.CreateBuffer(
            [width, height, rotationDegrees, isFloat ? 0 : 1], BindFlags.ConstantBuffer);

        context.ClearUnorderedAccessView(flag, default(Vortice.Mathematics.Int4));
        context.CSSetShader(_shader);
        context.CSSetConstantBuffer(0, settings);
        context.CSSetShaderResource(0, input);
        context.CSSetShaderResource(1, _linearView);
        context.CSSetUnorderedAccessView(0, output);
        context.CSSetUnorderedAccessView(1, flag);
        context.Dispatch((uint)(width + GroupSize - 1) / GroupSize, (uint)(height + GroupSize - 1) / GroupSize, 1);

        // Bound resources would stay alive, and Direct2D could not draw the result while it is bound for writing.
        context.CSSetShaderResource(0, null!);
        context.CSSetUnorderedAccessView(0, null!);
        context.CSSetUnorderedAccessView(1, null!);

        // 8-bit frames are display-referred, so SDR white is 1.0 whatever mode the monitor is in.
        return new FrozenMonitor(monitor, api, target, lit, isFloat ? monitor.SdrWhite : 1f);
    }

    public void Dispose()
    {
        _linearView.Dispose();
        _linear.Dispose();
        _shader.Dispose();
    }

    private static byte[] Compile()
    {
        byte[] source = Encoding.UTF8.GetBytes(Source);
        const uint optimizationLevel3 = 1 << 15;
        int result = D3DCompile(source, source.Length, null, 0, 0, "main", "cs_5_0", optimizationLevel3, 0, out nint code, out nint errors);
        using Blob? messages = errors == 0 ? null : new Blob(errors);
        if (result < 0)
            throw new InvalidOperationException($"The capture shader does not compile: {messages?.AsString()}");

        using var blob = new Blob(code);
        return blob.AsBytes();
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
    private static extern int D3DCompile(
        byte[] data,
        nint size,
        [MarshalAs(UnmanagedType.LPStr)] string? name,
        nint defines,
        nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
        [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1,
        uint flags2,
        out nint code,
        out nint errors);
}
