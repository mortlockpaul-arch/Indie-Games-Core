// Experimental reconstruction: vertices already in clip space.
struct VSOut { float4 Position : POSITION0; float4 Color : COLOR0; };
VSOut VS(float3 position : POSITION0, float4 color : COLOR0)
{
    VSOut o;
    o.Position = float4(position, 1.0);
    o.Color = color;
    return o;
}
float4 PS(float4 color : COLOR0) : COLOR0 { return color; }
technique Technique1
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VS();
        PixelShader = compile ps_3_0 PS();
    }
}
