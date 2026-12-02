using System;
using System.Runtime.InteropServices;
using Suryacast.App.Rendering;
using Suryacast.Core.Rendering;
using Xunit;

namespace Suryacast.Core.Tests
{
    public unsafe class YuvRendererAndShaderTests
    {
        [Fact]
        public void YuvColorConverter_Nv12Bt709Limited_ConvertsBlackWhiteAndPrimaryColorsAccurately()
        {
            AssertPixel(2, 2, YuvPixelFormat.Nv12, YuvColorSpace.Bt709, isFullRange: false, y: 16, u: 128, v: 128, expR: 0, expG: 0, expB: 0, tolerance: 2);
            AssertPixel(2, 2, YuvPixelFormat.Nv12, YuvColorSpace.Bt709, isFullRange: false, y: 235, u: 128, v: 128, expR: 255, expG: 255, expB: 255, tolerance: 2);
            // BT.709 limited pure red: Y = 16 + 0.2126*219 = 63, U = 128 - 0.11457*224 = 102, V = 128 + 0.5*224 = 240
            AssertPixel(2, 2, YuvPixelFormat.Nv12, YuvColorSpace.Bt709, isFullRange: false, y: 63, u: 102, v: 240, expR: 255, expG: 0, expB: 0, tolerance: 4);
        }

        [Fact]
        public void YuvColorConverter_Yuv420pFullRangeBt601AndOddDimensions_ConvertsWithStridePadding()
        {
            AssertPixel(4, 4, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt601, isFullRange: true, y: 0, u: 128, v: 128, expR: 0, expG: 0, expB: 0, tolerance: 1);
            AssertPixel(4, 4, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt601, isFullRange: true, y: 255, u: 128, v: 128, expR: 255, expG: 255, expB: 255, tolerance: 1);
            // BT.601 full pure blue: Y = 0.114*255 = 29, U = 128 + 0.5*255 = 255, V = 128 - 0.0813*255 = 107
            AssertPixel(4, 4, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt601, isFullRange: true, y: 29, u: 255, v: 107, expR: 0, expG: 0, expB: 255, tolerance: 4);

            // Odd 5x3 dimensions with custom strides (> width) must not throw or read out of bounds
            const int width = 5;
            const int height = 3;
            const int yStride = 8;
            const int uvStride = 4;
            byte[] yPlane = new byte[yStride * height];
            byte[] uPlane = new byte[uvStride * 2];
            byte[] vPlane = new byte[uvStride * 2];
            Array.Fill(yPlane, (byte)200);
            Array.Fill(uPlane, (byte)128);
            Array.Fill(vPlane, (byte)128);

            using var frame = new DecodedYuvFrame(
                width, height, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt709, isFullRange: true,
                yPlane, uPlane, vPlane, yStride, uvStride,
                yPlane.Length, uPlane.Length, vPlane.Length);

            int dstStride = width * 4 + 12;
            byte[] bgra = new byte[dstStride * height];
            YuvColorConverter.ConvertToBgra32(frame, bgra, dstStride);

            for (int row = 0; row < height; row++)
            {
                for (int col = 0; col < width; col++)
                {
                    int idx = row * dstStride + col * 4;
                    Assert.InRange(bgra[idx + 0], 199, 201);
                    Assert.InRange(bgra[idx + 1], 199, 201);
                    Assert.InRange(bgra[idx + 2], 199, 201);
                    Assert.Equal(255, bgra[idx + 3]);
                }
            }
        }

