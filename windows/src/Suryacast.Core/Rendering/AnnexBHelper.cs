using System;

namespace Suryacast.Core.Rendering
{
    /// <summary>
    /// Fast Annex-B NAL unit scanner to detect IDR/SPS/VPS sync frames for backlog catch-up.
    /// </summary>
    public static class AnnexBHelper
    {
        public static bool ContainsSyncFrame(ReadOnlySpan<byte> data, bool isHevc)
        {
            if (data.Length < 5)
            {
                return false;
            }

            int limit = Math.Min(data.Length, 256);
            int i = 0;
            while (i <= limit - 4)
            {
                int startCodeLen = 0;
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    if (data[i + 2] == 1)
                    {
                        startCodeLen = 3;
                    }
                    else if (i <= limit - 5 && data[i + 2] == 0 && data[i + 3] == 1)
                    {
                        startCodeLen = 4;
                    }
                }

                if (startCodeLen > 0)
                {
                    int nalIndex = i + startCodeLen;
                    if (nalIndex < data.Length)
                    {
                        byte nalHeader = data[nalIndex];
                        if (isHevc)
                        {
                            int nalType = (nalHeader >> 1) & 0x3F;
                            if (nalType is 19 or 20 or 21 or 32 or 33)
                            {
                                return true;
                            }
                        }
                        else
                        {
                            int nalType = nalHeader & 0x1F;
                            if (nalType is 5 or 7)
                            {
                                return true;
                            }
                        }
                    }

                    i = nalIndex + 1;
                }
                else
                {
                    i++;
                }
            }

            return false;
        }
    }
}
