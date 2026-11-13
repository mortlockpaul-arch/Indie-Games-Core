texture Texture;
float Alpha = 0.4;
float2 Offset;

sampler DecalSampler = sampler_state
{
    Texture = <Texture>;
    MinFilter = Linear;
    MagFilter = Linear;
    AddressU = Clamp;
    AddressV = Clamp;
};

struct VSInput
{
    float4 Position : POSITION0;
    float2 UV : TEXCOORD0;
    float4 Row0 : BLENDWEIGHT0;
    float4 Row1 : BLENDWEIGHT1;
    float4 Row2 : BLENDWEIGHT2;
    float4 Row3 : BLENDWEIGHT3;
};

struct VSOutput
{
    float4 Position : POSITION0;
    float2 UV : TEXCOORD0;
};

VSOutput VSMain(VSInput input)
{
    VSOutput output;

    output.Position =
        input.Position.x * input.Row0 +
        input.Position.y * input.Row1 +
        input.Position.z * input.Row2 +
        input.Row3;

    output.Position.xy += Offset + float2(1.0, -1.0);
    output.UV = input.UV;

    return output;
}

float4 PSMain(VSOutput input) : COLOR0
{
    return tex2D(DecalSampler, input.UV) * Alpha;
}

technique Technique1
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 PSMain();
    }
}