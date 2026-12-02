using System;

namespace Suryacast.Core.Input
{
    /// <summary>
    /// Maps pointer coordinates inside a Stretch="Uniform" WPF viewport strictly to
    /// the rendered video sub-rectangle, rejecting clicks on letterbox/pillarbox black bars.
    /// </summary>
    public static class ViewportTouchMapper
    {
        public static bool TryMapToVideo(
            double mouseX,
            double mouseY,
            double viewportW,
            double viewportH,
            int videoW,
            int videoH,
            out float normX,
            out float normY)
        {
            if (viewportW <= 0 || viewportH <= 0 || videoW <= 0 || videoH <= 0 ||
                double.IsNaN(mouseX) || double.IsNaN(mouseY) ||
                double.IsInfinity(mouseX) || double.IsInfinity(mouseY))
            {
                normX = 0f;
                normY = 0f;
                return false;
            }

            double scale = Math.Min(viewportW / videoW, viewportH / videoH);
            double renderW = videoW * scale;
            double renderH = videoH * scale;
            double offsetX = (viewportW - renderW) * 0.5;
            double offsetY = (viewportH - renderH) * 0.5;

            if (mouseX < offsetX || mouseX > offsetX + renderW ||
                mouseY < offsetY || mouseY > offsetY + renderH)
            {
                normX = 0f;
                normY = 0f;
                return false;
            }

            normX = Math.Clamp((float)((mouseX - offsetX) / renderW), 0f, 1f);
            normY = Math.Clamp((float)((mouseY - offsetY) / renderH), 0f, 1f);
            return true;
        }
    }
}
