// Source-owned cache lighting effect. SpriteBatch supplies its normal vertex shader.
// This opt-in path uses smooth per-tile lighting instead of Terraria's adaptive
// four/nine-slice quantization. Sampler 0 is the cached, unlit chunk.
sampler ChunkSampler : register(s0);
texture LightTexture;
float2 LightSize;

sampler2D LightSampler = sampler_state
{
    Texture = (LightTexture);
    AddressU = CLAMP;
    AddressV = CLAMP;
    MinFilter = LINEAR;
    MagFilter = LINEAR;
    MipFilter = NONE;
};

float4 LightChunk(float2 uv : TEXCOORD0) : COLOR0
{
    // One light texel of border surrounds each chunk. Tile centers map to
    // texel centers, including negative camera offsets and chunk boundaries.
    float2 lightUv = (uv * (LightSize - 2.0) + 1.0) / LightSize;
    float4 surface = tex2D(ChunkSampler, uv);
    return surface * float4(tex2D(LightSampler, lightUv).rgb, 1.0);
}

technique TileLighting
{
    pass MultiplyLighting
    {
        PixelShader = compile ps_3_0 LightChunk();
    }
}
