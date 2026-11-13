texture Texture;
float4 Color;
float2 TextureSize;
sampler Source = sampler_state {
    Texture = <Texture>;
    AddressU = Clamp; AddressV = Clamp;
    MinFilter = Linear; MagFilter = Linear; MipFilter = None;
};
struct VOut { float4 Position : POSITION0; float2 UV : TEXCOORD0; };
VOut QuadVS(float3 position : POSITION0, float2 uv : TEXCOORD0) {
    VOut o; o.Position = float4(position, 1); o.UV = uv; return o;
}
float4 NormalPS(float2 uv : TEXCOORD0) : COLOR0 {
    return tex2D(Source, uv);
}
float4 GlowPS(float2 uv : TEXCOORD0) : COLOR0 {
    float2 d = 2.0 / max(TextureSize, float2(1,1));
    float4 c = tex2D(Source, uv);
    float a = min(min(tex2D(Source, uv+float2(d.x,0)).a,
                      tex2D(Source, uv-float2(d.x,0)).a),
                  min(tex2D(Source, uv+float2(0,d.y)).a,
                      tex2D(Source, uv-float2(0,d.y)).a));
    c.rgb = lerp(c.rgb, Color.rgb*c.a, saturate(c.a-a)*0.45);
    return c;
}
float4 OutlinePS(float2 uv : TEXCOORD0) : COLOR0 {
    float2 d = 1.0 / max(TextureSize, float2(1,1));
    float4 c = tex2D(Source, uv);
    float a = max(max(tex2D(Source, uv+float2(d.x,0)).a,
                      tex2D(Source, uv-float2(d.x,0)).a),
                  max(tex2D(Source, uv+float2(0,d.y)).a,
                      tex2D(Source, uv-float2(0,d.y)).a));
    float edge = saturate(a-c.a)*Color.a;
    return float4(c.rgb+Color.rgb*edge, saturate(c.a+edge));
}
technique InnerGlow { pass P0 { VertexShader=compile vs_2_0 QuadVS(); PixelShader=compile ps_2_0 GlowPS(); AlphaBlendEnable=FALSE; ZEnable=FALSE; CullMode=NONE; } }
technique Normal { pass P0 { VertexShader=compile vs_2_0 QuadVS(); PixelShader=compile ps_2_0 NormalPS(); AlphaBlendEnable=FALSE; ZEnable=FALSE; CullMode=NONE; } }
technique Outline { pass P0 { VertexShader=compile vs_2_0 QuadVS(); PixelShader=compile ps_2_0 OutlinePS(); AlphaBlendEnable=FALSE; ZEnable=FALSE; CullMode=NONE; } }