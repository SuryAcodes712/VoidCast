using System;
using System.Runtime.InteropServices;
using System.Text;

namespace Suryacast.App.Rendering
{
    /// <summary>
    /// Zero-NuGet unsafe COM vtable bindings for Windows Direct3D11, DXGI, Direct3D9Ex,
    /// and D3DCompiler_47 used to render YUV frames into a shared D3D9Ex surface for WPF D3DImage.
    /// </summary>
    internal static unsafe class D3d11Interop
    {
        public const uint D3D11_SDK_VERSION = 7;
        public const uint D3D_SDK_VERSION = 32;

        public const int D3D_DRIVER_TYPE_HARDWARE = 1;
        public const int D3D_DRIVER_TYPE_WARP = 5;

        public const uint D3D_FEATURE_LEVEL_11_0 = 0xB000;
        public const uint D3D_FEATURE_LEVEL_10_1 = 0xA100;
        public const uint D3D_FEATURE_LEVEL_10_0 = 0xA000;

        public const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;

        public const uint DXGI_FORMAT_R8G8_UNORM = 49;
        public const uint DXGI_FORMAT_R8_UNORM = 61;
        public const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;

        public const uint D3D11_USAGE_DEFAULT = 0;
        public const uint D3D11_USAGE_DYNAMIC = 2;
        public const uint D3D11_USAGE_STAGING = 3;

        public const uint D3D11_BIND_SHADER_RESOURCE = 0x08;
        public const uint D3D11_BIND_RENDER_TARGET = 0x20;
        public const uint D3D11_BIND_CONSTANT_BUFFER = 0x04;

        public const uint D3D11_CPU_ACCESS_WRITE = 0x10000;
        public const uint D3D11_CPU_ACCESS_READ = 0x20000;

        public const uint D3D11_RESOURCE_MISC_SHARED = 0x02;

        public const uint D3D11_MAP_READ = 1;
        public const uint D3D11_MAP_WRITE_DISCARD = 4;

        public const uint D3D11_SRV_DIMENSION_TEXTURE2D = 4;

        public const uint D3D11_FILTER_MIN_MAG_MIP_LINEAR = 0x15;
        public const uint D3D11_TEXTURE_ADDRESS_CLAMP = 3;
        public const uint D3D11_COMPARISON_NEVER = 1;

        public const int D3D11_FILL_SOLID = 3;
        public const int D3D11_CULL_NONE = 1;
        public const uint D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST = 4;

        public const uint D3DDEVTYPE_HAL = 1;
        public const uint D3DCREATE_FPU_PRESERVE = 0x00000002;
        public const uint D3DCREATE_MULTITHREADED = 0x00000004;
        public const uint D3DCREATE_HARDWARE_VERTEXPROCESSING = 0x00000040;
        public const uint D3DCREATE_NOWINDOWCHANGES = 0x00000800;

        public const uint D3DUSAGE_RENDERTARGET = 0x00000001;
        public const uint D3DFMT_UNKNOWN = 0;
        public const uint D3DFMT_A8R8G8B8 = 21;
        public const uint D3DPOOL_DEFAULT = 0;
        public const int D3DSWAPEFFECT_DISCARD = 1;
        public const uint D3DPRESENT_INTERVAL_IMMEDIATE = 0x80000000;

        public const uint D3DCOMPILE_ENABLE_STRICTNESS = 1u << 11;
        public const uint D3DCOMPILE_OPTIMIZATION_LEVEL3 = 1u << 15;
        public const uint D3DCOMPILE_WARNINGS_ARE_ERRORS = 1u << 18;

