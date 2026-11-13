texture InputTexture;
sampler S0:register(s0)=sampler_state { Texture=<InputTexture>; AddressU=Clamp; AddressV=Clamp; MinFilter=Linear; MagFilter=Linear; MipFilter=None; };
float blueOverride;
struct VOut { float4 Position:POSITION0; float2 UV:TEXCOORD0; };
VOut VS(float4 p:POSITION0,float2 uv:TEXCOORD0) { VOut o; o.Position=p; o.UV=uv; return o; }
float4 PS(float2 uv:TEXCOORD0):COLOR0 { float4 v=tex2D(S0,uv); v.b*=blueOverride; return v; }
technique Main { pass P0 { VertexShader=compile vs_2_0 VS(); PixelShader=compile ps_2_0 PS(); } }
