texture InputTexture;
texture ShadowMapTexture;
texture InLightMap;

float2 outputDimensions = float2(1024, 1024);
float2 TextureDimensions;
float2 Offset;

float BackgroundDarkness = 0.1;
float copyMultiplier = 1.0;
float4 copyColor = float4(1, 1, 1, 1);

static const float PI = 3.14159265359;
static const float TAU = 6.28318530718;

sampler SpriteSampler : register(s0);

sampler InputSampler : register(s1) = sampler_state
{
    Texture = <InputTexture>;
    MinFilter = Point;
    MagFilter = Point;
    AddressU = Clamp;
    AddressV = Clamp;
};

sampler ShadowSampler : register(s2) = sampler_state
{
    Texture = <ShadowMapTexture>;
    MinFilter = Point;
    MagFilter = Point;
    AddressU = Clamp;
    AddressV = Clamp;
};

sampler LightSampler : register(s3) = sampler_state
{
    Texture = <InLightMap>;
    MinFilter = Linear;
    MagFilter = Linear;
    AddressU = Clamp;
    AddressV = Clamp;
};

struct VSInput
{
    float4 Position : POSITION0;
    float2 UV : TEXCOORD0;
};

struct VSOutput
{
    float4 Position : POSITION0;
    float2 UV : TEXCOORD0;
};

VSOutput VSMain(VSInput input)
{
    VSOutput output;
    output.Position = input.Position;
    output.UV = input.UV;
    return output;
}

// Stage 1: calculate distance to opaque occluders.

float4 DistancePS(VSOutput input) : COLOR0
{
    float4 occluder = tex2D(InputSampler, input.UV);

    float2 p = input.UV * 2.0 - 1.0;
    float distance = length(p);

    float result = lerp(
        1.0,
        saturate(distance),
        step(0.05, occluder.a)
    );

    return float4(result, result, 0, 1);
}

// Stage 2: convert Cartesian distances into polar space.

float4 DistortPS(VSOutput input) : COLOR0
{
    float angle = input.UV.y * TAU - PI;
    float radius = input.UV.x;

    float2 direction = float2(cos(angle), sin(angle));
    float2 uv = 0.5 + direction * radius * 0.5;

    return tex2D(InputSampler, uv);
}

// Stage 3: reduce each angular row to its nearest occluder.

float4 ReductionPS(VSOutput input) : COLOR0
{
    float2 delta = float2(TextureDimensions.x * 0.5, 0);

    float4 a = tex2D(InputSampler, input.UV - delta);
    float4 b = tex2D(InputSampler, input.UV + delta);

    return min(a, b);
}

// Stage 4: reconstruct a Cartesian visibility map.

float4 ShadowPS(VSOutput input) : COLOR0
{
    float2 p = input.UV * 2.0 - 1.0;
    float radius = length(p);

    float angle = atan2(p.y, p.x);
    float angularUV = (angle + PI) / TAU;

    float a = tex2D(
        ShadowSampler,
        float2(0.25, angularUV)
    ).r;

    float b = tex2D(
        ShadowSampler,
        float2(0.75, angularUV)
    ).r;

    float nearest = min(a, b);

    float visible = step(
        radius,
        nearest + 2.0 / max(outputDimensions.x, 1.0)
    );

    float attenuation = saturate(1.0 - radius);
    float intensity = visible * attenuation;

    return float4(
        intensity,
        intensity,
        intensity,
        intensity
    );
}

// Stage 5: horizontal shadow smoothing.

float4 BlurHPS(VSOutput input) : COLOR0
{
    float2 d = float2(
        1.0 / max(outputDimensions.x, 1.0),
        0
    );

    float4 result =
        tex2D(InputSampler, input.UV - d * 2) * 0.0625 +
        tex2D(InputSampler, input.UV - d) * 0.25 +
        tex2D(InputSampler, input.UV) * 0.375 +
        tex2D(InputSampler, input.UV + d) * 0.25 +
        tex2D(InputSampler, input.UV + d * 2) * 0.0625;

    return result;
}

// Stage 6: vertical shadow smoothing.

float4 BlurVPS(VSOutput input) : COLOR0
{
    float2 d = float2(
        0,
        1.0 / max(outputDimensions.y, 1.0)
    );

    float4 result =
        tex2D(InputSampler, input.UV - d * 2) * 0.0625 +
        tex2D(InputSampler, input.UV - d) * 0.25 +
        tex2D(InputSampler, input.UV) * 0.375 +
        tex2D(InputSampler, input.UV + d) * 0.25 +
        tex2D(InputSampler, input.UV + d * 2) * 0.0625;

    return result;
}

// Stage 7: SpriteBatch-compatible light mask copying.

float4 CopyPS(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0) : COLOR0
{
    float4 source = tex2D(SpriteSampler, uv);

    return saturate(source * copyColor * copyMultiplier);
}

// Stage 8: apply a rotated flashlight or other light mask.

float4 MaskPS(
    float4 color : COLOR0,
    float2 uv : TEXCOORD0) : COLOR0
{
    float4 mask = tex2D(SpriteSampler, uv);
    float4 shadow = tex2D(ShadowSampler, uv);

    float strength = max(mask.r, max(mask.g, mask.b));

    return shadow * strength * color;
}

// Stage 9: combine background, dynamic lights and entities.

float4 CompositePS(VSOutput input) : COLOR0
{
    float2 screenSize = float2(1280, 720);
    float2 backgroundSize = float2(1900, 1200);

    float2 backgroundUV =
        (input.UV * screenSize - Offset) / backgroundSize;

    float4 background = tex2D(InputSampler, backgroundUV);
    float4 lighting = tex2D(ShadowSampler, input.UV);
    float4 entities = tex2D(LightSampler, input.UV);

    float3 illumination = saturate(
        BackgroundDarkness + lighting.rgb
    );

    float3 scene =
        background.rgb * (1.0 - entities.a) +
        entities.rgb;

    return float4(scene * illumination, 1.0);
}

technique ComputeDistance
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 DistancePS();
    }
}

technique Distort
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 DistortPS();
    }
}

technique HorizontalReduction
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 ReductionPS();
    }
}

technique GetShadowMap
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 ShadowPS();
    }
}

technique BlurHorizontally
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 BlurHPS();
    }
}

technique BlurVerticallyAndAttenuate
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 BlurVPS();
    }
}

technique Copy
{
    pass Pass1
    {
        PixelShader = compile ps_3_0 CopyPS();
    }
}

technique ApplyMask
{
    pass Pass1
    {
        PixelShader = compile ps_3_0 MaskPS();
    }
}

technique ApplyShadowMap
{
    pass Pass1
    {
        VertexShader = compile vs_3_0 VSMain();
        PixelShader = compile ps_3_0 CompositePS();
    }
}