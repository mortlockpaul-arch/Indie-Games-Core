texture InputTexture;
sampler S0:register(s0)=sampler_state { Texture=<InputTexture>; AddressU=Clamp; AddressV=Clamp; MinFilter=Linear; MagFilter=Linear; MipFilter=None; };
int borderThickness; int maxWidth; int maxHeight;
struct VOut { float4 Position:POSITION0; float2 UV:TEXCOORD0; };
VOut VS(float4 p:POSITION0,float2 uv:TEXCOORD0) { VOut o; o.Position=p; o.UV=uv; return o; }
float4 PS(float2 uv:TEXCOORD0):COLOR0 { float2 p=uv*float2(maxWidth,maxHeight); float2 e=min(p,float2(maxWidth,maxHeight)-p); float a=1-smoothstep(borderThickness-2,borderThickness+2,min(e.x,e.y)); float4 v=tex2D(S0,uv); return lerp(v,float4(0.15,0.45,0.8,0.8),a); }
technique Main { pass P0 { VertexShader=compile vs_2_0 VS(); PixelShader=compile ps_2_0 PS(); } }
