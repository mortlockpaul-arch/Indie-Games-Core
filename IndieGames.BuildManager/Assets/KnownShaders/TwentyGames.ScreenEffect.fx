// Twenty Games - Astro Pods
// Experimental vector display compatibility shader.

float brightness = 1.0f;

sampler ScreenSampler : register(s0);

static const float2 TexelSize =
    float2(1.0f / 640.0f, 1.0f / 720.0f);

float4 BlurPS(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0
) : COLOR0
{
    float4 result = tex2D(ScreenSampler, uv) * 0.25f;

    result += tex2D(ScreenSampler,
        uv + float2(TexelSize.x, 0)) * 0.125f;

    result += tex2D(ScreenSampler,
        uv - float2(TexelSize.x, 0)) * 0.125f;

    result += tex2D(ScreenSampler,
        uv + float2(0, TexelSize.y)) * 0.125f;

    result += tex2D(ScreenSampler,
        uv - float2(0, TexelSize.y)) * 0.125f;

    result += tex2D(ScreenSampler,
        uv + TexelSize) * 0.0625f;

    result += tex2D(ScreenSampler,
        uv - TexelSize) * 0.0625f;

    result += tex2D(ScreenSampler,
        uv + float2(TexelSize.x, -TexelSize.y)) * 0.0625f;

    result += tex2D(ScreenSampler,
        uv + float2(-TexelSize.x, TexelSize.y)) * 0.0625f;

    return float4(
        result.rgb * color.rgb * brightness,
        1.0f);
}

float ScanLineFactor(float2 uv)
{
    float scanPhase = frac(uv.y * 360.0f);

    return lerp(0.65f, 1.0f, step(0.5f, scanPhase));
}

float4 ScanLinesPS(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0
) : COLOR0
{
    float4 source = tex2D(ScreenSampler, uv);

    return float4(
        source.rgb * color.rgb * ScanLineFactor(uv),
        1.0f);
}

float4 ScanLinesBrightPS(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0
) : COLOR0
{
    float4 source = tex2D(ScreenSampler, uv);

    return float4(
        source.rgb * color.rgb *
        brightness * ScanLineFactor(uv),
        source.a * color.a * brightness);
}

technique Blur
{
    pass Pass0
    {
        PixelShader = compile ps_2_0 BlurPS();
    }
}

technique ScanLines
{
    pass Pass0
    {
        PixelShader = compile ps_2_0 ScanLinesPS();
    }
}

technique ScanLinesBright
{
    pass Pass0
    {
        PixelShader = compile ps_2_0 ScanLinesBrightPS();
    }
}