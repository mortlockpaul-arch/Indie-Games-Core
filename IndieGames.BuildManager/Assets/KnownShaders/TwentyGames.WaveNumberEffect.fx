texture InputTexture;
float Time;

sampler SpriteSampler : register(s0);

sampler OverlaySampler : register(s1) = sampler_state
{
    Texture = <InputTexture>;
    MinFilter = Linear;
    MagFilter = Linear;
    AddressU = Wrap;
    AddressV = Wrap;
};

float4 PSMain(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0) : COLOR0
{
    float4 text = tex2D(SpriteSampler, uv);

    float2 animatedUV = uv;
    animatedUV.x += Time * 0.15;
    animatedUV.y += Time * 0.08;

    float4 overlay = tex2D(OverlaySampler, animatedUV);

    text.rgb *= 0.65 + overlay.rgb * 0.35;

    return text * color;
}

technique Technique1
{
    pass Pass1
    {
        PixelShader = compile ps_3_0 PSMain();
    }
}