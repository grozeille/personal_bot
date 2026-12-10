// Shader Muse Charm plein cadre (60 FPS) : conversion zero-copy NV12 -> RGB BT.709
// + composition directe de l'overlay SkiaSharp (BGRA prémultiplié/alpha).

Texture2D<float> texY : register(t0);
Texture2D<float2> texUV : register(t1);
Texture2D<float4> texOverlay : register(t2);
SamplerState linearSampler : register(s0);

cbuffer CharmDisplayParams : register(b0)
{
    float hasFrame;
    float hasOverlay;
    float videoAspect;
    float screenAspect;
};

struct VSOut
{
    float4 pos : SV_POSITION;
    float2 uv  : TEXCOORD0;
};

VSOut VSMain(uint vertexId : SV_VertexID)
{
    VSOut o;
    float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
    o.uv = uv;
    o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}

float3 SampleNv12Rgb(float2 uv)
{
    float y = texY.Sample(linearSampler, uv);
    float2 cbcr = texUV.Sample(linearSampler, uv);

    // Conversion BT.709 studio swing exacte (Y in [16..235]/255, CbCr in [16..240]/255).
    float yLin = (y - (16.0 / 255.0)) * (255.0 / 219.0);
    float u = (cbcr.x - (128.0 / 255.0)) * (255.0 / 224.0);
    float v = (cbcr.y - (128.0 / 255.0)) * (255.0 / 224.0);

    float r = yLin + 1.5748 * v;
    float g = yLin - 0.1873 * u - 0.4681 * v;
    float b = yLin + 1.8556 * u;
    return saturate(float3(r, g, b));
}

float4 PSMain(VSOut input) : SV_TARGET
{
    float3 rgb;
    if (hasFrame < 0.5)
    {
        float2 p = input.uv - 0.5;
        float glow = exp(-dot(p, p) * 5.0) * 0.12;
        rgb = float3(0.02 + glow * 0.3, 0.04 + glow * 0.7, 0.08 + glow);
    }
    else
    {
        // Adaptation aspect ratio sans déformation (cover léger si ratio proche, sinon fit propre).
        float2 uv = input.uv;
        if (videoAspect > 0.01 && screenAspect > 0.01)
        {
            float ratio = screenAspect / videoAspect;
            if (abs(ratio - 1.0) > 0.02)
            {
                if (ratio > 1.0)
                {
                    uv.x = (uv.x - 0.5) * ratio + 0.5;
                }
                else
                {
                    uv.y = (uv.y - 0.5) / ratio + 0.5;
                }
            }
        }
        if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
        {
            rgb = float3(0.02, 0.03, 0.06);
        }
        else
        {
            rgb = SampleNv12Rgb(clamp(uv, float2(0.0005, 0.0005), float2(0.9995, 0.9995)));
        }
    }

    if (hasOverlay > 0.5)
    {
        float4 ov = texOverlay.Sample(linearSampler, input.uv);
        // SkiaSharp SKAlphaType.Premul : rgb est déjà prémultiplié par ov.a.
        rgb = saturate(ov.rgb + rgb * (1.0 - ov.a));
    }

    return float4(rgb, 1.0);
}
