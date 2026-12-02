using System.Runtime.InteropServices;

namespace Suryacast.App.Rendering
{
    /// <summary>
    /// Lightweight single-pass HLSL shaders for Direct3D11 YUV420P/NV12 to BGRA conversion
    /// with BT.709/BT.601 + Full/Limited range math and optional 5-tap luma sharpening.
    /// </summary>
    public static class YuvShaders
    {
        public const string VertexShaderEntryPoint = "VSMain";
        public const string VertexShaderProfile = "vs_4_0";
        public const string PixelShaderEntryPoint = "PSMain";
        public const string PixelShaderProfile = "ps_4_0";

        [StructLayout(LayoutKind.Sequential)]
        public struct ShaderConstants
        {
            public float TexelWidth;
            public float TexelHeight;
            public float Sharpness;
            public uint IsNv12;
            public uint IsBt709;
            public uint IsFullRange;
            public float Padding0;
            public float Padding1;
        }

        public const string VertexShaderSource = """
            struct VSOut
            {
                float4 pos : SV_Position;
                float2 uv  : TEXCOORD0;
            };

            VSOut VSMain(uint vertexId : SV_VertexID)
            {
                VSOut output;
                float2 uv = float2((vertexId << 1) & 2, vertexId & 2);
                output.uv = uv;
                output.pos = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, 0.0f, 1.0f);
                return output;
            }
            """;

        public const string PixelShaderSource = """
            Texture2D tY : register(t0);
            Texture2D tU : register(t1);
            Texture2D tV : register(t2);
            SamplerState sLinear : register(s0);

            cbuffer Constants : register(b0)
            {
                float2 texelSize;
                float  sharpness;
                uint   isNv12;
                uint   isBt709;
                uint   isFullRange;
                float2 _pad;
            };

            struct PSIn
            {
                float4 pos : SV_Position;
                float2 uv  : TEXCOORD0;
            };

            float4 PSMain(PSIn input) : SV_Target
            {
                float yC = tY.SampleLevel(sLinear, input.uv, 0.0f).r;
                float y = yC;

                if (sharpness > 0.01f)
                {
                    float yN = tY.SampleLevel(sLinear, input.uv + float2(0.0f, -texelSize.y), 0.0f).r;
                    float yS = tY.SampleLevel(sLinear, input.uv + float2(0.0f,  texelSize.y), 0.0f).r;
                    float yW = tY.SampleLevel(sLinear, input.uv + float2(-texelSize.x, 0.0f), 0.0f).r;
                    float yE = tY.SampleLevel(sLinear, input.uv + float2( texelSize.x, 0.0f), 0.0f).r;

                    float minY = min(yC, min(min(yN, yS), min(yW, yE)));
                    float maxY = max(yC, max(max(yN, yS), max(yW, yE)));
                    float avgN = 0.25f * (yN + yS + yW + yE);
                    float highPass = yC - avgN;
                    float localContrast = maxY - minY;
                    float weight = clamp(sharpness, 0.0f, 1.0f) * saturate(localContrast * 4.0f);
                    y = clamp(yC + highPass * (weight * 1.25f), minY, maxY);
                }

                float2 uvSample = tU.SampleLevel(sLinear, input.uv, 0.0f).rg;
                float u = uvSample.x;
                float v;
                if (isNv12 != 0u)
                {
                    v = uvSample.y;
                }
                else
                {
                    v = tV.SampleLevel(sLinear, input.uv, 0.0f).r;
                }

                float yNorm;
                float uNorm;
                float vNorm;

                if (isFullRange != 0u)
                {
                    yNorm = y;
                    uNorm = u - (128.0f / 255.0f);
                    vNorm = v - (128.0f / 255.0f);
                }
                else
                {
                    yNorm = max(0.0f, (y - (16.0f / 255.0f)) * (255.0f / 219.0f));
                    uNorm = (u - (128.0f / 255.0f)) * (255.0f / 224.0f);
                    vNorm = (v - (128.0f / 255.0f)) * (255.0f / 224.0f);
                }

                float3 rgb;
                if (isBt709 != 0u)
                {
                    rgb.r = yNorm + 1.5748f * vNorm;
                    rgb.g = yNorm - 0.187324f * uNorm - 0.468124f * vNorm;
                    rgb.b = yNorm + 1.8556f * uNorm;
                }
                else
                {
                    rgb.r = yNorm + 1.402f * vNorm;
                    rgb.g = yNorm - 0.344136f * uNorm - 0.714136f * vNorm;
                    rgb.b = yNorm + 1.772f * uNorm;
                }

                return float4(saturate(rgb), 1.0f);
            }
            """;
    }
}