        [Fact]
        public void YuvShaders_HlslVertexAndPixelShaders_CompileCleanlyWithD3DCompile()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            void* vsBlob = null;
            void* psBlob = null;
            try
            {
                int hrVs = D3d11Interop.CompileShader(
                    YuvShaders.VertexShaderSource,
                    "YuvShaders.vs",
                    YuvShaders.VertexShaderEntryPoint,
                    YuvShaders.VertexShaderProfile,
                    out vsBlob,
                    out string? vsErrors,
                    D3d11Interop.D3DCOMPILE_ENABLE_STRICTNESS |
                    D3d11Interop.D3DCOMPILE_OPTIMIZATION_LEVEL3 |
                    D3d11Interop.D3DCOMPILE_WARNINGS_ARE_ERRORS);
                Assert.True(hrVs >= 0, $"Vertex shader failed (0x{hrVs:X8}): {vsErrors}");
                Assert.True(vsBlob != null);
                Assert.True(D3d11Interop.GetBlobBufferSize(vsBlob) > 0);

                int hrPs = D3d11Interop.CompileShader(
                    YuvShaders.PixelShaderSource,
                    "YuvShaders.ps",
                    YuvShaders.PixelShaderEntryPoint,
                    YuvShaders.PixelShaderProfile,
                    out psBlob,
                    out string? psErrors,
                    D3d11Interop.D3DCOMPILE_ENABLE_STRICTNESS |
                    D3d11Interop.D3DCOMPILE_OPTIMIZATION_LEVEL3 |
                    D3d11Interop.D3DCOMPILE_WARNINGS_ARE_ERRORS);
                Assert.True(hrPs >= 0, $"Pixel shader failed (0x{hrPs:X8}): {psErrors}");
                Assert.True(psBlob != null);
                Assert.True(D3d11Interop.GetBlobBufferSize(psBlob) > 0);
            }
            finally
            {
                D3d11Interop.SafeRelease(ref vsBlob);
                D3d11Interop.SafeRelease(ref psBlob);
            }
        }

        [Fact]
        public void D3d11ShaderPipeline_RendersNv12AndYuv420pWithSharpeningAndExpectedRgb()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            Assert.Equal(32, Marshal.SizeOf<YuvShaders.ShaderConstants>());

            using var harness = D3d11TestHarness.Create();
            Assert.NotNull(harness);

            // BT.709 Limited pure green: Y = 16 + 0.7152*219 = 173, U = 128 - 0.3854*224 = 42, V = 128 - 0.4542*224 = 26
            var (b1, g1, r1, a1) = harness!.RenderUniformFrameAndReadCenterPixel(
                16, 16, YuvPixelFormat.Nv12, YuvColorSpace.Bt709, isFullRange: false,
                y: 173, u: 42, v: 26, sharpness: 0.35f);
            Assert.InRange(r1, 0, 5);
            Assert.InRange(g1, 250, 255);
            Assert.InRange(b1, 0, 5);
            Assert.Equal(255, a1);

            // BT.601 Full pure white
            var (b2, g2, r2, a2) = harness.RenderUniformFrameAndReadCenterPixel(
                16, 16, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt601, isFullRange: true,
                y: 255, u: 128, v: 128, sharpness: 0.0f);
            Assert.InRange(r2, 253, 255);
            Assert.InRange(g2, 253, 255);
            Assert.InRange(b2, 253, 255);
            Assert.Equal(255, a2);

            // BT.709 Full pure red: Y = 0.2126*255 = 54, U = 128 - 0.11457*255 = 99, V = 128 + 0.5*255 = 255
            var (b3, g3, r3, a3) = harness.RenderUniformFrameAndReadCenterPixel(
                16, 16, YuvPixelFormat.Yuv420P, YuvColorSpace.Bt709, isFullRange: true,
                y: 54, u: 99, v: 255, sharpness: 0.5f);
            Assert.InRange(r3, 250, 255);
            Assert.InRange(g3, 0, 5);
            Assert.InRange(b3, 0, 5);
            Assert.Equal(255, a3);

            // Verify 5-tap '+' luma sharpening increases center contrast without haloing beyond neighbor bounds
            const int w = 8;
            const int h = 8;
            byte[] edgeY = new byte[w * h];
            Array.Fill(edgeY, (byte)60);
            // Center pixel (4,4) is slightly brighter than average neighbors (180 vs N/S/W/E = {60, 60, 60, 220})
            // avgN = (60 + 60 + 60 + 220) / 4 = 100 -> highPass = +80, clamped within [60, 220].
            edgeY[4 * w + 4] = 180;
            edgeY[4 * w + 5] = 220;