        public static readonly Guid IID_IDXGIResource = new Guid("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
        public static readonly Guid IID_IDXGIDevice = new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DXGI_SAMPLE_DESC
        {
            public uint Count;
            public uint Quality;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DXGI_ADAPTER_DESC
        {
            public fixed char Description[128];
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public nuint DedicatedVideoMemory;
            public nuint DedicatedSystemMemory;
            public nuint SharedSystemMemory;
            public LUID AdapterLuid;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public DXGI_SAMPLE_DESC SampleDesc;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_BUFFER_DESC
        {
            public uint ByteWidth;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
            public uint StructureByteStride;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_TEX2D_SRV
        {
            public uint MostDetailedMip;
            public uint MipLevels;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            public uint Format;
            public uint ViewDimension;
            public D3D11_TEX2D_SRV Texture2D;
            private uint _pad0;
            private uint _pad1;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_SAMPLER_DESC
        {
            public uint Filter;
            public uint AddressU;
            public uint AddressV;
            public uint AddressW;
            public float MipLODBias;
            public uint MaxAnisotropy;
            public uint ComparisonFunc;
            public fixed float BorderColor[4];
            public float MinLOD;
            public float MaxLOD;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_RASTERIZER_DESC
        {
            public int FillMode;
            public int CullMode;
            public int FrontCounterClockwise;
            public int DepthBias;
            public float DepthBiasClamp;
            public float SlopeScaledDepthBias;
            public int DepthClipEnable;
            public int ScissorEnable;
            public int MultisampleEnable;
            public int AntialiasedLineEnable;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3D11_VIEWPORT
        {
            public float TopLeftX;
            public float TopLeftY;
            public float Width;
            public float Height;
            public float MinDepth;
            public float MaxDepth;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct D3DPRESENT_PARAMETERS
        {
            public uint BackBufferWidth;
            public uint BackBufferHeight;
            public uint BackBufferFormat;
            public uint BackBufferCount;
            public uint MultiSampleType;
            public uint MultiSampleQuality;
            public int SwapEffect;
            public IntPtr hDeviceWindow;
            public int Windowed;
            public int EnableAutoDepthStencil;
            public uint AutoDepthStencilFormat;
            public uint Flags;
            public uint FullScreen_RefreshRateInHz;
            public uint PresentationInterval;
        }

        [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
        public static extern int D3D11CreateDevice(
            void* pAdapter,
            int driverType,
            IntPtr software,
            uint flags,
            uint* pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            void** ppDevice,
            uint* pFeatureLevel,
            void** ppImmediateContext);

        [DllImport("d3d9.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
        public static extern int Direct3DCreate9Ex(uint sdkVersion, void** ppD3D);

        [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall, ExactSpelling = true)]
        private static extern int D3DCompile(
            byte* pSrcData,
            nuint srcDataSize,
            byte* pSourceName,
            void* pDefines,
            void* pInclude,
            byte* pEntrypoint,
            byte* pTarget,
            uint flags1,
            uint flags2,
            void** ppCode,
            void** ppErrorMsgs);

        [DllImport("user32.dll", ExactSpelling = true)]
        public static extern IntPtr GetDesktopWindow();

        private static void* GetVtableSlot(void* comObj, int slotIndex)
        {
            void** vtbl = *(void***)comObj;
            return vtbl[slotIndex];
        }

        // IUnknown::QueryInterface (slot 0)
        public static int QueryInterface(void* comObj, Guid* iid, void** ppvObject)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, Guid*, void**, int>)GetVtableSlot(comObj, 0);
            return fn(comObj, iid, ppvObject);
        }

        // IUnknown::Release (slot 2)
        public static uint Release(void* comObj)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint>)GetVtableSlot(comObj, 2);
            return fn(comObj);
        }

        public static void SafeRelease(ref void* comObj)
        {
            if (comObj != null)
            {
                void* tmp = comObj;
                comObj = null;
                Release(tmp);
            }
        }

        // ID3DBlob::GetBufferPointer (slot 3)
        public static void* GetBlobBufferPointer(void* blob)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*>)GetVtableSlot(blob, 3);
            return fn(blob);
        }

        // ID3DBlob::GetBufferSize (slot 4)
        public static nuint GetBlobBufferSize(void* blob)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, nuint>)GetVtableSlot(blob, 4);
            return fn(blob);
        }

        public static int CompileShader(
            string hlslSource,
            string sourceName,
            string entryPoint,
            string targetProfile,
            out void* codeBlob,
            out string? errorMessage,
            uint flags = D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3)
        {
            byte[] srcBytes = Encoding.UTF8.GetBytes(hlslSource);
            byte[] nameBytes = Encoding.ASCII.GetBytes(sourceName + "\0");
            byte[] entryBytes = Encoding.ASCII.GetBytes(entryPoint + "\0");
            byte[] targetBytes = Encoding.ASCII.GetBytes(targetProfile + "\0");

            void* pCode = null;
            void* pErrors = null;

            try
            {
                int hr;
                fixed (byte* pSrc = srcBytes)
                fixed (byte* pName = nameBytes)
                fixed (byte* pEntry = entryBytes)
                fixed (byte* pTarget = targetBytes)
                {
                    hr = D3DCompile(
                        pSrc,
                        (nuint)srcBytes.Length,
                        pName,
                        null,
                        null,
                        pEntry,
                        pTarget,
                        flags,
                        0,
                        &pCode,
                        &pErrors);
                }

                errorMessage = null;
                if (pErrors != null)
                {
                    void* ptr = GetBlobBufferPointer(pErrors);
                    nuint len = GetBlobBufferSize(pErrors);
                    if (ptr != null && len > 0)
                    {
                        errorMessage = Marshal.PtrToStringAnsi((IntPtr)ptr, (int)Math.Min(len, 16384));
                    }
                }

                if (hr < 0)
                {
                    SafeRelease(ref pCode);
                }

                codeBlob = pCode;
                return hr;
            }
            finally
            {
                SafeRelease(ref pErrors);
            }
        }

        // ID3D11Device::CreateBuffer (slot 3)
        public static int CreateBuffer(void* device, D3D11_BUFFER_DESC* desc, void* initialData, void** buffer)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, D3D11_BUFFER_DESC*, void*, void**, int>)GetVtableSlot(device, 3);
            return fn(device, desc, initialData, buffer);
        }

