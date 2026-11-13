texture Texture;
sampler S0:register(s0)=sampler_state { Texture=<Texture>; AddressU=Clamp; AddressV=Clamp; MinFilter=Linear; MagFilter=Linear; MipFilter=None; };
texture Texture2;
sampler S1:register(s1)=sampler_state { Texture=<Texture2>; AddressU=Clamp; AddressV=Clamp; MinFilter=Linear; MagFilter=Linear; MipFilter=None; };
struct VOut { float4 Position:POSITION0; float2 UV:TEXCOORD0; };
VOut VS(float4 p:POSITION0,float2 uv:TEXCOORD0) { VOut o; o.Position=p; o.UV=uv; return o; }
float4 PS(float2 uv:TEXCOORD0):COLOR0 { float4 v=tex2D(S0,uv); float m=tex2D(S1,uv).r; return float4(v.rgb,v.a*m); }
technique Main { pass P0 { VertexShader=compile vs_2_0 VS(); PixelShader=compile ps_2_0 PS(); } }
