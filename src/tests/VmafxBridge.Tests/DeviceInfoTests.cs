using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace VmafxBridge.Tests
{
    /// <summary>
    /// 等价于插件中 GpuDeviceInfo.DisplayText 的格式化测试。
    /// </summary>
    [TestClass]
    public class DeviceInfoTests
    {
        private sealed class GpuDeviceInfo
        {
            public int Index { get; set; }
            public string Name { get; set; } = "";
            public long MemoryBytes { get; set; }
            public string Runtime { get; set; } = "";

            public string DisplayText
            {
                get
                {
                    var memoryText = "";
                    if (MemoryBytes > 0)
                        memoryText = " · " +
                            Math.Round(MemoryBytes / 1024.0 / 1024.0 / 1024.0, 1)
                                .ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
                    return $"显卡 {Index} · {Name}{memoryText}";
                }
            }
        }

        [TestMethod]
        public void DisplayText_ZeroMemory_NoGbSuffix()
        {
            var d = new GpuDeviceInfo { Index = 0, Name = "CPU", MemoryBytes = 0 };
            Assert.AreEqual("显卡 0 · CPU", d.DisplayText);
        }

        [TestMethod]
        public void DisplayText_EightGb_ShowsGbSuffix()
        {
            var d = new GpuDeviceInfo { Index = 1, Name = "NVIDIA RTX 3060", MemoryBytes = 8L * 1024 * 1024 * 1024 };
            var text = d.DisplayText;
            Assert.IsTrue(text.Contains("显卡 1 · NVIDIA RTX 3060"));
            Assert.IsTrue(text.Contains("8.0 GB"));
        }

        [TestMethod]
        public void DisplayText_SixGb_ShowsGbSuffix()
        {
            var d = new GpuDeviceInfo { Index = 0, Name = "GTX 1660", MemoryBytes = 6L * 1024 * 1024 * 1024 };
            var text = d.DisplayText;
            Assert.IsTrue(text.Contains("6.0 GB"));
        }

        [TestMethod]
        public void DisplayText_IncludesIndexAndName()
        {
            var d = new GpuDeviceInfo { Index = 2, Name = "Radeon RX 6700 XT", MemoryBytes = 12L * 1024 * 1024 * 1024 };
            var text = d.DisplayText;
            Assert.IsTrue(text.StartsWith("显卡 2 · Radeon RX 6700 XT"));
            Assert.IsTrue(text.EndsWith("12.0 GB"));
        }
    }
}
