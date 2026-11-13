// Experimental compatibility reconstruction.
// Twenty Games - Gun Lab.
// Original Xbox shader mathematics unverified.

texture TextureTwo;

sampler SourceSampler : register(s0);

sampler MaskSampler : register(s1) = sampler_state
{
    Texture = <TextureTwo>;
    AddressU = Clamp;
    AddressV = Clamp;
    MinFilter = Linear;
    MagFilter = Linear;
    MipFilter = None;
};

float4 MaskPixelShader(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0
) : COLOR0
{
    float4 source = tex2D(SourceSampler, uv);
    float4 mask = tex2D(MaskSampler, uv);

    return source * color * mask.a;
}

technique MaskTechnique
{
    pass Pass0
    {
        PixelShader = compile ps_2_0 MaskPixelShader();
    }
}