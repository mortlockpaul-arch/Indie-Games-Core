// Experimental compatibility shader, not original recovered HLSL.
texture InputTexture;
float delta = 0;
float colorDelta = 0;
float positionDelta = 0;
sampler2D inputSampler = sampler_state { Texture = <InputTexture>; MinFilter = LINEAR; MagFilter = LINEAR; MipFilter = NONE; AddressU = CLAMP; AddressV = CLAMP; };
struct VOut { float4 Position : POSITION0; float2 UV : TEXCOORD0; };
VOut VS(float4 position : POSITION0, float2 uv : TEXCOORD0) { VOut o; o.Position = position; o.UV = uv; return o; }
float4 PS(float2 uv : TEXCOORD0) : COLOR0 {
    float2 offset = float2(sin(positionDelta + uv.y * 6.283185), cos(delta + uv.x * 6.283185)) * 0.001;
    float4 c = tex2D(inputSampler, uv + offset);
    c.rgb *= 0.9 + 0.1 * cos(colorDelta);
    return c;
}
technique Technique1 { pass Pass1 { VertexShader = compile vs_3_0 VS(); PixelShader = compile ps_3_0 PS(); } }
