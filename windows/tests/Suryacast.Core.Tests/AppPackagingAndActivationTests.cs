using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Suryacast.Core.Tests
{
    public class AppPackagingAndActivationTests
    {
        private static string FindRepoRoot()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "windows", "src", "Suryacast.App", "Suryacast.App.csproj")))
                    return dir;
                dir = Directory.GetParent(dir)?.FullName;
            }
            throw new DirectoryNotFoundException("Could not locate repository root.");
        }

        [Fact]
        public void SuryacastIcon_ExistsAndHasMultiResolutionPngFrames()
        {
            string icoPath = Path.Combine(FindRepoRoot(), "windows", "src", "Suryacast.App", "Assets", "Suryacast.ico");
            Assert.True(File.Exists(icoPath), $"Expected icon file at {icoPath}");

            byte[] bytes = File.ReadAllBytes(icoPath);
            Assert.True(bytes.Length > 64);
            Assert.Equal(0, BitConverter.ToUInt16(bytes, 0)); // Reserved == 0
            Assert.Equal(1, BitConverter.ToUInt16(bytes, 2)); // Type == 1 (ICO)
            ushort count = BitConverter.ToUInt16(bytes, 4);
            Assert.True(count >= 4, $"Expected at least 4 icon sizes, got {count}");

            var sizes = new HashSet<int>();
            byte[] pngSig = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
            for (int i = 0; i < count; i++)
            {
                int entryOffset = 6 + i * 16;
                int width = bytes[entryOffset] == 0 ? 256 : bytes[entryOffset];
                int height = bytes[entryOffset + 1] == 0 ? 256 : bytes[entryOffset + 1];
                Assert.Equal(width, height);
                sizes.Add(width);

                uint imgSize = BitConverter.ToUInt32(bytes, entryOffset + 8);
                uint imgOffset = BitConverter.ToUInt32(bytes, entryOffset + 12);
                Assert.True(imgOffset + imgSize <= bytes.Length);
                Assert.Equal(pngSig, bytes.Skip((int)imgOffset).Take(8).ToArray());
            }

            Assert.Contains(16, sizes);
            Assert.Contains(32, sizes);
            Assert.Contains(48, sizes);
            Assert.Contains(256, sizes);
        }

        [Fact]
        public void AppProjectAndMainWindow_WireSuryacastIcon()
        {
            string root = FindRepoRoot();
            string csproj = File.ReadAllText(Path.Combine(root, "windows", "src", "Suryacast.App", "Suryacast.App.csproj"));
            string xaml = File.ReadAllText(Path.Combine(root, "windows", "src", "Suryacast.App", "MainWindow.xaml"));

            Assert.Contains("<ApplicationIcon>Assets\\Suryacast.ico</ApplicationIcon>", csproj);
            Assert.Contains("Assets\\Suryacast.ico", csproj);
            Assert.Contains("pack://application:,,,/Assets/Suryacast.ico", xaml);
        }
    }
}
