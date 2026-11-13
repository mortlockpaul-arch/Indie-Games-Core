float brightness = 1.0f;
sampler SourceSampler : register(s0);
static const float2 T = float2(1.0/1280.0, 1.0/720.0);
float4 BlurPS(float4 color : COLOR0, float2 uv : TEXCOORD0) : COLOR0
{
    float4 c = tex2D(SourceSampler, uv) * 0.25;
    c += tex2D(SourceSampler, uv + float2(T.x,0)) * 0.125;
    c += tex2D(SourceSampler, uv - float2(T.x,0)) * 0.125;
    c += tex2D(SourceSampler, uv + float2(0,T.y)) * 0.125;
    c += tex2D(SourceSampler, uv - float2(0,T.y)) * 0.125;
    c += tex2D(SourceSampler, uv + T) * 0.0625;
    c += tex2D(SourceSampler, uv - T) * 0.0625;
    c += tex2D(SourceSampler, uv + float2(T.x,-T.y)) * 0.0625;
    c += tex2D(SourceSampler, uv + float2(-T.x,T.y)) * 0.0625;
    return float4(c.rgb * color.rgb * saturate(brightness), 1.0);
}
technique Blur { pass Pass0 { PixelShader = compile ps_2_0 BlurPS(); } }