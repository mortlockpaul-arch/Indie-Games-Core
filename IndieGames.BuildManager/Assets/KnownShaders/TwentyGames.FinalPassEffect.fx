sampler SpriteSampler : register(s0);

float4 PSMain(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0) : COLOR0
{
    return tex2D(SpriteSampler, uv) * color;
}

technique Technique1
{
    pass Pass1
    {
        PixelShader = compile ps_3_0 PSMain();
    }
}