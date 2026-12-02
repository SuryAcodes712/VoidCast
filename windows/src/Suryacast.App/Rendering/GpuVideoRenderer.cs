using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Suryacast.Core.Rendering;

namespace Suryacast.App.Rendering
{
    /// <summary>
    /// Hardware-accelerated Direct3D11 YUV420P/NV12 renderer that outputs into a shared
    /// D3D9Ex surface presented via WPF <see cref="D3DImage"/>, with automatic
    /// <see cref="WriteableBitmap"/> CPU fallback on unsupported VMs or headless environments.
    /// </summary>
    public sealed unsafe class GpuVideoRenderer : IDisposable
    {
        private readonly Image _targetImage;
        private readonly LatestFrameSlot<DecodedYuvFrame> _frameSlot;
        private readonly Action _renderCallback;
        private readonly object _gpuLock = new object();

        private int _disposed;

        // WPF presentation surfaces (UI thread affine)
        private D3DImage? _d3dImage;
        private WriteableBitmap? _fallbackBitmap;

        // D3D11 / D3D9Ex COM objects
        private void* _d3d9Ex;
        private void* _d3d9Device;
        private void* _d3d11Device;
        private void* _d3d11Context;
        private void* _vertexShader;
        private void* _pixelShader;
        private void* _constantBuffer;
        private void* _samplerState;
        private void* _rasterizerState;

        // Size-dependent shared render target & input YUV textures
        private void* _sharedRtTex;
        private void* _sharedRtv;
        private void* _d3d9Texture;
        private void* _d3d9Surface;

        private void* _yTex;
        private void* _ySrv;
        private void* _uTex;
        private void* _uSrv;
        private void* _vTex;
        private void* _vSrv;

        private int _texWidth;
        private int _texHeight;
        private YuvPixelFormat _texPixelFormat = (YuvPixelFormat)(-1);

        public bool IsGpuActive { get; private set; }
        public bool QualityEnhanceEnabled { get; set; } = true;
        public float SharpnessAmount { get; set; } = 0.35f;

        public GpuVideoRenderer(Image targetImage)
        {
            _targetImage = targetImage ?? throw new ArgumentNullException(nameof(targetImage));
            _frameSlot = new LatestFrameSlot<DecodedYuvFrame>(frame => frame.Dispose());
            _renderCallback = RenderLatestFrameOnUiThread;

            InitializeOnUiThread();
        }

        public void PresentFrame(DecodedYuvFrame frame)
        {
            if (frame == null) return;

            if (Volatile.Read(ref _disposed) != 0)
            {
                frame.Dispose();
                return;
            }

            if (_frameSlot.Feed(frame))
            {
                ScheduleUiRender();
            }
        }

        private void ScheduleUiRender()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _frameSlot.Clear();
                return;
            }

