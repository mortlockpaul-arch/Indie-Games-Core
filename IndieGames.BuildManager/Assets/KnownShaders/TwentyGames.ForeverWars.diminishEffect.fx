texture InputTexture;
sampler S0:register(s0)=sampler_state { Texture=<InputTexture>; AddressU=Clamp; AddressV=Clamp; MinFilter=Linear; MagFilter=Linear; MipFilter=None; };
float diminishValue; float visualCutoff;
float4 PS(float4 c:COLOR0,float2 uv:TEXCOORD0):COLOR0 { float4 v=tex2D(S0,uv); v.b=max(0,v.b-diminishValue); v.rgb*=step(visualCutoff,v.b); return float4(v.rgb,1); }
technique Main { pass P0 { PixelShader=compile ps_2_0 PS(); } }
