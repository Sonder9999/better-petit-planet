using System.Drawing;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Box = Vortice.Mathematics.Box;

namespace BetterPetitPlanet.Capture;

// Uses the backend's immediate context and is called with the publication lock held.
internal sealed class WGCReadback(ID3D11Device device, ID3D11DeviceContext context, Format format) : IDisposable
{
    private const int StagingCacheCapacity = 8;
    private const string BlitShader = """
        cbuffer BlitBounds : register(b0)
        {
            uint4 sourceROI;
            uint2 outputSize;
        };
        Texture2D<float4> source : register(t0);

        float4 VertexMain(uint vertex : SV_VertexID) : SV_Position
        {
            // One triangle covers the viewport with no vertex buffer.
            float2 corner = float2((vertex << 1) & 2, vertex & 2);
            return float4(corner * float2(2, -2) + float2(-1, 1), 0, 1);
        }

        float4 PixelMain(float4 position : SV_Position) : SV_Target
        {
            // Match the CPU nearest-neighbor sampler at client-relative pixel offsets.
            uint2 pixel = sourceROI.xy + uint2(position.xy) * sourceROI.zw / outputSize;
            return source.Load(int3(pixel, 0));
        }
        """;

    private readonly Dictionary<Size, ID3D11Texture2D> _staging = [];
    private readonly Queue<Size> _stagingOrder = new();
    private ID3D11VertexShader? _vertexShader;
    private ID3D11PixelShader? _pixelShader;
    private ID3D11Buffer? _blitBounds;
    private ID3D11Texture2D? _scaledTexture;
    private ID3D11RenderTargetView? _scaledView;
    private Size _scaledSize;

    public ID3D11Texture2D Stage(ID3D11Texture2D source, ID3D11ShaderResourceView sourceView, Rectangle roi, Size outputSize)
    {
        var staging = GetStaging(outputSize);
        if (roi.Size == outputSize)
        {
            var region = new Box(roi.Left, roi.Top, 0, roi.Right, roi.Bottom, 1);
            context.CopySubresourceRegion(staging, 0, 0, 0, 0, source, 0, region);
        }
        else
        {
            Blit(sourceView, roi, outputSize);
            context.CopyResource(staging, _scaledTexture!);
        }
        return staging;
    }

    public byte[] ReadPixels(ID3D11Texture2D staging, Size size, byte[]? destination = null)
    {
        int stride = checked(size.Width * CaptureFrame.BytesPerPixel);
        byte[] pixels = destination ?? new byte[checked(stride * size.Height)];
        var mapped = context.Map(staging, 0, MapMode.Read);
        try
        {
            for (int row = 0; row < size.Height; row++)
            {
                Marshal.Copy(mapped.DataPointer + (nint)(row * (long)mapped.RowPitch), pixels, row * stride, stride);
            }
            return pixels;
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    private ID3D11Texture2D GetStaging(Size size)
    {
        if (_staging.TryGetValue(size, out var staging))
        {
            return staging;
        }
        if (_staging.Count == StagingCacheCapacity)
        {
            _staging.Remove(_stagingOrder.Dequeue(), out var oldest);
            oldest!.Dispose();
        }

        staging = CreateTexture(size, BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
        _staging.Add(size, staging);
        _stagingOrder.Enqueue(size);
        return staging;
    }

    private void Blit(ID3D11ShaderResourceView source, Rectangle roi, Size outputSize)
    {
        _vertexShader ??= device.CreateVertexShader(Compiler.Compile(BlitShader, "VertexMain", "WGCROIBlit", "vs_5_0").Span);
        _pixelShader ??= device.CreatePixelShader(Compiler.Compile(BlitShader, "PixelMain", "WGCROIBlit", "ps_5_0").Span);
        _blitBounds ??= device.CreateBuffer(32, BindFlags.ConstantBuffer);
        EnsureScaledTarget(outputSize);

        // Constant buffer rows are 16-byte aligned.
        ReadOnlySpan<int> bounds = stackalloc int[] { roi.X, roi.Y, roi.Width, roi.Height, outputSize.Width, outputSize.Height, 0, 0 };
        context.UpdateSubresource(bounds, _blitBounds);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        context.RSSetViewport(0, 0, outputSize.Width, outputSize.Height);
        context.VSSetShader(_vertexShader);
        context.PSSetShader(_pixelShader);
        context.PSSetShaderResource(0, source);
        context.PSSetConstantBuffer(0, _blitBounds);
        context.OMSetRenderTargets(_scaledView!);
        try
        {
            context.Draw(3, 0);
        }
        finally
        {
            context.UnsetRenderTargets();
            context.PSUnsetShaderResource(0);
            context.PSUnsetConstantBuffer(0);
            context.PSSetShader(null);
            context.VSSetShader(null);
        }
    }

    private void EnsureScaledTarget(Size size)
    {
        if (_scaledTexture is not null && _scaledSize == size)
        {
            return;
        }

        ReleaseScaledTarget();
        var texture = CreateTexture(size, BindFlags.RenderTarget, ResourceUsage.Default, CpuAccessFlags.None);
        try
        {
            _scaledView = device.CreateRenderTargetView(texture);
            _scaledTexture = texture;
            _scaledSize = size;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private ID3D11Texture2D CreateTexture(Size size, BindFlags flags, ResourceUsage usage, CpuAccessFlags cpuAccess) =>
        device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)size.Width,
            Height = (uint)size.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            BindFlags = flags,
            Usage = usage,
            CPUAccessFlags = cpuAccess
        });

    private void ReleaseScaledTarget()
    {
        _scaledView?.Dispose();
        _scaledView = null;
        _scaledTexture?.Dispose();
        _scaledTexture = null;
    }

    public void Dispose()
    {
        ReleaseScaledTarget();
        _blitBounds?.Dispose();
        _pixelShader?.Dispose();
        _vertexShader?.Dispose();
        foreach (var texture in _staging.Values)
        {
            texture.Dispose();
        }
        _staging.Clear();
        _stagingOrder.Clear();
    }
}