            Dispatcher dispatcher = _targetImage.Dispatcher;
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                _frameSlot.Clear();
                return;
            }

            try
            {
                dispatcher.BeginInvoke(DispatcherPriority.Render, _renderCallback);
            }
            catch
            {
                _frameSlot.Clear();
            }
        }

        private void InitializeOnUiThread()
        {
            Dispatcher dispatcher = _targetImage.Dispatcher;
            if (dispatcher.CheckAccess())
            {
                lock (_gpuLock)
                {
                    IsGpuActive = TryInitializeGpuPipeline();
                }
                return;
            }

            if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
            {
                try
                {
                    dispatcher.Invoke(() =>
                    {
                        lock (_gpuLock)
                        {
                            IsGpuActive = TryInitializeGpuPipeline();
                        }
                    });
                }
                catch
                {
                    IsGpuActive = false;
                }
            }
        }

        private bool TryInitializeGpuPipeline()
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            void* vsBlob = null;
            void* psBlob = null;

            try
            {
                void* d3d9Ex = null;
                if (D3d11Interop.Direct3DCreate9Ex(D3d11Interop.D3D_SDK_VERSION, &d3d9Ex) < 0 || d3d9Ex == null)
                {
                    return false;
                }
                _d3d9Ex = d3d9Ex;

                uint* featureLevels = stackalloc uint[3]
                {
                    D3d11Interop.D3D_FEATURE_LEVEL_11_0,
                    D3d11Interop.D3D_FEATURE_LEVEL_10_1,
                    D3d11Interop.D3D_FEATURE_LEVEL_10_0
                };

                void* d3d11Device = null;
                void* d3d11Context = null;
                uint chosenLevel = 0;

                int hr = D3d11Interop.D3D11CreateDevice(
                    null,
                    D3d11Interop.D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    D3d11Interop.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    featureLevels,
                    3,
                    D3d11Interop.D3D11_SDK_VERSION,
                    &d3d11Device,
                    &chosenLevel,
                    &d3d11Context);

                if (hr < 0 || d3d11Device == null || d3d11Context == null)
                {
                    D3d11Interop.SafeRelease(ref d3d11Context);
                    D3d11Interop.SafeRelease(ref d3d11Device);
                    ReleaseGpuPipeline();
                    return false;
                }

                _d3d11Device = d3d11Device;
                _d3d11Context = d3d11Context;

                IntPtr hwnd = ResolveWindowHandle();
                uint adapterIndex = D3d11Interop.FindMatchingD3D9Adapter(_d3d9Ex, _d3d11Device);

                var presentParams = new D3d11Interop.D3DPRESENT_PARAMETERS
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

                void* d3d9Device = null;
                uint behaviorFlags =
                    D3d11Interop.D3DCREATE_HARDWARE_VERTEXPROCESSING |
                    D3d11Interop.D3DCREATE_MULTITHREADED |
                    D3d11Interop.D3DCREATE_FPU_PRESERVE |
                    D3d11Interop.D3DCREATE_NOWINDOWCHANGES;

                hr = D3d11Interop.D3d9ExCreateDeviceEx(
                    _d3d9Ex,
                    adapterIndex,
                    D3d11Interop.D3DDEVTYPE_HAL,
                    hwnd,
                    behaviorFlags,
                    &presentParams,
                    null,
                    &d3d9Device);

                if (hr < 0 || d3d9Device == null)
                {
                    D3d11Interop.SafeRelease(ref d3d9Device);
                    ReleaseGpuPipeline();
                    return false;
                }
                _d3d9Device = d3d9Device;

                if (D3d11Interop.CompileShader(
                        YuvShaders.VertexShaderSource,
                        "YuvShaders.vs",
                        YuvShaders.VertexShaderEntryPoint,
                        YuvShaders.VertexShaderProfile,
                        out vsBlob,
                        out _) < 0 || vsBlob == null)
                {
                    ReleaseGpuPipeline();
                    return false;
                }

                void* vs = null;
                if (D3d11Interop.CreateVertexShader(
                        _d3d11Device,
                        D3d11Interop.GetBlobBufferPointer(vsBlob),
                        D3d11Interop.GetBlobBufferSize(vsBlob),
                        null,
                        &vs) < 0 || vs == null)
                {
                    D3d11Interop.SafeRelease(ref vs);
                    ReleaseGpuPipeline();
                    return false;
                }
                _vertexShader = vs;

                if (D3d11Interop.CompileShader(
                        YuvShaders.PixelShaderSource,
                        "YuvShaders.ps",
                        YuvShaders.PixelShaderEntryPoint,
                        YuvShaders.PixelShaderProfile,
                        out psBlob,
                        out _) < 0 || psBlob == null)
                {
                    ReleaseGpuPipeline();
                    return false;
                }

                void* ps = null;
                if (D3d11Interop.CreatePixelShader(
                        _d3d11Device,
                        D3d11Interop.GetBlobBufferPointer(psBlob),
                        D3d11Interop.GetBlobBufferSize(psBlob),
                        null,
                        &ps) < 0 || ps == null)
                {
                    D3d11Interop.SafeRelease(ref ps);
                    ReleaseGpuPipeline();
                    return false;
                }
                _pixelShader = ps;

                var cbDesc = new D3d11Interop.D3D11_BUFFER_DESC
                {
                    ByteWidth = (uint)Marshal.SizeOf<YuvShaders.ShaderConstants>(),
                    Usage = D3d11Interop.D3D11_USAGE_DYNAMIC,
                    BindFlags = D3d11Interop.D3D11_BIND_CONSTANT_BUFFER,
                    CPUAccessFlags = D3d11Interop.D3D11_CPU_ACCESS_WRITE
                };

                void* cb = null;
                if (D3d11Interop.CreateBuffer(_d3d11Device, &cbDesc, null, &cb) < 0 || cb == null)
                {
                    D3d11Interop.SafeRelease(ref cb);
                    ReleaseGpuPipeline();
                    return false;
                }
                _constantBuffer = cb;

                var samplerDesc = new D3d11Interop.D3D11_SAMPLER_DESC
                {
                    Filter = D3d11Interop.D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                    AddressU = D3d11Interop.D3D11_TEXTURE_ADDRESS_CLAMP,
                    AddressV = D3d11Interop.D3D11_TEXTURE_ADDRESS_CLAMP,
                    AddressW = D3d11Interop.D3D11_TEXTURE_ADDRESS_CLAMP,
                    MipLODBias = 0.0f,
                    MaxAnisotropy = 1,
                    ComparisonFunc = D3d11Interop.D3D11_COMPARISON_NEVER,
                    MinLOD = 0.0f,
                    MaxLOD = float.MaxValue
                };

                void* sampler = null;
                if (D3d11Interop.CreateSamplerState(_d3d11Device, &samplerDesc, &sampler) < 0 || sampler == null)
                {
                    D3d11Interop.SafeRelease(ref sampler);
                    ReleaseGpuPipeline();
                    return false;
                }
                _samplerState = sampler;

                var rastDesc = new D3d11Interop.D3D11_RASTERIZER_DESC
                {
                    FillMode = D3d11Interop.D3D11_FILL_SOLID,
                    CullMode = D3d11Interop.D3D11_CULL_NONE,
                    FrontCounterClockwise = 0,
                    DepthClipEnable = 1
                };

                void* rast = null;
                if (D3d11Interop.CreateRasterizerState(_d3d11Device, &rastDesc, &rast) < 0 || rast == null)
                {
                    D3d11Interop.SafeRelease(ref rast);
                    ReleaseGpuPipeline();
                    return false;
                }
                _rasterizerState = rast;

                _d3dImage = new D3DImage();
                _d3dImage.IsFrontBufferAvailableChanged += OnFrontBufferAvailableChanged;

                return true;
            }
            catch
            {
                ReleaseGpuPipeline();
                return false;
            }
            finally
            {
                D3d11Interop.SafeRelease(ref vsBlob);
                D3d11Interop.SafeRelease(ref psBlob);
            }
        }

        private IntPtr ResolveWindowHandle()
        {
            if (PresentationSource.FromVisual(_targetImage) is HwndSource hwndSource && hwndSource.Handle != IntPtr.Zero)
            {
                return hwndSource.Handle;
            }
            return D3d11Interop.GetDesktopWindow();
        }

        private void RenderLatestFrameOnUiThread()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _frameSlot.Clear();
                return;
            }

            if (!_frameSlot.TryTakeLatest(out var frame) || frame == null)
            {
                return;
            }

            try
            {
                lock (_gpuLock)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }

                    if (IsGpuActive)
                    {
                        if (TryRenderFrameGpu(frame, out bool frontBufferUnavailableOnly))
                        {
                            return;
                        }

                        if (!frontBufferUnavailableOnly)
                        {
                            // Device lost or D3D9 shared surface failed -> attempt one clean reinit before fallback
                            ReleaseGpuPipeline();
                            IsGpuActive = TryInitializeGpuPipeline();
                            if (IsGpuActive && TryRenderFrameGpu(frame, out _))
                            {
                                return;
                            }

                            ReleaseGpuPipeline();
                            IsGpuActive = false;
                        }
                    }

                    RenderFrameSoftware(frame);
                }
            }
            catch
            {
                // Swallow unexpected presentation errors cleanly so video never crashes the UI loop
            }
            finally
            {
                frame.Dispose();
            }
        }

        private bool TryRenderFrameGpu(DecodedYuvFrame frame, out bool frontBufferUnavailableOnly)
        {
            frontBufferUnavailableOnly = false;

            if (_d3d11Device == null || _d3d11Context == null || _d3d9Device == null || _d3dImage == null)
            {
                return false;
            }

            try
            {
                if (D3d11Interop.GetDeviceRemovedReason(_d3d11Device) < 0)
                {
                    return false;
                }

                if (D3d11Interop.D3d9DeviceCheckDeviceState(_d3d9Device, IntPtr.Zero) < 0)
                {
                    return false;
                }

                if (!EnsureRenderResources(frame.Width, frame.Height, frame.PixelFormat))
                {
                    return false;
                }

                if (!UploadYuvPlanes(frame))
                {
                    return false;
                }

                if (!UpdateConstants(frame))
                {
                    return false;
                }

                DrawFullscreenYuvPass(frame.Width, frame.Height, frame.PixelFormat);

                if (!PresentD3DImage(frame.Width, frame.Height, out frontBufferUnavailableOnly))
                {
                    return false;
                }

                return true;
            }
            catch
            {
                frontBufferUnavailableOnly = false;
                return false;
            }
        }

        private bool EnsureRenderResources(int width, int height, YuvPixelFormat pixelFormat)
        {
            bool sizeChanged = _texWidth != width || _texHeight != height;
            bool formatChanged = _texPixelFormat != pixelFormat;

            if (!sizeChanged && !formatChanged)
            {
                return _sharedRtv != null && _ySrv != null && _uSrv != null &&
                       (pixelFormat == YuvPixelFormat.Nv12 || _vSrv != null);
            }

            if (sizeChanged)
            {
                _texWidth = 0;
                _texHeight = 0;
                _texPixelFormat = (YuvPixelFormat)(-1);

                DetachD3DImageBackBuffer();
                ReleaseSharedRenderTargetResources();
                ReleaseLumaResources();

                if (!CreateSharedRenderTarget((uint)width, (uint)height))
                {
                    ReleaseSharedRenderTargetResources();
                    return false;
                }

                if (!CreateDynamicTextureWithSrv(
                        (uint)width,
                        (uint)height,
                        D3d11Interop.DXGI_FORMAT_R8_UNORM,
                        out _yTex,
                        out _ySrv))
                {
                    ReleaseLumaResources();
                    return false;
                }
            }

            if (sizeChanged || formatChanged)
            {
                _texPixelFormat = (YuvPixelFormat)(-1);
                ReleaseChromaResources();

                uint chromaW = (uint)((width + 1) / 2);
                uint chromaH = (uint)((height + 1) / 2);

                if (pixelFormat == YuvPixelFormat.Nv12)
                {
                    if (!CreateDynamicTextureWithSrv(
                            chromaW,
                            chromaH,
                            D3d11Interop.DXGI_FORMAT_R8G8_UNORM,
                            out _uTex,
                            out _uSrv))
                    {
                        ReleaseChromaResources();
                        return false;
                    }
                }
                else
                {
                    if (!CreateDynamicTextureWithSrv(
                            chromaW,
                            chromaH,
                            D3d11Interop.DXGI_FORMAT_R8_UNORM,
                            out _uTex,
                            out _uSrv) ||
                        !CreateDynamicTextureWithSrv(
                            chromaW,
                            chromaH,
                            D3d11Interop.DXGI_FORMAT_R8_UNORM,
                            out _vTex,
                            out _vSrv))
                    {
                        ReleaseChromaResources();
                        return false;
                    }
                }
            }

            _texWidth = width;
            _texHeight = height;
            _texPixelFormat = pixelFormat;
            return true;
        }

        private bool CreateSharedRenderTarget(uint width, uint height)
        {
            var rtDesc = new D3d11Interop.D3D11_TEXTURE2D_DESC
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = D3d11Interop.DXGI_FORMAT_B8G8R8A8_UNORM,
                SampleDesc = new D3d11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3d11Interop.D3D11_USAGE_DEFAULT,
                BindFlags = D3d11Interop.D3D11_BIND_RENDER_TARGET | D3d11Interop.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = 0,
                MiscFlags = D3d11Interop.D3D11_RESOURCE_MISC_SHARED
            };

            void* rtTex = null;
            if (D3d11Interop.CreateTexture2D(_d3d11Device, &rtDesc, null, &rtTex) < 0 || rtTex == null)
            {
                D3d11Interop.SafeRelease(ref rtTex);
                return false;
            }
            _sharedRtTex = rtTex;

            void* rtv = null;
            if (D3d11Interop.CreateRenderTargetView(_d3d11Device, _sharedRtTex, null, &rtv) < 0 || rtv == null)
            {
                D3d11Interop.SafeRelease(ref rtv);
                return false;
            }
            _sharedRtv = rtv;

            void* dxgiResource = null;
            IntPtr sharedHandle = IntPtr.Zero;
            try
            {
                Guid iidDxgiResource = D3d11Interop.IID_IDXGIResource;
                if (D3d11Interop.QueryInterface(_sharedRtTex, &iidDxgiResource, &dxgiResource) < 0 || dxgiResource == null)
                {
                    return false;
                }

                if (D3d11Interop.DxgiResourceGetSharedHandle(dxgiResource, &sharedHandle) < 0 || sharedHandle == IntPtr.Zero)
                {
                    return false;
                }
            }
            finally
            {
                D3d11Interop.SafeRelease(ref dxgiResource);
            }

            void* d3d9Tex = null;
            if (D3d11Interop.D3d9DeviceCreateTexture(
                    _d3d9Device,
                    width,
                    height,
                    1,
                    D3d11Interop.D3DUSAGE_RENDERTARGET,
                    D3d11Interop.D3DFMT_A8R8G8B8,
                    D3d11Interop.D3DPOOL_DEFAULT,
                    &d3d9Tex,
                    &sharedHandle) < 0 || d3d9Tex == null)
            {
                D3d11Interop.SafeRelease(ref d3d9Tex);
                return false;
            }
            _d3d9Texture = d3d9Tex;

            void* d3d9Surface = null;
            if (D3d11Interop.D3d9TextureGetSurfaceLevel(_d3d9Texture, 0, &d3d9Surface) < 0 || d3d9Surface == null)
            {
                D3d11Interop.SafeRelease(ref d3d9Surface);
                return false;
            }
            _d3d9Surface = d3d9Surface;

            return true;
        }

        private bool CreateDynamicTextureWithSrv(uint width, uint height, uint dxgiFormat, out void* texture, out void* srv)
        {
            texture = null;
            srv = null;

            var texDesc = new D3d11Interop.D3D11_TEXTURE2D_DESC
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = dxgiFormat,
                SampleDesc = new D3d11Interop.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = D3d11Interop.D3D11_USAGE_DYNAMIC,
                BindFlags = D3d11Interop.D3D11_BIND_SHADER_RESOURCE,
                CPUAccessFlags = D3d11Interop.D3D11_CPU_ACCESS_WRITE,
                MiscFlags = 0
            };

            void* texPtr = null;
            if (D3d11Interop.CreateTexture2D(_d3d11Device, &texDesc, null, &texPtr) < 0 || texPtr == null)
            {
                D3d11Interop.SafeRelease(ref texPtr);
                return false;
            }

            var srvDesc = new D3d11Interop.D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = dxgiFormat,
                ViewDimension = D3d11Interop.D3D11_SRV_DIMENSION_TEXTURE2D,
                Texture2D = new D3d11Interop.D3D11_TEX2D_SRV { MostDetailedMip = 0, MipLevels = 1 }
            };

            void* srvPtr = null;
            if (D3d11Interop.CreateShaderResourceView(_d3d11Device, texPtr, &srvDesc, &srvPtr) < 0 || srvPtr == null)
            {
                D3d11Interop.SafeRelease(ref srvPtr);
                D3d11Interop.SafeRelease(ref texPtr);
                return false;
            }

            texture = texPtr;
            srv = srvPtr;
            return true;
        }

        private bool UploadYuvPlanes(DecodedYuvFrame frame)
        {
            if (!UploadPlane(_yTex, frame.YPlane, frame.YStride, frame.Width, frame.Height))
            {
                return false;
            }

            int chromaH = (frame.Height + 1) / 2;
            if (frame.PixelFormat == YuvPixelFormat.Nv12)
            {
                int uvRowBytes = ((frame.Width + 1) / 2) * 2;
                return UploadPlane(_uTex, frame.UPlane, frame.UVStride, uvRowBytes, chromaH);
            }
            else
            {
                int chromaRowBytes = (frame.Width + 1) / 2;
                if (!UploadPlane(_uTex, frame.UPlane, frame.UVStride, chromaRowBytes, chromaH))
                {
                    return false;
                }
                if (frame.VPlane == null) return false;
                return UploadPlane(_vTex, frame.VPlane, frame.UVStride, chromaRowBytes, chromaH);
            }
        }

        private bool UploadPlane(void* texture, byte[] src, int srcStride, int rowBytes, int rows)
        {
            if (texture == null || src == null || rowBytes <= 0 || rows <= 0) return false;
            if (src.Length < (long)(rows - 1) * srcStride + rowBytes) return false;

            D3d11Interop.D3D11_MAPPED_SUBRESOURCE mapped;
            if (D3d11Interop.Map(_d3d11Context, texture, 0, D3d11Interop.D3D11_MAP_WRITE_DISCARD, 0, &mapped) < 0 ||
                mapped.pData == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                int dstPitch = (int)mapped.RowPitch;
                if (dstPitch < rowBytes) return false;

                byte* dstBase = (byte*)mapped.pData;
                fixed (byte* srcBase = src)
                {
                    if (srcStride == rowBytes && dstPitch == rowBytes)
                    {
                        long totalBytes = (long)rowBytes * rows;
                        Buffer.MemoryCopy(srcBase, dstBase, totalBytes, totalBytes);
                    }
                    else
                    {
                        for (int y = 0; y < rows; y++)
                        {
                            Buffer.MemoryCopy(
                                srcBase + (long)y * srcStride,
                                dstBase + (long)y * dstPitch,
                                dstPitch,
                                rowBytes);
                        }
                    }
                }
            }
            finally
            {
                D3d11Interop.Unmap(_d3d11Context, texture, 0);
            }

            return true;
        }

        private bool UpdateConstants(DecodedYuvFrame frame)
        {
            D3d11Interop.D3D11_MAPPED_SUBRESOURCE mapped;
            if (D3d11Interop.Map(_d3d11Context, _constantBuffer, 0, D3d11Interop.D3D11_MAP_WRITE_DISCARD, 0, &mapped) < 0 ||
                mapped.pData == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                float sharpness = QualityEnhanceEnabled ? Math.Clamp(SharpnessAmount, 0.0f, 1.0f) : 0.0f;
                var constants = new YuvShaders.ShaderConstants
                {
                    TexelWidth = 1.0f / frame.Width,
                    TexelHeight = 1.0f / frame.Height,
                    Sharpness = sharpness,
                    IsNv12 = frame.PixelFormat == YuvPixelFormat.Nv12 ? 1u : 0u,
                    IsBt709 = frame.ColorSpace == YuvColorSpace.Bt709 ? 1u : 0u,
                    IsFullRange = frame.IsFullRange ? 1u : 0u
                };

                *(YuvShaders.ShaderConstants*)mapped.pData = constants;
            }
            finally
            {
                D3d11Interop.Unmap(_d3d11Context, _constantBuffer, 0);
            }

            return true;
        }

        private void DrawFullscreenYuvPass(int width, int height, YuvPixelFormat pixelFormat)
        {
            void* rtv = _sharedRtv;
            void* cb = _constantBuffer;
            void* sampler = _samplerState;

            void** srvs = stackalloc void*[3];
            srvs[0] = _ySrv;
            srvs[1] = _uSrv;
            srvs[2] = pixelFormat == YuvPixelFormat.Nv12 ? null : _vSrv;

            var viewport = new D3d11Interop.D3D11_VIEWPORT
            {
                TopLeftX = 0.0f,
                TopLeftY = 0.0f,
                Width = width,
                Height = height,
                MinDepth = 0.0f,
                MaxDepth = 1.0f
            };

            D3d11Interop.IASetInputLayout(_d3d11Context, null);
            D3d11Interop.IASetPrimitiveTopology(_d3d11Context, D3d11Interop.D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            D3d11Interop.VSSetShader(_d3d11Context, _vertexShader, null, 0);
            D3d11Interop.PSSetShader(_d3d11Context, _pixelShader, null, 0);
            D3d11Interop.PSSetConstantBuffers(_d3d11Context, 0, 1, &cb);
            D3d11Interop.PSSetSamplers(_d3d11Context, 0, 1, &sampler);
            D3d11Interop.PSSetShaderResources(_d3d11Context, 0, 3, srvs);
            D3d11Interop.RSSetState(_d3d11Context, _rasterizerState);
            D3d11Interop.RSSetViewports(_d3d11Context, 1, &viewport);
            D3d11Interop.OMSetBlendState(_d3d11Context, null, null, 0xFFFFFFFF);
            D3d11Interop.OMSetDepthStencilState(_d3d11Context, null, 0);
            D3d11Interop.OMSetRenderTargets(_d3d11Context, 1, &rtv, null);

            D3d11Interop.Draw(_d3d11Context, 3, 0);

            // Clear shader/target bindings so resources are not held across frames/resizes
            void** nullSrvs = stackalloc void*[3];
            nullSrvs[0] = null;
            nullSrvs[1] = null;
            nullSrvs[2] = null;
            void* nullRtv = null;
            D3d11Interop.PSSetShaderResources(_d3d11Context, 0, 3, nullSrvs);
            D3d11Interop.OMSetRenderTargets(_d3d11Context, 1, &nullRtv, null);

            D3d11Interop.Flush(_d3d11Context);
        }

        private bool PresentD3DImage(int width, int height, out bool frontBufferUnavailableOnly)
        {
            frontBufferUnavailableOnly = false;
            if (_d3dImage == null || _d3d9Surface == null)
            {
                return false;
            }

            try
            {
                bool resolutionChanged = _d3dImage.PixelWidth != width || _d3dImage.PixelHeight != height;
                _d3dImage.Lock();
                try
                {
                    if (resolutionChanged)
                    {
                        _d3dImage.SetBackBuffer(
                            D3DResourceType.IDirect3DSurface9,
                            (IntPtr)_d3d9Surface,
                            enableSoftwareFallback: true);
                    }

                    if (_d3dImage.PixelWidth != width || _d3dImage.PixelHeight != height)
                    {
                        frontBufferUnavailableOnly = !_d3dImage.IsFrontBufferAvailable;
                        return false;
                    }

                    _d3dImage.AddDirtyRect(new Int32Rect(0, 0, width, height));
                }
                finally
                {
                    _d3dImage.Unlock();
                }

                if (!ReferenceEquals(_targetImage.Source, _d3dImage))
                {
                    _targetImage.Source = _d3dImage;
                }
                if (resolutionChanged)
                {
                    _targetImage.InvalidateMeasure();
                }

                return true;
            }
            catch
            {
                frontBufferUnavailableOnly = false;
                return false;
            }
        }

        private void RenderFrameSoftware(DecodedYuvFrame frame)
        {
            bool sizeChanged = _fallbackBitmap == null ||
                _fallbackBitmap.PixelWidth != frame.Width ||
                _fallbackBitmap.PixelHeight != frame.Height;

            if (sizeChanged)
            {
                _fallbackBitmap = new WriteableBitmap(
                    frame.Width,
                    frame.Height,
                    96,
                    96,
                    PixelFormats.Bgra32,
                    null);
            }

            if (!ReferenceEquals(_targetImage.Source, _fallbackBitmap))
            {
                _targetImage.Source = _fallbackBitmap;
            }
            if (sizeChanged)
            {
                _targetImage.InvalidateMeasure();
            }

            _fallbackBitmap.Lock();
            try
            {
                YuvColorConverter.ConvertToBgra32(
                    frame,
                    _fallbackBitmap.BackBuffer,
                    _fallbackBitmap.BackBufferStride);
                _fallbackBitmap.AddDirtyRect(new Int32Rect(0, 0, frame.Width, frame.Height));
            }
            finally
            {
                _fallbackBitmap.Unlock();
            }
        }

        private void OnFrontBufferAvailableChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            lock (_gpuLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || _d3dImage == null) return;

                if (_d3dImage.IsFrontBufferAvailable && _d3d9Surface != null && _texWidth > 0 && _texHeight > 0)
                {
                    try
                    {
                        if (_d3d11Device == null ||
                            D3d11Interop.GetDeviceRemovedReason(_d3d11Device) < 0 ||
                            _d3d9Device == null ||
                            D3d11Interop.D3d9DeviceCheckDeviceState(_d3d9Device, IntPtr.Zero) < 0)
                        {
                            ReleaseGpuPipeline();
                            IsGpuActive = TryInitializeGpuPipeline();
                            return;
                        }

                        _d3dImage.Lock();
                        try
                        {
                            _d3dImage.SetBackBuffer(
                                D3DResourceType.IDirect3DSurface9,
                                (IntPtr)_d3d9Surface,
                                enableSoftwareFallback: true);

                            if (_d3dImage.PixelWidth == _texWidth && _d3dImage.PixelHeight == _texHeight)
                            {
                                _d3dImage.AddDirtyRect(new Int32Rect(0, 0, _texWidth, _texHeight));
                            }
                        }
                        finally
                        {
                            _d3dImage.Unlock();
                        }
                    }
                    catch
                    {
                        ReleaseGpuPipeline();
                        IsGpuActive = false;
                    }
                }
            }
        }

        private void DetachD3DImageBackBuffer()
        {
            if (_d3dImage == null) return;

            try
            {
                if (_d3dImage.CheckAccess())
                {
                    _d3dImage.Lock();
                    try
                    {
                        _d3dImage.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero);
                    }
                    finally
                    {
                        _d3dImage.Unlock();
                    }
                }
            }
            catch { }
        }

        private void ReleaseSharedRenderTargetResources()
        {
            D3d11Interop.SafeRelease(ref _d3d9Surface);
            D3d11Interop.SafeRelease(ref _d3d9Texture);
            D3d11Interop.SafeRelease(ref _sharedRtv);
            D3d11Interop.SafeRelease(ref _sharedRtTex);
        }

        private void ReleaseLumaResources()
        {
            D3d11Interop.SafeRelease(ref _ySrv);
            D3d11Interop.SafeRelease(ref _yTex);
        }

        private void ReleaseChromaResources()
        {
            D3d11Interop.SafeRelease(ref _uSrv);
            D3d11Interop.SafeRelease(ref _uTex);
            D3d11Interop.SafeRelease(ref _vSrv);
            D3d11Interop.SafeRelease(ref _vTex);
        }

        private void ReleaseGpuPipeline()
        {
            if (_d3dImage != null)
            {
                try
                {
                    if (_d3dImage.CheckAccess())
                    {
                        _d3dImage.IsFrontBufferAvailableChanged -= OnFrontBufferAvailableChanged;
                    }
                }
                catch { }
            }

            DetachD3DImageBackBuffer();
            _d3dImage = null;

            ReleaseChromaResources();
            ReleaseLumaResources();
            ReleaseSharedRenderTargetResources();

            _texWidth = 0;
            _texHeight = 0;
            _texPixelFormat = (YuvPixelFormat)(-1);

            D3d11Interop.SafeRelease(ref _rasterizerState);
            D3d11Interop.SafeRelease(ref _samplerState);
            D3d11Interop.SafeRelease(ref _constantBuffer);
            D3d11Interop.SafeRelease(ref _pixelShader);
            D3d11Interop.SafeRelease(ref _vertexShader);
            D3d11Interop.SafeRelease(ref _d3d11Context);
            D3d11Interop.SafeRelease(ref _d3d11Device);
            D3d11Interop.SafeRelease(ref _d3d9Device);
            D3d11Interop.SafeRelease(ref _d3d9Ex);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _frameSlot.Dispose();

            Dispatcher dispatcher = _targetImage.Dispatcher;
            if (dispatcher.CheckAccess() || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                DisposeOnUiOrShutdown();
            }
            else
            {
                try
                {
                    dispatcher.Invoke(DisposeOnUiOrShutdown);
                }
                catch
                {
                    DisposeOnUiOrShutdown();
                }
            }
        }

        private void DisposeOnUiOrShutdown()
        {
            lock (_gpuLock)
            {
                IsGpuActive = false;

                try
                {
                    if (_targetImage.CheckAccess() &&
                        (ReferenceEquals(_targetImage.Source, _d3dImage) ||
                         ReferenceEquals(_targetImage.Source, _fallbackBitmap)))
                    {
                        _targetImage.Source = null;
                    }
                }
                catch { }

                ReleaseGpuPipeline();
                _fallbackBitmap = null;
            }
        }
    }
}
