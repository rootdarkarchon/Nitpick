// Converts linear scRGB pixels to limited-range 4:2:0 video, as 10-bit BT.2020 PQ or 8-bit BT.709.

Texture2D<float4> Source : register(t0);

cbuffer Constants : register(b0)
{
    int2 Size;
    uint IsHdr;
    float Scale;

    // Where the source starts in the output. Black surrounds it.
    int2 Offset;
};

static const float3x3 Bt709ToBt2020 =
{
    0.627404, 0.329283, 0.043313,
    0.069097, 0.919540, 0.011362,
    0.016391, 0.088013, 0.895595,
};

float3 EncodePq(float3 nits)
{
    float3 y = pow(saturate(nits / 10000.0), 2610.0 / 16384.0);
    return pow((3424.0 / 4096.0 + 2413.0 / 128.0 * y) / (1.0 + 2392.0 / 128.0 * y), 2523.0 / 32.0);
}

float3 EncodeSrgb(float3 value)
{
    value = saturate(value);
    return value <= 0.0031308 ? value * 12.92 : 1.055 * pow(value, 1.0 / 2.4) - 0.055;
}

float3 Load(int2 position)
{
    float3 color = Source.Load(int3(clamp(position, 0, Size - 1), 0)).rgb * Scale;
    return IsHdr ? EncodePq(mul(Bt709ToBt2020, color) * 80.0) : EncodeSrgb(color);
}

bool IsOutside(int2 position)
{
    return any(position < 0) || any(position >= Size);
}

float Luma(float3 color)
{
    return dot(color, IsHdr ? float3(0.2627, 0.6780, 0.0593) : float3(0.2126, 0.7152, 0.0722));
}

float4 VertexMain(uint id : SV_VertexID) : SV_Position
{
    float2 corner = float2((id << 1) & 2, id & 2);
    return float4(corner * float2(2, -2) + float2(-1, 1), 0, 1);
}

float LumaMain(float4 position : SV_Position) : SV_Target
{
    int2 at = int2(position.xy) - Offset;
    float y = IsOutside(at) ? 0.0 : Luma(Load(at));

    // 10-bit codes sit in the upper bits of 16-bit samples.
    return IsHdr ? round(876.0 * y + 64.0) * 64.0 / 65535.0 : (219.0 * y + 16.0) / 255.0;
}

float2 ChromaMain(float4 position : SV_Position) : SV_Target
{
    // Chroma samples sit on the left column of each 2x2 block, so the filter is centered there.
    int2 corner = int2(position.xy) * 2 - Offset;
    float3 color = 0;
    if (IsOutside(corner))
        return IsHdr ? 512.0 * 64.0 / 65535.0 : 128.0 / 255.0;

    for (int row = 0; row < 2; row++)
    {
        color += Load(corner + int2(-1, row)) + 2.0 * Load(corner + int2(0, row)) + Load(corner + int2(1, row));
    }

    color /= 8.0;
    float y = Luma(color);
    float2 chroma = IsHdr
        ? float2((color.b - y) / 1.8814, (color.r - y) / 1.4746)
        : float2((color.b - y) / 1.8556, (color.r - y) / 1.5748);
    return IsHdr ? round(896.0 * chroma + 512.0) * 64.0 / 65535.0 : (224.0 * chroma + 128.0) / 255.0;
}
