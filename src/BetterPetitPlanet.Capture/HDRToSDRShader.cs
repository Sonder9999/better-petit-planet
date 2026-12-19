using Vortice.D3DCompiler;
using Vortice.Direct3D11;

namespace BetterPetitPlanet.Capture;

internal static class HDRToSDRShader
{
    private const int ThreadGroupSize = 16;
    private const string Source = """
        Texture2D<float4> hdr : register(t0);
        RWTexture2D<unorm float4> sdr : register(u0);

        [numthreads(16, 16, 1)]
        void Main(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            sdr.GetDimensions(width, height);
            if (id.x >= width || id.y >= height)
                return;

            float4 color = hdr.Load(int3(id.xy, 0));
            float3 sceneRGB = max(color.rgb, 0);
            float3 mapped = saturate((sceneRGB * (2.51 * sceneRGB + 0.03)) /
                (sceneRGB * (2.43 * sceneRGB + 0.59) + 0.14));
            float3 srgb = lerp(12.92 * mapped, 1.055 * pow(mapped, 1.0 / 2.4) - 0.055,
                step(0.0031308, mapped));
            // RGBA8 supports D3D11 typed UAV stores. Write the channels in BGRA byte order.
            sdr[id.xy] = float4(srgb.bgr, saturate(color.a));
        }
        """;

    public static ID3D11ComputeShader Create(ID3D11Device device) =>
        device.CreateComputeShader(Compiler.Compile(Source, "Main", "HDRToSDR", "cs_5_0").Span);

    public static void Dispatch(ID3D11DeviceContext context, ID3D11ComputeShader shader,
        ID3D11ShaderResourceView source, ID3D11UnorderedAccessView destination, int width, int height)
    {
        context.CSSetShader(shader);
        context.CSSetShaderResource(0, source);
        context.CSSetUnorderedAccessView(0, destination);
        try
        {
            context.Dispatch((uint)((width + ThreadGroupSize - 1) / ThreadGroupSize),
                (uint)((height + ThreadGroupSize - 1) / ThreadGroupSize), 1);
        }
        finally
        {
            context.CSUnsetUnorderedAccessView(0);
            context.CSUnsetShaderResource(0);
            context.CSSetShader(null);
        }
    }
}
