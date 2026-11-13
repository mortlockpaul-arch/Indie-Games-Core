sampler S0:register(s0);
texture Texture2;
sampler S1:register(s1)=sampler_state { Texture=<Texture2>; AddressU=Clamp; AddressV=Clamp; MinFilter=Linear; MagFilter=Linear; MipFilter=None; };
float4 PS(float4 c:COLOR0,float2 uv:TEXCOORD0):COLOR0 { float4 w=tex2D(S1,uv); float2 d=(w.rg*2-1)*w.b*float2(0.035,0.062); return tex2D(S0,uv+d)*c; }
technique Main { pass P0 { PixelShader=compile ps_2_0 PS(); } }