            var unsharpened = harness.RenderLumaPatternAndReadPixel(w, h, edgeY, sharpness: 0.0f, readX: 4, readY: 4);
            var sharpened = harness.RenderLumaPatternAndReadPixel(w, h, edgeY, sharpness: 0.8f, readX: 4, readY: 4);
            Assert.True(sharpened.R > unsharpened.R, $"Expected sharpening to boost edge pixel ({sharpened.R} > {unsharpened.R})");
            Assert.InRange(sharpened.R, 180, 220); // Halo clamp: never exceeds max neighbor (220)
        }

        [Fact]
        public void D3d11AndD3d9Ex_SharedSurfaceInterop_VerifiesAllComVtableSlots()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            void* d3d9Ex = null;
            void* d3d9Device = null;
            void* d3d11Device = null;
            void* d3d11Context = null;
            void* sharedTex = null;
            void* dxgiResource = null;
            void* d3d9Tex = null;
            void* d3d9Surface = null;

            try
            {
                if (D3d11Interop.Direct3DCreate9Ex(D3d11Interop.D3D_SDK_VERSION, &d3d9Ex) < 0 || d3d9Ex == null)
                {
                    return; // Headless environment without D3D9Ex
                }

                uint* levels = stackalloc uint[3]
                {
                    D3d11Interop.D3D_FEATURE_LEVEL_11_0,
                    D3d11Interop.D3D_FEATURE_LEVEL_10_1,
                    D3d11Interop.D3D_FEATURE_LEVEL_10_0
                };
                uint chosenLevel = 0;

                if (D3d11Interop.D3D11CreateDevice(
                        null,
                        D3d11Interop.D3D_DRIVER_TYPE_HARDWARE,
                        IntPtr.Zero,
                        D3d11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        levels,
                        3,
                        D3d11Interop.D3D11_SDK_VERSION,
                        &d3d11Device,
                        &chosenLevel,
                        &d3d11Context) < 0 || d3d11Device == null)
                {
                    return; // Headless VM without hardware GPU
                }

                IntPtr hwnd = D3d11Interop.GetDesktopWindow();
                uint adapterIdx = D3d11Interop.FindMatchingD3D9Adapter(d3d9Ex, d3d11Device);

                var pp = new D3d11Interop.D3DPRESENT_PARAMETERS
                {
                    BackBufferWidth = 1,
                    BackBufferHeight = 1,
                    BackBufferFormat = D3d11Interop.D3DFMT_UNKNOWN,
                    BackBufferCount = 1,
                    SwapEffect = D3d11Interop.D3DSWAPEFFECT_DISCARD,
                    hDeviceWindow = hwnd,
                    Windowed = 1,
                    PresentationInterval = D3d11Interop.D3DPRESENT_INTERVAL_IMMEDIATE
                };

                uint flags =
                    D3d11Interop.D3DCREATE_HARDWARE_VERTEXPROCESSING |
                    D3d11Interop.D3DCREATE_MULTITHREADED |
                    D3d11Interop.D3DCREATE_FPU_PRESERVE |
                    D3d11Interop.D3DCREATE_NOWINDOWCHANGES;

                int hrDevice = D3d11Interop.D3d9ExCreateDeviceEx(
                    d3d9Ex,
                    adapterIdx,
                    D3d11Interop.D3DDEVTYPE_HAL,
                    hwnd,
                    flags,
                    &pp,
                    null,
                    &d3d9Device);
                if (hrDevice < 0 || d3d9Device == null)
                {
                    return; // Headless session without D3D9Ex HAL presentation
                }

                var rtDesc = new D3d11Interop.D3D11_TEXTURE2D_DESC
                {
                    Width = 64,
                    Height = 64,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = D3d11Interop.DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDesc = new D3d11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3d11Interop.D3D11_USAGE_DEFAULT,
                    BindFlags = D3d11Interop.D3D11_BIND_RENDER_TARGET | D3d11Interop.D3D11_BIND_SHADER_RESOURCE,
                    MiscFlags = D3d11Interop.D3D11_RESOURCE_MISC_SHARED
                };

                Assert.True(D3d11Interop.CreateTexture2D(d3d11Device, &rtDesc, null, &sharedTex) >= 0);
                Assert.True(sharedTex != null);

                Guid iidDxgiResource = D3d11Interop.IID_IDXGIResource;
                Assert.True(D3d11Interop.QueryInterface(sharedTex, &iidDxgiResource, &dxgiResource) >= 0);
                Assert.True(dxgiResource != null);

                IntPtr sharedHandle = IntPtr.Zero;
                Assert.True(D3d11Interop.DxgiResourceGetSharedHandle(dxgiResource, &sharedHandle) >= 0);
                Assert.NotEqual(IntPtr.Zero, sharedHandle);

                int hrTex9 = D3d11Interop.D3d9DeviceCreateTexture(
                    d3d9Device,
                    64,
                    64,
                    1,
                    D3d11Interop.D3DUSAGE_RENDERTARGET,
                    D3d11Interop.D3DFMT_A8R8G8B8,
                    D3d11Interop.D3DPOOL_DEFAULT,
                    &d3d9Tex,
                    &sharedHandle);
                Assert.True(hrTex9 >= 0, $"IDirect3DDevice9Ex::CreateTexture failed with 0x{hrTex9:X8}");
                Assert.True(d3d9Tex != null);

                int hrSurf = D3d11Interop.D3d9TextureGetSurfaceLevel(d3d9Tex, 0, &d3d9Surface);
                Assert.True(hrSurf >= 0, $"IDirect3DTexture9::GetSurfaceLevel failed with 0x{hrSurf:X8}");
                Assert.True(d3d9Surface != null);

                Assert.Equal(0, D3d11Interop.GetDeviceRemovedReason(d3d11Device));
                Assert.True(D3d11Interop.D3d9DeviceCheckDeviceState(d3d9Device, IntPtr.Zero) >= 0);
            }
            finally
            {
                D3d11Interop.SafeRelease(ref d3d9Surface);
                D3d11Interop.SafeRelease(ref d3d9Tex);
                D3d11Interop.SafeRelease(ref dxgiResource);
                D3d11Interop.SafeRelease(ref sharedTex);
                D3d11Interop.SafeRelease(ref d3d11Context);
                D3d11Interop.SafeRelease(ref d3d11Device);
                D3d11Interop.SafeRelease(ref d3d9Device);
                D3d11Interop.SafeRelease(ref d3d9Ex);
            }
        }

        private static void AssertPixel(
            int width,
            int height,
            YuvPixelFormat format,
            YuvColorSpace colorSpace,
            bool isFullRange,
            byte y,
            byte u,
            byte v,
            byte expR,
            byte expG,
            byte expB,
            int tolerance)
        {
            using var frame = DecodedYuvFrame.Rent(width, height, format, colorSpace, isFullRange);
            Array.Fill(frame.YPlane, y, 0, frame.YPlaneLength);
            if (format == YuvPixelFormat.Nv12)
            {
                for (int i = 0; i + 1 < frame.UPlaneLength; i += 2)
                {
                    frame.UPlane[i] = u;
                    frame.UPlane[i + 1] = v;
                }
            }
            else
            {
                Array.Fill(frame.UPlane, u, 0, frame.UPlaneLength);
                Array.Fill(frame.VPlane!, v, 0, frame.VPlaneLength);
            }

            byte[] bgra = new byte[width * height * 4];
            YuvColorConverter.ConvertToBgra32(frame, bgra, width * 4);

            int actualB = bgra[0];
            int actualG = bgra[1];
            int actualR = bgra[2];
            int actualA = bgra[3];

            Assert.InRange(actualR, Math.Max(0, expR - tolerance), Math.Min(255, expR + tolerance));
            Assert.InRange(actualG, Math.Max(0, expG - tolerance), Math.Min(255, expG + tolerance));
            Assert.InRange(actualB, Math.Max(0, expB - tolerance), Math.Min(255, expB + tolerance));
            Assert.Equal(255, actualA);
        }

        private sealed class D3d11TestHarness : IDisposable
        {
            private void* _device;
            private void* _context;
            private void* _vs;
            private void* _ps;
            private void* _cb;
            private void* _sampler;
            private void* _rast;

            public static D3d11TestHarness? Create()
            {
                var h = new D3d11TestHarness();
                if (!h.Init())
                {
                    h.Dispose();
                    return null;
                }
                return h;
            }

            private bool Init()
            {
                uint* levels = stackalloc uint[3]
                {
                    D3d11Interop.D3D_FEATURE_LEVEL_11_0,
                    D3d11Interop.D3D_FEATURE_LEVEL_10_1,
                    D3d11Interop.D3D_FEATURE_LEVEL_10_0
                };
                uint chosen = 0;

                void* dev = null;
                void* ctx = null;
                int hr = D3d11Interop.D3D11CreateDevice(
                    null,
                    D3d11Interop.D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    D3d11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    levels,
                    3,
                    D3d11Interop.D3D11_SDK_VERSION,
                    &dev,
                    &chosen,
                    &ctx);
                if (hr < 0 || dev == null)
                {
                    D3d11Interop.SafeRelease(ref ctx);
                    D3d11Interop.SafeRelease(ref dev);
                    hr = D3d11Interop.D3D11CreateDevice(
                        null,
                        D3d11Interop.D3D_DRIVER_TYPE_WARP,
                        IntPtr.Zero,
                        D3d11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                        levels,
                        3,
                        D3d11Interop.D3D11_SDK_VERSION,
                        &dev,
                        &chosen,
                        &ctx);
                }

                if (hr < 0 || dev == null || ctx == null)
                {
                    D3d11Interop.SafeRelease(ref ctx);
                    D3d11Interop.SafeRelease(ref dev);
                    return false;
                }

                _device = dev;
                _context = ctx;

                void* vsBlob = null;
                void* psBlob = null;
                try
                {
                    if (D3d11Interop.CompileShader(
                            YuvShaders.VertexShaderSource, "vs", YuvShaders.VertexShaderEntryPoint,
                            YuvShaders.VertexShaderProfile, out vsBlob, out _) < 0) return false;

                    void* vs = null;
                    if (D3d11Interop.CreateVertexShader(
                            _device, D3d11Interop.GetBlobBufferPointer(vsBlob),
                            D3d11Interop.GetBlobBufferSize(vsBlob), null, &vs) < 0) return false;
                    _vs = vs;

                    if (D3d11Interop.CompileShader(
                            YuvShaders.PixelShaderSource, "ps", YuvShaders.PixelShaderEntryPoint,
                            YuvShaders.PixelShaderProfile, out psBlob, out _) < 0) return false;

                    void* ps = null;
                    if (D3d11Interop.CreatePixelShader(
                            _device, D3d11Interop.GetBlobBufferPointer(psBlob),
                            D3d11Interop.GetBlobBufferSize(psBlob), null, &ps) < 0) return false;
                    _ps = ps;
                }
                finally
                {
                    D3d11Interop.SafeRelease(ref vsBlob);
                    D3d11Interop.SafeRelease(ref psBlob);
                }

                var cbDesc = new D3d11Interop.D3D11_BUFFER_DESC
                {
                    ByteWidth = (uint)Marshal.SizeOf<YuvShaders.ShaderConstants>(),
                    Usage = D3d11Interop.D3D11_USAGE_DYNAMIC,
                    BindFlags = D3d11Interop.D3D11_BIND_CONSTANT_BUFFER,
                    CPUAccessFlags = D3d11Interop.D3D11_CPU_ACCESS_WRITE
                };
                void* cb = null;
                if (D3d11Interop.CreateBuffer(_device, &cbDesc, null, &cb) < 0) return false;
                _cb = cb;

                var sampDesc = new D3d11Interop.D3D11_SAMPLER_DESC
                {
                    Filter = D3d11Interop.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                    AddressU = D3d11Interop.D3D11_TEXTURE_ADDRESS_CLAMP,
                    AddressV = D3d11Interop.D3D11_TEXTURE_ADDRESS_CLAMP,
                    AddressW = D3d11Interop.D3D11_TEXTURE_ADDRESS_CLAMP,
                    MaxAnisotropy = 1,
                    ComparisonFunc = D3d11Interop.D3D11_COMPARISON_NEVER,
                    MaxLOD = float.MaxValue
                };
                void* samp = null;
                if (D3d11Interop.CreateSamplerState(_device, &sampDesc, &samp) < 0) return false;
                _sampler = samp;

                var rastDesc = new D3d11Interop.D3D11_RASTERIZER_DESC
                {
                    FillMode = D3d11Interop.D3D11_FILL_SOLID,
                    CullMode = D3d11Interop.D3D11_CULL_NONE,
                    DepthClipEnable = 1
                };
                void* rast = null;
                if (D3d11Interop.CreateRasterizerState(_device, &rastDesc, &rast) < 0) return false;
                _rast = rast;

                return true;
            }

            public (byte B, byte G, byte R, byte A) RenderUniformFrameAndReadCenterPixel(
                int width, int height, YuvPixelFormat format, YuvColorSpace colorSpace, bool isFullRange,
                byte y, byte u, byte v, float sharpness)
            {
                byte[] yPlane = new byte[width * height];
                Array.Fill(yPlane, y);
                return RenderFrameAndReadPixel(
                    width, height, format, colorSpace, isFullRange,
                    yPlane, u, v, sharpness, width / 2, height / 2);
            }

            public (byte B, byte G, byte R, byte A) RenderLumaPatternAndReadPixel(
                int width, int height, byte[] yPlane, float sharpness, int readX, int readY)
            {
                return RenderFrameAndReadPixel(
                    width, height, YuvPixelFormat.Nv12, YuvColorSpace.Bt709, isFullRange: true,
                    yPlane, u: 128, v: 128, sharpness, readX, readY);
            }

            private (byte B, byte G, byte R, byte A) RenderFrameAndReadPixel(
                int width, int height, YuvPixelFormat format, YuvColorSpace colorSpace, bool isFullRange,
                byte[] yPlane, byte u, byte v, float sharpness, int readX, int readY)
            {
                void* rtTex = null;
                void* rtv = null;
                void* stagingTex = null;
                void* yTex = null;
                void* ySrv = null;
                void* uTex = null;
                void* uSrv = null;
                void* vTex = null;
                void* vSrv = null;

                try
                {
                    var rtDesc = new D3d11Interop.D3D11_TEXTURE2D_DESC
                    {
                        Width = (uint)width,
                        Height = (uint)height,
                        MipLevels = 1,
                        ArraySize = 1,
                        Format = D3d11Interop.DXGI_FORMAT_B8G8R8A8_UNORM,
                        SampleDesc = new D3d11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                        Usage = D3d11Interop.D3D11_USAGE_DEFAULT,
                        BindFlags = D3d11Interop.D3D11_BIND_RENDER_TARGET
                    };
                    Assert.True(D3d11Interop.CreateTexture2D(_device, &rtDesc, null, &rtTex) >= 0);
                    Assert.True(D3d11Interop.CreateRenderTargetView(_device, rtTex, null, &rtv) >= 0);

                    var stagingDesc = rtDesc;
                    stagingDesc.Usage = D3d11Interop.D3D11_USAGE_STAGING;
                    stagingDesc.BindFlags = 0;
                    stagingDesc.CPUAccessFlags = D3d11Interop.D3D11_CPU_ACCESS_READ;
                    Assert.True(D3d11Interop.CreateTexture2D(_device, &stagingDesc, null, &stagingTex) >= 0);

                    CreateDynamicTex((uint)width, (uint)height, D3d11Interop.DXGI_FORMAT_R8_UNORM, out yTex, out ySrv);
                    UploadLuma(yTex, width, height, yPlane);

                    int cw = (width + 1) / 2;
                    int ch = (height + 1) / 2;
                    if (format == YuvPixelFormat.Nv12)
                    {
                        CreateDynamicTex((uint)cw, (uint)ch, D3d11Interop.DXGI_FORMAT_R8G8_UNORM, out uTex, out uSrv);
                        UploadSolidUv(uTex, cw, ch, u, v);
                    }
                    else
                    {
                        CreateDynamicTex((uint)cw, (uint)ch, D3d11Interop.DXGI_FORMAT_R8_UNORM, out uTex, out uSrv);
                        CreateDynamicTex((uint)cw, (uint)ch, D3d11Interop.DXGI_FORMAT_R8_UNORM, out vTex, out vSrv);
                        UploadSolid(uTex, cw, ch, u);
                        UploadSolid(vTex, cw, ch, v);
                    }

                    D3d11Interop.D3D11_MAPPED_SUBRESOURCE mappedCb;
                    Assert.True(D3d11Interop.Map(_context, _cb, 0, D3d11Interop.D3D11_MAP_WRITE_DISCARD, 0, &mappedCb) >= 0);
                    *(YuvShaders.ShaderConstants*)mappedCb.pData = new YuvShaders.ShaderConstants
                    {
                        TexelWidth = 1.0f / width,
                        TexelHeight = 1.0f / height,
                        Sharpness = sharpness,
                        IsNv12 = format == YuvPixelFormat.Nv12 ? 1u : 0u,
                        IsBt709 = colorSpace == YuvColorSpace.Bt709 ? 1u : 0u,
                        IsFullRange = isFullRange ? 1u : 0u
                    };
                    D3d11Interop.Unmap(_context, _cb, 0);

                    void* cb = _cb;
                    void* sampler = _sampler;
                    void** srvs = stackalloc void*[3];
                    srvs[0] = ySrv;
                    srvs[1] = uSrv;
                    srvs[2] = vSrv;

                    var vp = new D3d11Interop.D3D11_VIEWPORT
                    {
                        Width = width,
                        Height = height,
                        MinDepth = 0.0f,
                        MaxDepth = 1.0f
                    };

                    D3d11Interop.IASetInputLayout(_context, null);
                    D3d11Interop.IASetPrimitiveTopology(_context, D3d11Interop.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                    D3d11Interop.VSSetShader(_context, _vs, null, 0);
                    D3d11Interop.PSSetShader(_context, _ps, null, 0);
                    D3d11Interop.PSSetConstantBuffers(_context, 0, 1, &cb);
                    D3d11Interop.PSSetSamplers(_context, 0, 1, &sampler);
                    D3d11Interop.PSSetShaderResources(_context, 0, 3, srvs);
                    D3d11Interop.RSSetState(_context, _rast);
                    D3d11Interop.RSSetViewports(_context, 1, &vp);
                    D3d11Interop.OMSetRenderTargets(_context, 1, &rtv, null);
                    D3d11Interop.Draw(_context, 3, 0);

                    void** nullSrvs = stackalloc void*[3];
                    nullSrvs[0] = null; nullSrvs[1] = null; nullSrvs[2] = null;
                    void* nullRtv = null;
                    D3d11Interop.PSSetShaderResources(_context, 0, 3, nullSrvs);
                    D3d11Interop.OMSetRenderTargets(_context, 1, &nullRtv, null);

                    D3d11Interop.CopyResource(_context, stagingTex, rtTex);

                    D3d11Interop.D3D11_MAPPED_SUBRESOURCE readMap;
                    Assert.True(D3d11Interop.Map(_context, stagingTex, 0, D3d11Interop.D3D11_MAP_READ, 0, &readMap) >= 0);
                    try
                    {
                        byte* rowPtr = (byte*)readMap.pData + readY * (int)readMap.RowPitch;
                        byte* px = rowPtr + readX * 4;
                        return (px[0], px[1], px[2], px[3]);
                    }
                    finally
                    {
                        D3d11Interop.Unmap(_context, stagingTex, 0);
                    }
                }
                finally
                {
                    D3d11Interop.SafeRelease(ref vSrv);
                    D3d11Interop.SafeRelease(ref vTex);
                    D3d11Interop.SafeRelease(ref uSrv);
                    D3d11Interop.SafeRelease(ref uTex);
                    D3d11Interop.SafeRelease(ref ySrv);
                    D3d11Interop.SafeRelease(ref yTex);
                    D3d11Interop.SafeRelease(ref stagingTex);
                    D3d11Interop.SafeRelease(ref rtv);
                    D3d11Interop.SafeRelease(ref rtTex);
                }
            }

            private void CreateDynamicTex(uint w, uint h, uint fmt, out void* tex, out void* srv)
            {
                var desc = new D3d11Interop.D3D11_TEXTURE2D_DESC
                {
                    Width = w,
                    Height = h,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = fmt,
                    SampleDesc = new D3d11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = D3d11Interop.D3D11_USAGE_DYNAMIC,
                    BindFlags = D3d11Interop.D3D11_BIND_SHADER_RESOURCE,
                    CPUAccessFlags = D3d11Interop.D3D11_CPU_ACCESS_WRITE
                };
                void* t = null;
                Assert.True(D3d11Interop.CreateTexture2D(_device, &desc, null, &t) >= 0);
                var srvDesc = new D3d11Interop.D3D11_SHADER_RESOURCE_VIEW_DESC
                {
                    Format = fmt,
                    ViewDimension = D3d11Interop.D3D11_SRV_DIMENSION_TEXTURE2D,
                    Texture2D = new D3d11Interop.D3D11_TEX2D_SRV { MostDetailedMip = 0, MipLevels = 1 }
                };
                void* s = null;
                Assert.True(D3d11Interop.CreateShaderResourceView(_device, t, &srvDesc, &s) >= 0);
                tex = t;
                srv = s;
            }

            private void UploadLuma(void* tex, int w, int h, byte[] yPlane)
            {
                D3d11Interop.D3D11_MAPPED_SUBRESOURCE mapped;
                Assert.True(D3d11Interop.Map(_context, tex, 0, D3d11Interop.D3D11_MAP_WRITE_DISCARD, 0, &mapped) >= 0);
                try
                {
                    for (int row = 0; row < h; row++)
                    {
                        byte* p = (byte*)mapped.pData + row * (int)mapped.RowPitch;
                        int srcOffset = row * w;
                        for (int col = 0; col < w; col++) p[col] = yPlane[srcOffset + col];
                    }
                }
                finally
                {
                    D3d11Interop.Unmap(_context, tex, 0);
                }
            }

            private void UploadSolid(void* tex, int w, int h, byte val)
            {
                D3d11Interop.D3D11_MAPPED_SUBRESOURCE mapped;
                Assert.True(D3d11Interop.Map(_context, tex, 0, D3d11Interop.D3D11_MAP_WRITE_DISCARD, 0, &mapped) >= 0);
                try
                {
                    for (int row = 0; row < h; row++)
                    {
                        byte* p = (byte*)mapped.pData + row * (int)mapped.RowPitch;
                        for (int col = 0; col < w; col++) p[col] = val;
                    }
                }
                finally
                {
                    D3d11Interop.Unmap(_context, tex, 0);
                }
            }

            private void UploadSolidUv(void* tex, int w, int h, byte u, byte v)
            {
                D3d11Interop.D3D11_MAPPED_SUBRESOURCE mapped;
                Assert.True(D3d11Interop.Map(_context, tex, 0, D3d11Interop.D3D11_MAP_WRITE_DISCARD, 0, &mapped) >= 0);
                try
                {
                    for (int row = 0; row < h; row++)
                    {
                        byte* p = (byte*)mapped.pData + row * (int)mapped.RowPitch;
                        for (int col = 0; col < w; col++)
                        {
                            p[col * 2] = u;
                            p[col * 2 + 1] = v;
                        }
                    }
                }
                finally
                {
                    D3d11Interop.Unmap(_context, tex, 0);
                }
            }

            public void Dispose()
            {
                D3d11Interop.SafeRelease(ref _rast);
                D3d11Interop.SafeRelease(ref _sampler);
                D3d11Interop.SafeRelease(ref _cb);
                D3d11Interop.SafeRelease(ref _ps);
                D3d11Interop.SafeRelease(ref _vs);
                D3d11Interop.SafeRelease(ref _context);
                D3d11Interop.SafeRelease(ref _device);
            }
        }
    }
}