        // ID3D11Device::CreateTexture2D (slot 5)
        public static int CreateTexture2D(void* device, D3D11_TEXTURE2D_DESC* desc, void* initialData, void** texture)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, D3D11_TEXTURE2D_DESC*, void*, void**, int>)GetVtableSlot(device, 5);
            return fn(device, desc, initialData, texture);
        }

        // ID3D11Device::CreateShaderResourceView (slot 7)
        public static int CreateShaderResourceView(void* device, void* resource, D3D11_SHADER_RESOURCE_VIEW_DESC* desc, void** srv)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, D3D11_SHADER_RESOURCE_VIEW_DESC*, void**, int>)GetVtableSlot(device, 7);
            return fn(device, resource, desc, srv);
        }

        // ID3D11Device::CreateRenderTargetView (slot 9)
        public static int CreateRenderTargetView(void* device, void* resource, void* desc, void** rtv)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, void*, void**, int>)GetVtableSlot(device, 9);
            return fn(device, resource, desc, rtv);
        }

        // ID3D11Device::CreateVertexShader (slot 12)
        public static int CreateVertexShader(void* device, void* bytecode, nuint bytecodeLen, void* classLinkage, void** vs)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, nuint, void*, void**, int>)GetVtableSlot(device, 12);
            return fn(device, bytecode, bytecodeLen, classLinkage, vs);
        }

        // ID3D11Device::CreatePixelShader (slot 15)
        public static int CreatePixelShader(void* device, void* bytecode, nuint bytecodeLen, void* classLinkage, void** ps)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, nuint, void*, void**, int>)GetVtableSlot(device, 15);
            return fn(device, bytecode, bytecodeLen, classLinkage, ps);
        }

        // ID3D11Device::CreateRasterizerState (slot 22)
        public static int CreateRasterizerState(void* device, D3D11_RASTERIZER_DESC* desc, void** rasterizerState)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, D3D11_RASTERIZER_DESC*, void**, int>)GetVtableSlot(device, 22);
            return fn(device, desc, rasterizerState);
        }

        // ID3D11Device::CreateSamplerState (slot 23)
        public static int CreateSamplerState(void* device, D3D11_SAMPLER_DESC* desc, void** samplerState)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, D3D11_SAMPLER_DESC*, void**, int>)GetVtableSlot(device, 23);
            return fn(device, desc, samplerState);
        }

        // ID3D11Device::GetDeviceRemovedReason (slot 39)
        public static int GetDeviceRemovedReason(void* device)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, int>)GetVtableSlot(device, 39);
            return fn(device);
        }

        // ID3D11DeviceContext::PSSetShaderResources (slot 8)
        public static void PSSetShaderResources(void* ctx, uint startSlot, uint numViews, void** srvs)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, uint, void**, void>)GetVtableSlot(ctx, 8);
            fn(ctx, startSlot, numViews, srvs);
        }

        // ID3D11DeviceContext::PSSetShader (slot 9)
        public static void PSSetShader(void* ctx, void* ps, void** classInstances, uint numClassInstances)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, void**, uint, void>)GetVtableSlot(ctx, 9);
            fn(ctx, ps, classInstances, numClassInstances);
        }

        // ID3D11DeviceContext::PSSetSamplers (slot 10)
        public static void PSSetSamplers(void* ctx, uint startSlot, uint numSamplers, void** samplers)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, uint, void**, void>)GetVtableSlot(ctx, 10);
            fn(ctx, startSlot, numSamplers, samplers);
        }

        // ID3D11DeviceContext::VSSetShader (slot 11)
        public static void VSSetShader(void* ctx, void* vs, void** classInstances, uint numClassInstances)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, void**, uint, void>)GetVtableSlot(ctx, 11);
            fn(ctx, vs, classInstances, numClassInstances);
        }

        // ID3D11DeviceContext::Draw (slot 13)
        public static void Draw(void* ctx, uint vertexCount, uint startVertexLocation)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, uint, void>)GetVtableSlot(ctx, 13);
            fn(ctx, vertexCount, startVertexLocation);
        }

        // ID3D11DeviceContext::Map (slot 14)
        public static int Map(void* ctx, void* resource, uint subresource, uint mapType, uint mapFlags, D3D11_MAPPED_SUBRESOURCE* mapped)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)GetVtableSlot(ctx, 14);
            return fn(ctx, resource, subresource, mapType, mapFlags, mapped);
        }

        // ID3D11DeviceContext::Unmap (slot 15)
        public static void Unmap(void* ctx, void* resource, uint subresource)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, uint, void>)GetVtableSlot(ctx, 15);
            fn(ctx, resource, subresource);
        }

        // ID3D11DeviceContext::PSSetConstantBuffers (slot 16)
        public static void PSSetConstantBuffers(void* ctx, uint startSlot, uint numBuffers, void** constantBuffers)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, uint, void**, void>)GetVtableSlot(ctx, 16);
            fn(ctx, startSlot, numBuffers, constantBuffers);
        }

        // ID3D11DeviceContext::IASetInputLayout (slot 17)
        public static void IASetInputLayout(void* ctx, void* inputLayout)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, void>)GetVtableSlot(ctx, 17);
            fn(ctx, inputLayout);
        }

        // ID3D11DeviceContext::IASetPrimitiveTopology (slot 24)
        public static void IASetPrimitiveTopology(void* ctx, uint topology)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, void>)GetVtableSlot(ctx, 24);
            fn(ctx, topology);
        }

        // ID3D11DeviceContext::OMSetRenderTargets (slot 33)
        public static void OMSetRenderTargets(void* ctx, uint numViews, void** rtvs, void* dsv)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, void**, void*, void>)GetVtableSlot(ctx, 33);
            fn(ctx, numViews, rtvs, dsv);
        }

        // ID3D11DeviceContext::OMSetBlendState (slot 35)
        public static void OMSetBlendState(void* ctx, void* blendState, float* blendFactor, uint sampleMask)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, float*, uint, void>)GetVtableSlot(ctx, 35);
            fn(ctx, blendState, blendFactor, sampleMask);
        }

        // ID3D11DeviceContext::OMSetDepthStencilState (slot 36)
        public static void OMSetDepthStencilState(void* ctx, void* depthStencilState, uint stencilRef)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, uint, void>)GetVtableSlot(ctx, 36);
            fn(ctx, depthStencilState, stencilRef);
        }

        // ID3D11DeviceContext::RSSetState (slot 43)
        public static void RSSetState(void* ctx, void* rasterizerState)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, void>)GetVtableSlot(ctx, 43);
            fn(ctx, rasterizerState);
        }

        // ID3D11DeviceContext::RSSetViewports (slot 44)
        public static void RSSetViewports(void* ctx, uint numViewports, D3D11_VIEWPORT* viewports)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, D3D11_VIEWPORT*, void>)GetVtableSlot(ctx, 44);
            fn(ctx, numViewports, viewports);
        }

        // ID3D11DeviceContext::CopyResource (slot 47)
        public static void CopyResource(void* ctx, void* dstResource, void* srcResource)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void*, void*, void>)GetVtableSlot(ctx, 47);
            fn(ctx, dstResource, srcResource);
        }

        // ID3D11DeviceContext::Flush (slot 111)
        public static void Flush(void* ctx)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void>)GetVtableSlot(ctx, 111);
            fn(ctx);
        }

        // IDXGIDevice::GetAdapter (slot 7)
        public static int DxgiDeviceGetAdapter(void* dxgiDevice, void** adapter)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, void**, int>)GetVtableSlot(dxgiDevice, 7);
            return fn(dxgiDevice, adapter);
        }

        // IDXGIAdapter::GetDesc (slot 8)
        public static int DxgiAdapterGetDesc(void* dxgiAdapter, DXGI_ADAPTER_DESC* desc)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, DXGI_ADAPTER_DESC*, int>)GetVtableSlot(dxgiAdapter, 8);
            return fn(dxgiAdapter, desc);
        }

        // IDXGIResource::GetSharedHandle (slot 8)
        public static int DxgiResourceGetSharedHandle(void* dxgiResource, IntPtr* sharedHandle)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, IntPtr*, int>)GetVtableSlot(dxgiResource, 8);
            return fn(dxgiResource, sharedHandle);
        }

        // IDirect3D9::GetAdapterCount (slot 4)
        public static uint D3d9GetAdapterCount(void* d3d9)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint>)GetVtableSlot(d3d9, 4);
            return fn(d3d9);
        }

        // IDirect3D9Ex::CreateDeviceEx (slot 20)
        public static int D3d9ExCreateDeviceEx(
            void* d3d9Ex,
            uint adapter,
            uint deviceType,
            IntPtr focusWindow,
            uint behaviorFlags,
            D3DPRESENT_PARAMETERS* presentParams,
            void* fullscreenDisplayMode,
            void** returnedDevice)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, uint, IntPtr, uint, D3DPRESENT_PARAMETERS*, void*, void**, int>)GetVtableSlot(d3d9Ex, 20);
            return fn(d3d9Ex, adapter, deviceType, focusWindow, behaviorFlags, presentParams, fullscreenDisplayMode, returnedDevice);
        }

        // IDirect3D9Ex::GetAdapterLUID (slot 21)
        public static int D3d9ExGetAdapterLuid(void* d3d9Ex, uint adapter, LUID* luid)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, LUID*, int>)GetVtableSlot(d3d9Ex, 21);
            return fn(d3d9Ex, adapter, luid);
        }

        // IDirect3DDevice9::CreateTexture (slot 23)
        public static int D3d9DeviceCreateTexture(
            void* d3d9Device,
            uint width,
            uint height,
            uint levels,
            uint usage,
            uint format,
            uint pool,
            void** texture,
            IntPtr* sharedHandle)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, uint, uint, uint, uint, uint, void**, IntPtr*, int>)GetVtableSlot(d3d9Device, 23);
            return fn(d3d9Device, width, height, levels, usage, format, pool, texture, sharedHandle);
        }

        // IDirect3DDevice9Ex::CheckDeviceState (slot 128)
        public static int D3d9DeviceCheckDeviceState(void* d3d9Device, IntPtr destinationWindow)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, IntPtr, int>)GetVtableSlot(d3d9Device, 128);
            return fn(d3d9Device, destinationWindow);
        }

        // IDirect3DTexture9::GetSurfaceLevel (slot 18)
        public static int D3d9TextureGetSurfaceLevel(void* d3d9Texture, uint level, void** surface)
        {
            var fn = (delegate* unmanaged[Stdcall]<void*, uint, void**, int>)GetVtableSlot(d3d9Texture, 18);
            return fn(d3d9Texture, level, surface);
        }

        public static bool TryGetD3D11AdapterLuid(void* d3d11Device, out LUID luid)
        {
            luid = default;
            void* dxgiDevice = null;
            void* dxgiAdapter = null;
            try
            {
                Guid iidDevice = IID_IDXGIDevice;
                if (QueryInterface(d3d11Device, &iidDevice, &dxgiDevice) < 0 || dxgiDevice == null)
                {
                    return false;
                }

                if (DxgiDeviceGetAdapter(dxgiDevice, &dxgiAdapter) < 0 || dxgiAdapter == null)
                {
                    return false;
                }

                DXGI_ADAPTER_DESC desc;
                if (DxgiAdapterGetDesc(dxgiAdapter, &desc) < 0)
                {
                    return false;
                }

                luid = desc.AdapterLuid;
                return true;
            }
            finally
            {
                SafeRelease(ref dxgiAdapter);
                SafeRelease(ref dxgiDevice);
            }
        }

        public static uint FindMatchingD3D9Adapter(void* d3d9Ex, void* d3d11Device)
        {
            uint count = D3d9GetAdapterCount(d3d9Ex);
            if (count <= 1 || !TryGetD3D11AdapterLuid(d3d11Device, out var targetLuid))
            {
                return 0;
            }

            for (uint i = 0; i < count; i++)
            {
                LUID d3d9Luid;
                if (D3d9ExGetAdapterLuid(d3d9Ex, i, &d3d9Luid) >= 0 &&
                    d3d9Luid.LowPart == targetLuid.LowPart &&
                    d3d9Luid.HighPart == targetLuid.HighPart)
                {
                    return i;
                }
            }

            return 0;
        }
    }
}
