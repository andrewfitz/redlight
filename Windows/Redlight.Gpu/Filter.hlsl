// Use SDR UNORM source and target views. Ramp rows contain the planar ushort
// words from Redlight.Output's GammaRamp.Compose, including requested inversion.
Texture2D<float4> Source : register(t0);
Texture2D<uint> Ramp : register(t1);
cbuffer FilterParameters : register(b0)
{
    float Saturation;
    float3 Padding;
};

float4 FullscreenTriangle(uint vertex : SV_VertexID) : SV_Position
{
    return float4(vertex == 1 ? 3.0 : -1.0, vertex == 2 ? -3.0 : 1.0, 0.0, 1.0);
}

float Channel(float value, uint row)
{
    float position = saturate(value) * 255.0;
    uint index = (uint)position;
    float lower = (float)Ramp.Load(int3(index, row, 0));
    float upper = (float)Ramp.Load(int3(min(index + 1, 255u), row, 0));
    return lerp(lower, upper, position - index) / 65535.0;
}

float4 ApplyFilter(float4 position : SV_Position) : SV_Target
{
    float3 rgb = Source.Load(int3(uint2(position.xy), 0)).rgb;
    float gray = dot(rgb, float3(0.2126, 0.7152, 0.0722));
    rgb = lerp(gray.xxx, rgb, Saturation);
    return float4(Channel(rgb.r, 0), Channel(rgb.g, 1), Channel(rgb.b, 2), 1.0);
}
