texture InputTexture;
sampler S0:register(s0)=sampler_state { Texture=<InputTexture>; AddressU=Clamp; AddressV=Clamp; MinFilter=Linear; MagFilter=Linear; MipFilter=None; };
float delta; float2 screenDimensions;
struct VOut { float4 Position:POSITION0; float2 UV:TEXCOORD0; };
VOut VS(float4 p:POSITION0,float2 uv:TEXCOORD0) { VOut o; o.Position=p; o.UV=uv; return o; }
float4 PS(float2 uv:TEXCOORD0):COLOR0 { float2 p=(uv-0.5)*screenDimensions; float wave=0.5+0.5*cos(p.x*0.12+delta*8); float a=saturate(1-abs(p.y)/max(1,screenDimensions.y*0.5)); a*=smoothstep(0,8,screenDimensions.x*0.5-abs(p.x)); float4 v=tex2D(S0,uv); return float4(0.15+v.r*0.001,0.4+wave*0.4,1,a*wave); }
technique Main { pass P0 { VertexShader=compile vs_2_0 VS(); PixelShader=compile ps_2_0 PS(); } }
